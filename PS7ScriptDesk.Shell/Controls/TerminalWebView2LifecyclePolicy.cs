using System;
using System.Text;

namespace PS7ScriptDesk.Shell.Controls
{
    internal enum TerminalWebView2LifecycleState
    {
        Created,
        Initializing,
        Ready,
        Faulted,
        Disposing,
        Disposed
    }

    internal sealed class TerminalWebView2LifecyclePolicy
    {
        private readonly object _syncRoot = new();
        private TerminalWebView2LifecycleState _state = TerminalWebView2LifecycleState.Created;

        public TerminalWebView2LifecycleState State
        {
            get
            {
                lock (_syncRoot)
                {
                    return _state;
                }
            }
        }

        public bool CanUseRenderer
        {
            get
            {
                lock (_syncRoot)
                {
                    return _state == TerminalWebView2LifecycleState.Ready;
                }
            }
        }

        public bool CanAcceptRendererCallback
        {
            get
            {
                lock (_syncRoot)
                {
                    return _state == TerminalWebView2LifecycleState.Initializing ||
                           _state == TerminalWebView2LifecycleState.Ready;
                }
            }
        }

        public bool IsRetired
        {
            get
            {
                lock (_syncRoot)
                {
                    return _state == TerminalWebView2LifecycleState.Faulted ||
                           _state == TerminalWebView2LifecycleState.Disposing ||
                           _state == TerminalWebView2LifecycleState.Disposed;
                }
            }
        }

        public bool TryBeginInitialization()
        {
            lock (_syncRoot)
            {
                if (_state != TerminalWebView2LifecycleState.Created)
                {
                    return false;
                }

                _state = TerminalWebView2LifecycleState.Initializing;
                return true;
            }
        }

        public bool MarkReady()
        {
            lock (_syncRoot)
            {
                if (_state != TerminalWebView2LifecycleState.Initializing)
                {
                    return false;
                }

                _state = TerminalWebView2LifecycleState.Ready;
                return true;
            }
        }

        public bool MarkFaulted()
        {
            lock (_syncRoot)
            {
                if (_state == TerminalWebView2LifecycleState.Faulted ||
                    _state == TerminalWebView2LifecycleState.Disposed)
                {
                    return false;
                }

                _state = TerminalWebView2LifecycleState.Faulted;
                return true;
            }
        }

        public bool MarkDisposed()
        {
            lock (_syncRoot)
            {
                if (_state == TerminalWebView2LifecycleState.Disposed)
                {
                    return false;
                }

                _state = TerminalWebView2LifecycleState.Disposed;
                return true;
            }
        }

        public bool TryBeginDisposal()
        {
            lock (_syncRoot)
            {
                if (_state == TerminalWebView2LifecycleState.Disposing ||
                    _state == TerminalWebView2LifecycleState.Disposed)
                {
                    return false;
                }

                _state = TerminalWebView2LifecycleState.Disposing;
                return true;
            }
        }
    }

    internal static class TerminalWebView2BootstrapPolicy
    {
        public static bool IsAuthorizedNavigation(string? navigationUri, string? expectedDocument)
        {
            if (string.IsNullOrEmpty(navigationUri) || string.IsNullOrEmpty(expectedDocument) ||
                !navigationUri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            try
            {
                var separator = navigationUri.IndexOf(',');
                if (separator < 0) return false;
                var metadata = navigationUri[5..separator].Split(';');
                if (metadata.Length == 0 || !string.Equals(metadata[0], "text/html", StringComparison.OrdinalIgnoreCase))
                    return false;

                var isBase64 = false;
                for (var index = 1; index < metadata.Length; index++)
                {
                    if (string.Equals(metadata[index], "base64", StringComparison.OrdinalIgnoreCase))
                        isBase64 = true;
                    else if (!string.Equals(metadata[index], "charset=utf-8", StringComparison.OrdinalIgnoreCase))
                        return false;
                }

                var payload = navigationUri[(separator + 1)..];
                var document = isBase64
                    ? new UTF8Encoding(false, true).GetString(Convert.FromBase64String(payload))
                    : Uri.UnescapeDataString(payload);
                return string.Equals(document, expectedDocument, StringComparison.Ordinal);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or DecoderFallbackException)
            {
                return false;
            }
        }
    }
}
