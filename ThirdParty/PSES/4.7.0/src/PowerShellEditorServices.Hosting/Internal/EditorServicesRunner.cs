// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.PowerShell.EditorServices.Logging;
using Microsoft.PowerShell.EditorServices.Server;

namespace Microsoft.PowerShell.EditorServices.Hosting
{
    /// <summary>
    /// Class to manage the startup of PowerShell Editor Services.
    /// </summary>
    /// <remarks>
    /// This should be called by <see cref="EditorServicesLoader"/> only after Editor Services has
    /// been loaded. It relies on <see cref="EditorServicesServerFactory"/> to indirectly load <see
    /// cref="Microsoft.Extensions.Logging"/> and <see
    /// cref="Microsoft.Extensions.DependencyInjection"/>.
    /// </remarks>
    internal class EditorServicesRunner : IDisposable
    {
        private readonly HostLogger _logger;

        private readonly EditorServicesConfig _config;

        private readonly ISessionFileWriter _sessionFileWriter;

        private readonly EditorServicesServerFactory _serverFactory;

        private readonly IReadOnlyCollection<IDisposable> _loggersToUnsubscribe;

        private bool _alreadySubscribedDebug;
        private PsesDebugServer _activeDebugServer;
        private readonly object _debugServerSessionEndedLock = new();
        private Task _debugServerSessionEndedTask = Task.CompletedTask;
        private bool _stoppingDebugServer;

        public EditorServicesRunner(
            HostLogger logger,
            EditorServicesConfig config,
            ISessionFileWriter sessionFileWriter,
            IReadOnlyCollection<IDisposable> loggersToUnsubscribe)
        {
            _logger = logger;
            _config = config;
            _sessionFileWriter = sessionFileWriter;
            // NOTE: This factory helps to isolate `Microsoft.Extensions.Logging/DependencyInjection`.
            _serverFactory = new(logger);
            _alreadySubscribedDebug = false;
            _loggersToUnsubscribe = loggersToUnsubscribe;
        }

        /// <summary>
        /// Start and run Editor Services and then wait for shutdown.
        /// </summary>
        /// <remarks>
        /// TODO: Use "Async" suffix in names of methods that return an awaitable type.
        /// </remarks>
        /// <returns>A task that ends when Editor Services shuts down.</returns>
        public async Task RunUntilShutdown()
        {
            HostingR8ShutdownTrace.Write("EDITOR_SERVICES_RUNNER_ENTERED");
            // Start Editor Services (see function below)
            Task runAndAwaitShutdown = CreateEditorServicesAndRunUntilShutdown();

            // Now write the session file
            _logger.Log(PsesLogLevel.Trace, "Writing session file");
            _sessionFileWriter.WriteSessionStarted(_config.LanguageServiceTransport, _config.DebugServiceTransport);

            // Finally, wait for Editor Services to shut down
            _logger.Log(PsesLogLevel.Debug, "Waiting on PSES run/shutdown");
            await runAndAwaitShutdown.ConfigureAwait(false);
            HostingR8ShutdownTrace.Write("EDITOR_SERVICES_RUNNER_COMPLETED");
        }

        /// <summary>
        /// TODO: This class probably should not be <see cref="IDisposable"/> as the primary
        /// intention of that interface is to provide cleanup of unmanaged resources, which the
        /// logger certainly is not. Nor is this class used with a <see langword="using"/>. It is
        /// only because of the use of <see cref="_serverFactory"/> that this class is also
        /// disposable, and instead that class should be fixed.
        /// </summary>
        public void Dispose() => _serverFactory.Dispose();

