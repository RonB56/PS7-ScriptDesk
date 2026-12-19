using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.PowerShell.Services;

internal sealed class PsesEditorExecutionBridgeClient : IAsyncDisposable
{
    private const int MaximumMessageLength = 4 * 1024 * 1024;
    private static readonly TimeSpan PostCancellationSettlementTimeout = TimeSpan.FromSeconds(5);
    private readonly NamedPipeClientStream _pipe;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _activeRequestSync = new();
    private readonly Guid _hostInstanceId;
    private readonly Guid _transportRunspaceInstanceId;
    private BridgeExecutionTargetSnapshot _executionTarget;
    private readonly string _bridgeGeneration;
    private readonly int _processId;
    private ActiveRequestIdentity? _activeRequest;
    private Task<bool>? _activeCancellationDispatchTask;
    private CancellationTokenSource? _activeCancellationSettlementTimeout;
    private int _disposed;
    private int _faulted;

    public BridgeExecutionTargetSnapshot CurrentExecutionTarget => Volatile.Read(ref _executionTarget);

    private PsesEditorExecutionBridgeClient(NamedPipeClientStream pipe, string bridgeGeneration,
        int processId, Guid hostInstanceId, Guid transportRunspaceInstanceId, BridgeExecutionTargetSnapshot executionTarget)
    {
        _pipe = pipe;
        _reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, true);
        _writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true, NewLine = "\n" };
        _bridgeGeneration = bridgeGeneration;
        _processId = processId;
        _hostInstanceId = hostInstanceId;
        _transportRunspaceInstanceId = transportRunspaceInstanceId;
        _executionTarget = executionTarget;
    }

    public static async Task<PsesEditorExecutionBridgeClient> ConnectAsync(string pipeName, string secret,
        int expectedProcessId, string expectedGeneration, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(15000, cancellationToken).ConfigureAwait(false);
            var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, true);
            var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true, NewLine = "\n" };
            await writer.WriteLineAsync(JsonSerializer.Serialize(new { Operation = "authenticate", Token = secret })).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var ready = JsonDocument.Parse(await ReadBoundedLineAsync(reader, timeout.Token).ConfigureAwait(false));
            var root = ready.RootElement;
            var actualProcessId = GetProperty(root, "ProcessId").GetInt32();
            var actualGeneration = GetProperty(root, "Generation").GetString();
            var host = GetProperty(root, "HostInstanceId").GetGuid();
            var runspace = GetProperty(root, "RunspaceInstanceId").GetGuid();
            var executionTarget = ReadExecutionTarget(root);
            if (GetProperty(root, "Operation").GetString() != "ready" ||
                GetProperty(root, "Status").GetString() != "Authenticated" || actualProcessId != expectedProcessId ||
                GetProperty(root, "ProtocolVersion").GetInt32() != 2 ||
                !string.Equals(actualGeneration, expectedGeneration, StringComparison.Ordinal) || host == Guid.Empty || runspace == Guid.Empty)
                throw new InvalidOperationException("The PSES bridge readiness identity did not match the launched session.");

            var client = new PsesEditorExecutionBridgeClient(pipe, actualGeneration!, actualProcessId, host, runspace, executionTarget);
            pipe = null!;
            reader.Dispose();
            writer.Dispose();
            return client;
        }
        finally
        {
            pipe?.Dispose();
        }
    }

    public async Task<BridgeExecutionResult> ExecuteAsync(Guid requestId, long sessionGeneration,
        string script, bool scriptScope, CancellationToken cancellationToken, EditorExecutionTarget? expectedTarget = null)
        => await ExecuteCoreAsync(requestId, sessionGeneration, script, scriptScope ? "Script" : "Current", cancellationToken, expectedTarget: expectedTarget)
            .ConfigureAwait(false);

    public Task<BridgeExecutionResult> ExecuteFileAsync(Guid requestId, long sessionGeneration,
        string scriptPath, CancellationToken cancellationToken, string? expectedContentHash = null, EditorExecutionTarget? expectedTarget = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scriptPath);
        return ExecuteCoreAsync(requestId, sessionGeneration, scriptPath, "File", cancellationToken, expectedContentHash, expectedTarget);
    }

    public Task<BridgeExecutionResult> ExecuteFilesystemAsync(Guid requestId, long sessionGeneration,
        string requestJson, CancellationToken cancellationToken, EditorExecutionTarget expectedTarget) =>
        ExecuteCoreAsync(requestId, sessionGeneration, requestJson, "Filesystem", cancellationToken, expectedTarget: expectedTarget);

    public async Task<BridgeExecutionReadinessSnapshot> GetExecutionReadinessAsync(
        long sessionGeneration, CancellationToken cancellationToken)
    {
        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var requestId = Guid.NewGuid().ToString("N");
            await WriteMessageAsync(new BridgeMessage
            {
                Operation = "readiness",
                RequestId = requestId,
                ProcessId = _processId,
                Generation = _bridgeGeneration,
                HostInstanceId = _hostInstanceId,
                RunspaceInstanceId = _transportRunspaceInstanceId,
                SessionGeneration = sessionGeneration,
                ProtocolVersion = 2
            }, cancellationToken).ConfigureAwait(false);

            using var response = JsonDocument.Parse(await ReadBoundedLineAsync(_reader, cancellationToken).ConfigureAwait(false));
            var root = response.RootElement;
            if (GetProperty(root, "Operation").GetString() != "readiness" ||
                GetProperty(root, "RequestId").GetString() != requestId)
                throw new InvalidDataException("The PSES bridge returned a readiness snapshot for a different request.");
            ValidateIdentity(root, sessionGeneration);
            var executionTarget = ReadExecutionTarget(root);
            Volatile.Write(ref _executionTarget, executionTarget);
            return new(
                GetProperty(root, "Status").GetString() == "Ready",
                GetProperty(root, "DebugServerGeneration").GetInt64(),
                GetProperty(root, "DebuggerContextActive").GetBoolean(),
                GetProperty(root, "DebugExecutionActive").GetBoolean(),
                GetProperty(root, "DebuggerStopped").GetBoolean(),
                GetProperty(root, "DebugServerActive").GetBoolean(),
                GetProperty(root, "ForegroundExecutionActive").GetBoolean(),
                executionTarget.IsRemote,
                executionTarget.ComputerName,
                executionTarget.Generation);
        }
        catch
        {
            FaultConnection();
            throw;
        }
        finally { _requestGate.Release(); }
    }

    private async Task<BridgeExecutionResult> ExecuteCoreAsync(Guid requestId, long sessionGeneration,
        string script, string scope, CancellationToken cancellationToken, string? expectedContentHash = null,
        EditorExecutionTarget? expectedTarget = null)
    {
        if (requestId == Guid.Empty) throw new ArgumentException("A request identity is required.", nameof(requestId));
        ArgumentNullException.ThrowIfNull(script);
        var capturedTarget = Volatile.Read(ref _executionTarget);
        expectedTarget ??= new(capturedTarget.RunspaceInstanceId, capturedTarget.Generation);
        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var settlementTimeout = new CancellationTokenSource();
        ActiveRequestIdentity? activeRequest = null;
        if (CurrentExecutionTarget.RunspaceInstanceId != expectedTarget.RunspaceInstanceId ||
            CurrentExecutionTarget.Generation != expectedTarget.Generation)
        {
            _requestGate.Release();
            throw new InvalidOperationException("The execution target changed before bridge admission.");
        }
        try
        {
            var publishedRequest = new ActiveRequestIdentity(requestId.ToString("N"), sessionGeneration);
            activeRequest = publishedRequest;
            lock (_activeRequestSync)
            {
                ThrowIfDisposed();
                if (_activeRequest is not null)
                    throw new InvalidOperationException("A PSES bridge request identity is already active.");
                _activeCancellationDispatchTask = null;
                _activeCancellationSettlementTimeout = settlementTimeout;
                Volatile.Write(ref _activeRequest, publishedRequest);
            }
            var executionTarget = Volatile.Read(ref _executionTarget);
            var request = new BridgeMessage
            {
                Operation = "execute", RequestId = requestId.ToString("N"), ProcessId = _processId,
                Generation = _bridgeGeneration, HostInstanceId = _hostInstanceId, RunspaceInstanceId = _transportRunspaceInstanceId,
                ExecutionTargetRunspaceInstanceId = executionTarget.RunspaceInstanceId,
                ExecutionTargetGeneration = executionTarget.Generation,
                Scope = scope, Script = script, ExpectedContentHash = expectedContentHash, SessionGeneration = sessionGeneration,
                ProtocolVersion = 2
            };
            // Once the request identity is published, cancellation is handled by the correlated
            // cancel message below. Cancelling a partially flushed execute frame can fault the
            // protocol stream before the provider has a chance to acknowledge cancellation.
            await WriteMessageAsync(request, _lifetime.Token).ConfigureAwait(false);

            var cancellationAcknowledged = false;
            using var waitToken = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, settlementTimeout.Token);
            using var cancelRegistration = cancellationToken.Register(static state =>
            {
                var tuple = ((PsesEditorExecutionBridgeClient Client, ActiveRequestIdentity Identity))state!;
                tuple.Client.StartCancellationDispatch(tuple.Identity);
            }, (this, publishedRequest));
            while (true)
            {
                string line;
                try
                {
                    line = await ReadBoundedLineAsync(_reader, waitToken.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested && settlementTimeout.IsCancellationRequested && !_lifetime.IsCancellationRequested)
                {
                    throw new EditorBridgeSettlementException(
                        "The PSES bridge did not confirm terminal request settlement within the bounded cancellation window.", ex);
                }
                using var response = JsonDocument.Parse(line);
                var root = response.RootElement;
                var operation = TryGetProperty(root, "Operation", out var responseOperation) ? responseOperation.GetString() : null;
                if (!TryGetProperty(root, "RequestId", out var responseId) || responseId.GetString() != requestId.ToString("N"))
                    throw new InvalidDataException("The PSES bridge returned a completion for a different request.");
                ValidateIdentity(root, sessionGeneration, executionTarget);
                if (operation == "cancelAcknowledged")
                {
                    cancellationAcknowledged = GetProperty(root, "Status").GetString() == "CancellationRequested";
                    continue;
                }
                if (operation != "complete") throw new InvalidDataException("The PSES bridge returned an unexpected response.");
                var status = GetProperty(root, "Status").GetString();
                return new(status switch
                {
                    "Completed" => BridgeExecutionStatus.Completed,
                    "Cancelled" => BridgeExecutionStatus.Cancelled,
                    "Rejected" => BridgeExecutionStatus.Rejected,
                    _ => BridgeExecutionStatus.Failed
                }, cancellationAcknowledged, TryGetProperty(root, "Error", out var error) ? error.GetString() : null,
                    TryGetProperty(root, "FilesystemResult", out var data) ? data.GetString() : null);
            }
        }
        catch
        {
            FaultConnection();
            throw;
        }
        finally
        {
            ActiveRequestIdentity? completedIdentity;
            lock (_activeRequestSync)
            {
                completedIdentity = ReferenceEquals(_activeRequest, activeRequest) ? _activeRequest : null;
                if (completedIdentity is not null)
                {
                    Volatile.Write(ref _activeRequest, null);
                    _activeCancellationDispatchTask = null;
                    _activeCancellationSettlementTimeout = null;
                }
            }
            completedIdentity?.Settled.TrySetResult(true);
            _requestGate.Release();
        }
    }

    private static JsonElement GetProperty(JsonElement root, string name) =>
        TryGetProperty(root, name, out JsonElement value)
            ? value
            : throw new InvalidDataException($"The PSES bridge response omitted the '{name}' field.");

    private static bool TryGetProperty(JsonElement root, string name, out JsonElement value)
    {
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static BridgeExecutionTargetSnapshot ReadExecutionTarget(JsonElement root) => new(
        GetProperty(root, "ExecutionTargetRunspaceInstanceId").GetGuid(),
        GetProperty(root, "ExecutionTargetGeneration").GetInt64(),
        GetProperty(root, "IsRemoteRunspace").GetBoolean(),
        GetProperty(root, "ComputerName").GetString() ?? string.Empty,
        TryGetProperty(root, "SshHost", out var sshHost) ? sshHost.GetString() : null,
        TryGetProperty(root, "SshUserName", out var sshUser) ? sshUser.GetString() : null,
        TryGetProperty(root, "SshPort", out var sshPort) && sshPort.ValueKind == JsonValueKind.Number ? sshPort.GetInt32() : null,
        TryGetProperty(root, "SshKeyFilePath", out var sshKey) ? sshKey.GetString() : null,
        TryGetProperty(root, "ConnectionMethod", out var method) ? method.GetString() : null,
        TryGetProperty(root, "ConnectionHost", out var host) ? host.GetString() : null,
        TryGetProperty(root, "ConnectionPort", out var port) && port.ValueKind == JsonValueKind.Number ? port.GetInt32() : null,
        TryGetProperty(root, "UseSsl", out var ssl) && ssl.ValueKind is JsonValueKind.True or JsonValueKind.False ? ssl.GetBoolean() : null,
        TryGetProperty(root, "ConfigurationName", out var config) ? config.GetString() : null,
        TryGetProperty(root, "RemotePowerShellVersion", out var version) ? version.GetString() : null,
        TryGetProperty(root, "WinRmAuthentication", out var auth) ? auth.GetString() : null,
        TryGetProperty(root, "HasExplicitCredential", out var credential) && credential.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? credential.GetBoolean() : null,
        TryGetProperty(root, "SshSubsystem", out var subsystem) ? subsystem.GetString() : null);

    private void ValidateIdentity(JsonElement root, long sessionGeneration, BridgeExecutionTargetSnapshot? expectedTarget = null)
    {
        var actualTarget = ReadExecutionTarget(root);
        if (GetProperty(root, "ProtocolVersion").GetInt32() != 2 ||
            GetProperty(root, "ProcessId").GetInt32() != _processId ||
            GetProperty(root, "Generation").GetString() != _bridgeGeneration ||
            GetProperty(root, "HostInstanceId").GetGuid() != _hostInstanceId ||
            GetProperty(root, "RunspaceInstanceId").GetGuid() != _transportRunspaceInstanceId ||
            GetProperty(root, "SessionGeneration").GetInt64() != sessionGeneration ||
            (expectedTarget is not null &&
                (GetProperty(root, "AdmittedTargetRunspaceInstanceId").GetGuid() != expectedTarget.RunspaceInstanceId ||
                    GetProperty(root, "AdmittedTargetGeneration").GetInt64() != expectedTarget.Generation)))
            throw new InvalidDataException("The PSES bridge response belonged to a stale or incompatible session.");
        Volatile.Write(ref _executionTarget, actualTarget);
    }

    private Task<bool> StartCancellationDispatch(ActiveRequestIdentity identity)
    {
        lock (_activeRequestSync)
        {
            if (!ReferenceEquals(_activeRequest, identity)) return Task.FromResult(false);
            try { _activeCancellationSettlementTimeout?.CancelAfter(PostCancellationSettlementTimeout); }
            catch (ObjectDisposedException) { }
            return _activeCancellationDispatchTask ??= SendCancelBestEffortAsync(identity, duringDispose: false);
        }
    }

    private async Task<bool> SendCancelBestEffortAsync(ActiveRequestIdentity identity, bool duringDispose)
    {
        try
        {
            if (!duringDispose && !ReferenceEquals(Volatile.Read(ref _activeRequest), identity)) return false;
            if (Volatile.Read(ref _faulted) != 0) return false;
            await WriteMessageAsync(new BridgeMessage
            {
                Operation = "cancel", RequestId = identity.RequestId, ProcessId = _processId, Generation = _bridgeGeneration,
                HostInstanceId = _hostInstanceId, RunspaceInstanceId = _transportRunspaceInstanceId,
                SessionGeneration = identity.SessionGeneration, ProtocolVersion = 2
            }, _lifetime.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception) { return false; }
    }

    public async Task<bool> RequestActiveCancellationAsync()
    {
        var identity = Volatile.Read(ref _activeRequest);
        if (identity is not null && ReferenceEquals(identity, Volatile.Read(ref _activeRequest)))
        {
            await StartCancellationDispatch(identity).ConfigureAwait(false);
            return true;
        }
        return false;
    }

    public Task<bool> FlushActiveCancellationDispatchAsync()
    {
        var identity = Volatile.Read(ref _activeRequest);
        if (identity is not null && ReferenceEquals(identity, Volatile.Read(ref _activeRequest)))
            return StartCancellationDispatch(identity);
        return Task.FromResult(false);
    }

    public Task<bool> FlushCancellationDispatchAsync(Guid requestId)
    {
        var identity = Volatile.Read(ref _activeRequest);
        if (identity is not null &&
            identity.RequestId == requestId.ToString("N") &&
            ReferenceEquals(identity, Volatile.Read(ref _activeRequest)))
        {
            return StartCancellationDispatch(identity);
        }

        return Task.FromResult(false);
    }

    private async Task WriteMessageAsync(BridgeMessage message, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(message);
        if (json.Length > MaximumMessageLength) throw new InvalidDataException("The editor bridge request exceeded the configured size limit.");
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await _writer.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false); await _writer.FlushAsync(cancellationToken).ConfigureAwait(false); }
        finally { _writeGate.Release(); }
    }

    private static async Task<string> ReadBoundedLineAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var line = new StringBuilder(1024);
        var buffer = new char[1];
        while (true)
        {
            int read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("The PSES bridge closed before completing a response.");
            if (buffer[0] == '\n') return line.ToString();
            if (buffer[0] != '\r')
            {
                if (line.Length >= MaximumMessageLength) throw new InvalidDataException("The PSES bridge response exceeded the configured size limit.");
                line.Append(buffer[0]);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        ActiveRequestIdentity? activeRequest;
        lock (_activeRequestSync)
        {
            if (_disposed != 0) return;
            _disposed = 1;
            activeRequest = _activeRequest;
        }
        if (activeRequest is not null)
            await SendCancelBestEffortAsync(activeRequest, true).ConfigureAwait(false);
        _lifetime.Cancel();
        try { _pipe.Dispose(); } catch (IOException) { } catch (ObjectDisposedException) { }
        bool requestSettled = activeRequest is null ||
            await Task.WhenAny(activeRequest.Settled.Task, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false) == activeRequest.Settled.Task;
        if (requestSettled)
        {
            _reader.Dispose();
            try { _writer.Dispose(); } catch (IOException) { } catch (ObjectDisposedException) { }
            _lifetime.Dispose();
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed != 0) throw new ObjectDisposedException(nameof(PsesEditorExecutionBridgeClient));
        if (_faulted != 0) throw new InvalidOperationException("The PSES bridge protocol stream is faulted and cannot be reused.");
    }

    private void FaultConnection()
    {
        if (Interlocked.Exchange(ref _faulted, 1) == 0)
        {
            _lifetime.Cancel();
            try { _pipe.Dispose(); } catch (IOException) { } catch (ObjectDisposedException) { }
        }
    }

    private sealed class ActiveRequestIdentity(string requestId, long sessionGeneration)
    {
        public string RequestId { get; } = requestId;
        public long SessionGeneration { get; } = sessionGeneration;
        public TaskCompletionSource<bool> Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class BridgeMessage
    {
        public string? Operation { get; init; }
        public string? RequestId { get; init; }
        public int ProcessId { get; init; }
        public string? Generation { get; init; }
        public Guid HostInstanceId { get; init; }
        public Guid RunspaceInstanceId { get; init; }
        public Guid ExecutionTargetRunspaceInstanceId { get; init; }
        public long ExecutionTargetGeneration { get; init; }
        public string? Scope { get; init; }
        public string? Script { get; init; }
        public string? ExpectedContentHash { get; init; }
        public long SessionGeneration { get; init; }
        public int ProtocolVersion { get; init; }
    }
}

internal enum BridgeExecutionStatus { Completed, Cancelled, Rejected, Failed }
internal sealed record BridgeExecutionResult(BridgeExecutionStatus Status, bool CancellationAcknowledged, string? Error,
    string? FilesystemResult = null);
internal sealed record BridgeExecutionTargetSnapshot(Guid RunspaceInstanceId, long Generation, bool IsRemote, string ComputerName, string? SshHost = null, string? SshUserName = null, int? SshPort = null, string? SshKeyFilePath = null,
    string? ConnectionMethod = null, string? ConnectionHost = null, int? ConnectionPort = null,
    bool? UseSsl = null, string? ConfigurationName = null, string? RemotePowerShellVersion = null,
    string? WinRmAuthentication = null, bool? HasExplicitCredential = null, string? SshSubsystem = null);
internal sealed record BridgeExecutionReadinessSnapshot(bool IsReady, long DebugServerGeneration,
    bool DebuggerContextActive, bool DebugExecutionActive, bool DebuggerStopped,
    bool DebugServerActive, bool ForegroundExecutionActive, bool IsRemoteRunspace,
    string ComputerName, long ExecutionTargetGeneration);
internal sealed class EditorBridgeSettlementException(string message, Exception innerException)
    : IOException(message, innerException);
