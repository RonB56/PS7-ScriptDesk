// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.PowerShell.EditorServices.Hosting
{
    /// <summary>
    /// Configuration specifying an editor services protocol transport stream configuration.
    /// </summary>
    public interface ITransportConfig
    {
        /// <summary>
        /// Create, connect and return the configured transport streams.
        /// </summary>
        /// <returns>The connected transport streams. inStream and outStream may be the same stream for duplex streams.</returns>
        Task<(Stream inStream, Stream outStream)> ConnectStreamsAsync();

        /// <summary>
        /// The name of the transport endpoint for logging.
        /// </summary>
        string EndpointDetails { get; }

        /// <summary>
        /// The name of the transport to record in the session file.
        /// </summary>
        string SessionFileTransportName { get; }

        /// <summary>
        /// Extra entries to record in the session file.
        /// </summary>
        IReadOnlyDictionary<string, object> SessionFileEntries { get; }
    }

    internal interface IDebugListenerReadyTransportConfig
    {
        Task<(Stream inStream, Stream outStream)> ConnectStreamsAsync(Action onListenersCreated, CancellationToken cancellationToken);
    }

    internal static class NamedPipeTransportConnection
    {
        public static async Task WaitForConnectionAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
        {
#if !CoreCLR
            using CancellationTokenRegistration registration = cancellationToken.Register(
                static state => ((NamedPipeServerStream)state).Dispose(), pipe);
#endif
            try
            {
#if CoreCLR
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
#else
#pragma warning disable CA2016 // net462 has no cancellation-token overload; cancellation disposes the server pipe.
                await pipe.WaitForConnectionAsync().ConfigureAwait(false);
#pragma warning restore CA2016
#endif
            }
            catch (Exception exception) when (cancellationToken.IsCancellationRequested)
            {
                await DisposePipeAsync(pipe).ConfigureAwait(false);
                throw new OperationCanceledException("Named pipe connection was canceled.", exception, cancellationToken);
            }
            catch
            {
                await DisposePipeAsync(pipe).ConfigureAwait(false);
                throw;
            }
        }

#if CoreCLR
        public static Task DisposePipeAsync(NamedPipeServerStream pipe) => pipe.DisposeAsync().AsTask();
#else
        public static Task DisposePipeAsync(NamedPipeServerStream pipe)
        {
            pipe.Dispose();
            return Task.CompletedTask;
        }
#endif
    }

    /// <summary>
    /// Configuration for the standard input/output transport.
    /// </summary>
    public sealed class StdioTransportConfig : ITransportConfig
    {
        private readonly HostLogger _logger;

        public StdioTransportConfig(HostLogger logger) => _logger = logger;

        public string EndpointDetails => "<stdio>";

        public string SessionFileTransportName => "Stdio";

        public IReadOnlyDictionary<string, object> SessionFileEntries { get; }

        public Task<(Stream inStream, Stream outStream)> ConnectStreamsAsync()
        {
            _logger.Log(PsesLogLevel.Trace, "Connecting stdio streams");
            return Task.FromResult((Console.OpenStandardInput(), Console.OpenStandardOutput()));
        }
    }

    /// <summary>
    /// Configuration for a full duplex named pipe.
    /// </summary>
    public sealed class DuplexNamedPipeTransportConfig : ITransportConfig, IDebugListenerReadyTransportConfig
    {
        /// <summary>
        /// Create a duplex named pipe transport config with an automatically generated pipe name.
        /// </summary>
        /// <returns>A new duplex named pipe transport configuration.</returns>
        public static DuplexNamedPipeTransportConfig Create(HostLogger logger) => new(logger, NamedPipeUtils.GenerateValidNamedPipeName());

        /// <summary>
        /// Create a duplex named pipe transport config with the given pipe name.
        /// </summary>
        /// <returns>A new duplex named pipe transport configuration.</returns>
        public static DuplexNamedPipeTransportConfig Create(HostLogger logger, string pipeName)
        {
            if (pipeName == null)
            {
                return DuplexNamedPipeTransportConfig.Create(logger);
            }

            return new DuplexNamedPipeTransportConfig(logger, pipeName);
        }

        private readonly HostLogger _logger;

        private readonly string _pipeName;

        private DuplexNamedPipeTransportConfig(HostLogger logger, string pipeName)
        {
            _logger = logger;
            _pipeName = pipeName;
            SessionFileEntries = new Dictionary<string, object> { { "PipeName", NamedPipeUtils.GetNamedPipePath(pipeName) } };
        }

        public string EndpointDetails => $"InOut pipe: {_pipeName}";

        public string SessionFileTransportName => "NamedPipe";

        public IReadOnlyDictionary<string, object> SessionFileEntries { get; }

        public Task<(Stream inStream, Stream outStream)> ConnectStreamsAsync() => ConnectStreamsAsync(null, CancellationToken.None);

        Task<(Stream inStream, Stream outStream)> IDebugListenerReadyTransportConfig.ConnectStreamsAsync(Action onListenersCreated, CancellationToken cancellationToken) =>
            ConnectStreamsAsync(onListenersCreated, cancellationToken);

        private async Task<(Stream inStream, Stream outStream)> ConnectStreamsAsync(Action onListenersCreated, CancellationToken cancellationToken)
        {
            _logger.Log(PsesLogLevel.Trace, "Creating named pipe");
            NamedPipeServerStream namedPipe = NamedPipeUtils.CreateNamedPipe(_pipeName, PipeDirection.InOut);
            try
            {
                onListenersCreated?.Invoke();
                _logger.Log(PsesLogLevel.Trace, "Waiting for named pipe connection");
                await NamedPipeTransportConnection.WaitForConnectionAsync(namedPipe, cancellationToken).ConfigureAwait(false);
                _logger.Log(PsesLogLevel.Trace, "Named pipe connected");
                return (namedPipe, namedPipe);
            }
            catch
            {
                await NamedPipeTransportConnection.DisposePipeAsync(namedPipe).ConfigureAwait(false);
                throw;
            }
        }
    }

    /// <summary>
    /// Configuration for two simplex named pipes.
    /// </summary>
    public sealed class SimplexNamedPipeTransportConfig : ITransportConfig, IDebugListenerReadyTransportConfig
    {
        private const string InPipePrefix = "in";
        private const string OutPipePrefix = "out";

        /// <summary>
        /// Create a pair of simplex named pipes using generated names.
        /// </summary>
        /// <returns>A new simplex named pipe transport config.</returns>
        public static SimplexNamedPipeTransportConfig Create(HostLogger logger) => SimplexNamedPipeTransportConfig.Create(logger, NamedPipeUtils.GenerateValidNamedPipeName(new[] { InPipePrefix, OutPipePrefix }));

        /// <summary>
        /// Create a pair of simplex named pipes using the given name as a base.
        /// </summary>
        /// <returns>A new simplex named pipe transport config.</returns>
        public static SimplexNamedPipeTransportConfig Create(HostLogger logger, string pipeNameBase)
        {
            if (pipeNameBase == null)
            {
                return SimplexNamedPipeTransportConfig.Create(logger);
            }

            string inPipeName = $"{InPipePrefix}_{pipeNameBase}";
            string outPipeName = $"{OutPipePrefix}_{pipeNameBase}";

            return SimplexNamedPipeTransportConfig.Create(logger, inPipeName, outPipeName);
        }

        /// <summary>
        /// Create a pair of simplex named pipes using the given names.
        /// </summary>
        /// <returns>A new simplex named pipe transport config.</returns>
        public static SimplexNamedPipeTransportConfig Create(HostLogger logger, string inPipeName, string outPipeName) => new(logger, inPipeName, outPipeName);

        private readonly HostLogger _logger;
        private readonly string _inPipeName;
        private readonly string _outPipeName;

        private SimplexNamedPipeTransportConfig(HostLogger logger, string inPipeName, string outPipeName)
        {
            _logger = logger;
            _inPipeName = inPipeName;
            _outPipeName = outPipeName;

            SessionFileEntries = new Dictionary<string, object>
            {
                { "ReadPipeName", NamedPipeUtils.GetNamedPipePath(inPipeName) },
                { "WritePipeName", NamedPipeUtils.GetNamedPipePath(outPipeName) },
            };
        }

        public string EndpointDetails => $"In pipe: {_inPipeName} Out pipe: {_outPipeName}";

        public string SessionFileTransportName => "NamedPipeSimplex";

        public IReadOnlyDictionary<string, object> SessionFileEntries { get; }

        public Task<(Stream inStream, Stream outStream)> ConnectStreamsAsync() => ConnectStreamsAsync(null, CancellationToken.None);

        Task<(Stream inStream, Stream outStream)> IDebugListenerReadyTransportConfig.ConnectStreamsAsync(Action onListenersCreated, CancellationToken cancellationToken) =>
            ConnectStreamsAsync(onListenersCreated, cancellationToken);

        private async Task<(Stream inStream, Stream outStream)> ConnectStreamsAsync(Action onListenersCreated, CancellationToken cancellationToken)
        {
            _logger.Log(PsesLogLevel.Trace, "Starting in pipe connection");
            NamedPipeServerStream inPipe = NamedPipeUtils.CreateNamedPipe(_inPipeName, PipeDirection.InOut);
            _logger.Log(PsesLogLevel.Trace, "Starting out pipe connection");
            NamedPipeServerStream outPipe = NamedPipeUtils.CreateNamedPipe(_outPipeName, PipeDirection.Out);
            try
            {
                onListenersCreated?.Invoke();
                Task inPipeConnected = NamedPipeTransportConnection.WaitForConnectionAsync(inPipe, cancellationToken);
                Task outPipeConnected = NamedPipeTransportConnection.WaitForConnectionAsync(outPipe, cancellationToken);

                _logger.Log(PsesLogLevel.Trace, "Waiting for pipe connections");
                await Task.WhenAll(inPipeConnected, outPipeConnected).ConfigureAwait(false);

                _logger.Log(PsesLogLevel.Trace, "Simplex named pipe transport connected");
                return (inPipe, outPipe);
            }
            catch
            {
                await NamedPipeTransportConnection.DisposePipeAsync(inPipe).ConfigureAwait(false);
                await NamedPipeTransportConnection.DisposePipeAsync(outPipe).ConfigureAwait(false);
                throw;
            }
        }
    }
}