        /// <summary>
        /// This is the servers' entry point, e.g. <c>main</c>, as it instantiates, runs and waits
        /// for the LSP and debug servers at the heart of Editor Services. Uses <see
        /// cref="HostStartupInfo"/>.
        /// </summary>
        /// <remarks>
        /// The logical stack of the program is:
        /// <list type="number">
        /// <listheader>
        ///     <term>Symbol</term>
        ///     <description>Description</description>
        /// </listheader>
        /// <item>
        ///     <term><see cref="Commands.StartEditorServicesCommand"/></term>
        ///     <description>
        ///     The StartEditorServicesCommand PSCmdlet, our PowerShell cmdlet written in C# and
        ///     shipped in the module.
        ///     </description>
        /// </item>
        /// <item>
        ///     <term><see cref="Commands.StartEditorServicesCommand.EndProcessing"/></term>
        ///     <description>
        ///     As a cmdlet, this is the end of its "process" block, and it instantiates <see
        ///     cref="EditorServicesLoader"/>.
        ///     </description>
        /// </item>
        /// <item>
        ///     <term><see cref="EditorServicesLoader.LoadAndRunEditorServicesAsync"></term>
        ///     <description>
        ///     Loads isolated dependencies then runs and returns the next task.
        ///     </description>
        /// </item>
        /// <item>
        ///     <term><see cref="RunUntilShutdown"></term>
        ///     <description>Task which opens a logfile then returns this task.</description>
        /// </item>
        /// <item>
        ///     <term><see cref="CreateEditorServicesAndRunUntilShutdown"></term>
        ///     <description>This task!</description>
        /// </item>
        /// </list>
        /// </remarks>
        /// <returns>A task that ends when Editor Services shuts down.</returns>
        private async Task CreateEditorServicesAndRunUntilShutdown()
        {
            try
            {
                _logger.Log(PsesLogLevel.Debug, "Creating/running editor services");

                bool creatingLanguageServer = _config.LanguageServiceTransport != null;
                bool creatingDebugServer = _config.DebugServiceTransport != null;
                bool isTempDebugSession = creatingDebugServer && !creatingLanguageServer;

                // Set up information required to instantiate servers
                HostStartupInfo hostStartupInfo = CreateHostStartupInfo();

                // If we just want a temp debug session, run that and do nothing else
                if (isTempDebugSession)
                {
                    await RunTempDebugSessionAsync(hostStartupInfo).ConfigureAwait(false);
                    return;
                }

                _logger.Log(PsesLogLevel.Information, "PSES Startup Completed. Starting Language Server.");
                _logger.Log(PsesLogLevel.Information, "Please check the LSP log file in your client for further messages. In VSCode, this is the 'PowerShell' output pane");

                // We want LSP and maybe debugging
                // To do that we:
                //  - Create the LSP server
                //  - Possibly kick off the debug server creation
                //  - Start the LSP server
                //  - Possibly start the debug server
                //  - Wait for the LSP server to finish

                // Unsubscribe the host logger here so that the Extension Terminal is not polluted with input after the first prompt
                if (_loggersToUnsubscribe != null)
                {
                    foreach (IDisposable loggerToUnsubscribe in _loggersToUnsubscribe)
                    {
                        loggerToUnsubscribe.Dispose();
                    }
                }

                WriteStartupBanner();

                PsesLanguageServer languageServer = await CreateLanguageServerAsync(hostStartupInfo).ConfigureAwait(false);

                Task<PsesDebugServer> debugServerCreation = null;
                CancellationTokenSource debugServerConnectionCancellation = null;
                if (creatingDebugServer)
                {
                    debugServerConnectionCancellation = new CancellationTokenSource();
                    debugServerCreation = CreateDebugServerWithLanguageServerAsync(languageServer, debugServerConnectionCancellation.Token);
                }

                Task debugServerStart = null;
                try
                {
                    Task languageServerStart = languageServer.StartAsync();
                    if (creatingDebugServer)
                    {
                        // We don't need to wait for this to start, since we instead wait for it to complete later
                        debugServerStart = StartDebugServer(debugServerCreation);
                    }

                    HostingR8ShutdownTrace.Write("EDITOR_SERVICES_LANGUAGE_SERVER_START_WAIT_ENTERED");
                    await languageServerStart.ConfigureAwait(false);
                    HostingR8ShutdownTrace.Write("EDITOR_SERVICES_LANGUAGE_SERVER_START_COMPLETED");
                    Task languageServerShutdown = languageServer.WaitForShutdown();
                    if (debugServerStart != null)
                    {
                        HostingR8ShutdownTrace.Write("EDITOR_SERVICES_DEBUG_SERVER_START_WAIT_ENTERED");
                        Task completedStart = await Task.WhenAny(languageServerShutdown, debugServerStart).ConfigureAwait(false);
                        if (completedStart == debugServerStart)
                        {
                            await debugServerStart.ConfigureAwait(false);
                            HostingR8ShutdownTrace.Write("EDITOR_SERVICES_DEBUG_SERVER_START_COMPLETED");
                        }
                        else
                        {
                            HostingR8ShutdownTrace.Write("EDITOR_SERVICES_LSP_EXIT_WON_BEFORE_DEBUG_SERVER_START");
                        }
                    }

                    HostingR8ShutdownTrace.Write("EDITOR_SERVICES_LANGUAGE_SERVER_WAIT_FOR_SHUTDOWN_ENTERED");
                    await languageServerShutdown.ConfigureAwait(false);
                    HostingR8ShutdownTrace.Write("EDITOR_SERVICES_LANGUAGE_SERVER_WAIT_FOR_SHUTDOWN_COMPLETED");
                }
                finally
                {
                    if (debugServerConnectionCancellation is not null)
                    {
#if CoreCLR
                        await debugServerConnectionCancellation.CancelAsync().ConfigureAwait(false);
#else
                        debugServerConnectionCancellation.Cancel();
#endif
                        if (debugServerStart is not null)
                        {
                            try
                            {
                                await debugServerStart.ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (debugServerConnectionCancellation.IsCancellationRequested)
                            {
                                HostingR8ShutdownTrace.Write("EDITOR_SERVICES_PENDING_DEBUG_SERVER_CONNECTION_CANCELED");
                            }
                            catch (Exception exception)
                            {
                                _logger.LogException("Debug server startup did not settle cleanly during language server shutdown", exception);
                                if (!debugServerStart.IsFaulted)
                                {
                                    throw;
                                }
                            }
                        }

                        debugServerConnectionCancellation.Dispose();
                    }
                }
                HostingR8ShutdownTrace.Write("LANGUAGE_SERVER_AND_HOST_SHUTDOWN_COMPLETED");
                _logger.Log(PsesLogLevel.Debug, "Language server and PowerShell host shutdown completed; stopping active DAP server.");
                await StopActiveDebugServerAsync().ConfigureAwait(false);
                _logger.Log(PsesLogLevel.Debug, "Active DAP server shutdown completed.");
            }
            finally
            {
                // Resubscribe host logger to log shutdown events to the console
                _logger.Subscribe(new PSHostLogger(_config.PSHost.UI));
                HostingR8ShutdownTrace.Write("EDITOR_SERVICES_RUNNER_SHUTDOWN_BOUNDARIES_COMPLETED");
            }
        }

        private async Task RunTempDebugSessionAsync(HostStartupInfo hostDetails)
        {
            _logger.Log(PsesLogLevel.Information, "Starting temporary debug session");
            PsesDebugServer debugServer = await CreateDebugServerForTempSessionAsync(hostDetails).ConfigureAwait(false);
            _logger.Log(PsesLogLevel.Debug, "Debug server created");
            await debugServer.StartAsync().ConfigureAwait(false);
            _logger.Log(PsesLogLevel.Debug, "Debug server started");
            await debugServer.WaitForShutdown().ConfigureAwait(false);
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "VSTHRD003:Avoid awaiting foreign Tasks", Justification = "It's a wrapper.")]
        private async Task StartDebugServer(Task<PsesDebugServer> debugServerCreation)
        {
            PsesDebugServer debugServer = await debugServerCreation.ConfigureAwait(false);

            // When the debug server shuts down, we want it to automatically restart
            // To do this, we set an event to allow it to create a new debug server as its session ends
            if (!_alreadySubscribedDebug)
            {
                _logger.Log(PsesLogLevel.Trace, "Subscribing debug server for session ended event");
                _alreadySubscribedDebug = true;
                debugServer.SessionEnded += DebugServer_OnSessionEnded;
            }

            _activeDebugServer = debugServer;

            _logger.Log(PsesLogLevel.Trace, "Starting debug server");

            await debugServer.StartAsync().ConfigureAwait(false);
        }

