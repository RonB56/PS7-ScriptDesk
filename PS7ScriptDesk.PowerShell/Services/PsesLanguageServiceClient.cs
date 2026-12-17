using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.PowerShell.Services;

/// <summary>Request-capable client for the pinned VS Code/PSES language-service contract.</summary>
public sealed class PsesLanguageServiceClient : IPsesStructuredExecutionAdapter
{
    private readonly ConcurrentDictionary<int, PendingRequest> _pending = new();
    private readonly ConcurrentDictionary<Guid, int> _requestIds = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SemaphoreSlim _evaluationGate = new(1, 1);
    private readonly SemaphoreSlim _completionGate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly Dictionary<string, SyncedDocument> _openDocuments = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _lifetime;
    private Stream? _pipe;
    private Task? _readerTask;
    private Func<string, CancellationToken, Task>? _sendSyntheticTerminalInputAsync;
    private Func<int, string, bool, Task<bool>>? _openEditorFileAsync;
    private bool _busy;
    private long _busyNotificationSequence;
    private long _lastIdleNotificationSequence;
    private long _psesWireNotificationSequence;
    private long _lastPsesWireIdleSequence;
    private long _psesIdleNotificationCount;
    private int _nextRequestId;
    private int _disposed;
    private int _gracefulExitNotificationInFlight;
    private int _processId;
    private long? _processStartUtcTicks;
    private Guid _runtimeSessionIdentity;

    public event Action<bool>? BusyChanged;
    public event Action? ConsolePromptReadyObserved;
    public event Action<Exception>? SessionFaulted;
    public int SessionGeneration { get; private set; }
    internal Guid RuntimeSessionIdentity => _runtimeSessionIdentity;
    internal long? RuntimeGeneration { get; private set; }
    internal bool RuntimeIdentityVerified { get; private set; }
    internal long? ProcessStartUtcTicks => _processStartUtcTicks;
    internal bool PsesLifecycleContractVerified { get; private set; }
    internal string PsesLifecycleVersion { get; private set; } = "unverified";
    public bool IsInitialized { get; private set; }
    internal int PendingRequestCount => _pending.Count;
    internal bool GracefulExitNotificationInFlight => Volatile.Read(ref _gracefulExitNotificationInFlight) != 0;

    internal void SetEditorOpenHandler(Func<int, string, bool, Task<bool>>? handler)
        => _openEditorFileAsync = handler;

