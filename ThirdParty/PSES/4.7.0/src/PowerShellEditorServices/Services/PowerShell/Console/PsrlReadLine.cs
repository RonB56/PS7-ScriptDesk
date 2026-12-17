// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.PowerShell.EditorServices.Services.PowerShell.Execution;
using Microsoft.PowerShell.EditorServices.Services.PowerShell.Host;
using System.Management.Automation;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.PowerShell.EditorServices.Services.PowerShell.Console
{
    using System;

    internal class PsrlReadLine : TerminalReadLine
    {
        private readonly PSReadLineProxy _psrlProxy;

        private readonly PsesInternalHost _psesHost;

        private readonly EngineIntrinsics _engineIntrinsics;
        private readonly object _clearSync = new();
        private bool _reading;
        private TaskCompletionSource<string> _clearCompletion;
        private CancellationToken _clearCancellation;
        private string _clearMarker;

        public PsrlReadLine(
            PSReadLineProxy psrlProxy,
            PsesInternalHost psesHost,
            EngineIntrinsics engineIntrinsics,
            Func<bool, ConsoleKeyInfo> readKeyFunc,
            Action<CancellationToken> onIdleAction)
        {
            _psrlProxy = psrlProxy;
            _psesHost = psesHost;
            _engineIntrinsics = engineIntrinsics;
            _psrlProxy.OverrideReadKey(readKeyFunc);
            _psrlProxy.OverrideIdleHandler(token =>
            {
                ProcessNativeClear(token);
                onIdleAction(token);
            });
        }

        public override string ReadLine(CancellationToken cancellationToken) => _psesHost.InvokeDelegate(
            representation: "ReadLine",
            new ExecutionOptions { RequiresForeground = true },
            InvokePSReadLine,
            cancellationToken);

        public override void AddToHistory(string historyEntry) => _psrlProxy.AddToHistory(historyEntry);

        protected override ConsoleKeyInfo ReadKey(CancellationToken cancellationToken) => _psesHost.ReadKey(intercept: true, cancellationToken);

        internal async Task<string> RequestNativeClearAsync(string marker, CancellationToken cancellationToken)
        {
            TaskCompletionSource<string> completion;
            lock (_clearSync)
            {
                if (_psrlProxy.ClearScreen is null)
                {
                    return "ClearScreenUnavailable";
                }
                if (_clearCompletion is not null)
                {
                    return "Busy";
                }

                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _clearCompletion = completion;
                _clearCancellation = cancellationToken;
                _clearMarker = marker;
            }

            try
            {
                using CancellationTokenRegistration registration = cancellationToken.Register(
                    () => completion.TrySetCanceled(cancellationToken));
                return await completion.Task.ConfigureAwait(false);
            }
            finally
            {
                lock (_clearSync)
                {
                    if (_clearCompletion == completion)
                    {
                        _clearCompletion = null;
                        _clearMarker = null;
                    }
                }
            }
        }

        // This callback runs on the PSReadLine pipeline thread while ReadKey waits.
        private void ProcessNativeClear(CancellationToken idleToken)
        {
            lock (_clearSync)
            {
                if (!_reading || _clearCompletion is null || _clearCompletion.Task.IsCompleted)
                {
                    return;
                }

                if (idleToken.IsCancellationRequested)
                {
                    // The foreground reader may be unwinding for an editor command.
                    // Keep the request for the next native ReadLine idle callback.
                    return;
                }
                if (_clearCancellation.IsCancellationRequested || _psesHost.DebugContext.IsActive)
                {
                    _clearCompletion.TrySetResult("CancelledOrDebugging");
                    return;
                }

                try
                {
                    _psrlProxy.ClearScreen(null, null);
                    // This marker follows the native redraw on the same console stream.
                    System.Console.Write("\x1b]633;ScriptDeskClear;" + _clearMarker + "\x07");
                    System.Console.Out.Flush();
                    _clearCompletion.TrySetResult("Cleared");
                }
                catch (Exception error)
                {
                    _clearCompletion.TrySetException(error);
                }
            }
        }

        private string InvokePSReadLine(CancellationToken cancellationToken)
        {
            EngineIntrinsics engineIntrinsics = _psesHost.IsRunspacePushed ? null : _engineIntrinsics;
            lock (_clearSync) { _reading = true; }
            try
            {
                return _psrlProxy.ReadLine(_psesHost.Runspace, engineIntrinsics, cancellationToken, /* lastExecutionStatus */ null);
            }
            finally
            {
                lock (_clearSync)
                {
                    _reading = false;
                }
            }
        }
    }
}
