// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Diagnostics;
using System.Linq;
using System.Management.Automation;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.PowerShell.EditorServices.Logging;
using Microsoft.PowerShell.EditorServices.Services.PowerShell.Debugging;
using Microsoft.PowerShell.EditorServices.Services.PowerShell.Execution;
using Microsoft.PowerShell.EditorServices.Services.PowerShell.Host;
using Newtonsoft.Json;

namespace Microsoft.PowerShell.EditorServices.Server
{
    /// <summary>
    /// Opt-in, version-pinned control channel for ScriptDesk editor execution. Requests are
    /// submitted to PsesInternalHost's existing serialized pipeline queue and use its real host.
    /// </summary>
    internal sealed class EditorExecutionBridge : IAsyncDisposable
    {
        private const string PipeEnvironmentVariable = "PS7SD_EDITOR_BRIDGE_PIPE";
        private const string GenerationEnvironmentVariable = "PS7SD_EDITOR_BRIDGE_GENERATION";
        private const string AuthenticationEnvironmentVariable = "PS7SD_EDITOR_BRIDGE_AUTH";
        private const string ClientProcessIdEnvironmentVariable = "PS7SD_EDITOR_BRIDGE_CLIENT_PID";
        private const int MaximumMessageLength = 4 * 1024 * 1024;
        private const int ProtocolVersion = 1;

        private readonly PsesInternalHost _host;
        private readonly ConcurrentDictionary<string, ActiveRequest> _activeRequests = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, Task> _executionTasks = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _executionAdmission = new(1, 1);
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly CancellationTokenSource _lifetime = new();
        private NamedPipeServerStream _pipe;
        private StreamReader _reader;
        private StreamWriter _writer;
        private Task _listenerTask;
        private string _pipeName;
        private string _generation;
        private string _authenticationSecret;
        private int _authorizedClientProcessId;
        private int _disposed;
        private int _ownedResourcesDisposed;

        public EditorExecutionBridge(PsesInternalHost host) => _host = host;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _pipeName = Environment.GetEnvironmentVariable(PipeEnvironmentVariable);
            _generation = Environment.GetEnvironmentVariable(GenerationEnvironmentVariable);
            _authenticationSecret = Environment.GetEnvironmentVariable(AuthenticationEnvironmentVariable);
            int.TryParse(Environment.GetEnvironmentVariable(ClientProcessIdEnvironmentVariable), out _authorizedClientProcessId);
            Environment.SetEnvironmentVariable(AuthenticationEnvironmentVariable, null);
            if (string.IsNullOrWhiteSpace(_pipeName) && string.IsNullOrWhiteSpace(_generation) && string.IsNullOrWhiteSpace(_authenticationSecret))
            {
                return Task.CompletedTask;
            }

            if (string.IsNullOrWhiteSpace(_pipeName) || string.IsNullOrWhiteSpace(_generation) ||
                string.IsNullOrWhiteSpace(_authenticationSecret) || _authenticationSecret.Length < 32 || _authorizedClientProcessId <= 0)
            {
                throw new InvalidOperationException("Both ScriptDesk editor bridge environment values must be supplied together.");
            }

            _listenerTask = ListenAsync(_lifetime.Token);
            return Task.CompletedTask;
        }

