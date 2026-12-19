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
using Microsoft.PowerShell.EditorServices.Services.PowerShell.Runspace;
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
        private const int ProtocolVersion = 2;

        private readonly PsesInternalHost _host;
        private Guid _transportRunspaceInstanceId;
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

            // The language server resolves this bridge from DI before PsesInternalHost.TryStartAsync
            // initializes its runspace stack. Capture the stable transport identity only after the
            // host has started and the active execution target exists.
            _transportRunspaceInstanceId = _host.Runspace.InstanceId;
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
                RunspaceInstanceId = _transportRunspaceInstanceId,
                ExecutionTargetRunspaceInstanceId = _host.Runspace.InstanceId,
                ExecutionTargetGeneration = _host.RunspaceChangeGeneration,
                IsRemoteRunspace = IsRemoteRunspace,
                ComputerName = _host.CurrentRunspace.SessionDetails.ComputerName,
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
                            RunspaceInstanceId = _transportRunspaceInstanceId,
                            ExecutionTargetRunspaceInstanceId = _host.Runspace.InstanceId,
                            ExecutionTargetGeneration = _host.RunspaceChangeGeneration,
                            AdmittedTargetRunspaceInstanceId = active.TargetRunspaceInstanceId,
                            AdmittedTargetGeneration = active.TargetGeneration,
                            IsRemoteRunspace = IsRemoteRunspace,
                            ComputerName = _host.CurrentRunspace.SessionDetails.ComputerName,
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
                    // The DAP transport can still be initializing when the shared LSP/console
                    // session is already usable. Transport absence alone does not mean a debugger
                    // owns the runspace; actual debugger activity and unsettled breakpoints do.
                    bool ready = !debugger.IsActive && !debugger.IsDebugExecutionActive && !debuggerStopped &&
                        debugger.AreDebugBreakpointsSettled && !bridgeExecutionActive;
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
                        RunspaceInstanceId = _transportRunspaceInstanceId,
                        ExecutionTargetRunspaceInstanceId = _host.Runspace.InstanceId,
                        ExecutionTargetGeneration = _host.RunspaceChangeGeneration,
                        IsRemoteRunspace = IsRemoteRunspace,
                        ComputerName = _host.CurrentRunspace.SessionDetails.ComputerName,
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
                RunspaceInstanceId = _transportRunspaceInstanceId,
                ExecutionTargetRunspaceInstanceId = _host.Runspace.InstanceId,
                ExecutionTargetGeneration = _host.RunspaceChangeGeneration,
                AdmittedTargetRunspaceInstanceId = request.ExecutionTargetRunspaceInstanceId,
                AdmittedTargetGeneration = request.ExecutionTargetGeneration,
                IsRemoteRunspace = IsRemoteRunspace,
                ComputerName = _host.CurrentRunspace.SessionDetails.ComputerName,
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

            if (!IsExecutionTargetCurrent(request))
            {
                _executionAdmission.Release();
                response.Status = "Rejected";
                response.Error = "The active runspace changed before the editor request was admitted.";
                await WriteAsync(response, lifetimeToken).ConfigureAwait(false);
                return;
            }

            ActiveRequest requestCancellation = new(request.SessionGeneration, request.ExecutionTargetRunspaceInstanceId,
                request.ExecutionTargetGeneration, lifetimeToken);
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
                PSCommand command = request.Scope == "Filesystem"
                    ? new PSCommand().AddScript(RemoteFilesystemBridge.Script, true).AddArgument(request.Script)
                    : request.Scope == "File"
                    ? IsRemoteRunspace
                        ? new PSCommand()
                            .AddScript("param($scriptPath,$expectedHash) if (-not [IO.File]::Exists($scriptPath)) { throw 'Remote script missing.' }; $sha=[Security.Cryptography.SHA256]::Create(); try { $actual=[BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes([IO.File]::ReadAllText($scriptPath)))).Replace('-','') } finally { $sha.Dispose() }; if ($actual -cne $expectedHash) { throw 'Remote script changed.' }; & $scriptPath")
                            .AddArgument(request.Script).AddArgument(request.ExpectedContentHash)
                        : new PSCommand().AddCommand(request.Script)
                    : new PSCommand().AddScript(request.Script, request.Scope == "Script");
                PowerShellExecutionOptions options = new()
                {
                    IsEditorBridgeRequest = true,
                    RequiresForeground = true,
                    WriteInputToHost = false,
                    WriteOutputToHost = request.Scope != "Filesystem",
                    AddToHistory = false,
                    ThrowOnError = request.Scope == "Filesystem",
                    ThrowOnTerminatingError = true,
                };

                System.Collections.Generic.IReadOnlyList<PSObject> output = await _host.ExecuteEditorBridgeCommandAsync(command, options,
                    request.ExecutionTargetRunspaceInstanceId, request.ExecutionTargetGeneration,
                    requestCancellation.Token).ConfigureAwait(false);
                if (request.Scope == "Filesystem")
                {
                    if (output.Count != 1 || output[0]?.BaseObject is not string data || data.Length > 3000000)
                    {
                        throw new InvalidDataException("Invalid filesystem result.");
                    }
                    response.FilesystemResult = data;
                }
                response.Status = "Completed";
            }
            catch (StaleExecutionTargetException)
            {
                response.Status = "Rejected";
                response.Error = "The active runspace changed before the editor request began executing.";
            }
            catch (OperationCanceledException)
            {
                if (_host.IsRecoveringRunspace || !IsExecutionTargetCurrent(request))
                {
                    response.Status = "Rejected";
                    response.Error = "The active runspace became unusable before the editor request could settle.";
                }
                else
                {
                    response.Status = "Cancelled";
                }
            }
            catch (Exception exception)
            {
                response.Status = "Failed";
                response.Error = request.Scope == "Filesystem"
                    ? RemoteFilesystemBridge.GetFilesystemFailureKind(exception)
                    : exception.GetType().Name;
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

        private bool IsRemoteRunspace => _host.CurrentRunspace.RunspaceOrigin != RunspaceOrigin.Local;

        private bool IsExecutionTargetCurrent(BridgeRequest request) =>
            request.ExecutionTargetRunspaceInstanceId == _host.Runspace.InstanceId &&
            request.ExecutionTargetGeneration == _host.RunspaceChangeGeneration;

        private bool IsValid(BridgeRequest request) =>
            !string.IsNullOrWhiteSpace(request.RequestId)
            && request.ProcessId == Process.GetCurrentProcess().Id
            && string.Equals(request.Generation, _generation, StringComparison.Ordinal)
            && request.HostInstanceId == _host.InstanceId
            && request.RunspaceInstanceId == _transportRunspaceInstanceId
            && IsExecutionTargetCurrent(request)
            && request.SessionGeneration > 0
            && request.ProtocolVersion == ProtocolVersion
            && request.Operation == "execute"
            && (request.Scope is "Current" or "Script" ||
                request.Scope == "Filesystem" && request.Script != null && request.Script.Length <= 3000000 ||
                request.Scope == "File" && IsValidFileRequest(request))
            && request.Script is not null;

        private bool IsValidCancel(BridgeRequest request) =>
            !string.IsNullOrWhiteSpace(request.RequestId)
            && request.ProcessId == Process.GetCurrentProcess().Id
            && string.Equals(request.Generation, _generation, StringComparison.Ordinal)
            && request.HostInstanceId == _host.InstanceId
            && request.RunspaceInstanceId == _transportRunspaceInstanceId
            && request.SessionGeneration > 0
            && request.ProtocolVersion == ProtocolVersion;

        private bool IsValidReadiness(BridgeRequest request) =>
            !string.IsNullOrWhiteSpace(request.RequestId)
            && request.ProcessId == Process.GetCurrentProcess().Id
            && string.Equals(request.Generation, _generation, StringComparison.Ordinal)
            && request.HostInstanceId == _host.InstanceId
            && request.RunspaceInstanceId == _transportRunspaceInstanceId
            && request.SessionGeneration > 0
            && request.ProtocolVersion == ProtocolVersion
            && request.Operation == "readiness";

        private bool IsValidFileRequest(BridgeRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.Script))
            {
                return false;
            }

            if (IsRemoteRunspace)
            {
                // The target runspace validates the actual filesystem path.
                return request.ExpectedContentHash?.Length == 64 && (request.Script.StartsWith("/", StringComparison.Ordinal) ||
                    (request.Script.Length >= 3 && char.IsLetter(request.Script[0]) && request.Script[1] == ':' &&
                     (request.Script[2] == '\\' || request.Script[2] == '/')) ||
                    request.Script.StartsWith(@"\\", StringComparison.Ordinal));
            }

            return Path.IsPathRooted(request.Script) && File.Exists(request.Script);
        }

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
            // Only expose native connection metadata for the exact authenticated target.
            RunspaceInfo target = _host.CurrentRunspace;
            object connection = target.Runspace.ConnectionInfo;
            // PowerShellStandard does not reference the transport-specific types.
            if (target.RunspaceOrigin == RunspaceOrigin.PSSession &&
                target.Runspace.InstanceId == response.ExecutionTargetRunspaceInstanceId &&
                _host.RunspaceChangeGeneration == response.ExecutionTargetGeneration)
            {
                string typeName = connection?.GetType().FullName;
                if (typeName is "System.Management.Automation.Runspaces.SSHConnectionInfo" or
                    "System.Management.Automation.Runspaces.WSManConnectionInfo")
                {
                    Type type = connection.GetType();
                    response.ConnectionHost = type.GetProperty("ComputerName")?.GetValue(connection) as string;
                    response.ConnectionPort = type.GetProperty("Port")?.GetValue(connection) is int port && port > 0 ? port : null;
                    if (target.PowerShellVersionDetails.IsVerified)
                    {
                        response.RemotePowerShellVersion = target.PowerShellVersionDetails.Version.ToString();
                    }
                    if (typeName.EndsWith(".SSHConnectionInfo", StringComparison.Ordinal))
                    {
                        response.ConnectionMethod = "Ssh";
                        response.SshHost = response.ConnectionHost;
                        response.SshUserName = type.GetProperty("UserName")?.GetValue(connection) as string;
                        response.SshPort = response.ConnectionPort ?? 22;
                        response.SshKeyFilePath = type.GetProperty("KeyFilePath")?.GetValue(connection) as string;
                        response.SshSubsystem = type.GetProperty("Subsystem")?.GetValue(connection) as string;
                    }
                    else
                    {
                        response.ConnectionMethod = "WinRm";
                        response.UseSsl = string.Equals(type.GetProperty("Scheme")?.GetValue(connection) as string,
                            "https", StringComparison.OrdinalIgnoreCase);
                        response.ConfigurationName = type.GetProperty("ShellUri")?.GetValue(connection) as string;
                        // Record the configured mechanism and credential presence only.
                        // Certificate authentication cannot be recreated by this dialog.
                        System.Reflection.PropertyInfo credentialProperty = type.GetProperty("Credential");
                        string certificate = type.GetProperty("CertificateThumbprint")?.GetValue(connection) as string;
                        if (credentialProperty != null && string.IsNullOrEmpty(certificate))
                        {
                            response.WinRmAuthentication = type.GetProperty("AuthenticationMechanism")?.GetValue(connection)?.ToString();
                            response.HasExplicitCredential = credentialProperty.GetValue(connection) != null;
                        }
                    }
                }
            }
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
            public Guid ExecutionTargetRunspaceInstanceId { get; set; }
            public long ExecutionTargetGeneration { get; set; }
            public string Scope { get; set; }
            public string Script { get; set; }
            public string ExpectedContentHash { get; set; }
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

            public Guid TargetRunspaceInstanceId { get; }

            public long TargetGeneration { get; }

            public ActiveRequest(long sessionGeneration, Guid targetRunspaceInstanceId, long targetGeneration, CancellationToken lifetimeToken)
            {
                _source = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
                _sessionGeneration = sessionGeneration;
                TargetRunspaceInstanceId = targetRunspaceInstanceId;
                TargetGeneration = targetGeneration;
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
            public string FilesystemResult { get; set; }
            public string Operation { get; set; }
            public string RequestId { get; set; }
            public string Status { get; set; }
            public string Error { get; set; }
            public int ProcessId { get; set; }
            public string Generation { get; set; }
            public Guid HostInstanceId { get; set; }
            public Guid RunspaceInstanceId { get; set; }
            public Guid ExecutionTargetRunspaceInstanceId { get; set; }
            public long ExecutionTargetGeneration { get; set; }
            public Guid AdmittedTargetRunspaceInstanceId { get; set; }
            public long AdmittedTargetGeneration { get; set; }
            public long SessionGeneration { get; set; }
            public int ProtocolVersion { get; set; }
            public long DebugServerGeneration { get; set; }
            public bool DebuggerContextActive { get; set; }
            public bool DebugExecutionActive { get; set; }
            public bool DebuggerStopped { get; set; }
            public bool DebugServerActive { get; set; }
            public bool ForegroundExecutionActive { get; set; }
            public bool IsRemoteRunspace { get; set; }
            public string ComputerName { get; set; }
            public string SshHost { get; set; }
            public string SshUserName { get; set; }
            public int? SshPort { get; set; }
            public string SshKeyFilePath { get; set; }
            public string SshSubsystem { get; set; }
            public string ConnectionMethod { get; set; }
            public string ConnectionHost { get; set; }
            public int? ConnectionPort { get; set; }
            public bool? UseSsl { get; set; }
            public string ConfigurationName { get; set; }
            public string RemotePowerShellVersion { get; set; }
            public string WinRmAuthentication { get; set; }
            public bool? HasExplicitCredential { get; set; }
        }
    }
}