        private async Task StopActiveDebugServerAsync()
        {
            HostingR8ShutdownTrace.Write("DEBUG_ADAPTER_TEARDOWN_ENTERED");
            PsesDebugServer activeDebugServer;
            Task sessionEndedTask;
            lock (_debugServerSessionEndedLock)
            {
                _stoppingDebugServer = true;
                activeDebugServer = _activeDebugServer;
                if (activeDebugServer is { } activeServer)
                {
                    activeServer.SessionEnded -= DebugServer_OnSessionEnded;
                }
                sessionEndedTask = _debugServerSessionEndedTask;
            }

            await sessionEndedTask.ConfigureAwait(false);
            PsesDebugServer debugServer = _activeDebugServer;
            _activeDebugServer = null;
            if (debugServer is null)
            {
                HostingR8ShutdownTrace.Write("DEBUG_ADAPTER_TEARDOWN_COMPLETED_NO_ACTIVE_SERVER");
                return;
            }

            debugServer.SessionEnded -= DebugServer_OnSessionEnded;
            _logger.Log(PsesLogLevel.Debug, "Settling DAP breakpoint resources for application shutdown.");
            await debugServer.SettleBreakpointResourcesAsync().ConfigureAwait(false);
            debugServer.Dispose();
            _logger.Log(PsesLogLevel.Debug, "DAP server disposed; awaiting DAP transport shutdown.");
            await debugServer.WaitForShutdown().ConfigureAwait(false);
            _logger.Log(PsesLogLevel.Debug, "DAP transport shutdown completed.");
            HostingR8ShutdownTrace.Write("DEBUG_ADAPTER_TEARDOWN_COMPLETED");
        }