        private async Task ListenAsync(CancellationToken cancellationToken)
        {
            try
            {
                await ListenConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (IOException) when (cancellationToken.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { }
            finally
            {
                // A single named-pipe stream is never reused after disconnect or protocol
                // failure. Any in-flight request becomes uncertain and is actively stopped.
                foreach (ActiveRequest active in _activeRequests.Values)
                {
                    active.RequestCancellation();
                }
                _pipe?.Dispose();
            }
        }

        private async Task ListenConnectionAsync(CancellationToken cancellationToken)
        {
            // The assembly targets netstandard2.0, whose reference enum omits this
            // CoreCLR runtime option. PSES Hosting uses the same value symbolically.
            const PipeOptions currentUserOnly = (PipeOptions)0x20000000;
            _pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | currentUserOnly, 4096, 4096);
            await _pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            if (!GetNamedPipeClientProcessId(_pipe.SafePipeHandle.DangerousGetHandle(), out uint clientProcessId) ||
                clientProcessId != (uint)_authorizedClientProcessId)
            {
                return;
            }
            _reader = new StreamReader(_pipe, new System.Text.UTF8Encoding(false), false, 4096, true);
            _writer = new StreamWriter(_pipe, new System.Text.UTF8Encoding(false), 4096, true)
            {
                AutoFlush = true,
                NewLine = "\n",
            };

            string authenticationLine = await ReadBoundedLineAsync(_reader, cancellationToken).ConfigureAwait(false);
            BridgeRequest authentication;
            try
            {
                authentication = JsonConvert.DeserializeObject<BridgeRequest>(authenticationLine);
            }
            catch (JsonException)
            {
                return;
            }

            string expectedSecret = _authenticationSecret;
            _authenticationSecret = null;
            if (authentication is null || authentication.Operation != "authenticate" ||
                !FixedTimeEquals(authentication.Token, expectedSecret))
            {
                return;
            }

            await WriteAsync(new BridgeResponse
            {
                Operation = "ready",
                Status = "Authenticated",
                ProtocolVersion = ProtocolVersion,
                ProcessId = Process.GetCurrentProcess().Id,
                Generation = _generation,
                HostInstanceId = _host.InstanceId,
                RunspaceInstanceId = _host.Runspace.InstanceId,
            }, cancellationToken).ConfigureAwait(false);

            while (!cancellationToken.IsCancellationRequested)
            {
                string line = await ReadBoundedLineAsync(_reader, cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                    BridgeRequest request;
                try
                {
                    request = JsonConvert.DeserializeObject<BridgeRequest>(line);
                }
                catch (JsonException)
                {
                        throw new InvalidDataException("Malformed editor bridge request.");
                }

                if (request is null)
                {
                    throw new InvalidDataException("Empty editor bridge request.");
                }
                else if (request.Operation == "cancel")
                {
                    if (!IsValidCancel(request))
                    {
                        throw new InvalidDataException("Invalid editor bridge cancellation identity.");
                    }
                    if (_activeRequests.TryGetValue(request.RequestId ?? string.Empty, out ActiveRequest active))
                    {
                        await active.RequestCancellationAsync(request.SessionGeneration, () => WriteAsync(new BridgeResponse
                        {
                            Operation = "cancelAcknowledged",
                            RequestId = request.RequestId,
                            Status = "CancellationRequested",
                            ProtocolVersion = ProtocolVersion,
                            ProcessId = Process.GetCurrentProcess().Id,
                            Generation = _generation,
                            HostInstanceId = _host.InstanceId,
                            RunspaceInstanceId = _host.Runspace.InstanceId,
                            SessionGeneration = request.SessionGeneration,
                        }, cancellationToken)).ConfigureAwait(false);
                    }
                    // A settled/unknown request has no control response. In particular, do
                    // not leave a late NotActive frame behind a terminal completion.
                }
                else if (request.Operation == "execute")
                {
                    TaskCompletionSource<bool> settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (string.IsNullOrWhiteSpace(request.RequestId) || !_executionTasks.TryAdd(request.RequestId, settlement.Task))
                    {
                        throw new InvalidDataException("Duplicate editor bridge request task identity.");
                    }
                    _ = RunTrackedRequestAsync(request, settlement, cancellationToken);
                }
                else if (request.Operation == "readiness")
                {
                    if (!IsValidReadiness(request))
                    {
                        throw new InvalidDataException("Invalid editor bridge readiness identity.");
                    }

                    PowerShellDebugContext debugger = _host.DebugContext;
                    bool debuggerStopped = debugger.IsStopped || _host.Runspace.Debugger.InBreakpoint;
                    bool bridgeExecutionActive = _activeRequests.Count != 0 || _executionTasks.Values.Any(task => !task.IsCompleted);
                    bool ready = !debugger.IsActive && !debugger.IsDebugExecutionActive && !debuggerStopped &&
                        debugger.IsDebugServerActive && debugger.AreDebugBreakpointsSettled && !bridgeExecutionActive;
                    await WriteAsync(new BridgeResponse
                    {
                        Operation = "readiness",
                        RequestId = request.RequestId,
                        Status = ready ? "Ready" : "NotReady",
                        DebugServerGeneration = debugger.DebugServerGeneration,
                        DebuggerContextActive = debugger.IsActive,
                        DebugExecutionActive = debugger.IsDebugExecutionActive,
                        DebuggerStopped = debuggerStopped,
                        DebugServerActive = debugger.IsDebugServerActive,
                        ForegroundExecutionActive = debugger.IsDebugExecutionActive || bridgeExecutionActive,
                        ProcessId = Process.GetCurrentProcess().Id,
                        Generation = _generation,
                        HostInstanceId = _host.InstanceId,
                        RunspaceInstanceId = _host.Runspace.InstanceId,
                        SessionGeneration = request.SessionGeneration,
                        ProtocolVersion = ProtocolVersion,
                    }, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    throw new InvalidDataException("Unsupported editor bridge operation.");
                }
            }
        }

        private async Task ExecuteRequestAsync(BridgeRequest request, CancellationToken lifetimeToken)
        {
            BridgeResponse response = new()
            {
                RequestId = request.RequestId,
                Operation = "complete",
                ProtocolVersion = ProtocolVersion,
                ProcessId = Process.GetCurrentProcess().Id,
                Generation = _generation,
                HostInstanceId = _host.InstanceId,
                RunspaceInstanceId = _host.Runspace.InstanceId,
                SessionGeneration = request.SessionGeneration,
            };

            if (!IsValid(request))
            {
                response.Status = "Rejected";
                response.Error = "Request identity, generation, or source was invalid.";
                await WriteAsync(response, lifetimeToken).ConfigureAwait(false);
                return;
            }

            if (_host.DebugContext.IsActive || _host.Runspace.Debugger.InBreakpoint)
            {
                response.Status = "Rejected";
                response.Error = "The debugger owns the PSES session.";
                await WriteAsync(response, lifetimeToken).ConfigureAwait(false);
                return;
            }

            if (!await _executionAdmission.WaitAsync(0, lifetimeToken).ConfigureAwait(false))
            {
                response.Status = "Rejected";
                response.Error = "Another editor bridge request is active.";
                await WriteAsync(response, lifetimeToken).ConfigureAwait(false);
                return;
            }

            ActiveRequest requestCancellation = new(request.SessionGeneration, lifetimeToken);
            if (!_activeRequests.TryAdd(request.RequestId, requestCancellation))
            {
                _executionAdmission.Release();
                response.Status = "Rejected";
                response.Error = "The request identifier is already active.";
                await WriteAsync(response, lifetimeToken).ConfigureAwait(false);
                return;
            }

            try
            {
                PSCommand command = request.Scope == "File"
                    ? new PSCommand().AddCommand(request.Script)
                    : new PSCommand().AddScript(request.Script, request.Scope == "Script");
                PowerShellExecutionOptions options = new()
                {
                    IsEditorBridgeRequest = true,
                    RequiresForeground = true,
                    WriteInputToHost = false,
                    WriteOutputToHost = true,
                    AddToHistory = false,
                    ThrowOnError = false,
                    ThrowOnTerminatingError = true,
                };

                await _host.ExecutePSCommandAsync(command, requestCancellation.Token, options).ConfigureAwait(false);
                response.Status = "Completed";
            }
            catch (OperationCanceledException)
            {
                response.Status = "Cancelled";
            }
            catch (Exception exception)
            {
                response.Status = "Failed";
                response.Error = exception.GetType().Name;
            }
            finally
            {
                await requestCancellation.MarkSettledAsync().ConfigureAwait(false);
                _activeRequests.TryRemove(request.RequestId, out _);
                requestCancellation.Dispose();
                _executionAdmission.Release();
            }

            await WriteAsync(response, lifetimeToken).ConfigureAwait(false);
        }

        private async Task RunTrackedRequestAsync(BridgeRequest request, TaskCompletionSource<bool> settlement, CancellationToken lifetimeToken)
        {
            try
            {
                await ExecuteRequestAsync(request, lifetimeToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A failed response write means the protocol stream is no longer authoritative.
                _lifetime.Cancel();
                _pipe?.Dispose();
            }
            finally
            {
                if (request.RequestId is not null)
                {
                    _executionTasks.TryRemove(request.RequestId, out _);
                }
                settlement.TrySetResult(true);
            }
        }

        private bool IsValid(BridgeRequest request) =>
            !string.IsNullOrWhiteSpace(request.RequestId)
            && request.ProcessId == Process.GetCurrentProcess().Id
            && string.Equals(request.Generation, _generation, StringComparison.Ordinal)
            && request.HostInstanceId == _host.InstanceId
            && request.RunspaceInstanceId == _host.Runspace.InstanceId
            && request.SessionGeneration > 0
            && request.ProtocolVersion == ProtocolVersion
            && request.Operation == "execute"
            && (request.Scope is "Current" or "Script" ||
                request.Scope == "File" && !string.IsNullOrWhiteSpace(request.Script) && Path.IsPathRooted(request.Script) && File.Exists(request.Script))
            && request.Script is not null;

        private bool IsValidCancel(BridgeRequest request) =>
            !string.IsNullOrWhiteSpace(request.RequestId)
            && request.ProcessId == Process.GetCurrentProcess().Id
            && string.Equals(request.Generation, _generation, StringComparison.Ordinal)
            && request.HostInstanceId == _host.InstanceId
            && request.RunspaceInstanceId == _host.Runspace.InstanceId
            && request.SessionGeneration > 0
            && request.ProtocolVersion == ProtocolVersion;

        private bool IsValidReadiness(BridgeRequest request) =>
            !string.IsNullOrWhiteSpace(request.RequestId)
            && request.ProcessId == Process.GetCurrentProcess().Id
            && string.Equals(request.Generation, _generation, StringComparison.Ordinal)
            && request.HostInstanceId == _host.InstanceId
            && request.RunspaceInstanceId == _host.Runspace.InstanceId
            && request.SessionGeneration > 0
            && request.ProtocolVersion == ProtocolVersion
            && request.Operation == "readiness";

        private static async Task<string> ReadBoundedLineAsync(StreamReader reader, CancellationToken cancellationToken)
        {
            System.Text.StringBuilder buffer = new System.Text.StringBuilder(1024);
            char[] one = new char[1];
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read;
                try
                {
                    // Pipe disposal is the reliable interruption mechanism on the
                    // netstandard2.0 StreamReader surface used by PSES.
                    read = await reader.ReadAsync(one, 0, 1).ConfigureAwait(false);
                }
                catch (IOException) when (cancellationToken.IsCancellationRequested)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw;
                }
                catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw;
                }
                if (read == 0)
                {
                    return buffer.Length == 0 ? null : buffer.ToString();
                }

                if (one[0] == '\n')
                {
                    return buffer.ToString();
                }
                if (one[0] != '\r')
                {
                    if (buffer.Length >= MaximumMessageLength)
                    {
                        throw new InvalidDataException("Editor bridge message exceeded the configured size limit.");
                    }
                    buffer.Append(one[0]);
                }
            }
        }

        private static bool FixedTimeEquals(string left, string right)
        {
            if (left == null || right == null)
            {
                return false;
            }
            int difference = left.Length ^ right.Length;
            int count = Math.Min(left.Length, right.Length);
            for (int index = 0; index < count; index++)
            {
                difference |= left[index] ^ right[index];
            }
            return difference == 0;
        }

        private static async Task WaitBoundedAsync(Task task, TimeSpan bound)
        {
            if (await Task.WhenAny(task, Task.Delay(bound)).ConfigureAwait(false) != task)
            {
                throw new TimeoutException("The editor bridge listener did not settle within its shutdown bound.");
            }
#pragma warning disable VSTHRD003 // The task is the listener started and owned by this bridge.
            await task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);

        private async Task WriteAsync(BridgeResponse response, CancellationToken cancellationToken)
        {
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _writer.WriteLineAsync(JsonConvert.SerializeObject(response)).ConfigureAwait(false);
                await _writer.FlushAsync().ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _lifetime.Cancel();
            foreach (ActiveRequest active in _activeRequests.Values)
            {
                active.RequestCancellation();
            }
            // StreamReader.ReadAsync here cannot consume the cancellation token. Abort
            // the pipe first so an authenticated idle client cannot pin host shutdown.
            try { _pipe?.Dispose(); } catch (IOException) { }
            catch (ObjectDisposedException) { }
            if (_listenerTask is not null)
            {
#pragma warning disable VSTHRD003 // This listener task is started by StartAsync and owned by this bridge.
                // This disposal runs before PSES signals completion to the outer process.
                // Keep its listener wait shorter than ScriptDesk's five-second process-exit
                // grace period; if a pipe read does not unwind promptly, the already-closed
                // bridge remains disposed logically and its in-use resources stay alive.
                try
                {
                    await WaitBoundedAsync(_listenerTask, TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                    CoreR8ShutdownTrace.Write("EDITOR_BRIDGE_LISTENER_SETTLED");
                }
                catch (TimeoutException)
                {
                    CoreR8ShutdownTrace.Write("EDITOR_BRIDGE_LISTENER_SETTLEMENT_TIMED_OUT");
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
                catch (InvalidDataException) { }
#pragma warning restore VSTHRD003
            }

            Task[] executions = _executionTasks.Values.ToArray();
            bool executionsSettled = true;
            if (executions.Length > 0)
            {
                Task allExecutions = Task.WhenAll(executions);
                executionsSettled = await Task.WhenAny(allExecutions, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false) == allExecutions;
            }

            bool listenerSettled = _listenerTask is null || _listenerTask.IsCompleted;
            if (executionsSettled && listenerSettled)
            {
                CoreR8ShutdownTrace.Write("EDITOR_BRIDGE_EXECUTIONS_AND_LISTENER_SETTLED");
                DisposeOwnedResources();
            }
            else
            {
                CoreR8ShutdownTrace.Write("EDITOR_BRIDGE_SETTLEMENT_BOUND_EXCEEDED");
                Task[] pending = executions
                    .Concat(_listenerTask is null ? Array.Empty<Task>() : new[] { _listenerTask })
                    .Where(task => !task.IsCompleted)
                    .ToArray();
                _ = DisposeOwnedResourcesAfterSettlementAsync(pending);
            }
            CoreR8ShutdownTrace.Write("EDITOR_BRIDGE_DISPOSE_RETURNING");
        }

        private async Task DisposeOwnedResourcesAfterSettlementAsync(Task[] pending)
        {
            try { await Task.WhenAll(pending).ConfigureAwait(false); }
            catch { /* A faulted owned task is settled; its resources can now be released. */ }
            DisposeOwnedResources();
        }

        private void DisposeOwnedResources()
        {
            if (Interlocked.Exchange(ref _ownedResourcesDisposed, 1) != 0)
            {
                CoreR8ShutdownTrace.Write("EDITOR_BRIDGE_RESOURCES_ALREADY_DISPOSED");
                return;
            }

            CoreR8ShutdownTrace.Write("EDITOR_BRIDGE_RESOURCE_DISPOSAL_ENTERED");
            _pipe?.Dispose();
            CoreR8ShutdownTrace.Write("EDITOR_BRIDGE_PIPE_DISPOSED");
            _reader?.Dispose();
            CoreR8ShutdownTrace.Write("EDITOR_BRIDGE_READER_DISPOSED");
            try
            {
                _writer?.Dispose();
            }
            catch (ObjectDisposedException) when (_lifetime.IsCancellationRequested)
            {
                // The bridge deliberately closes its duplex pipe first to release the listener.
                // AutoFlush keeps the writer buffer empty, so this is only wrapper cleanup against
                // the already-closed underlying pipe.
                CoreR8ShutdownTrace.Write("EDITOR_BRIDGE_WRITER_CLOSED_PIPE_DISPOSE_OBSERVED");
            }
            catch (IOException) when (_lifetime.IsCancellationRequested)
            {
                // See the ObjectDisposedException case above; unexpected failures still propagate.
                CoreR8ShutdownTrace.Write("EDITOR_BRIDGE_WRITER_CLOSED_PIPE_DISPOSE_OBSERVED");
            }
            CoreR8ShutdownTrace.Write("EDITOR_BRIDGE_WRITER_DISPOSED");
            _lifetime.Dispose();
            CoreR8ShutdownTrace.Write("EDITOR_BRIDGE_LIFETIME_DISPOSED");
            _executionAdmission.Dispose();
            CoreR8ShutdownTrace.Write("EDITOR_BRIDGE_EXECUTION_ADMISSION_DISPOSED");
            _writeGate.Dispose();
            CoreR8ShutdownTrace.Write("EDITOR_BRIDGE_WRITE_GATE_DISPOSED");
            CoreR8ShutdownTrace.Write("EDITOR_BRIDGE_RESOURCES_DISPOSED");
        }

        private sealed class BridgeRequest
        {
            public string Operation { get; set; }
            public string RequestId { get; set; }
            public int ProcessId { get; set; }
            public string Generation { get; set; }
            public Guid HostInstanceId { get; set; }
            public Guid RunspaceInstanceId { get; set; }
            public string Scope { get; set; }
            public string Script { get; set; }
            public string Token { get; set; }
            public long SessionGeneration { get; set; }
            public int ProtocolVersion { get; set; }
        }

        private sealed class ActiveRequest : IDisposable
        {
            private readonly object _sync = new();
            private readonly CancellationTokenSource _source;
            private readonly long _sessionGeneration;
            private bool _disposed;
            private bool _settled;
            private Task _pendingAcknowledgment = Task.CompletedTask;

            public ActiveRequest(long sessionGeneration, CancellationToken lifetimeToken)
            {
                _source = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
                _sessionGeneration = sessionGeneration;
            }

            public CancellationToken Token => _source.Token;

            public void RequestCancellation()
            {
                lock (_sync)
                {
                    if (_disposed)
                    {
                        return;
                    }
                    try { _source.Cancel(); }
                    catch (ObjectDisposedException) { }
                }
            }

            public async Task RequestCancellationAsync(long sessionGeneration, Func<Task> acknowledge)
            {
                TaskCompletionSource<bool> acknowledgment;
                lock (_sync)
                {
                    if (sessionGeneration != _sessionGeneration)
                    {
                        throw new InvalidDataException("The editor bridge cancellation session generation did not match its request.");
                    }
                    if (_settled || _disposed)
                    {
                        return;
                    }
                    RequestCancellation();
                    acknowledgment = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _pendingAcknowledgment = acknowledgment.Task;
                }
                try { await acknowledge().ConfigureAwait(false); }
                finally { acknowledgment.TrySetResult(true); }
            }

            public async Task MarkSettledAsync()
            {
                Task pendingAcknowledgment;
                lock (_sync)
                {
                    _settled = true;
                    pendingAcknowledgment = _pendingAcknowledgment;
                }
                await pendingAcknowledgment.ConfigureAwait(false);
            }

            public void Dispose()
            {
                lock (_sync)
                {
                    if (_disposed)
                    {
                        return;
                    }
                    _disposed = true;
                    _source.Dispose();
                }
            }
        }

        private sealed class BridgeResponse
        {
            public string Operation { get; set; }
            public string RequestId { get; set; }
            public string Status { get; set; }
            public string Error { get; set; }
            public int ProcessId { get; set; }
            public string Generation { get; set; }
            public Guid HostInstanceId { get; set; }
            public Guid RunspaceInstanceId { get; set; }
            public long SessionGeneration { get; set; }
            public int ProtocolVersion { get; set; }
            public long DebugServerGeneration { get; set; }
            public bool DebuggerContextActive { get; set; }
            public bool DebugExecutionActive { get; set; }
            public bool DebuggerStopped { get; set; }
            public bool DebugServerActive { get; set; }
            public bool ForegroundExecutionActive { get; set; }
        }
    }
}