    internal async Task<bool> RequestNativeClearAsync(Guid requestId, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (!IsInitialized) throw new InvalidOperationException("PSES is not initialized.");
        var response = await SendRequestAsync("scriptDesk/clearNativeScreen",
            new { marker = requestId.ToString("N") }, cancellationToken, requestId).ConfigureAwait(false);
        if (response.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
            throw new InvalidOperationException($"Native clear protocol failed: {SanitizeProtocolErrorMessage(error.ToString())}");
        var status = response.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.String
            ? result.GetString() : null;
        if (status != "Cleared")
            throw new InvalidOperationException($"Native clear rejected: {status ?? "InvalidResponse"}.");
        return true;
    }

    internal async Task<string> GetCurrentUserCurrentHostProfilePathAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (!IsInitialized) throw new InvalidOperationException("The PSES language-service session is not ready.");
        await _evaluationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsBusy) await WaitForIdleAsync(cancellationToken).ConfigureAwait(false);
            var response = await SendRequestAsync("scriptDesk/getCurrentUserCurrentHostProfilePath", new { }, cancellationToken).ConfigureAwait(false);
            if (response.TryGetProperty("error", out var error))
                throw new InvalidOperationException($"PSES could not read the native profile path: {SanitizeProtocolErrorMessage(error.ToString())}");
            if (!response.TryGetProperty("result", out var value) || value.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(value.GetString()))
                throw new InvalidOperationException("PSES did not return the native current-user/current-host profile path.");
            if (IsBusy) await WaitForIdleAsync(cancellationToken).ConfigureAwait(false);
            return value.GetString()!;
        }
        finally { _evaluationGate.Release(); }
    }

    internal async Task RequestGracefulShutdownAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (!IsInitialized || _pipe is null)
            throw new InvalidOperationException("The authoritative PSES language service is unavailable for graceful shutdown.");
        JsonElement response = await SendRequestAsync("shutdown", null, cancellationToken).ConfigureAwait(false);
        DeveloperDiagnostics.LogInfo("PSES", "LSP shutdown response received.", Metadata());
        if (response.TryGetProperty("error", out JsonElement error) && error.ValueKind != JsonValueKind.Null)
        {
            string errorCode = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out JsonElement code)
                ? code.ToString()
                : "unknown";
            string errorMessage = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out JsonElement message)
                && message.ValueKind == JsonValueKind.String
                    ? SanitizeProtocolErrorMessage(message.GetString())
                    : "No protocol error message was supplied.";

            DeveloperDiagnostics.LogWarning("PSES", "PSES rejected the LSP shutdown request.", Metadata(new()
            {
                ["protocolMethod"] = "shutdown",
                ["protocolErrorCode"] = errorCode,
                ["protocolErrorMessage"] = errorMessage
            }));
            throw new InvalidOperationException($"PSES rejected LSP shutdown (code {errorCode}): {errorMessage}");
        }

        // Match OmniSharp's ILanguageClient.SendExit(), which sends ExitParams.Instance,
        // so the server-side IExitHandler receives a bindable empty params object.
        Volatile.Write(ref _gracefulExitNotificationInFlight, 1);
        try
        {
            await SendNotificationAsync("exit", new { }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Volatile.Write(ref _gracefulExitNotificationInFlight, 0);
            throw;
        }
        DeveloperDiagnostics.LogInfo("PSES", "LSP shutdown response was accepted and the exit notification was sent; transport remains open until owned-process cleanup.", Metadata());
    }

    internal async Task<bool> TryCancelActiveConsoleCommandAsync(CancellationToken cancellationToken)
    {
        if (!IsInitialized || _pipe is null)
        {
            return false;
        }

        using var boundedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        boundedCancellation.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            JsonElement response = await SendRequestAsync(
                "powerShell/cancelConsoleCommand",
                new { },
                boundedCancellation.Token).ConfigureAwait(false);
            bool accepted = response.ValueKind == JsonValueKind.Object &&
                response.TryGetProperty("result", out JsonElement result) && result.ValueKind == JsonValueKind.True;
            string? protocolErrorCode = response.ValueKind == JsonValueKind.Object &&
                response.TryGetProperty("error", out JsonElement error) &&
                error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out JsonElement code)
                    ? code.ToString()
                    : null;
            DeveloperDiagnostics.LogInfo("PSESBridge", "PSES active-console cancellation request completed.", Metadata(new()
            {
                ["accepted"] = accepted,
                ["responseKind"] = response.ValueKind.ToString(),
                ["protocolErrorCode"] = protocolErrorCode,
                ["contentOmitted"] = true
            }));
            return accepted;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException or EndOfStreamException or ObjectDisposedException or InvalidOperationException)
        {
            DeveloperDiagnostics.LogWarning("PSESBridge", "Active console cancellation request was unavailable; native ETX remains the fallback.", Metadata(new()
            {
                ["exceptionType"] = ex.GetType().Name,
                ["requestTimeoutMilliseconds"] = 2000,
                ["contentOmitted"] = true
            }));
            return false;
        }
    }

    public Task InitializeAsync(string languageServicePipePath, int processId, int sessionGeneration, Func<string, CancellationToken, Task> sendSyntheticTerminalInputAsync, CancellationToken cancellationToken = default)
        => InitializeAsync(languageServicePipePath, processId, sessionGeneration, sendSyntheticTerminalInputAsync, cancellationToken, enableProfileLoading: false);

    internal async Task InitializeAsync(string languageServicePipePath, int processId, int sessionGeneration, Func<string, CancellationToken, Task> sendSyntheticTerminalInputAsync, CancellationToken cancellationToken, bool enableProfileLoading, string? initialWorkingDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(languageServicePipePath);
        ArgumentNullException.ThrowIfNull(sendSyntheticTerminalInputAsync);
        ThrowIfDisposed();
        if (IsInitialized) throw new InvalidOperationException("The PSES language-service client is already initialized.");
        var pipeName = languageServicePipePath[(languageServicePipePath.LastIndexOf('\\') + 1)..];
        if (string.IsNullOrWhiteSpace(pipeName)) throw new InvalidOperationException("PSES language-service pipe name was empty.");
        WritePipeForensics(new
        {
            eventName = "client-connect-attempt",
            utc = DateTimeOffset.UtcNow,
            monotonicTimestamp = Stopwatch.GetTimestamp(),
            clientProcessId = Environment.ProcessId,
            serverProcessId = processId,
            languageServicePipePath,
            pipeName,
            serverProcess = GetProcessForensics(processId)
        });
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            await InitializeConnectedAsync(pipe, processId, sessionGeneration, sendSyntheticTerminalInputAsync, cancellationToken, enableProfileLoading, initialWorkingDirectory).ConfigureAwait(false);
            WritePipeForensics(new
            {
                eventName = "client-connect-success",
                utc = DateTimeOffset.UtcNow,
                monotonicTimestamp = Stopwatch.GetTimestamp(),
                clientProcessId = Environment.ProcessId,
                serverProcessId = processId,
                languageServicePipePath,
                pipeName
            });
        }
        catch (Exception exception)
        {
            var hresult = Marshal.GetHRForException(exception);
            WritePipeForensics(new
            {
                eventName = "client-connect-failure",
                utc = DateTimeOffset.UtcNow,
                monotonicTimestamp = Stopwatch.GetTimestamp(),
                clientProcessId = Environment.ProcessId,
                serverProcessId = processId,
                languageServicePipePath,
                pipeName,
                serverProcess = GetProcessForensics(processId),
                exceptionType = exception.GetType().FullName,
                exceptionMessage = exception.Message,
                hresult = $"0x{hresult:X8}",
                nativeErrorCode = hresult is unchecked((int)0x80070000) or unchecked((int)0x80004000) ? (int?)null : hresult & 0xFFFF,
                nativeErrorMessage = hresult is unchecked((int)0x80070000) or unchecked((int)0x80004000) ? null : new Win32Exception(hresult & 0xFFFF).Message,
                stack = exception.ToString()
            });
            if (int.TryParse(Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PIPE_FORENSICS_HOLD_MS"), out var holdMilliseconds) && holdMilliseconds > 0)
            {
                Thread.Sleep(Math.Min(holdMilliseconds, 30000));
            }
            // The stream is still local when ConnectAsync or the handshake fails.
            // Dispose it here so failed startup cannot strand a connected pipe.
            pipe.Dispose();
            throw;
        }
    }

    private static object GetProcessForensics(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return new
            {
                alive = !process.HasExited,
                processName = process.ProcessName,
                sessionId = process.SessionId,
                startTimeUtc = process.StartTime.ToUniversalTime(),
                architecture = process.MainModule?.FileName,
                clientIdentity = SafeIdentity(process),
                clientProcessId = Environment.ProcessId
            };
        }
        catch (Exception exception)
        {
            return new { alive = (bool?)null, error = exception.GetType().FullName + ": " + exception.Message };
        }
    }

    private static string SafeIdentity(Process process)
    {
        if (!OperatingSystem.IsWindows()) return "<non-windows>";
        return SafeWindowsIdentity(process);
    }

    [SupportedOSPlatform("windows")]
    private static string SafeWindowsIdentity(Process process)
    {
        try
        {
            using var identity = new WindowsIdentity(process.Handle);
            return identity.Name ?? "<unnamed>";
        }
        catch (Exception exception)
        {
            return "<unavailable:" + exception.GetType().Name + ">";
        }
    }

    private static void WritePipeForensics(object record)
    {
        var path = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PIPE_FORENSICS_PATH");
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var line = JsonSerializer.Serialize(record) + Environment.NewLine;
            File.AppendAllText(path, line, Encoding.UTF8);
        }
        catch
        {
            // Forensic output is strictly opt-in and must never affect session startup.
        }
    }

    internal Task InitializeConnectedAsync(Stream transport, int processId, int sessionGeneration, Func<string, CancellationToken, Task> sendSyntheticTerminalInputAsync, CancellationToken cancellationToken = default)
        => InitializeConnectedAsync(transport, processId, sessionGeneration, sendSyntheticTerminalInputAsync, cancellationToken, enableProfileLoading: false);

    internal async Task InitializeConnectedAsync(Stream transport, int processId, int sessionGeneration, Func<string, CancellationToken, Task> sendSyntheticTerminalInputAsync, CancellationToken cancellationToken, bool enableProfileLoading, string? initialWorkingDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(sendSyntheticTerminalInputAsync);
        ThrowIfDisposed();
        if (IsInitialized || _pipe is not null) throw new InvalidOperationException("The PSES language-service client is already initialized.");
        _sendSyntheticTerminalInputAsync = sendSyntheticTerminalInputAsync;
        SessionGeneration = sessionGeneration;
        _processId = processId;
        _runtimeSessionIdentity = Guid.NewGuid();
        _processStartUtcTicks = TryGetProcessStartUtcTicks(processId);
        _pipe = transport;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _readerTask = Task.Run(() => ReadLoopAsync(_lifetime.Token), CancellationToken.None);
        try
        {
            var initialize = await SendRequestAsync("initialize", new
            {
                processId = (int?)null,
                clientInfo = new { name = "Visual Studio Code", version = "1.105.0" },
                locale = "en", rootPath = (string?)null, rootUri = (string?)null,
                capabilities = new { }, trace = "off", workspaceFolders = (object?)null,
                initializationOptions = new { enableProfileLoading, initialWorkingDirectory = Path.GetFullPath(initialWorkingDirectory ?? Environment.CurrentDirectory), shellIntegrationScript = (string?)null }
            }, cancellationToken, requestTimeout: StartupInitializationTimeout).ConfigureAwait(false);
            if (initialize.TryGetProperty("error", out var initializeError)) throw new InvalidOperationException($"PSES initialize failed: {initializeError.GetRawText()}");
            await SendNotificationAsync("initialized", new { }, cancellationToken).ConfigureAwait(false);
            await SendNotificationAsync("workspace/didChangeConfiguration", new { settings = new { } }, cancellationToken).ConfigureAwait(false);
            IsInitialized = true;
            DeveloperDiagnostics.LogInfo("PSES", "PSES language-service adapter initialized.", Metadata());
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task<PsesStructuredEvaluationResult> EvaluateAsync(Guid requestId, string expression, CancellationToken cancellationToken = default)
        => EvaluateAsync(requestId, expression, cancellationToken, null);

    public async Task<PsesStructuredEvaluationResult> EvaluateAsync(Guid requestId, string expression, CancellationToken cancellationToken, Action? onRequestSubmitted)
    {
        ArgumentNullException.ThrowIfNull(expression); ThrowIfDisposed();
        if (!IsInitialized) throw new InvalidOperationException("The PSES language-service client is not initialized.");
        await _evaluationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var observedBusy = false;
        int? protocolRequestId = null;
        long? responseSequence = null;
        long? idleCountAtResponse = null;
        try
        {
            observedBusy = IsBusy;
            var evaluationStartNotificationSequence = BusyNotificationSequence;
            if (observedBusy) await WaitForIdleAsync(cancellationToken).ConfigureAwait(false);

            // A foreground evaluation can legitimately outlive a language-service request timeout.
            // Its owner supplies cancellation, and a lost pipe faults the pending response.
            var response = await SendRequestAsync("evaluate", new { expression }, cancellationToken, requestId,
                waitForForegroundCompletion: true,
                protocolIdAssigned: id =>
                {
                    onRequestSubmitted?.Invoke();
                    protocolRequestId = id;
                    if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                        ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("PsesEvaluationSubmitted",
                            RequestId: requestId, ProtocolRequestId: id,
                            RuntimeSessionId: RuntimeIdentityVerified ? RuntimeSessionIdentity : null,
                            RuntimeGeneration: RuntimeGeneration, TerminalGeneration: SessionGeneration,
                            ProcessId: _processId, ProcessStartUtcTicks: _processStartUtcTicks,
                            PsesVersion: PsesLifecycleVersion, EventSource: "PSES/LSP",
                            EventType: "EvaluateRequestSubmitted", CorrelationConfidence: "RequestIdentity"));
                },
                responseObserved: (_, sequence, idleCount) => { responseSequence = sequence; idleCountAtResponse = idleCount; }).ConfigureAwait(false);
            var hasResult = response.TryGetProperty("result", out var resultElement);
            WritePipeForensics(new
            {
                eventName = "evaluate-response-shape",
                utc = DateTimeOffset.UtcNow,
                requestId,
                sessionGeneration = SessionGeneration,
                responseProperties = response.ValueKind == JsonValueKind.Object
                    ? response.EnumerateObject().Select(property => property.Name).ToArray()
                    : Array.Empty<string>(),
                hasProtocolError = response.TryGetProperty("error", out _),
                hasResult,
                resultKind = hasResult ? resultElement.ValueKind.ToString() : null,
                resultProperties = hasResult && resultElement.ValueKind == JsonValueKind.Object
                    ? resultElement.EnumerateObject().Select(property => property.Name).ToArray()
                    : Array.Empty<string>(),
                nestedResultKind = hasResult && resultElement.ValueKind == JsonValueKind.Object && resultElement.TryGetProperty("result", out var nestedResult)
                    ? nestedResult.ValueKind.ToString()
                    : null,
                nestedResultMetadata = hasResult && resultElement.ValueKind == JsonValueKind.Object && resultElement.TryGetProperty("result", out nestedResult) && nestedResult.ValueKind == JsonValueKind.String
                    ? DeveloperDiagnostics.CreatePrivateTextMetadata(nestedResult.GetString())
                    : null,
                nestedResultPreview = hasResult && resultElement.ValueKind == JsonValueKind.Object && resultElement.TryGetProperty("result", out nestedResult) && nestedResult.ValueKind == JsonValueKind.String
                    ? DeveloperDiagnostics.SanitizePreview(nestedResult.GetString(), 120)
                    : null,
                resultStringLength = hasResult && resultElement.ValueKind == JsonValueKind.String
                    ? resultElement.GetString()?.Length
                    : null,
                contentOmitted = true
            });
            if (response.TryGetProperty("error", out var protocolError)) return new(EditorExecutionStatus.Unknown, true, observedBusy || IsBusy, protocolError.GetRawText(), "PSES returned a protocol error; script outcome is unknown.", protocolRequestId, responseSequence, LastIdleSequence, CountIdleEventsSince(idleCountAtResponse));
            var completed = await WaitForPostEvaluateIdleAsync(evaluationStartNotificationSequence, cancellationToken).ConfigureAwait(false);
            if (!completed)
            {
                return new(EditorExecutionStatus.Unknown, true, observedBusy || IsBusy, null,
                    "PSES returned an evaluate response without a post-evaluate idle transition; script outcome is unknown.", protocolRequestId, responseSequence, null, CountIdleEventsSince(idleCountAtResponse));
            }
            return new(EditorExecutionStatus.Completed, true, observedBusy || IsBusy, null, null, protocolRequestId, responseSequence, LastIdleSequence, CountIdleEventsSince(idleCountAtResponse));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { throw; }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException)
        { return new(EditorExecutionStatus.Unknown, false, observedBusy || IsBusy, null, "The PSES language-service session was lost; script outcome is unknown."); }
        finally { _evaluationGate.Release(); }
    }

    public async Task<AuthoritativeCompletionResult?> GetLiveCompletionsAsync(
        string documentUri,
        string documentText,
        int cursorOffset,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentUri);
        ArgumentNullException.ThrowIfNull(documentText);
        ThrowIfDisposed();
        if (!IsInitialized)
        {
            return null;
        }

        var stopwatch = Stopwatch.StartNew();
        await _completionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var requestId = Guid.NewGuid();
        try
        {
            var alreadyOpen = _openDocuments.TryGetValue(documentUri, out var priorDocument);
            var changed = !alreadyOpen || !string.Equals(priorDocument!.Text, documentText, StringComparison.Ordinal);
            var version = alreadyOpen ? priorDocument!.Version + (changed ? 1 : 0) : 1;
            var normalizedCursor = Math.Clamp(cursorOffset, 0, documentText.Length);
            var position = ToDocumentPosition(documentText, normalizedCursor);
            if (!alreadyOpen)
            {
                await SendNotificationAsync(
                    "textDocument/didOpen",
                    new { textDocument = new { uri = documentUri, languageId = "powershell", version, text = documentText } },
                    cancellationToken).ConfigureAwait(false);
            }
            else if (changed)
            {
                await SendNotificationAsync(
                    "textDocument/didChange",
                    new { textDocument = new { uri = documentUri, version }, contentChanges = new[] { new { text = documentText } } },
                    cancellationToken).ConfigureAwait(false);
            }

            if (changed) _openDocuments[documentUri] = new SyncedDocument(version, documentText);
            DeveloperDiagnostics.LogInfo("PSES", "Authoritative live completion request sent.", Metadata(new()
            {
                ["requestId"] = requestId,
                ["documentUri"] = DeveloperDiagnostics.SanitizePath(documentUri),
                ["documentVersion"] = version,
                ["documentChanged"] = changed,
                ["documentLength"] = documentText.Length,
                ["cursorOffset"] = normalizedCursor,
                ["line"] = position.Line,
                ["character"] = position.Character
            }));

            var response = await SendRequestAsync(
                "textDocument/completion",
                new
                {
                    textDocument = new { uri = documentUri },
                    position = new { line = position.Line, character = position.Character },
                    context = new { triggerKind = 1 }
                },
                cancellationToken,
                requestId).ConfigureAwait(false);

            var result = ParseCompletionResult(response, documentText, normalizedCursor);
            DeveloperDiagnostics.LogInfo("PSES", "Authoritative live completion response received.", Metadata(new()
            {
                ["requestId"] = requestId,
                ["documentUri"] = DeveloperDiagnostics.SanitizePath(documentUri),
                ["documentVersion"] = version,
                ["itemCount"] = result?.Items.Count ?? 0,
                ["replacementIndex"] = result?.ReplacementIndex,
                ["replacementLength"] = result?.ReplacementLength,
                ["elapsedMs"] = stopwatch.ElapsedMilliseconds,
                ["processId"] = Environment.ProcessId
            }));
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            DeveloperDiagnostics.LogInfo("PSES", "Authoritative live completion request canceled.", Metadata(new() { ["requestId"] = requestId, ["elapsedMs"] = stopwatch.ElapsedMilliseconds }));
            throw;
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException or InvalidOperationException or TimeoutException)
        {
            DeveloperDiagnostics.LogWarning("PSES", $"Authoritative live completion request failed: {ex.Message}", Metadata(new() { ["requestId"] = requestId, ["exceptionType"] = ex.GetType().Name, ["elapsedMs"] = stopwatch.ElapsedMilliseconds }));
            return null;
        }
        finally
        {
            _completionGate.Release();
        }
    }

    public async Task CloseDocumentAsync(string documentUri, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentUri);
        ThrowIfDisposed();
        await _completionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_openDocuments.ContainsKey(documentUri)) return;
            if (IsInitialized)
                await SendNotificationAsync("textDocument/didClose", new { textDocument = new { uri = documentUri } }, cancellationToken).ConfigureAwait(false);
            _openDocuments.Remove(documentUri);
            DeveloperDiagnostics.LogInfo("PSES", "Authoritative completion document closed.", Metadata(new()
            {
                ["documentUri"] = DeveloperDiagnostics.SanitizePath(documentUri),
                ["sessionGeneration"] = SessionGeneration
            }));
        }
        finally { _completionGate.Release(); }
    }

    public async Task CancelRequestAsync(Guid requestId, CancellationToken cancellationToken = default)
    {
        if (_requestIds.TryGetValue(requestId, out var protocolId))
        {
            await SendNotificationAsync("$/cancelRequest", new { id = protocolId }, cancellationToken).ConfigureAwait(false);
            DeveloperDiagnostics.LogInfo("PSES", "PSES request cancellation notification sent; pipeline interruption remains unproven.", Metadata(new() { ["requestId"] = requestId, ["protocolId"] = protocolId }));
        }
    }

    private async Task CancelRequestBestEffortAsync(Guid requestId)
    {
        try
        {
            await CancelRequestAsync(requestId).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException or InvalidOperationException)
        {
            DeveloperDiagnostics.LogWarning("PSES", "PSES request cancellation could not be delivered because the language-service transport was already unavailable.", Metadata(new()
            {
                ["requestId"] = requestId,
                ["exceptionType"] = ex.GetType().Name
            }));
        }
    }

    private bool IsBusy { get { lock (_stateGate) return _busy; } }
    private long BusyNotificationSequence { get { lock (_stateGate) return _busyNotificationSequence; } }
    private long LastIdleSequence { get { lock (_stateGate) return _lastPsesWireIdleSequence; } }

    private int CountIdleEventsSince(long? priorCount)
    {
        if (priorCount is null) return 0;
        lock (_stateGate) return (int)Math.Clamp(_psesIdleNotificationCount - priorCount.Value, 0, int.MaxValue);
    }

    internal TimeSpan ShortRequestTimeout { get; set; } = TimeSpan.FromSeconds(30);
    internal TimeSpan StartupInitializationTimeout { get; set; } = TimeSpan.FromMinutes(5);

    internal void SetRuntimeSessionIdentity(Guid sessionId, long generation)
    {
        if (sessionId == Guid.Empty) throw new ArgumentException("A nonempty runtime session identity is required.", nameof(sessionId));
        if (generation <= 0) throw new ArgumentOutOfRangeException(nameof(generation));
        _runtimeSessionIdentity = sessionId;
        RuntimeGeneration = generation;
        RuntimeIdentityVerified = true;
    }

    private static long? TryGetProcessStartUtcTicks(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.HasExited ? null : process.StartTime.ToUniversalTime().Ticks;
        }
        catch { return null; }
    }

    internal void SetVerifiedPsesRuntimeContract(string runtimeRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeRoot);
        if (!PsesEditorBridgeRuntimeContract.TryValidate(runtimeRoot, out var identity))
            throw new InvalidOperationException("The PSES language-service session is not backed by the supported PSES 4.7.0 bridge runtime.");
        PsesLifecycleContractVerified = true;
        PsesLifecycleVersion = identity;
    }

    private async Task<JsonElement> SendRequestAsync(string method, object? parameters, CancellationToken cancellationToken, Guid? requestId = null, bool waitForForegroundCompletion = false, Action<int>? protocolIdAssigned = null, Action<int, long?, long?>? responseObserved = null, TimeSpan? requestTimeout = null)
    {
        var protocolId = Interlocked.Increment(ref _nextRequestId); var pending = new PendingRequest();
        var stopwatch = DeveloperDiagnostics.IsEnabled ? Stopwatch.StartNew() : null;
        if (!_pending.TryAdd(protocolId, pending)) throw new InvalidOperationException("Duplicate PSES request identifier.");
        if (requestId is { } requestKey) _requestIds[requestKey] = protocolId;
        protocolIdAssigned?.Invoke(protocolId);
        try
        {
            var message = new Dictionary<string, object?>
            {
                ["jsonrpc"] = "2.0",
                ["id"] = protocolId,
                ["method"] = method
            };
            if (parameters is not null)
            {
                message["params"] = parameters;
            }

            await SendMessageAsync(message, cancellationToken).ConfigureAwait(false);
            try
            {
                if (DeveloperDiagnostics.IsEnabled)
                    DeveloperDiagnostics.LogInfo("PSES", "PSES request response wait started.", Metadata(new()
                    {
                        ["method"] = method,
                        ["protocolId"] = protocolId,
                        ["requestId"] = requestId,
                        ["timeoutPolicy"] = waitForForegroundCompletion ? "foreground-cancellation-or-session-failure" : requestTimeout is not null ? "bounded-request-override" : "bounded-short-request",
                        ["timeoutMilliseconds"] = waitForForegroundCompletion ? null : (requestTimeout ?? ShortRequestTimeout).TotalMilliseconds
                    }));
                var response = waitForForegroundCompletion
                    ? await pending.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false)
                    : await pending.Completion.Task.WaitAsync(requestTimeout ?? ShortRequestTimeout, cancellationToken).ConfigureAwait(false);
                responseObserved?.Invoke(protocolId, pending.ResponseSequence, pending.ResponseIdleCount);
                return response;
            }
            catch (TimeoutException) when (requestId is not null)
            {
                await CancelRequestBestEffortAsync(requestId.Value).ConfigureAwait(false);
                throw;
            }
            catch (OperationCanceledException) when (requestId is not null)
            {
                // Keep the request correlation entry alive until the cancellation
                // notification has been attempted. A fire-and-forget registration
                // races the finally block and can otherwise remove the protocol id
                // before PSES receives $/cancelRequest.
                await CancelRequestBestEffortAsync(requestId.Value).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _pending.TryRemove(protocolId, out _);
            if (requestId is { } requestKey2) _requestIds.TryRemove(requestKey2, out _);
            if (stopwatch is not null)
                DeveloperDiagnostics.LogInfo("PSES", "PSES request response wait ended.", Metadata(new()
                {
                    ["method"] = method,
                    ["protocolId"] = protocolId,
                    ["requestId"] = requestId,
                    ["foregroundExecution"] = waitForForegroundCompletion,
                    ["elapsedMs"] = stopwatch.ElapsedMilliseconds,
                    ["responseCompleted"] = pending.Completion.Task.IsCompletedSuccessfully,
                    ["cancellationRequested"] = cancellationToken.IsCancellationRequested
                }));
        }
    }

    private Task SendNotificationAsync(string method, object? parameters, CancellationToken cancellationToken)
    {
        var message = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method
        };
        if (parameters is not null)
        {
            message["params"] = parameters;
        }

        return SendMessageAsync(message, cancellationToken);
    }

    private static string SanitizeProtocolErrorMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "No protocol error message was supplied.";
        }

        string sanitized = new(message
            .Select(character => char.IsControl(character) ? ' ' : character)
            .ToArray());
        sanitized = string.Join(' ', sanitized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return sanitized.Length <= 256 ? sanitized : sanitized[..256];
    }

    private async Task SendMessageAsync(object message, CancellationToken cancellationToken)
    {
        var pipe = _pipe ?? throw new InvalidOperationException("PSES language-service pipe is not connected."); var body = JsonSerializer.Serialize(message); var payload = Encoding.UTF8.GetBytes(body);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await pipe.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {payload.Length}\r\n\r\n"), cancellationToken).ConfigureAwait(false); await pipe.WriteAsync(payload, cancellationToken).ConfigureAwait(false); await pipe.FlushAsync(cancellationToken).ConfigureAwait(false); DeveloperDiagnostics.LogInfo("PSES", "PSES protocol message sent.", Metadata(new() { ["byteCount"] = payload.Length, ["contentOmitted"] = true })); }
        finally { _writeGate.Release(); }
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var body = await ReadFrameAsync(cancellationToken).ConfigureAwait(false); if (body is null) throw new EndOfStreamException("PSES language-service pipe closed.");
                using var document = JsonDocument.Parse(body); var root = document.RootElement;
                if (root.TryGetProperty("id", out var responseId) && responseId.ValueKind == JsonValueKind.Number && _pending.TryGetValue(responseId.GetInt32(), out var pending))
                {
                    lock (_stateGate)
                    {
                        pending.ResponseSequence = _psesWireNotificationSequence;
                        pending.ResponseIdleCount = _psesIdleNotificationCount;
                    }
                    pending.Completion.TrySetResult(root.Clone()); continue;
                }
                if (root.TryGetProperty("method", out var method))
                {
                    var methodName = method.GetString() ?? string.Empty;
                    var parameters = root.TryGetProperty("params", out var notificationParameters) ? notificationParameters.Clone() : default;
                    if (root.TryGetProperty("id", out var serverRequestId))
                    {
                        _ = HandleServerRequestSafelyAsync(methodName, serverRequestId.Clone(), parameters, cancellationToken);
                        continue;
                    }
                    long? wireNotificationSequence = null;
                    if (methodName == "powerShell/executionBusyStatus" && parameters.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        var busy = parameters.GetBoolean();
                        lock (_stateGate)
                        {
                            wireNotificationSequence = ++_psesWireNotificationSequence;
                            if (!busy)
                            {
                                _lastPsesWireIdleSequence = wireNotificationSequence.Value;
                                _psesIdleNotificationCount++;
                            }
                        }
                        if (DeveloperDiagnostics.IsEnabled && !_requestIds.IsEmpty)
                            DeveloperDiagnostics.LogInfo("PSES", "PSES busy status observed while a correlated request was pending.", Metadata(new()
                            {
                                ["busy"] = busy,
                                ["wireNotificationSequence"] = wireNotificationSequence,
                                ["pendingForegroundRequestCount"] = _requestIds.Count,
                                ["contentOmitted"] = true
                            }));
                    }
                    _ = DispatchNotificationSafelyAsync(methodName, parameters, cancellationToken, wireNotificationSequence);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            FailPending(new OperationCanceledException("The PSES language-service lifetime was canceled.", cancellationToken));
            IsInitialized = false;
        }
        catch (Exception ex)
        {
            IsInitialized = false;
            DeveloperDiagnostics.LogException("PSES", ex, "PSES language-service reader terminated; session generation is no longer usable.", Metadata());
            try { SessionFaulted?.Invoke(ex); } catch (Exception subscriberException) { DeveloperDiagnostics.LogException("PSES", subscriberException, "PSES session-fault subscriber failed."); }
            FailPending(ex);
        }
    }

    private async Task HandleServerRequestSafelyAsync(string method, JsonElement requestId, JsonElement parameters, CancellationToken cancellationToken)
    {
        var succeeded = false;
        try
        {
            if (method == "editor/openFile" && parameters.ValueKind == JsonValueKind.Object &&
                parameters.TryGetProperty("filePath", out var pathElement) && pathElement.ValueKind == JsonValueKind.String)
            {
                var path = pathElement.GetString();
                var preview = parameters.TryGetProperty("preview", out var previewElement) && previewElement.ValueKind == JsonValueKind.True;
                var handler = _openEditorFileAsync;
                succeeded = !string.IsNullOrWhiteSpace(path) && handler is not null &&
                    await handler(SessionGeneration, path!, preview).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            DeveloperDiagnostics.LogException("PSES", ex, "PSES editor request could not be completed.", Metadata(new()
            {
                ["method"] = method,
                ["sessionGeneration"] = SessionGeneration
            }));
        }

        if (cancellationToken.IsCancellationRequested || _pipe is null) return;
        await SendMessageAsync(new
        {
            jsonrpc = "2.0",
            id = requestId,
            result = succeeded ? 0 : 1
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task DispatchNotificationSafelyAsync(string method, JsonElement parameters, CancellationToken cancellationToken, long? wireNotificationSequence = null)
    {
        try { await DispatchNotificationAsync(method, parameters, cancellationToken, wireNotificationSequence).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException or InvalidOperationException)
        {
            IsInitialized = false;
            try { SessionFaulted?.Invoke(ex); } catch { }
            DeveloperDiagnostics.LogException("PSES", ex, "PSES notification dispatch failed; session generation is no longer usable.", Metadata());
            FailPending(ex);
        }
    }

    private async Task DispatchNotificationAsync(string method, JsonElement parameters, CancellationToken cancellationToken, long? wireNotificationSequence)
    {
        if (method == "scriptDesk/consolePromptReady")
        {
            var handlers = ConsolePromptReadyObserved;
            if (handlers is not null)
            {
                foreach (Action handler in handlers.GetInvocationList())
                {
                    try { handler(); }
                    catch (Exception ex) { DeveloperDiagnostics.LogException("PSES", ex, "PSES prompt-readiness subscriber failed."); }
                }
            }
            return;
        }
        if (method == "powerShell/executionBusyStatus" && parameters.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            var busy = parameters.GetBoolean();
            long notificationSequence;
            lock (_stateGate)
            {
                _busy = busy;
                notificationSequence = ++_busyNotificationSequence;
                if (!busy) _lastIdleNotificationSequence = notificationSequence;
            }
            if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                ExecutionCorrelationTelemetry.Shared.RecordPsesBusy(busy, wireNotificationSequence ?? notificationSequence);
            try { BusyChanged?.Invoke(busy); } catch (Exception ex) { DeveloperDiagnostics.LogException("PSES", ex, "PSES busy notification subscriber failed."); } return;
        }
        if (method == "powerShell/sendKeyPress" && _sendSyntheticTerminalInputAsync is not null)
        {
            DeveloperDiagnostics.LogInfo("PSES", "PSES requested the VS Code-compatible synthetic terminal key.", Metadata(new() { ["syntheticInput"] = "p" }));
            await _sendSyntheticTerminalInputAsync("p", cancellationToken).ConfigureAwait(false);
            return;
        }
    }

    private async Task WaitForIdleAsync(CancellationToken cancellationToken)
    {
        while (IsBusy)
        {
            if (!IsInitialized) throw new IOException("The PSES language-service session was lost while waiting for an idle runspace.");
            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> WaitForPostEvaluateIdleAsync(long evaluationStartNotificationSequence, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            lock (_stateGate)
            {
                if (!_busy && _lastIdleNotificationSequence > evaluationStartNotificationSequence)
                {
                    return true;
                }
            }

            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        }

        DeveloperDiagnostics.LogWarning("PSES", "PSES evaluate response arrived without an observed post-evaluate idle transition; completion remains unproven and the evaluation is being reported as failed.", Metadata(new()
        {
            ["evaluationStartNotificationSequence"] = evaluationStartNotificationSequence,
            ["busyNotificationSequence"] = BusyNotificationSequence
        }));
        return false;
    }

    private async Task<string?> ReadFrameAsync(CancellationToken cancellationToken)
    {
        var pipe = _pipe ?? throw new InvalidOperationException("PSES language-service pipe is not connected."); var header = new List<byte>();
        while (true) { var one = new byte[1]; var count = await pipe.ReadAsync(one, cancellationToken).ConfigureAwait(false); if (count == 0) return null; header.Add(one[0]); if (header.Count >= 4 && header[^4] == 13 && header[^3] == 10 && header[^2] == 13 && header[^1] == 10) break; if (header.Count >= 2 && header[^2] == 10 && header[^1] == 10) break; if (header.Count > 8192) throw new InvalidDataException("PSES protocol header exceeded the bounded limit."); }
        var headerText = Encoding.ASCII.GetString(header.ToArray()); var contentLine = headerText.Split('\n').FirstOrDefault(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
        if (contentLine is null || !int.TryParse(contentLine[15..].Trim(), out var length) || length < 0 || length > 16 * 1024 * 1024) throw new InvalidDataException("PSES protocol content length was invalid.");
        var body = new byte[length]; for (var offset = 0; offset < length;) { var count = await pipe.ReadAsync(body.AsMemory(offset), cancellationToken).ConfigureAwait(false); if (count == 0) return null; offset += count; } return Encoding.UTF8.GetString(body);
    }

    private void FailPending(Exception exception) { foreach (var pair in _pending) pair.Value.Completion.TrySetException(exception); _pending.Clear(); _requestIds.Clear(); }

    private static AuthoritativeCompletionResult? ParseCompletionResult(JsonElement response, string documentText, int cursorOffset)
    {
        if (!response.TryGetProperty("result", out var result) || result.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var itemsElement = result.ValueKind == JsonValueKind.Array
            ? result
            : result.TryGetProperty("items", out var listedItems) ? listedItems : default;
        if (itemsElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var items = new List<AuthoritativeCompletionItem>();
        var replacementIndex = cursorOffset;
        var replacementLength = 0;
        var replacementResolved = false;
        foreach (var item in itemsElement.EnumerateArray())
        {
            if (!item.TryGetProperty("label", out var labelElement)) continue;
            var label = labelElement.GetString() ?? string.Empty;
            var completionText = item.TryGetProperty("insertText", out var insertTextElement)
                ? insertTextElement.GetString() ?? label
                : item.TryGetProperty("textEdit", out var textEditValue) && textEditValue.TryGetProperty("newText", out var newTextElement)
                    ? newTextElement.GetString() ?? label
                    : label;
            var detail = item.TryGetProperty("detail", out var detailElement) && detailElement.ValueKind == JsonValueKind.String
                ? detailElement.GetString()
                : null;
            var tooltip = string.IsNullOrWhiteSpace(detail) ? ReadCompletionDocumentation(item) : detail;
            var kind = item.TryGetProperty("kind", out var kindElement) && kindElement.TryGetInt32(out var numericKind) ? numericKind : 1;

            if (!replacementResolved && item.TryGetProperty("textEdit", out var textEdit) && textEdit.ValueKind == JsonValueKind.Object &&
                textEdit.TryGetProperty("range", out var range) && TryGetRangeOffsets(range, documentText, out var rangeStart, out var rangeEnd))
            {
                replacementIndex = rangeStart;
                replacementLength = Math.Max(0, rangeEnd - rangeStart);
                replacementResolved = true;
            }

            if (!string.IsNullOrWhiteSpace(completionText))
                items.Add(new AuthoritativeCompletionItem(completionText, string.IsNullOrWhiteSpace(label) ? completionText : label, kind, tooltip));
        }

        return items.Count == 0 ? null : new AuthoritativeCompletionResult(replacementIndex, replacementLength, items);
    }

    private static string ReadCompletionDocumentation(JsonElement item)
    {
        if (!item.TryGetProperty("documentation", out var documentation)) return string.Empty;
        if (documentation.ValueKind == JsonValueKind.String) return documentation.GetString() ?? string.Empty;
        return documentation.ValueKind == JsonValueKind.Object &&
               documentation.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static bool TryGetRangeOffsets(JsonElement range, string documentText, out int start, out int end)
    {
        start = end = 0;
        if (!TryGetPosition(range, "start", out var startPosition) || !TryGetPosition(range, "end", out var endPosition)) return false;
        start = PositionToOffset(documentText, startPosition.Line, startPosition.Character);
        end = PositionToOffset(documentText, endPosition.Line, endPosition.Character);
        return true;
    }

    private static bool TryGetPosition(JsonElement parent, string name, out DocumentPosition position)
    {
        position = default;
        if (!parent.TryGetProperty(name, out var element) || !element.TryGetProperty("line", out var lineElement) ||
            !element.TryGetProperty("character", out var characterElement) || !lineElement.TryGetInt32(out var line) ||
            !characterElement.TryGetInt32(out var character)) return false;
        position = new DocumentPosition(Math.Max(0, line), Math.Max(0, character));
        return true;
    }

    private static DocumentPosition ToDocumentPosition(string documentText, int offset)
    {
        var line = 0;
        var lineStart = 0;
        for (var index = 0; index < offset; index++)
        {
            if (documentText[index] == '\n') { line++; lineStart = index + 1; }
        }
        return new DocumentPosition(line, offset - lineStart);
    }

    private static int PositionToOffset(string documentText, int line, int character)
    {
        var currentLine = 0;
        var offset = 0;
        while (offset < documentText.Length && currentLine < line) if (documentText[offset++] == '\n') currentLine++;
        return Math.Clamp(offset + character, 0, documentText.Length);
    }

    private readonly record struct DocumentPosition(int Line, int Character);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return; _lifetime?.Cancel(); _pipe?.Dispose(); if (_readerTask is not null) try { await _readerTask.ConfigureAwait(false); } catch { }
        FailPending(new ObjectDisposedException(nameof(PsesLanguageServiceClient))); _lifetime?.Dispose();
        // An evaluation may still be unwinding after lifetime cancellation. Keep
        // the semaphores valid so its finally path can release them safely.
        IsInitialized = false;
    }

    private Dictionary<string, object?> Metadata(Dictionary<string, object?>? extra = null) { var result = new Dictionary<string, object?> { ["sessionGeneration"] = SessionGeneration, ["initialized"] = IsInitialized, ["busy"] = IsBusy, ["pendingCount"] = _pending.Count }; if (extra is not null) foreach (var pair in extra) result[pair.Key] = pair.Value; return result; }
    private void ThrowIfDisposed() { if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(PsesLanguageServiceClient)); }
    private sealed class PendingRequest { public TaskCompletionSource<JsonElement> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously); public long? ResponseSequence { get; set; } public long? ResponseIdleCount { get; set; } }
    private sealed record SyncedDocument(int Version, string Text);
}