        private Task RestartDebugServerAsync(PsesDebugServer debugServer)
        {
            _logger.Log(PsesLogLevel.Debug, "Restarting debug server");
            Task<PsesDebugServer> debugServerCreation = RecreateDebugServerAsync(debugServer);
            return StartDebugServer(debugServerCreation);
        }

        private async Task<PsesLanguageServer> CreateLanguageServerAsync(HostStartupInfo hostDetails)
        {
            _logger.Log(PsesLogLevel.Trace, $"Creating LSP transport with endpoint {_config.LanguageServiceTransport.EndpointDetails}");
            (Stream inStream, Stream outStream) = await _config.LanguageServiceTransport.ConnectStreamsAsync().ConfigureAwait(false);

            _logger.Log(PsesLogLevel.Debug, "Creating language server");
            return _serverFactory.CreateLanguageServer(inStream, outStream, hostDetails);
        }

        private async Task<PsesDebugServer> CreateDebugServerWithLanguageServerAsync(PsesLanguageServer languageServer, CancellationToken cancellationToken)
        {
            _logger.Log(PsesLogLevel.Trace, $"Creating debug adapter transport with endpoint {_config.DebugServiceTransport.EndpointDetails}");
            HostingR8ShutdownTrace.Write("DEBUG_SERVER_PIPE_CONNECT_ENTERED");
            (Stream inStream, Stream outStream) = _config.DebugServiceTransport is IDebugListenerReadyTransportConfig cancellableTransport
                ? await cancellableTransport.ConnectStreamsAsync(null, cancellationToken).ConfigureAwait(false)
                : await _config.DebugServiceTransport.ConnectStreamsAsync().ConfigureAwait(false);

            _logger.Log(PsesLogLevel.Debug, "Creating debug adapter");
            HostingR8ShutdownTrace.Write("DEBUG_SERVER_PIPE_CONNECT_COMPLETED");
            return _serverFactory.CreateDebugServerWithLanguageServer(inStream, outStream, languageServer);
        }

        private async Task<PsesDebugServer> RecreateDebugServerAsync(PsesDebugServer debugServer)
        {
            _logger.Log(PsesLogLevel.Debug, "Recreating debug adapter transport");
            (Stream inStream, Stream outStream) = _config.DebugServiceTransport is IDebugListenerReadyTransportConfig listenerReadyTransport
                ? await listenerReadyTransport.ConnectStreamsAsync(debugServer.NotifyDebugServerListenerReady, CancellationToken.None).ConfigureAwait(false)
                : await _config.DebugServiceTransport.ConnectStreamsAsync().ConfigureAwait(false);

            _logger.Log(PsesLogLevel.Debug, "Recreating debug adapter");
            return _serverFactory.RecreateDebugServer(inStream, outStream, debugServer);
        }

        private async Task<PsesDebugServer> CreateDebugServerForTempSessionAsync(HostStartupInfo hostDetails)
        {
            (Stream inStream, Stream outStream) = await _config.DebugServiceTransport.ConnectStreamsAsync().ConfigureAwait(false);

            return _serverFactory.CreateDebugServerForTempSession(inStream, outStream, hostDetails);
        }

        private HostStartupInfo CreateHostStartupInfo()
        {
            _logger.Log(PsesLogLevel.Debug, "Creating startup info object");

            ProfilePathInfo profilePaths = new(
                _config.ProfilePaths.CurrentUserAllHosts,
                _config.ProfilePaths.CurrentUserCurrentHost,
                _config.ProfilePaths.AllUsersAllHosts,
                _config.ProfilePaths.AllUsersCurrentHost
            );

            return new HostStartupInfo(
                _config.HostInfo.Name,
                _config.HostInfo.ProfileId,
                _config.HostInfo.Version,
                _config.PSHost,
                profilePaths,
                _config.FeatureFlags,
                _config.AdditionalModules,
                _config.InitialSessionState,
                _config.LogPath,
                (int)_config.LogLevel, //This maps to MEL log levels, we use int so this is easily supplied externally.
                consoleReplEnabled: _config.ConsoleRepl != ConsoleReplKind.None,
                useNullPSHostUI: _config.UseNullPSHostUI,
                usesLegacyReadLine: _config.ConsoleRepl == ConsoleReplKind.LegacyReadLine,
                bundledModulePath: _config.BundledModulePath);
        }

        private void WriteStartupBanner()
        {
            if (_config.ConsoleRepl == ConsoleReplKind.None)
            {
                return;
            }

            _config.PSHost.UI.WriteLine(_config.StartupBanner);
        }

        private void DebugServer_OnSessionEnded(object sender, EventArgs args)
        {
            lock (_debugServerSessionEndedLock)
            {
                if (_stoppingDebugServer)
                {
                    return;
                }
                _debugServerSessionEndedTask = HandleDebugServerSessionEndedAsync((PsesDebugServer)sender);
            }
        }

        private async Task HandleDebugServerSessionEndedAsync(PsesDebugServer oldServer)
        {
            _logger.Log(PsesLogLevel.Debug, "Debug session ended, restarting debug service...");
            try
            {
                await oldServer.SettleBreakpointResourcesAsync().ConfigureAwait(false);
                oldServer.Dispose();
                if (oldServer.IsApplicationShutdownRequested)
                {
                    _logger.Log(PsesLogLevel.Debug, "Application shutdown is in progress; the debug adapter will not be recreated.");
                    return;
                }

                _alreadySubscribedDebug = false;
                await RestartDebugServerAsync(oldServer).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.Log(PsesLogLevel.Error, $"Debug server replacement refused because settlement failed: {e}");
            }
        }
    }
}
