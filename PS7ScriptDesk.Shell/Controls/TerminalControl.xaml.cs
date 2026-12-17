using System;
using System.IO;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.PowerShell.Services;
using PS7ScriptDesk.UI.ViewModels;

namespace PS7ScriptDesk.Shell.Controls
{
    /// <summary>
    /// A WPF UserControl that hosts an xterm.js terminal emulator inside a WebView2
    /// control, providing full VT100/ANSI rendering of ConPTY output.
    ///
    /// Data flow:
    ///   PSES visible-output publication → bounded WriteRawAwaitableAsync() → xterm.js
    ///   xterm.js onData → UserInput event → ILiveConsoleService.WriteRawInputAsync()
    ///   ResizeObserver → proposed exact grid → TerminalResized event → ILiveConsoleService.ResizeConsole() → xterm.js resize commit
    /// </summary>
    public partial class TerminalControl : System.Windows.Controls.UserControl
    {
        private const string ClipboardCopyOperation = "ClipboardCopy";
        private const string ClipboardPasteReadOperation = "ClipboardPasteRead";
        private const string XtermVersion = "6.0.0";
        private const string XtermWindowsPtyBackend = "conpty";
        private const string Bug006VtCaptureModeEnvironmentVariable = "PS7SCRIPTDESK_BUG006_VT_CAPTURE";
        private const string Bug006VtCaptureDirectoryEnvironmentVariable = "PS7SCRIPTDESK_BUG006_VT_CAPTURE_DIR";
        private const string Bug006VtCaptureMode = "R29_SYNTHETIC_CLEAR";
        private const string Bug006VtCaptureArmMarker = "R29_BUG006_VT_CAPTURE_ARMED";
        private const int Bug006VtCaptureMaxWrites = 32;
        private const int Bug006VtCaptureMaxWriteBytes = 8 * 1024;
        private const int Bug006VtCaptureMaxTotalBytes = 64 * 1024;
        private const int MaximumTerminalWebMessageCharacters = 1024 * 1024;
        private const string TrustedTerminalDocumentSource = "about:blank";
        private static readonly string? Bug006VtCaptureDirectory = Environment.GetEnvironmentVariable(Bug006VtCaptureDirectoryEnvironmentVariable);
        private long _interactionRoutingVersion;
        private readonly object _interactionContextSync = new();
        private string _interactionDebuggerState = "Inactive";
        private bool _interactionNativeInputOwned;
        private string _interactionContextToken = string.Empty;
        private static readonly object Bug006VtCaptureSync = new();
        private static readonly bool Bug006VtCaptureEnabled =
            ResizeForensicsTrace.Enabled &&
            string.Equals(Environment.GetEnvironmentVariable(Bug006VtCaptureModeEnvironmentVariable), Bug006VtCaptureMode, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(Bug006VtCaptureDirectory);
        private static int _bug006VtCaptureCompleted;

        // ── xterm.js HTML page ───────────────────────────────────────────────────
        //
        // xterm.js and its addons are served from the virtual host "terminal.local"
        // which is mapped to the <output>/terminal/ folder via
        // SetVirtualHostNameToFolderMapping in OnLoaded. This avoids CDN dependency
        // and null-origin CSP issues from NavigateToString.
        //
        // Files required in <output>/terminal/:
        //   xterm.min.js                 (@xterm/xterm@6.0.0)
        //   xterm.css                    (@xterm/xterm@6.0.0)
        //   xterm-addon-fit.min.js       (@xterm/addon-fit@0.11.0)
        //   xterm-addon-web-links.min.js (@xterm/addon-web-links@0.12.0)
        // No Unicode-width addon is packaged; xterm's built-in Unicode v6 provider is used.
        private static string TerminalHtml => TerminalHtmlTemplate.Replace(
            "__PS7_XTERM_VERSION__",
            XtermVersion).Replace(
            "__PS7_WINDOWS_PTY_BACKEND__",
            XtermWindowsPtyBackend).Replace(
            "__PS7_WINDOWS_PTY_BUILD_NUMBER__",
            GetWindowsPtyBuildNumber()).Replace(
            "__PS7_RESIZE_FORENSICS_ENABLED__",
            ResizeForensicsTrace.Enabled ? "true" : "false").Replace(
            "__PS7_RESIZE_FORENSICS_SESSION_ID__",
            ResizeForensicsTrace.Enabled ? ResizeForensicsTrace.CurrentSessionGuid : string.Empty).Replace(
            "__PS7_BUG006_VT_CAPTURE_ENABLED__",
            Bug006VtCaptureEnabled ? "true" : "false");

        private const string TerminalHtmlTemplate = """
            <!DOCTYPE html>
            <html>
            <head>
            <meta charset="UTF-8">
            <meta http-equiv="Content-Security-Policy"
                  content="default-src 'none'; script-src 'unsafe-inline' https://terminal.local; style-src 'unsafe-inline' https://terminal.local; connect-src 'none';">
            <style>
            * { box-sizing: border-box; margin: 0; padding: 0; }
            html, body {
              position: fixed;
              inset: 0;
              width: 100vw;
              height: 100vh;
              overflow: hidden !important;
              background: var(--terminal-background, #000000);
            }
            body { display: block; }
            body::-webkit-scrollbar { width: 0 !important; height: 0 !important; display: none !important; }
            #terminal {
              position: fixed;
              inset: 0;
              width: 100vw;
              height: 100vh;
              min-width: 0;
              min-height: 0;
              overflow: hidden !important;
              background: var(--terminal-background, #000000);
              outline: none;
            }
            .xterm { width: 100% !important; height: 100% !important; }
            .xterm-viewport { background: var(--terminal-background, #000000) !important; }
            .xterm-screen { background: var(--terminal-background, #000000) !important; }
            </style>
            <link rel="stylesheet" href="https://terminal.local/xterm.css">
            </head>
            <body>
            <div id="terminal" data-ps7-bootstrap-token="__PS7_TERMINAL_BOOTSTRAP_NONCE__"></div>
            <script src="https://terminal.local/xterm.min.js"></script>
            <script src="https://terminal.local/xterm-addon-fit.min.js"></script>
            <script src="https://terminal.local/xterm-addon-web-links.min.js"></script>
            <script>
            document.title = 'XTERM_LOADED_' + (typeof Terminal !== 'undefined');
            (function () {
              'use strict';

              function post(obj) {
                try {
                  if (!Number.isSafeInteger(obj.rendererGeneration)) obj.rendererGeneration = rendererInstanceGeneration;
                  window.chrome.webview.postMessage(JSON.stringify(obj));
                } catch (e) {}
              }

              function decodeBase64Utf8(value) {
                var binary = atob(value);
                var bytes = new Uint8Array(binary.length);
                for (var i = 0; i < binary.length; i++) {
                  bytes[i] = binary.charCodeAt(i);
                }
                return new TextDecoder('utf-8').decode(bytes);
              }

              var termApi = null;
              var readyPosted = false;
              var rendererInstanceGeneration = __PS7_RENDERER_GENERATION__;
              var resizeForensicsEnabled = __PS7_RESIZE_FORENSICS_ENABLED__;
              var resizeForensicsSessionId = '__PS7_RESIZE_FORENSICS_SESSION_ID__';
              var bug006VtCaptureEnabled = __PS7_BUG006_VT_CAPTURE_ENABLED__;
              var bug006VtArmMarker = 'R29_BUG006_VT_CAPTURE_ARMED';
              var bug006VtClearMarker = 'R29_BUG006_VT_CAPTURE_CLEAR_NEXT';
              var bug006VtCaptureArmed = false;
              var bug006VtClearAuthorized = false;
              var bug006VtCaptureFinished = false;
              var bug006VtCaptureStopped = false;
              var bug006VtArmScanTail = '';
              var bug006VtArmedAtUtc = null;
              var bug006VtGeneration = null;
              var bug006VtRendererGeneration = null;
              var bug006VtCaptureWrites = [];
              var bug006VtCaptureBytes = 0;
              var bug006VtCaptureMaxWrites = 32;
              var bug006VtCaptureMaxWriteBytes = 8192;
              var bug006VtCaptureMaxTotalBytes = 65536;
              var clearWriteCounter = 0;
              var diagnosticPromptObservationCounter = 0;
              var pendingXtermWriteCount = 0;
              var pendingClearWrites = [];
              var pendingPromptBoundaryStates = [];
              var promptSessionGeneration = 0;
              var initialResizeCommitCaptured = false;
              var awaitingPostResizeOutput = false;
              var clearSequenceScanner = {
                generation: null,
                csiTail: '',
                homeSeen: false,
                eraseLineCount: 0,
                writeIds: [],
                writesRemaining: 0
              };

              // The integrated console remains a traditional black terminal regardless
              // of the surrounding application theme. This also keeps PowerShell's
              // ANSI-coloured prompt and output readable when the shell is in Light mode.
              var traditionalTerminalTheme = {
                background: '#000000', foreground: '#F2F2F2',
                cursor: '#00FF00', cursorAccent: '#000000',
                selectionBackground: 'rgba(88,166,255,0.35)', selectionForeground: '#FFFFFF',
                black: '#5C6370', brightBlack: '#9AA4B2',
                red: '#FF5555', brightRed: '#FF7A7A',
                green: '#50FA7B', brightGreen: '#69FF94',
                yellow: '#F1FA8C', brightYellow: '#FFFFA5',
                blue: '#66B2FF', brightBlue: '#99CCFF',
                magenta: '#FF79C6', brightMagenta: '#FF99D6',
                cyan: '#8BE9FD', brightCyan: '#A4F3FF',
                white: '#F2F2F2', brightWhite: '#FFFFFF'
              };

              var terminalThemes = {
                Dark: traditionalTerminalTheme,
                Light: traditionalTerminalTheme,
                IseBlue: traditionalTerminalTheme
              };

              function applyTerminalTheme(name) {
                var theme = terminalThemes[name] || terminalThemes.Dark;
                document.documentElement.style.setProperty('--terminal-background', theme.background);
                if (termApi) term.options.theme = theme;
                post({
                  type: 'terminal_theme_applied',
                  theme: terminalThemes[name] ? name : 'Dark',
                  background: theme.background,
                  foreground: theme.foreground,
                  selectionBackground: theme.selectionBackground
                });
              }

              function reportFocus(type, source) {
                var activeElement = document.activeElement;
                var activeElementTag = activeElement ? activeElement.tagName : '';
                var activeElementClass = activeElement && activeElement.className ? String(activeElement.className) : '';
                post({
                  type: type,
                  source: source,
                  documentHasFocus: document.hasFocus(),
                  activeElement: activeElementClass ? activeElementTag + '.' + activeElementClass : activeElementTag
                });
              }

              try {
                var term = new Terminal({
                  theme: terminalThemes.Dark,
                  fontFamily:  "'Cascadia Code','Cascadia Mono',Consolas,'Courier New',monospace",
                  fontSize:     14,
                  lineHeight:   1.2,
                  // Keep the accessibility DOM bounded during high-volume output.
                  // The authoritative session and its output diagnostics remain
                  // independent of the renderer's retained visual history.
                  scrollback:   500,
                  cursorBlink:  true,
                  cursorStyle:  'block',
                  cursorInactiveStyle: 'outline',
                  cursorWidth:  2,
                  convertEol:   false,
                  allowTransparency: false,
                  minimumContrastRatio: 4.5,
                  screenReaderMode: true,
                  windowsPty: {
                    backend: '__PS7_WINDOWS_PTY_BACKEND__',
                    buildNumber: __PS7_WINDOWS_PTY_BUILD_NUMBER__
                  }
                });

                var fitAddon = new FitAddon.FitAddon();
                var webLinksAddon = new WebLinksAddon.WebLinksAddon();
                var terminalElement = document.getElementById('terminal');
                terminalElement.tabIndex = 0;
                terminalElement.setAttribute('aria-label', 'Interactive PowerShell terminal');
                term.loadAddon(fitAddon);
                term.loadAddon(webLinksAddon);
                term.open(terminalElement);

                var terminalState = function () {
                  var buffer = term.buffer && term.buffer.active ? term.buffer.active : null;
                  var canvas = terminalElement.querySelector('canvas');
                  return {
                    cols: term.cols,
                    rows: term.rows,
                    cursorX: buffer ? buffer.cursorX : 0,
                    cursorY: buffer ? buffer.cursorY : 0,
                    baseY: buffer ? buffer.baseY : 0,
                    viewportY: buffer ? buffer.viewportY : 0,
                    absoluteCursorY: buffer ? buffer.baseY + buffer.cursorY : 0,
                    bufferType: buffer && buffer.type ? buffer.type : 'unknown',
                    bufferLength: buffer && buffer.length ? buffer.length : 0,
                    scrollbackLength: buffer && buffer.length ? buffer.length : 0,
                    // Preserve the established diagnostic field while also
                    // exposing the clearer bounded extent name.
                    scrollback: term.options && Number.isSafeInteger(term.options.scrollback) ? term.options.scrollback : 0,
                    scrollbackExtent: term.options && Number.isSafeInteger(term.options.scrollback) ? term.options.scrollback : 0,
                    scrollPosition: buffer ? buffer.viewportY : 0,
                    atBottom: !!(buffer && buffer.viewportY >= buffer.baseY),
                    alternateBuffer: !!(buffer && buffer.type === 'alternate'),
                    selectionPresent: !!(term.hasSelection && term.hasSelection()),
                    rendererDisposed: false,
                    clientWidth: terminalElement.clientWidth,
                    clientHeight: terminalElement.clientHeight,
                    canvasWidth: canvas ? canvas.width : 0,
                    canvasHeight: canvas ? canvas.height : 0
                  };
                };

                // These helpers are referenced by the WebView message handler below
                // the initialization try/catch. Use function-scoped variables so
                // strict-mode block scoping cannot hide them from that handler.
                var scanMarkerRows = function () {
                  var buffer = term.buffer && term.buffer.active ? term.buffer.active : null;
                  if (!buffer || typeof buffer.getLine !== 'function') return [];
                  var viewportStart = Math.max(0, Number.isFinite(buffer.viewportY) ? buffer.viewportY : 0);
                  // Inspect only a bounded window around the active viewport. This
                  // captures completed fixture rows that moved just above/below the
                  // viewport during reflow without scanning the entire scrollback on
                  // every diagnostic snapshot.
                  var start = Math.max(0, viewportStart - 96);
                  var limit = Math.min(buffer.length || 0, viewportStart + Math.min((term.rows || 0) + 96, 192));
                  var rows = [];
                  for (var row = start; row < limit && rows.length < 32; row++) {
                    var line = buffer.getLine(row);
                    if (!line || typeof line.translateToString !== 'function') continue;
                    var text = line.translateToString(true) || '';
                    var match = null;
                    var markerDefinitions = [
                      { text: 'PHASEB_INTERRUPT_TICK', identity: 'e04d332b01f42572' },
                      { text: 'COMPLETION_TEST_START', identity: 'completion-start-7b3e' },
                      { text: 'COMPLETION_TEST_END', identity: 'completion-end-4a91' }
                    ];
                    for (var definitionIndex = 0; definitionIndex < markerDefinitions.length; definitionIndex++) {
                      var definition = markerDefinitions[definitionIndex];
                      var definitionIndexInRow = text.indexOf(definition.text);
                      if (definitionIndexInRow >= 0) {
                        match = {
                          markerText: definition.text,
                          markerIdentity: definition.identity,
                          markerStartColumn: definitionIndexInRow,
                          numberedSequence: null
                        };
                        break;
                      }
                    }
                    if (!match) {
                      var numberedMatch = text.match(/COMPLETION_TEST\s+(\d{1,3})/);
                      if (numberedMatch) {
                        match = {
                          markerText: 'COMPLETION_TEST',
                          markerIdentity: 'completion-numbered-c2c',
                          markerStartColumn: numberedMatch.index,
                          numberedSequence: Number(numberedMatch[1])
                        };
                      }
                    }
                    if (!match) {
                      var legacyMarker = 'PHASEB_INTERRUPT_TICK';
                      for (var partialLength = Math.min(legacyMarker.length - 1, text.length); partialLength >= 4; partialLength--) {
                        if (text.endsWith(legacyMarker.substring(0, partialLength)) || text.startsWith(legacyMarker.substring(legacyMarker.length - partialLength))) {
                          match = {
                            markerText: legacyMarker.substring(0, partialLength),
                            markerIdentity: 'e04d332b01f42572',
                            markerStartColumn: -1,
                            numberedSequence: null,
                            markerMatchKind: 'partial'
                          };
                          break;
                        }
                      }
                    }
                    if (match) {
                      rows.push({
                        markerIdentity: match.markerIdentity,
                        markerMatchKind: match.markerMatchKind || 'exact',
                        markerPrefixLength: match.markerText.length,
                        markerStartColumn: match.markerStartColumn,
                        markerEndColumn: match.markerStartColumn + match.markerText.length,
                        numberedSequence: Number.isSafeInteger(match.numberedSequence) ? match.numberedSequence : null,
                        absoluteRow: row,
                        viewportRelativeRow: row - viewportStart,
                        isWrapped: !!line.isWrapped,
                        contentOmitted: true
                      });
                    }
                  }
                  return rows;
                };

                var postScreenStateSnapshot = function (reason, msg, promptBoundary, forensicFields) {
                  try {
                    var state = terminalState();
                    state.type = 'xterm_screen_state_snapshot';
                    state.reason = reason || 'unknown';
                    state.rendererGeneration = msg && Number.isSafeInteger(msg.rendererGeneration) ? msg.rendererGeneration : rendererInstanceGeneration;
                    state.terminalSessionGeneration = msg && Number.isSafeInteger(msg.generation) ? msg.generation : 0;
                    state.outputSequence = msg && Number.isSafeInteger(msg.sequence) ? msg.sequence : 0;
                    state.submissionId = msg && Number.isSafeInteger(msg.submissionId) ? msg.submissionId : 0;
                    state.promptBoundary = promptBoundary === true;
                    var isForensicSnapshot = forensicFields && forensicFields.forensic === true;
                    state.markerRows = isForensicSnapshot ? [] : scanMarkerRows();
                    state.visibleRows = isForensicSnapshot ? scanForensicVisibleRows(state) : scanVisibleRows();
                    // DeveloperDiagnostics flattens nested objects through ToString;
                    // retain a JSON form so marker identities and row coordinates
                    // survive the host boundary without retaining terminal text.
                    state.markerRowsJson = JSON.stringify(state.markerRows);
                    state.rendererIdentity = 'xterm-webview-active';
                    state.contentOmitted = true;
                    if (isForensicSnapshot) {
                      state.captureTimestampUtc = new Date().toISOString();
                      state.diagnosticSessionId = resizeForensicsSessionId;
                      for (var field in forensicFields) {
                        if (field !== 'forensic' && Object.prototype.hasOwnProperty.call(forensicFields, field)) {
                          state[field] = forensicFields[field];
                        }
                      }
                    }
                    post(state);
                  } catch (snapshotErr) {
                    post({ type: 'xterm_screen_state_snapshot_error', reason: reason || 'unknown', message: String(snapshotErr), contentOmitted: true });
                  }
                };

                var stableRowHash = function (text) {
                  var hash = 2166136261;
                  for (var i = 0; i < text.length; i++) {
                    hash ^= text.charCodeAt(i);
                    hash = Math.imul(hash, 16777619);
                  }
                  return ('00000000' + (hash >>> 0).toString(16)).slice(-8);
                };

                var captureLogicalScreenState = function () {
                  var state = terminalState();
                  var buffer = term.buffer && term.buffer.active ? term.buffer.active : null;
                  var visibleRows = [];
                  var nonBlankVisibleRowCount = 0;
                  if (buffer) {
                    var start = Math.max(0, Number.isFinite(buffer.viewportY) ? buffer.viewportY : 0);
                    var count = Math.min(term.rows, 128);
                    for (var index = 0; index < count; index++) {
                      var rowIndex = start + index;
                      var line = buffer.getLine(rowIndex);
                      if (!line) continue;
                      var text = line.translateToString(true);
                      var nonBlank = text.trim().length > 0;
                      if (nonBlank) nonBlankVisibleRowCount++;
                      visibleRows.push({
                        rowIndex: rowIndex,
                        isWrapped: !!line.isWrapped,
                        nonBlank: nonBlank,
                        textLength: text.length,
                        textHash: stableRowHash(text)
                      });
                    }
                  }
                  state.nonBlankVisibleRowCount = nonBlankVisibleRowCount;
                  state.visibleRows = visibleRows;
                  return state;
                };

                var encodeCaptureBytesBase64 = function (bytes) {
                  var binary = '';
                  for (var index = 0; index < bytes.length; index++) binary += String.fromCharCode(bytes[index]);
                  return btoa(binary);
                };

                var observeBug006CaptureArmMarker = function (data) {
                  if (!bug006VtCaptureEnabled || bug006VtCaptureFinished || bug006VtCaptureStopped) return;
                  var combined = bug006VtArmScanTail + data;
                  var clearMarkerSeenThisWrite = false;
                  if (!bug006VtCaptureArmed && combined.indexOf(bug006VtArmMarker) >= 0) {
                    bug006VtCaptureArmed = true;
                    bug006VtArmedAtUtc = new Date().toISOString();
                    clearSequenceScanner = {
                      generation: null,
                      csiTail: '',
                      homeSeen: false,
                      eraseLineCount: 0,
                      writeIds: [],
                      writesRemaining: 0
                    };
                  }
                  if (bug006VtCaptureArmed && !bug006VtClearAuthorized && combined.indexOf(bug006VtClearMarker) >= 0) {
                    bug006VtClearAuthorized = true;
                    clearMarkerSeenThisWrite = true;
                    clearSequenceScanner = {
                      generation: null,
                      csiTail: '',
                      homeSeen: false,
                      eraseLineCount: 0,
                      writeIds: [],
                      writesRemaining: 0
                    };
                  }
                  bug006VtArmScanTail = combined.slice(-Math.max(bug006VtArmMarker.length, bug006VtClearMarker.length));
                  return clearMarkerSeenThisWrite;
                };

                var stopBug006VtCapture = function (reason, msg) {
                  if (!bug006VtCaptureEnabled || bug006VtCaptureFinished || bug006VtCaptureStopped) return;
                  bug006VtCaptureStopped = true;
                  post({
                    type: 'bug006_vt_capture_status',
                    diagnosticSessionId: resizeForensicsSessionId,
                    rendererGeneration: rendererInstanceGeneration,
                    terminalSessionGeneration: bug006VtGeneration,
                    lastOutputSequence: msg && Number.isSafeInteger(msg.sequence) ? msg.sequence : 0,
                    state: 'stopped-without-payload',
                    reason: reason,
                    capturedWriteCount: bug006VtCaptureWrites.length,
                    capturedUtf8Bytes: bug006VtCaptureBytes,
                    contentOmitted: true
                  });
                  bug006VtCaptureWrites = [];
                  bug006VtCaptureBytes = 0;
                };

                var scanVisibleRows = function () {
                  var buffer = term.buffer && term.buffer.active ? term.buffer.active : null;
                  if (!buffer) return [];
                  var start = Math.max(0, Number.isFinite(buffer.viewportY) ? buffer.viewportY : 0);
                  var count = Math.min(term.rows + 2, 128);
                  var rows = [];
                  for (var i = 0; i < count; i++) {
                    var rowIndex = start + i;
                    var line = buffer.getLine(rowIndex);
                    if (!line) continue;
                    var text = line.translateToString(true);
                    rows.push({ rowIndex: rowIndex, isWrapped: !!line.isWrapped, textHash: stableRowHash(text), preview: text.slice(0, 200) });
                  }
                  return rows;
                };

                var scanForensicVisibleRows = function (state) {
                  var buffer = term.buffer && term.buffer.active ? term.buffer.active : null;
                  if (!buffer) {
                    state.visibleRowCount = 0;
                    state.nonBlankVisibleRowCount = 0;
                    state.visibleScreenBlank = true;
                    return [];
                  }

                  var start = Math.max(0, Number.isFinite(buffer.viewportY) ? buffer.viewportY : 0);
                  var count = Math.min(term.rows, 128);
                  var sampleIndexes = {};
                  for (var first = 0; first < Math.min(count, 4); first++) sampleIndexes[first] = true;
                  for (var last = Math.max(0, count - 4); last < count; last++) sampleIndexes[last] = true;

                  var rows = [];
                  var nonBlankRows = 0;
                  for (var row = 0; row < count; row++) {
                    var line = buffer.getLine(start + row);
                    if (!line) continue;
                    var text = line.translateToString(true);
                    var nonBlank = text.trim().length > 0;
                    if (nonBlank) nonBlankRows++;
                    if (sampleIndexes[row]) {
                      rows.push({
                        rowIndex: start + row,
                        isWrapped: !!line.isWrapped,
                        nonBlank: nonBlank,
                        textLength: text.length,
                        textHash: stableRowHash(text)
                      });
                    }
                  }

                  state.visibleRowCount = count;
                  state.nonBlankVisibleRowCount = nonBlankRows;
                  state.visibleScreenBlank = nonBlankRows === 0;
                  state.visibleRowsSampled = rows.length;
                  return rows;
                };

                var removeClearWriteRecord = function (record) {
                  var index = pendingClearWrites.indexOf(record);
                  if (index >= 0) pendingClearWrites.splice(index, 1);
                };

                var flushPromptBoundaryStates = function () {
                  if (!resizeForensicsEnabled || pendingXtermWriteCount > 0) return;
                  while (pendingPromptBoundaryStates.length > 0) {
                    var pending = pendingPromptBoundaryStates.shift();
                    postScreenStateSnapshot('XTERM_PROMPT_BOUNDARY_STATE', pending.message, true, {
                      forensic: true,
                      diagnosticSessionId: resizeForensicsSessionId,
                      rendererGeneration: rendererInstanceGeneration,
                      terminalSessionGeneration: pending.generation,
                      promptObservationId: pending.promptObservationId,
                      promptObservationSource: 'existing-prompt-boundary-bridge-local-renderer-counter',
                      correlationStatus: 'not-correlated-no-output-sequence-watermark'
                    });
                  }
                };

                var classifyClearRelatedWrite = function (data, msg) {
                  if (!resizeForensicsEnabled) return null;
                  var generation = Number.isSafeInteger(msg.generation) ? msg.generation : 0;
                  if (clearSequenceScanner.generation !== generation) {
                    clearSequenceScanner = {
                      generation: generation,
                      csiTail: '',
                      homeSeen: false,
                      eraseLineCount: 0,
                      writeIds: [],
                      writesRemaining: 0
                    };
                  }

                  var writeId = [generation, msg.sequence || 0, msg.submissionId || 0].join(':');
                  if (clearSequenceScanner.homeSeen && clearSequenceScanner.writeIds.indexOf(writeId) < 0) {
                    clearSequenceScanner.writeIds.push(writeId);
                    if (clearSequenceScanner.writeIds.length > 8) clearSequenceScanner.writeIds.shift();
                  }
                  var combined = clearSequenceScanner.csiTail + data;
                  var previousLength = clearSequenceScanner.csiTail.length;
                  var csi = /\x1b\[([0-?]*)([ -/]*)([@-~])/g;
                  var match;
                  var classification = null;
                  var eraseDisplayCount = 0;
                  while ((match = csi.exec(combined)) !== null) {
                    if (match.index + match[0].length <= previousLength) continue;
                    var parameters = match[1];
                    var finalByte = match[3];
                    if (finalByte === 'J' && (parameters === '' || parameters === '0' || parameters === '2' || parameters === '3')) {
                      eraseDisplayCount++;
                      classification = parameters === '3' ? 'erase-display-and-scrollback' : 'erase-display';
                    } else if ((finalByte === 'H' || finalByte === 'f') && (parameters === '' || parameters === '1' || parameters === '1;1')) {
                      clearSequenceScanner.homeSeen = true;
                      clearSequenceScanner.eraseLineCount = 0;
                      clearSequenceScanner.writeIds = [writeId];
                      clearSequenceScanner.writesRemaining = 8;
                    } else if (clearSequenceScanner.homeSeen && finalByte === 'K') {
                      clearSequenceScanner.eraseLineCount++;
                      if (clearSequenceScanner.writeIds.indexOf(writeId) < 0) clearSequenceScanner.writeIds.push(writeId);
                      if (clearSequenceScanner.writeIds.length > 8) clearSequenceScanner.writeIds.shift();
                      if (clearSequenceScanner.eraseLineCount >= 4) classification = 'cursor-home-plus-multiple-line-erase';
                    }
                    if (classification) break;
                  }

                  clearSequenceScanner.csiTail = combined.slice(-32);
                  if (!classification && clearSequenceScanner.homeSeen) {
                    clearSequenceScanner.writesRemaining--;
                    if (clearSequenceScanner.writesRemaining <= 0) {
                      clearSequenceScanner.homeSeen = false;
                      clearSequenceScanner.eraseLineCount = 0;
                      clearSequenceScanner.writeIds = [];
                    }
                  }
                  if (!classification) return null;

                  var classifiedEraseLineCount = clearSequenceScanner.eraseLineCount;
                  var sourceWriteIds = clearSequenceScanner.writeIds.slice(0, 8);
                  if (sourceWriteIds.length === 0) sourceWriteIds.push(writeId);
                  clearSequenceScanner.homeSeen = false;
                  clearSequenceScanner.eraseLineCount = 0;
                  clearSequenceScanner.writeIds = [];
                  clearSequenceScanner.writesRemaining = 0;
                  return {
                    writeId: writeId,
                    generation: generation,
                    classification: classification,
                    eraseDisplayCount: eraseDisplayCount,
                    eraseLineCount: classifiedEraseLineCount,
                    sourceWriteIds: sourceWriteIds
                  };
                };

                var captureViewportAnchor = function () {
                  var buffer = term.buffer && term.buffer.active ? term.buffer.active : null;
                  if (!buffer) return null;
                  var baseY = Number.isFinite(buffer.baseY) ? buffer.baseY : 0;
                  var viewportY = Number.isFinite(buffer.viewportY) ? buffer.viewportY : baseY;
                  return {
                    atBottom: viewportY >= baseY,
                    distanceFromBottom: Math.max(0, baseY - viewportY),
                    viewportY: viewportY,
                    baseY: baseY
                  };
                };

                var restoreViewportAnchor = function (anchor, source) {
                  if (!anchor || !term.buffer || !term.buffer.active) return;
                  var buffer = term.buffer.active;
                  var targetViewportY = anchor.atBottom
                    ? buffer.baseY
                    : Math.max(0, buffer.baseY - anchor.distanceFromBottom);
                  if (typeof term.scrollToLine === 'function') {
                    term.scrollToLine(targetViewportY);
                  } else if (typeof term.scrollLines === 'function') {
                    term.scrollLines(targetViewportY - buffer.viewportY);
                  }
                  postTerminalState('Xterm.ViewportRestored', source, {
                    viewportAnchorAtBottom: anchor.atBottom,
                    viewportAnchorDistanceFromBottom: anchor.distanceFromBottom,
                    viewportRestoreTarget: targetViewportY
                  });
                };

                var postTerminalState = function (stage, source, extra) {
                  var state = terminalState();
                  state.type = 'xterm_resize_trace';
                  state.stage = stage;
                  state.source = source || 'unknown';
                  if (extra) {
                    Object.keys(extra).forEach(function (key) { state[key] = extra[key]; });
                  }
                  post(state);
                };

                var tryPostTerminalState = function (stage, source, extra) {
                  try {
                    if (typeof postTerminalState === 'function') {
                      postTerminalState(stage, source, extra);
                    } else {
                      post({ type: 'xterm_resize_trace_error', source: source || 'unknown', stage: stage, message: 'postTerminalState unavailable' });
                    }
                  } catch (traceErr) {
                    post({ type: 'xterm_resize_trace_error', source: source || 'unknown', stage: stage, message: String(traceErr) });
                  }
                };

                var createControlSummary = function () {
                  return {
                    carriageReturnCount: 0,
                    lineFeedCount: 0,
                    carriageReturnLineFeedPairCount: 0,
                    escapeCount: 0,
                    csiCount: 0,
                    csiCursorUpCount: 0,
                    csiCursorDownCount: 0,
                    csiCursorForwardCount: 0,
                    csiCursorBackwardCount: 0,
                    csiCursorPositionCount: 0,
                    csiEraseLineCount: 0,
                    csiEraseDisplayCount: 0,
                    csiSaveCursorCount: 0,
                    csiRestoreCursorCount: 0,
                    csiInsertLineCount: 0,
                    csiDeleteLineCount: 0,
                    csiScrollUpCount: 0,
                    csiScrollDownCount: 0,
                    csiSgrCount: 0,
                    csiOtherCount: 0,
                    oscCount: 0,
                    otherEscapeCount: 0,
                    otherControlCount: 0,
                    printableCharacterCount: 0,
                    csiCommands: [],
                    cursorDestinations: []
                  };
                };

                var appendControlSummaryPart = function (parts, name, value) {
                  if (value > 0) parts.push(name + '=' + value);
                };

                var formatControlSummary = function (summary) {
                  var parts = [];
                  appendControlSummaryPart(parts, 'CR', summary.carriageReturnCount);
                  appendControlSummaryPart(parts, 'LF', summary.lineFeedCount);
                  appendControlSummaryPart(parts, 'CRLF', summary.carriageReturnLineFeedPairCount);
                  appendControlSummaryPart(parts, 'ESC', summary.escapeCount);
                  appendControlSummaryPart(parts, 'CSI', summary.csiCount);
                  appendControlSummaryPart(parts, 'CSI_CursorUp', summary.csiCursorUpCount);
                  appendControlSummaryPart(parts, 'CSI_CursorDown', summary.csiCursorDownCount);
                  appendControlSummaryPart(parts, 'CSI_CursorForward', summary.csiCursorForwardCount);
                  appendControlSummaryPart(parts, 'CSI_CursorBackward', summary.csiCursorBackwardCount);
                  appendControlSummaryPart(parts, 'CSI_CursorPosition', summary.csiCursorPositionCount);
                  appendControlSummaryPart(parts, 'CSI_EraseLine', summary.csiEraseLineCount);
                  appendControlSummaryPart(parts, 'CSI_EraseDisplay', summary.csiEraseDisplayCount);
                  appendControlSummaryPart(parts, 'CSI_SaveCursor', summary.csiSaveCursorCount);
                  appendControlSummaryPart(parts, 'CSI_RestoreCursor', summary.csiRestoreCursorCount);
                  appendControlSummaryPart(parts, 'CSI_InsertLine', summary.csiInsertLineCount);
                  appendControlSummaryPart(parts, 'CSI_DeleteLine', summary.csiDeleteLineCount);
                  appendControlSummaryPart(parts, 'CSI_ScrollUp', summary.csiScrollUpCount);
                  appendControlSummaryPart(parts, 'CSI_ScrollDown', summary.csiScrollDownCount);
                  appendControlSummaryPart(parts, 'SGR', summary.csiSgrCount);
                  appendControlSummaryPart(parts, 'CSI_Other', summary.csiOtherCount);
                  appendControlSummaryPart(parts, 'OSC', summary.oscCount);
                  appendControlSummaryPart(parts, 'ESC_Other', summary.otherEscapeCount);
                  appendControlSummaryPart(parts, 'OtherControl', summary.otherControlCount);
                  appendControlSummaryPart(parts, 'Printable', summary.printableCharacterCount);
                  return parts.length === 0 ? '(none)' : parts.join(' ');
                };

                var findCsiEnd = function (data, start) {
                  for (var index = start; index < data.length; index++) {
                    var code = data.charCodeAt(index);
                    if (code >= 0x40 && code <= 0x7e) return index;
                  }

                  return -1;
                };

                var findOscEnd = function (data, start) {
                  for (var index = start; index < data.length; index++) {
                    if (data.charAt(index) === '\x07') return index;
                    if (data.charAt(index) === '\x1b' && index + 1 < data.length && data.charAt(index + 1) === '\\') return index + 1;
                  }

                  return data.length - 1;
                };

                var parseCsiParameters = function (data, start, end) {
                  var raw = data.substring(start + 2, end);
                  var sanitized = raw.replace(/[? >!]/g, '');
                  var numericParameters = sanitized.length === 0
                    ? []
                    : sanitized.split(';').map(function (value) {
                        var parsed = Number(value);
                        return Number.isFinite(parsed) ? parsed : null;
                      });
                  return { raw: raw.substring(0, 64), numericParameters: numericParameters.slice(0, 8) };
                };

                var classifyTerminalControls = function (data) {
                  var summary = createControlSummary();
                  if (!data) {
                    summary.summaryText = formatControlSummary(summary);
                    return summary;
                  }

                  for (var index = 0; index < data.length; index++) {
                    var character = data.charAt(index);
                    if (character === '\r') {
                      summary.carriageReturnCount++;
                      if (index + 1 < data.length && data.charAt(index + 1) === '\n') summary.carriageReturnLineFeedPairCount++;
                      continue;
                    }

                    if (character === '\n') {
                      summary.lineFeedCount++;
                      continue;
                    }

                    if (character !== '\x1b') {
                      var code = data.charCodeAt(index);
                      if ((code >= 0 && code < 32) || code === 127) {
                        summary.otherControlCount++;
                      } else {
                        summary.printableCharacterCount++;
                      }
                      continue;
                    }

                    summary.escapeCount++;
                    if (index + 1 >= data.length) {
                      summary.otherEscapeCount++;
                      continue;
                    }

                    var next = data.charAt(index + 1);
                    if (next === '[') {
                      var csiEnd = findCsiEnd(data, index + 2);
                      if (csiEnd < 0) {
                        summary.otherEscapeCount++;
                        continue;
                      }

                      summary.csiCount++;
                      var csiParameters = parseCsiParameters(data, index, csiEnd);
                      if (summary.csiCommands.length < 32) {
                        summary.csiCommands.push({
                          command: data.charAt(csiEnd),
                          parameters: csiParameters.raw,
                          numericParameters: csiParameters.numericParameters
                        });
                      }
                      switch (data.charAt(csiEnd)) {
                        case 'A': summary.csiCursorUpCount++; break;
                        case 'B': summary.csiCursorDownCount++; break;
                        case 'C': summary.csiCursorForwardCount++; break;
                        case 'D': summary.csiCursorBackwardCount++; break;
                        case 'H':
                        case 'f':
                        case 'G':
                        case 'd':
                          summary.csiCursorPositionCount++;
                          break;
                        case 'J': summary.csiEraseDisplayCount++; break;
                        case 'K': summary.csiEraseLineCount++; break;
                        case 's': summary.csiSaveCursorCount++; break;
                        case 'u': summary.csiRestoreCursorCount++; break;
                        case 'L': summary.csiInsertLineCount++; break;
                        case 'M': summary.csiDeleteLineCount++; break;
                        case 'S': summary.csiScrollUpCount++; break;
                        case 'T': summary.csiScrollDownCount++; break;
                        case 'm': summary.csiSgrCount++; break;
                        default: summary.csiOtherCount++; break;
                      }

                      index = csiEnd;
                      continue;
                    }

                    if (next === ']') {
                      summary.oscCount++;
                      index = findOscEnd(data, index + 2);
                      continue;
                    }

                    switch (next) {
                      case '7':
                        summary.csiSaveCursorCount++;
                        break;
                      case '8':
                        summary.csiRestoreCursorCount++;
                        break;
                      default:
                        summary.otherEscapeCount++;
                        break;
                    }

                    index++;
                  }

                  summary.cursorDestinations = summary.csiCommands.map(function (command) {
                    var parameters = command.numericParameters || [];
                    var first = parameters.length > 0 && parameters[0] !== null && parameters[0] > 0 ? parameters[0] : 1;
                    var second = parameters.length > 1 && parameters[1] !== null && parameters[1] > 0 ? parameters[1] : 1;
                    if (command.command === 'H' || command.command === 'f') {
                      return { command: command.command, row: first, column: second };
                    }
                    if (command.command === 'G') {
                      return { command: command.command, row: null, column: first };
                    }
                    if (command.command === 'd') {
                      return { command: command.command, row: first, column: null };
                    }
                    return { command: command.command, row: null, column: null };
                  });
                  summary.summaryText = formatControlSummary(summary);
                  return summary;
                };

                var postOutputCursorTraceError = function (stage, message) {
                  post({
                    type: 'xterm_output_cursor_trace_error',
                    source: 'renderer.outputWrite',
                    stage: stage,
                    message: String(message),
                    contentOmitted: true
                  });
                };

                var tryPostOutputCursorTraceError = function (stage, message) {
                  try {
                    if (typeof postOutputCursorTraceError === 'function') {
                      postOutputCursorTraceError(stage, message);
                    } else {
                      post({
                        type: 'xterm_output_cursor_trace_error',
                        source: 'renderer.outputWrite',
                        stage: stage,
                        message: String(message),
                        contentOmitted: true
                      });
                    }
                  } catch (traceErrorReportErr) {
                  }
                };

                var postOutputCursorTrace = function (stage, msg, beforeState, classification) {
                  var state = terminalState();
                  var summary = classification || createControlSummary();
                  post({
                    type: 'xterm_output_cursor_trace',
                    stage: stage,
                    source: 'renderer.outputWrite',
                    rendererGeneration: Number.isSafeInteger(msg.rendererGeneration) ? msg.rendererGeneration : 0,
                    terminalSessionGeneration: Number.isSafeInteger(msg.generation) ? msg.generation : 0,
                    outputSequence: Number.isSafeInteger(msg.sequence) ? msg.sequence : 0,
                    submissionId: Number.isSafeInteger(msg.submissionId) ? msg.submissionId : 0,
                    resizeAdjacent: msg.resizeAdjacent === true,
                    resizeGeneration: Number.isSafeInteger(msg.resizeGeneration) ? msg.resizeGeneration : 0,
                    resizeElapsedMilliseconds: typeof msg.resizeElapsedMilliseconds === 'number' ? msg.resizeElapsedMilliseconds : -1,
                    outputCharacterLength: Number.isSafeInteger(msg.outputCharacterLength) ? msg.outputCharacterLength : 0,
                    hostControlSummary: typeof msg.hostControlSummary === 'string' ? msg.hostControlSummary : '',
                    classificationSummary: summary.summaryText || formatControlSummary(summary),
                    carriageReturnCount: summary.carriageReturnCount,
                    lineFeedCount: summary.lineFeedCount,
                    carriageReturnLineFeedPairCount: summary.carriageReturnLineFeedPairCount,
                    escapeCount: summary.escapeCount,
                    csiCount: summary.csiCount,
                    csiCursorUpCount: summary.csiCursorUpCount,
                    csiCursorDownCount: summary.csiCursorDownCount,
                    csiCursorForwardCount: summary.csiCursorForwardCount,
                    csiCursorBackwardCount: summary.csiCursorBackwardCount,
                    csiCursorPositionCount: summary.csiCursorPositionCount,
                    csiEraseLineCount: summary.csiEraseLineCount,
                    csiEraseDisplayCount: summary.csiEraseDisplayCount,
                    csiSaveCursorCount: summary.csiSaveCursorCount,
                    csiRestoreCursorCount: summary.csiRestoreCursorCount,
                    csiInsertLineCount: summary.csiInsertLineCount,
                    csiDeleteLineCount: summary.csiDeleteLineCount,
                    csiScrollUpCount: summary.csiScrollUpCount,
                    csiScrollDownCount: summary.csiScrollDownCount,
                    csiSgrCount: summary.csiSgrCount,
                    csiOtherCount: summary.csiOtherCount,
                    oscCount: summary.oscCount,
                    otherEscapeCount: summary.otherEscapeCount,
                    otherControlCount: summary.otherControlCount,
                    printableCharacterCount: summary.printableCharacterCount,
                    csiCommands: summary.csiCommands,
                    cursorDestinations: summary.cursorDestinations,
                    cols: state.cols,
                    rows: state.rows,
                    cursorX: state.cursorX,
                    cursorY: state.cursorY,
                    baseY: state.baseY,
                    viewportY: state.viewportY,
                    absoluteCursorY: state.absoluteCursorY,
                    scrollbackLength: state.scrollbackLength,
                    beforeCursorX: beforeState ? beforeState.cursorX : null,
                    beforeCursorY: beforeState ? beforeState.cursorY : null,
                    beforeBaseY: beforeState ? beforeState.baseY : null,
                    beforeViewportY: beforeState ? beforeState.viewportY : null,
                    beforeAbsoluteCursorY: beforeState ? beforeState.absoluteCursorY : null,
                    deltaCursorX: beforeState ? state.cursorX - beforeState.cursorX : null,
                    deltaCursorY: beforeState ? state.cursorY - beforeState.cursorY : null,
                    deltaBaseY: beforeState ? state.baseY - beforeState.baseY : null,
                    deltaViewportY: beforeState ? state.viewportY - beforeState.viewportY : null,
                    deltaAbsoluteCursorY: beforeState ? state.absoluteCursorY - beforeState.absoluteCursorY : null,
                    contentOmitted: true
                  });
                  return state;
                };

                function reportLayout(source) {
                  var state = terminalState();
                  state.type = 'layout';
                  state.source = source;
                  post(state);
                }

                function fitTerminal(source) {
                  try {
                    postTerminalState('Xterm.BeforeFit', source, { fitCommitted: true });
                    fitAddon.fit();
                    postTerminalState('Xterm.AfterFit', source, { fitCommitted: true });
                  } catch (fitErr) {
                    post({ type: 'xterm_fit_error', source: source, message: String(fitErr) });
                  }

                  reportLayout(source);
                  if (resizeForensicsEnabled && source === 'startup.raf2') {
                    postScreenStateSnapshot('XTERM_INITIAL_FIT', {}, false, {
                      forensic: true,
                      diagnosticSessionId: resizeForensicsSessionId,
                      fitSource: source,
                      clientWidth: terminalElement.clientWidth,
                      clientHeight: terminalElement.clientHeight
                    });
                  }
                }

                function focusTerminal(source) {
                  try { window.focus(); } catch (ignore) { }
                  try { document.body.focus(); } catch (ignore) { }
                  try { terminalElement.focus(); } catch (ignore) { }
                  term.focus();
                  reportFocus('focus', source);
                }

                function signalReady(source) {
                  if (readyPosted) {
                    return;
                  }

                  readyPosted = true;
                  post({
                    type: 'ready',
                    source: source,
                    cols: term.cols,
                    rows: term.rows,
                    clientWidth: terminalElement.clientWidth,
                    clientHeight: terminalElement.clientHeight
                  });
                  post({
                    type: 'terminal_compatibility',
                    screenReaderMode: true,
                    unicodeWidthProvider: 'built-in-v6',
                    binaryInputBridge: false,
                    mousePasteGesture: 'shift-right-click',
                    leaveTerminalShortcut: 'ctrl-shift-f6',
                    xtermVersion: '__PS7_XTERM_VERSION__',
                    windowsPtyBackend: '__PS7_WINDOWS_PTY_BACKEND__',
                    windowsPtyBuildNumber: __PS7_WINDOWS_PTY_BUILD_NUMBER__
                  });
                }

                function initializeTerminalHost() {
                  if (resizeForensicsEnabled) {
                    postScreenStateSnapshot('XTERM_STARTUP_STATE', {}, false, {
                      forensic: true,
                      diagnosticSessionId: resizeForensicsSessionId,
                      initializationStage: 'terminal-opened-before-startup-fit',
                      clientWidth: terminalElement.clientWidth,
                      clientHeight: terminalElement.clientHeight
                    });
                  }
                  window.requestAnimationFrame(function() {
                    fitTerminal('startup.raf1');
                    window.requestAnimationFrame(function() {
                      fitTerminal('startup.raf2');
                      focusTerminal('startup.raf2');
                      signalReady('startup.raf2');
                    });
                  });

                }

                // Re-focus on mouse activation so the helper textarea becomes the
                // active input element after clicking away to the editor.
                terminalElement.addEventListener('mousedown', function() {
                  post({ type: 'activated', source: 'terminal.mousedown' });
                  window.setTimeout(function() {
                    focusTerminal('terminal.mousedown');
                  }, 0);
                });

                terminalElement.addEventListener('click', function() {
                  window.setTimeout(function() {
                    focusTerminal('terminal.click');
                  }, 0);
                });

                // Re-focus when the WebView2 host window gains focus (e.g. Alt+Tab back).
                window.addEventListener('focus', function() {
                  focusTerminal('window.focus');
                });

                terminalElement.addEventListener('focusin', function() {
                  reportFocus('focus', 'terminal.focusin');
                });

                terminalElement.addEventListener('focusout', function() {
                  reportFocus('blur', 'terminal.focusout');
                });

                term.onData(function (data) { post({ type: 'input', data: data }); });
                // The host writes this marker after PSReadLine's native redraw.
                // xterm parses it in the same ordered stream as the redraw.
                var pendingNativeClearId = null;
                window.__ps7ScriptDeskArmNativeClear = function (id) {
                  if (id === null) { pendingNativeClearId = null; return true; }
                  if (!/^[0-9a-f]{32}$/.test(id) || pendingNativeClearId !== null) return false;
                  pendingNativeClearId = id;
                  return true;
                };
                term.parser.registerOscHandler(633, function (data) {
                  var match = /^ScriptDeskClear;([0-9a-f]{32})$/.exec(data);
                  if (!match || match[1] !== pendingNativeClearId) return false;
                  var requestId = match[1];
                  pendingNativeClearId = null;
                  if (term.buffer.active.type !== 'normal') {
                    post({ type: 'native_clear_rendered', requestId: requestId, success: false });
                    return true;
                  }
                  term.write('\x1b[3J', function () {
                    try {
                      term.scrollToBottom();
                      term.refresh(0, Math.max(0, term.rows - 1));
                      post({ type: 'native_clear_rendered', requestId: requestId, success: true });
                    } catch (error) {
                      post({ type: 'native_clear_rendered', requestId: requestId, success: false });
                    }
                  });
                  return true;
                });
                window.ps7InteractionContext = { version: 0, debuggerState: 'Inactive', nativeInputOwned: false, token: '' };
                window.ps7SetInteractionContext = function(version, debuggerState, nativeInputOwned, token) {
                  if (!Number.isSafeInteger(version) || version <= window.ps7InteractionContext.version) return false;
                  window.ps7InteractionContext = { version: version, debuggerState: debuggerState, nativeInputOwned: nativeInputOwned === true, token: token };
                  return true;
                };
                var lastRequestedCols = 0;
                var lastRequestedRows = 0;
                var pendingResizeCommit = null;
                var pendingResizeObserverAnchor = null;
                var requestedResizeAnchor = null;
                term.onResize(function (e) {
                  if (!e || e.cols <= 0 || e.rows <= 0) return;
                  var commit = pendingResizeCommit;
                  postTerminalState('Xterm.OnResize', commit ? 'host.resizeCommit' : 'xterm.internal', {
                    reportedCols: e.cols,
                    reportedRows: e.rows,
                    rendererGeneration: commit ? commit.rendererGeneration : null,
                    resizeGeneration: commit ? commit.resizeGeneration : null,
                    hostResizeCommit: !!commit
                  });
                });

                // ── Contextual terminal key handling ─────────────────────────────
                // Preserve PSReadLine's Ctrl+A, Ctrl+F, and Ctrl+H bindings. Copy uses
                // Ctrl+C only with a selection; Ctrl+Shift+A is terminal select-all.
                // Ctrl+Shift+F6 is the documented accessibility override to leave xterm.
                term.attachCustomKeyEventHandler(function(e) {
                  if (e.type !== 'keydown') return true;

                  const route = window.ps7InteractionContext;
                  const modifiersExact = !e.altKey && !e.metaKey;
                  const activeDebugger = route.debuggerState !== 'Inactive';
                  const pausedDebugger = route.debuggerState === 'Paused';
                  if (modifiersExact && activeDebugger && !route.nativeInputOwned) {
                    let command = null;
                    if (!e.ctrlKey && !e.shiftKey && e.key === 'F5') command = 'debug_continue';
                    else if (!e.ctrlKey && !e.shiftKey && e.key === 'F10') command = 'debug_step_over';
                    else if (!e.ctrlKey && !e.shiftKey && e.key === 'F11') command = 'debug_step_into';
                    else if (!e.ctrlKey && e.shiftKey && e.key === 'F11') command = 'debug_step_out';
                    else if (e.ctrlKey && !e.shiftKey && e.key === 'F5') command = 'reserved_run_file';
                    else if (!e.ctrlKey && e.shiftKey && e.key === 'F5') command = 'debug_stop';
                    else if (!e.ctrlKey && !e.shiftKey && e.key === 'F8') command = 'reserved_run_selection';
                    else if (pausedDebugger && !route.nativeInputOwned && !e.ctrlKey && !e.shiftKey && /^F(?:[1-9]|1[0-2])$/.test(e.key)) command = 'reserved_debugger_function_key';
                    if (command !== null) {
                      post({ type: 'app_shortcut', command: command + ':' + route.version, contextToken: route.token });
                      return false;
                    }
                  }

                  if (e.ctrlKey && e.shiftKey && !e.altKey && !e.metaKey && e.key === 'F6') {
                    post({ type: 'app_shortcut', command: 'leave_terminal' });
                    return false;
                  }

                  if (e.ctrlKey && !e.altKey && !e.metaKey && e.key && e.key.toLowerCase() === 'c') {
                    if (term.hasSelection()) {
                      post({ type: 'copy', text: term.getSelection() });
                      term.clearSelection();
                      return false;
                    }
                    return true; // no selection → pass through as \x03 (SIGINT)
                  }
                  if (e.ctrlKey && !e.altKey && !e.metaKey && e.key === 'Insert' && term.hasSelection()) {
                    post({ type: 'copy', text: term.getSelection() });
                    term.clearSelection();
                    return false;
                  }
                  if (e.ctrlKey && e.shiftKey && !e.altKey && !e.metaKey && e.key && e.key.toLowerCase() === 'a') {
                    term.selectAll();
                    return false;
                  }
                  return true;
                });

                var rightClickCopyRequestId = 0;
                var pendingRightClickCopyRequestId = 0;
                terminalElement.addEventListener('contextmenu', function(e) {
                  // Preserve the existing Shift+right-click paste gesture. Native
                  // terminal mouse reporting keeps unmodified right-click events.
                  if (e.shiftKey) {
                    e.preventDefault();
                    focusTerminal('terminal.contextmenu.paste');
                    post({ type: 'paste_request' });
                    return;
                  }
                  if (term.modes && term.modes.mouseTrackingMode !== 'none') return;

                  e.preventDefault();
                  focusTerminal('terminal.contextmenu');
                  if (term.hasSelection()) {
                    var selectionText = term.getSelection();
                    if (!selectionText) return;
                    var requestId = ++rightClickCopyRequestId;
                    pendingRightClickCopyRequestId = requestId;
                    post({ type: 'copy', requestId: requestId, text: selectionText });
                    return;
                  }

                  post({ type: 'paste_request' });
                });

                var resizeFramePending = false;
                var resizeRequested = false;
                var scheduleResizeFit = function () {
                  // Capture the user's logical viewport position at the resize
                  // notification boundary. Browser/xterm layout can transiently
                  // reflow the active buffer before the host resize commit arrives;
                  // capturing at commit time can then mistake that transient state
                  // for an intentional scroll position.
                  pendingResizeObserverAnchor = captureViewportAnchor();
                  resizeRequested = true;
                  if (resizeFramePending) return;
                  resizeFramePending = true;
                  window.requestAnimationFrame(function() {
                    resizeFramePending = false;
                    if (!resizeRequested) return;
                    resizeRequested = false;
                    if (terminalElement.clientWidth <= 0 || terminalElement.clientHeight <= 0) return;
                    postTerminalState('ResizeObserver.Observed', 'resizeObserver');
                    postScreenStateSnapshot('before-fit', null, false);
                    postTerminalState('Xterm.BeforeFit', 'resizeObserver', { fitCommitted: false });
                    var proposed = fitAddon.proposeDimensions ? fitAddon.proposeDimensions() : null;
                    if (!proposed || proposed.cols <= 0 || proposed.rows <= 0) {
                      post({ type: 'xterm_fit_error', source: 'resizeObserver.proposeDimensions', message: 'fit-addon did not return usable dimensions' });
                      return;
                    }
                    postTerminalState('Xterm.AfterFit', 'resizeObserver', {
                      fitCommitted: false,
                      proposedCols: proposed.cols,
                      proposedRows: proposed.rows
                    });
                    postScreenStateSnapshot('after-fit-proposal', null, false);
                    if (proposed.cols === lastRequestedCols && proposed.rows === lastRequestedRows) return;
                    requestedResizeAnchor = {
                      cols: proposed.cols,
                      rows: proposed.rows,
                      anchor: pendingResizeObserverAnchor
                    };
                    pendingResizeObserverAnchor = null;
                    lastRequestedCols = proposed.cols;
                    lastRequestedRows = proposed.rows;
                    var state = terminalState();
                    state.type = 'resize_request';
                    state.source = 'resizeObserver';
                    state.proposedCols = proposed.cols;
                    state.proposedRows = proposed.rows;
                    post(state);
                  });
                };
                var ro = new ResizeObserver(function () {
                  scheduleResizeFit();
                });
                ro.observe(terminalElement);

                termApi = {
                  write: function (d, callback) {
                    try {
                      term.write(d, callback);
                      return true;
                    } catch (writeErr) {
                      post({ type: 'xterm_write_error', message: String(writeErr) });
                      return false;
                    }
                  },
                  paste: function (d) {
                    try {
                      term.paste(d);
                    } catch (pasteErr) {
                      post({ type: 'xterm_write_error', message: String(pasteErr) });
                    }
                  },
                  clear: function ()  {
                    // Renderer-only clear is used only when no authoritative
                    // ConPTY input path is available. Reset the xterm buffer as
                    // one operation so screen, scrollback, viewport, and cursor
                    // state cannot be left in different coordinate systems.
                    try { term.reset(); } catch (ignoreReset) {
                      try { term.clear(); } catch (ignoreClear) { }
                    }
                    focusTerminal('termApi.clear');
                  },
                  focus: function ()  { focusTerminal('termApi.focus'); },
                  normalizeInteractiveState: function () {
                    try {
                      // A completed or interrupted native/GUI command can leave xterm's
                      // cursor layer stale until the next input repaint. Restore the
                      // normal visible cursor and repaint without moving keyboard focus
                      // away from the editor.
                      term.write('\x1b[0m\x1b[?25h', function () {
                        try { term.refresh(0, Math.max(0, term.rows - 1)); } catch (ignoreRefresh) { }
                        post({ type: 'interactive_state_normalized' });
                      });
                    } catch (normalizeErr) {
                      post({ type: 'xterm_normalize_error', message: String(normalizeErr) });
                    }
                  },
                  observePromptBoundary: function (msg) {
                    postScreenStateSnapshot('prompt-boundary', msg || {}, true);
                  },
                  reconcileAuthoritativeClear: function () {
                    try {
                      // PowerShell's cls clears/redraws the active screen through
                      // ConPTY, but it does not own xterm.js's scroll position.
                      // Bring the renderer back to the current screen without
                      // resetting the session or discarding its scrollback.
                      if (typeof term.scrollToBottom === 'function') term.scrollToBottom();
                      try { term.refresh(0, Math.max(0, term.rows - 1)); } catch (ignoreRefresh) { }
                      postScreenStateSnapshot('authoritative-clear-reconciled', {}, false);
                    } catch (reconcileErr) {
                      post({ type: 'xterm_authoritative_clear_reconcile_error', message: String(reconcileErr), contentOmitted: true });
                    }
                  }
                };
                window.__ps7ScriptDeskFocusTerminal = function () {
                  var helperTextarea = terminalElement.querySelector('textarea.xterm-helper-textarea');
                  if (!termApi || !helperTextarea) {
                    return {
                      terminalAvailable: !!termApi,
                      inputActive: false,
                      activeElement: document.activeElement ? document.activeElement.tagName : '',
                      failureReason: 'xterm-input-unavailable'
                    };
                  }

                  focusTerminal('host.executeScript.focus');
                  var activeElement = document.activeElement;
                  var activeElementClass = activeElement && activeElement.className ? String(activeElement.className) : '';
                  return {
                    terminalAvailable: true,
                    inputActive: activeElement === helperTextarea,
                    activeElement: activeElementClass ? activeElement.tagName + '.' + activeElementClass : activeElement.tagName,
                    failureReason: activeElement === helperTextarea ? '' : 'xterm-input-not-active'
                  };
                };
                applyTerminalTheme('Dark');
                initializeTerminalHost();
              } catch (initErr) {
                post({ type: 'xterm_init_error', message: String(initErr) });
              }

              // ── Receive messages from C# ─────────────────────────────────────────
              window.chrome.webview.addEventListener('message', function (e) {
                try {
                  var msg = (typeof e.data === 'string') ? JSON.parse(e.data) : e.data;
                  if (!termApi || !msg || !msg.type) return;
                  if (msg.type === 'copy_result' && typeof msg.data === 'string') {
                    var resultParts = msg.data.split(':');
                    var completedRequestId = Number(resultParts[0]);
                    if (completedRequestId === pendingRightClickCopyRequestId) {
                      if (resultParts[1] === '1' && term.hasSelection()) term.clearSelection();
                      pendingRightClickCopyRequestId = 0;
                    }
                    return;
                  }
                  if      (msg.type === 'output_b64' && typeof msg.data === 'string') {
                    const generation = Number.isSafeInteger(msg.generation) ? msg.generation : null;
                    if (generation !== null && generation > promptSessionGeneration) {
                      promptSessionGeneration = generation;
                    }
                    const sequence = Number.isSafeInteger(msg.sequence) ? msg.sequence : null;
                    const decodedOutput = decodeBase64Utf8(msg.data);
                    var clearMarkerSeenThisWrite = observeBug006CaptureArmMarker(decodedOutput) === true;
                    if (msg.resizeForensicsEnabled === true) {
                      post({
                        type: 'resize_forensics_xterm_write',
                        generation: generation,
                        sequence: sequence,
                        submissionId: Number.isSafeInteger(msg.submissionId) ? msg.submissionId : 0,
                        rendererGeneration: Number.isSafeInteger(msg.rendererGeneration) ? msg.rendererGeneration : 0,
                        resizeGeneration: Number.isSafeInteger(msg.resizeGeneration) ? msg.resizeGeneration : 0,
                        cols: term.cols,
                        rows: term.rows,
                        cursorX: term.buffer && term.buffer.active ? term.buffer.active.cursorX : 0,
                        cursorY: term.buffer && term.buffer.active ? term.buffer.active.cursorY : 0,
                        baseY: term.buffer && term.buffer.active ? term.buffer.active.baseY : 0,
                        viewportY: term.buffer && term.buffer.active ? term.buffer.active.viewportY : 0,
                        payloadBase64: msg.data
                      });
                    }
                    const traceOutputCursor = msg.resizeAdjacent === true;
                    var outputControlSummary = null;
                    var beforeOutputWriteState = null;
                    if (traceOutputCursor) {
                      try {
                        outputControlSummary = classifyTerminalControls(decodedOutput);
                        tryPostTerminalState('Xterm.RedrawWriteBegin', 'renderer.outputWrite', {
                          outputSequence: Number.isSafeInteger(msg.sequence) ? msg.sequence : 0,
                          submissionId: Number.isSafeInteger(msg.submissionId) ? msg.submissionId : 0,
                          resizeGeneration: Number.isSafeInteger(msg.resizeGeneration) ? msg.resizeGeneration : 0,
                          outputCharacterLength: decodedOutput.length
                        });
                        beforeOutputWriteState = postOutputCursorTrace('Xterm.OutputBeforeWrite', msg, null, outputControlSummary);
                      } catch (traceBeforeErr) {
                        tryPostOutputCursorTraceError('Xterm.OutputBeforeWrite', traceBeforeErr);
                      }
                    }

                    var clearClassification = classifyClearRelatedWrite(decodedOutput, msg);
                    if (clearMarkerSeenThisWrite) {
                      clearSequenceScanner = {
                        generation: generation === null ? 0 : generation,
                        csiTail: '',
                        homeSeen: false,
                        eraseLineCount: 0,
                        writeIds: [],
                        writesRemaining: 0
                      };
                    }
                    var bug006VtCaptureWrite = null;
                    if (bug006VtCaptureEnabled && resizeForensicsEnabled && bug006VtCaptureArmed && !bug006VtCaptureFinished && !bug006VtCaptureStopped) {
                      var currentGeneration = generation === null ? 0 : generation;
                      var currentRendererGeneration = Number.isSafeInteger(msg.rendererGeneration) ? msg.rendererGeneration : 0;
                      if ((bug006VtGeneration !== null && bug006VtGeneration !== currentGeneration) ||
                          (bug006VtRendererGeneration !== null && bug006VtRendererGeneration !== currentRendererGeneration)) {
                        stopBug006VtCapture('terminal-generation-changed-before-clear-completed', msg);
                      } else {
                        bug006VtGeneration = currentGeneration;
                        bug006VtRendererGeneration = currentRendererGeneration;
                        try {
                          var captureBytes = new TextEncoder().encode(decodedOutput);
                          if (captureBytes.length > bug006VtCaptureMaxWriteBytes ||
                              bug006VtCaptureWrites.length >= bug006VtCaptureMaxWrites ||
                              bug006VtCaptureBytes + captureBytes.length > bug006VtCaptureMaxTotalBytes) {
                            stopBug006VtCapture('capture-byte-or-write-limit-exceeded', msg);
                          } else {
                            var captureSubmissionId = Number.isSafeInteger(msg.submissionId) ? msg.submissionId : 0;
                            bug006VtCaptureWrite = {
                              writeId: [currentGeneration, sequence || 0, captureSubmissionId].join(':'),
                              generation: currentGeneration,
                              sequence: sequence || 0,
                              submissionId: captureSubmissionId,
                              rendererGeneration: currentRendererGeneration,
                              resizeGeneration: Number.isSafeInteger(msg.resizeGeneration) ? msg.resizeGeneration : 0,
                              resizeTransactionId: Number.isSafeInteger(msg.resizeGeneration) && msg.resizeGeneration > 0
                                ? currentRendererGeneration + ':' + msg.resizeGeneration
                                : null,
                              sourceBoundary: 'decoded JavaScript output string passed to xterm.js term.write; payload is its UTF-8 encoding',
                              payloadUtf8Base64: encodeCaptureBytesBase64(captureBytes),
                              payloadUtf8ByteLength: captureBytes.length,
                              payloadUtf16Length: decodedOutput.length,
                              writeSubmittedUtc: new Date().toISOString(),
                              writeSubmittedMonotonicMs: performance.now(),
                              cols: term.cols,
                              rows: term.rows,
                              beforeState: captureLogicalScreenState(),
                              writeCompletedUtc: null,
                              writeCompletedMonotonicMs: null,
                              afterState: null
                            };
                            bug006VtCaptureWrites.push(bug006VtCaptureWrite);
                            bug006VtCaptureBytes += captureBytes.length;
                          }
                        } catch (captureErr) {
                          stopBug006VtCapture('capture-encoding-failed', msg);
                        }
                      }
                    }
                    var clearWriteRecord = null;
                    if (resizeForensicsEnabled) {
                      pendingXtermWriteCount++;
                      if (clearClassification) {
                        clearWriteCounter++;
                        clearWriteRecord = {
                          clearWriteId: resizeForensicsSessionId + ':' + rendererInstanceGeneration + ':' + clearClassification.generation + ':' + clearWriteCounter,
                          generation: clearClassification.generation,
                          rendererGeneration: Number.isSafeInteger(msg.rendererGeneration) ? msg.rendererGeneration : 0,
                          sequence: sequence || 0,
                          submissionId: Number.isSafeInteger(msg.submissionId) ? msg.submissionId : 0,
                          classification: clearClassification.classification,
                          eraseDisplayCount: clearClassification.eraseDisplayCount,
                          eraseLineCount: clearClassification.eraseLineCount,
                          sourceWriteIds: clearClassification.sourceWriteIds
                        };
                        pendingClearWrites.push(clearWriteRecord);
                        if (pendingClearWrites.length > 8) removeClearWriteRecord(pendingClearWrites[0]);
                      }
                    }

                    var writeAccepted = termApi.write(decodedOutput, () => {
                      if (bug006VtCaptureWrite) {
                        try {
                          bug006VtCaptureWrite.writeCompletedUtc = new Date().toISOString();
                          bug006VtCaptureWrite.writeCompletedMonotonicMs = performance.now();
                          bug006VtCaptureWrite.afterState = captureLogicalScreenState();
                        } catch (captureCompletionErr) {
                          stopBug006VtCapture('post-write-state-capture-failed', msg);
                        }
                      }
                      try {
                        if (traceOutputCursor) {
                          try {
                            if (!outputControlSummary) outputControlSummary = classifyTerminalControls(decodedOutput);
                            postOutputCursorTrace('Xterm.OutputAfterWrite', msg, beforeOutputWriteState, outputControlSummary);
                            tryPostTerminalState('Xterm.RedrawWriteCallbackComplete', 'renderer.outputWrite', {
                              outputSequence: Number.isSafeInteger(msg.sequence) ? msg.sequence : 0,
                              submissionId: Number.isSafeInteger(msg.submissionId) ? msg.submissionId : 0,
                              resizeGeneration: Number.isSafeInteger(msg.resizeGeneration) ? msg.resizeGeneration : 0,
                              outputCharacterLength: decodedOutput.length
                            });
                          } catch (traceAfterErr) {
                            tryPostOutputCursorTraceError('Xterm.OutputAfterWrite', traceAfterErr);
                          }
                        }
                        if (msg.markerCandidate === true) postScreenStateSnapshot('marker-write-after', msg, false);
                        if (msg.resizeAdjacent === true) postScreenStateSnapshot('resize-adjacent-output-after', msg, false);
                      } finally {
                        if (resizeForensicsEnabled) {
                          pendingXtermWriteCount = Math.max(0, pendingXtermWriteCount - 1);
                          if (awaitingPostResizeOutput) {
                            awaitingPostResizeOutput = false;
                            postScreenStateSnapshot('XTERM_RESIZE_OUTPUT_AFTER', msg, false, {
                              forensic: true,
                              diagnosticSessionId: resizeForensicsSessionId,
                              outputWriteCompleted: true,
                              resizeGeneration: Number.isSafeInteger(msg.resizeGeneration) ? msg.resizeGeneration : 0
                            });
                          }
                          if (clearWriteRecord) {
                            postScreenStateSnapshot('XTERM_CLEAR_POST_WRITE', msg, false, {
                              forensic: true,
                              diagnosticSessionId: resizeForensicsSessionId,
                              clearWriteId: clearWriteRecord.clearWriteId,
                              clearSequenceClassification: clearWriteRecord.classification,
                              clearEraseDisplayCount: clearWriteRecord.eraseDisplayCount,
                              clearEraseLineCount: clearWriteRecord.eraseLineCount,
                              clearSourceWriteIds: clearWriteRecord.sourceWriteIds,
                              writeCompletion: 'xterm-write-callback',
                              correlationStatus: 'prompt-uncorrelated-no-output-sequence-watermark'
                            });
                            removeClearWriteRecord(clearWriteRecord);
                          }
                          var correlatedClearSequence = clearClassification &&
                            Array.isArray(clearClassification.sourceWriteIds) && clearClassification.sourceWriteIds.length >= 2 &&
                            clearClassification.classification === 'cursor-home-plus-multiple-line-erase';
                          if (correlatedClearSequence && !clearMarkerSeenThisWrite && bug006VtCaptureArmed && bug006VtClearAuthorized && !bug006VtCaptureFinished && !bug006VtCaptureStopped) {
                            var allCaptureWritesCompleted = bug006VtCaptureWrites.length > 0 &&
                              bug006VtCaptureWrites.every(function (captureWrite) {
                                return !!captureWrite.writeCompletedUtc && !!captureWrite.afterState;
                              });
                            if (!allCaptureWritesCompleted) {
                              stopBug006VtCapture('clear-completed-before-all-captured-writes', msg);
                            } else {
                              post({
                                type: 'bug006_vt_capture_sequence',
                                diagnosticSessionId: resizeForensicsSessionId,
                                armMarker: bug006VtArmMarker,
                                armMarkerObserved: true,
                                clearMarker: bug006VtClearMarker,
                                clearMarkerObserved: true,
                                armedAtUtc: bug006VtArmedAtUtc,
                                rendererGeneration: bug006VtRendererGeneration,
                                terminalSessionGeneration: bug006VtGeneration,
                                sequenceComplete: true,
                                clearClassification: clearClassification.classification,
                                clearSourceWriteIds: clearClassification.sourceWriteIds,
                                sourceBoundary: 'decoded JavaScript output strings passed to xterm.js term.write; payloads are UTF-8 encodings of those strings, not raw ConPTY bytes',
                                totalUtf8Bytes: bug006VtCaptureBytes,
                                writes: bug006VtCaptureWrites
                              });
                              bug006VtCaptureFinished = true;
                              bug006VtCaptureWrites = [];
                              bug006VtCaptureBytes = 0;
                            }
                          }
                          flushPromptBoundaryStates();
                        }
                        if (generation !== null && sequence !== null) post({ type: 'output_ack', rendererGeneration: Number.isSafeInteger(msg.rendererGeneration) ? msg.rendererGeneration : 0, generation: generation, sequence: sequence });
                      }
                    });
                    if (writeAccepted === false && bug006VtCaptureWrite) {
                      stopBug006VtCapture('xterm-write-rejected', msg);
                    }
                    if (writeAccepted === false && resizeForensicsEnabled) {
                      pendingXtermWriteCount = Math.max(0, pendingXtermWriteCount - 1);
                      if (clearWriteRecord) removeClearWriteRecord(clearWriteRecord);
                      flushPromptBoundaryStates();
                    }
                  }
                  else if (msg.type === 'output') { termApi.write(msg.data || ''); }
                  else if (msg.type === 'prompt_boundary') {
                    // xterm writes are asynchronous. Queue the observation behind
                    // preceding writes even when forensic tracing is disabled.
                    term.write('', function () { termApi.observePromptBoundary(msg); });
                    if (resizeForensicsEnabled) {
                      diagnosticPromptObservationCounter++;
                      pendingPromptBoundaryStates.push({
                        message: msg,
                        generation: msg.generation,
                        promptObservationId: diagnosticPromptObservationCounter
                      });
                      if (pendingPromptBoundaryStates.length > 8) pendingPromptBoundaryStates.shift();
                      flushPromptBoundaryStates();
                    }
                  }
                  else if (msg.type === 'clear')  { termApi.clear(); }
                  else if (msg.type === 'reconcile_authoritative_clear') { termApi.reconcileAuthoritativeClear(); }
                  else if (msg.type === 'resize_commit') {
                    var commitCols = Number.isSafeInteger(msg.cols) ? msg.cols : 0;
                    var commitRows = Number.isSafeInteger(msg.rows) ? msg.rows : 0;
                    if (commitCols > 0 && commitRows > 0) {
                      var commit = {
                        rendererGeneration: Number.isSafeInteger(msg.rendererGeneration) ? msg.rendererGeneration : null,
                        terminalSessionGeneration: Number.isSafeInteger(msg.terminalSessionGeneration) ? msg.terminalSessionGeneration : null,
                        resizeGeneration: Number.isSafeInteger(msg.resizeGeneration) ? msg.resizeGeneration : null
                      };
                      tryPostTerminalState('Xterm.BeforeHostResizeCommit', 'host.resizeCommit', {
                        rendererGeneration: commit.rendererGeneration,
                        resizeGeneration: commit.resizeGeneration,
                        committedCols: commitCols,
                        committedRows: commitRows
                      });
                      tryPostTerminalState('Xterm.ResizeCommitReceived', 'host.resizeCommit', {
                        committedCols: commitCols,
                        committedRows: commitRows,
                        resizeGeneration: commit.resizeGeneration
                      });
                      postScreenStateSnapshot('before-host-resize-commit', msg, false);
                      var isInitialResizeCommit = !initialResizeCommitCaptured;
                      if (resizeForensicsEnabled && !isInitialResizeCommit) {
                        postScreenStateSnapshot('XTERM_RESIZE_BEFORE', msg, false, {
                          forensic: true,
                          diagnosticSessionId: resizeForensicsSessionId,
                          resizeGeneration: commit.resizeGeneration,
                          requestedColumns: commitCols,
                          requestedRows: commitRows,
                          resizeStage: 'before-xterm-term-resize',
                          conptyResizeAcknowledgement: 'not-provided-by-current-host-contract'
                        });
                      }
                      var viewportAnchor = requestedResizeAnchor &&
                        requestedResizeAnchor.cols === commitCols &&
                        requestedResizeAnchor.rows === commitRows
                        ? requestedResizeAnchor.anchor
                        : captureViewportAnchor();
                      requestedResizeAnchor = null;
                      pendingResizeCommit = commit;
                      try {
                        term.resize(commitCols, commitRows);
                        restoreViewportAnchor(viewportAnchor, 'host.resizeCommit');
                        tryPostTerminalState('Xterm.AfterTermResize', 'host.resizeCommit', {
                          committedCols: commitCols,
                          committedRows: commitRows,
                          resizeGeneration: commit.resizeGeneration
                        });
                        postScreenStateSnapshot('after-host-resize-commit', msg, false);
                        var acknowledgedState = terminalState();
                        if (resizeForensicsEnabled) {
                          if (isInitialResizeCommit) {
                            initialResizeCommitCaptured = true;
                            postScreenStateSnapshot('XTERM_INITIAL_RESIZE_AFTER', msg, false, {
                              forensic: true,
                              diagnosticSessionId: resizeForensicsSessionId,
                              resizeGeneration: commit.resizeGeneration,
                              requestedColumns: commitCols,
                              requestedRows: commitRows,
                              resizeStage: 'after-xterm-term-resize-ack-posted',
                              conptyResizeAcknowledgement: 'not-provided-by-current-host-contract'
                            });
                          } else {
                            postScreenStateSnapshot('XTERM_RESIZE_AFTER', msg, false, {
                              forensic: true,
                              diagnosticSessionId: resizeForensicsSessionId,
                              resizeGeneration: commit.resizeGeneration,
                              requestedColumns: commitCols,
                              requestedRows: commitRows,
                              resizeStage: 'after-xterm-term-resize-before-host-ack',
                              conptyResizeAcknowledgement: 'not-provided-by-current-host-contract'
                            });
                            awaitingPostResizeOutput = true;
                          }
                        }
                        post({
                          type: 'resize_commit_ack',
                          rendererGeneration: commit.rendererGeneration,
                          terminalSessionGeneration: commit.terminalSessionGeneration,
                          resizeGeneration: commit.resizeGeneration,
                          actualCols: acknowledgedState.cols,
                          actualRows: acknowledgedState.rows,
                          cursorX: acknowledgedState.cursorX,
                          cursorY: acknowledgedState.cursorY,
                          baseY: acknowledgedState.baseY,
                          viewportY: acknowledgedState.viewportY
                        });
                        tryPostTerminalState('Xterm.ResizeCommitAckPosted', 'host.resizeCommit', {
                          committedCols: acknowledgedState.cols,
                          committedRows: acknowledgedState.rows,
                          resizeGeneration: commit.resizeGeneration
                        });
                      } finally {
                        pendingResizeCommit = null;
                      }
                      lastRequestedCols = commitCols;
                      lastRequestedRows = commitRows;
                      tryPostTerminalState('Xterm.AfterHostResizeCommit', 'host.resizeCommit', {
                        rendererGeneration: commit.rendererGeneration,
                        resizeGeneration: commit.resizeGeneration,
                        committedCols: commitCols,
                        committedRows: commitRows
                      });
                    }
                  }
                  else if (msg.type === 'focus')  {
                    termApi.focus();
                    reportFocus('focus', 'host.message.focus');
                  }
                  else if (msg.type === 'normalize_interactive_state') {
                    termApi.normalizeInteractiveState();
                  }
                  else if (msg.type === 'paste' && typeof msg.data === 'string') { termApi.paste(msg.data); }
                  else if (msg.type === 'settheme' && msg.data && terminalThemes[msg.data]) {
                    applyTerminalTheme(msg.data);
                  }
                } catch (err) {
                  post({ type: 'xterm_host_message_error', message: String(err) });
                }
              });

            })();
            </script>
            </body>
            </html>
            """;

        // ── State ────────────────────────────────────────────────────────────────

        private static readonly TimeSpan ResizeAdjacentOutputTraceWindow = TimeSpan.FromSeconds(1);

        private readonly TerminalOutputFlowController _outputFlowController = new();
        private readonly TerminalRendererRecoveryStateMachine _rendererRecovery = new();
        private readonly TerminalPersistentOutputHistory _persistentOutputHistory = new();
        private readonly TerminalResizeOutputBarrier _resizeOutputBarrier = new();
        private readonly TerminalProtocolOutputFilter _terminalProtocolOutputFilter = new();
        private readonly TerminalResizePolicy _terminalResizePolicy = new();
        private readonly DispatcherTimer _resizeOutputBarrierTimer;
        private readonly DispatcherTimer _outputAcknowledgmentTimer;
        private volatile bool          _isReady;
        private bool                   _webView2Available = true;
        private bool                   _firstOutputQueuedLogged;
        private bool                   _firstOutputPostedLogged;
        private bool                   _firstInputReceivedLogged;
        private bool                   _firstInputObservedForDiagnostics;
        private bool                   _firstOutputAfterInputLogged;
        private bool                   _rendererReadyReplayPending;
        private bool                   _applicationShutdownInProgress;
        private bool                   _presentationDegraded;
        private int?                   _presentationDegradedSessionGeneration;
        private int                    _inputInfoLogCount;
        private bool                   _clipboardCopyFailureEpisodeActive;
        private bool                   _clipboardPasteReadFailureEpisodeActive;
        private long                   _droppedOutputCharacters;
        private long                   _reportedDroppedOutputCharacters;
        private readonly object _rendererSyncRoot = new();
        private readonly object _resizeOutputIntegrationSyncRoot = new();
        private readonly SemaphoreSlim _coordinatedOutputAvailabilityPulse = new(0, 1);
        private Guid _nativeClearRequest;
        private TaskCompletionSource<bool>? _nativeClearRendered;
        private WebView2? _webView;
        private TerminalWebView2LifecyclePolicy _webViewLifecycle = new();
        private CoreWebView2?          _subscribedCoreWebView2;
        private CoreWebView2?          _pendingTerminalBootstrapNavigationCoreWebView2;
        private int                    _pendingTerminalBootstrapNavigationGeneration;
        private string?                _pendingTerminalBootstrapNonce;
        private string?                _pendingTerminalBootstrapDocument;
        private ulong?                 _intentionallyBlockedNavigationId;
        private bool                   _webViewDetachedFromLayout;
        private int                    _rendererInstanceGeneration;
        private long                   _nextOutputSubmissionId;
        private long                   _lastOutputPostTimestamp;
        private long                   _lastOutputPostSequence;
        private int                    _lastOutputPostGeneration;
        private int                    _lastOutputPostRendererGeneration;
        private DateTimeOffset         _lastResizeCommitAcknowledgedUtc = DateTimeOffset.MinValue;
        private long                   _lastResizeCommitAcknowledgedGeneration;
        private int                    _lastResizeCommitAcknowledgedColumns;
        private int                    _lastResizeCommitAcknowledgedRows;
        private TerminalResizeDecision? _pendingResizeDecision;

        private TerminalWebView2FallbackState _fallbackState;

        private readonly record struct RendererOutputDiagnostics(
            bool ResizeAdjacent,
            long ResizeGeneration,
            double ResizeElapsedMilliseconds,
            int ResizeColumns,
            int ResizeRows,
            string ControlSummary);

        // ── Events ────────────────────────────────────────────────────────────────

        /// <summary>Fires (on the UI thread) the first time xterm.js signals ready and the output queue is flushed.</summary>
        public event Action? TerminalReady;

        /// <summary>Fires when the user types in xterm.js (keystroke data to send to ConPTY).</summary>
        public event Action<string>? UserInput;

        /// <summary>Fires when xterm.js reports a resize (cols, rows to send to ConPTY).</summary>
        public event Action<int, int>? TerminalResized;

        /// <summary>Fires when the terminal is explicitly activated by click/focus/input.</summary>
        public event Action<string>? TerminalActivated;

        /// <summary>Fires when the current WebView2 renderer is permanently retired.</summary>
        public event Action<string>? TerminalRendererUnavailable;

        /// <summary>Fires when xterm.js captures a keyboard gesture that belongs to the host app, such as Ctrl+F or Ctrl+H.</summary>
        public event Action<string>? AppShortcutRequested;

        public long InteractionRoutingVersion => Volatile.Read(ref _interactionRoutingVersion);

        public void UpdateInteractionRoutingContext(string debuggerState, bool nativeInputOwned, string contextToken)
        {
            long version;
            lock (_interactionContextSync)
            {
                _interactionDebuggerState = debuggerState;
                _interactionNativeInputOwned = nativeInputOwned;
                _interactionContextToken = contextToken;
                version = Interlocked.Increment(ref _interactionRoutingVersion);
            }
            _ = Dispatcher.BeginInvoke(new Action(async () =>
            {
                if (!TryGetCoreWebView2("InteractionRoutingContext", out var coreWebView2))
                    return;
                try
                {
                    var stateJson = JsonSerializer.Serialize(debuggerState);
                    var nativeInputOwnedJson = JsonSerializer.Serialize(nativeInputOwned);
                    var tokenJson = JsonSerializer.Serialize(contextToken);
                    await coreWebView2.ExecuteScriptAsync($"window.ps7SetInteractionContext && window.ps7SetInteractionContext({version}, {stateJson}, {nativeInputOwnedJson}, {tokenJson});").ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    DeveloperDiagnostics.LogException("Terminal", ex, "Failed to update the versioned terminal keyboard-routing context.",
                        new Dictionary<string, object?> { ["contextVersion"] = version, ["debuggerState"] = debuggerState });
                }
            }));
        }

        /// <summary>Current WebView2/xterm renderer identity for diagnostics and UAT correlation.</summary>
        public int RendererGeneration => Volatile.Read(ref _rendererInstanceGeneration);

        private async ValueTask<bool> WaitUntilOutputCanBePostedForGenerationAsync(
            int generation,
            CancellationToken cancellationToken)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_outputFlowController.ActiveGeneration != generation ||
                    Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                    return false;
                var isAvailable = await Dispatcher.InvokeAsync(
                    () => _isReady && _webView2Available && !_resizeOutputBarrier.IsActive,
                    DispatcherPriority.Background).Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (isAvailable) return true;
                await _coordinatedOutputAvailabilityPulse.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>Current PowerShell terminal session generation accepted by the output flow.</summary>
        public int? ActiveSessionGeneration => _outputFlowController.ActiveGeneration;

        /// <summary>Latest resize generation evaluated by the exact-grid resize policy.</summary>
        public long ResizeGeneration => _terminalResizePolicy.ResizeGeneration;

        // ── Constructor ───────────────────────────────────────────────────────────

        public TerminalControl()
        {
            InitializeComponent();
            TerminalStartupTrace.Write("TERMINAL_CONTROL_CONSTRUCTED", $"controlId={GetHashCode():X8}");
            if (Bug006VtCaptureEnabled)
            {
                DeveloperDiagnostics.LogInfo("Terminal", "Opt-in BUG-006 VT capture is enabled and waiting for the R29 synthetic arm marker.", new Dictionary<string, object?>
                {
                    ["captureDirectory"] = DeveloperDiagnostics.SanitizePath(Bug006VtCaptureDirectory ?? string.Empty),
                    ["captureMode"] = Bug006VtCaptureMode,
                    ["existingResizeForensicsEnabled"] = ResizeForensicsTrace.Enabled,
                    ["contentOmitted"] = true
                });
            }
            _resizeOutputBarrierTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(100)
            };
            _resizeOutputBarrierTimer.Tick += OnResizeOutputBarrierTimerTick;
            _outputAcknowledgmentTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _outputAcknowledgmentTimer.Tick += OnOutputAcknowledgmentTimerTick;
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        // ── Initialization ────────────────────────────────────────────────────────

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            TerminalStartupTrace.Write("RENDERER_INIT_START", $"controlId={GetHashCode():X8}; uiThread={Dispatcher.CheckAccess()}");
            StartupLifecycleTrace.Write("TerminalControl.OnLoaded", "ENTER");
            if (!TryCreateRenderer(out var renderer, out var lifecycle))
            {
                TerminalStartupTrace.Write("RENDERER_INIT_SKIPPED", "reason=renderer-already-active-or-creation-failed");
                StartupLifecycleTrace.Write("TerminalControl.OnLoaded", "SKIP", "renderer already active or creation failed");
                return;
            }

            await InitializeRendererAsync(renderer, lifecycle).ConfigureAwait(true);
            StartupLifecycleTrace.Write("TerminalControl.OnLoaded", "EXIT");
        }

        public void ResetRendererForRetry()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(ResetRendererForRetry), DispatcherPriority.Send);
                return;
            }

            if (!IsLoaded || _applicationShutdownInProgress || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                return;
            }

            if (!TryCreateRenderer(out var renderer, out var lifecycle))
            {
                return;
            }

            _ = InitializeRendererAsync(renderer, lifecycle);
        }

        public void SetApplicationShutdownInProgress(bool inProgress = true)
        {
            _applicationShutdownInProgress = inProgress;
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                RetryDisplayButton.IsEnabled = !inProgress;
                return;
            }
            Dispatcher.BeginInvoke(new Action(() => RetryDisplayButton.IsEnabled = !inProgress), DispatcherPriority.Send);
        }

        public void SetPresentationDegraded(int sessionGeneration, Exception exception)
        {
            ArgumentNullException.ThrowIfNull(exception);
            void Update()
            {
                if (_outputFlowController.ActiveGeneration != sessionGeneration)
                {
                    DeveloperDiagnostics.LogDecision(
                        "Terminal",
                        "PresentationDegraded",
                        "Ignored a stale PSES presentation failure notification.",
                        "StaleGeneration",
                        new Dictionary<string, object?>
                        {
                            ["failedSessionGeneration"] = sessionGeneration,
                            ["activeSessionGeneration"] = _outputFlowController.ActiveGeneration,
                            ["contentOmitted"] = true
                        });
                    return;
                }

                _presentationDegraded = true;
                _presentationDegradedSessionGeneration = sessionGeneration;
                FallbackMessageText.Text = "Terminal presentation is degraded for this PowerShell session. Restart the console session to restore output.";
                RetryDisplayButton.Visibility = Visibility.Collapsed;
                FallbackBanner.Visibility = Visibility.Visible;
            }
            if (Dispatcher.CheckAccess()) Update();
            else if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                Dispatcher.BeginInvoke(new Action(Update), DispatcherPriority.Send);
        }

        private void RetryDisplayButton_Click(object sender, RoutedEventArgs e)
        {
            if (_applicationShutdownInProgress || _presentationDegraded || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                return;
            ResetRendererForRetry();
        }

        private bool TryCreateRenderer(
            out WebView2 renderer,
            out TerminalWebView2LifecyclePolicy lifecycle)
        {
            renderer = null!;
            lifecycle = null!;

            lock (_rendererSyncRoot)
            {
                if (_webView is not null && !_webViewLifecycle.IsRetired)
                {
                    return false;
                }

                renderer = new WebView2
                {
                    Focusable = true,
                    ToolTip = "Interactive PowerShell terminal. Ctrl+Shift+F6 moves focus back to the editor."
                };
                System.Windows.Automation.AutomationProperties.SetName(renderer, "Interactive PowerShell terminal");
                System.Windows.Automation.AutomationProperties.SetHelpText(renderer, "Uses xterm screen-reader support when provided by WebView2. Ctrl+Shift+F6 moves focus back to the editor.");
                lifecycle = new TerminalWebView2LifecyclePolicy();
                var replacementRequested = _fallbackState != TerminalWebView2FallbackState.None;
                lifecycle.TryBeginInitialization();
                _webView = renderer;
                _webViewLifecycle = lifecycle;
                _webViewDetachedFromLayout = false;
                _webView2Available = true;
                _fallbackState = TerminalWebView2FallbackState.None;
                _rendererInstanceGeneration++;
                _terminalResizePolicy.Reset(_rendererInstanceGeneration);
                _rendererRecovery.RendererCreated(_rendererInstanceGeneration);
                StartupLifecycleTrace.Write("TerminalControl.Renderer", "CREATED", $"generation={_rendererInstanceGeneration}");
                AppLogger.Info("Terminal", $"Created fresh dynamic WebView2 terminal renderer. RendererInstanceGeneration={_rendererInstanceGeneration}.");
                DeveloperDiagnostics.LogStateTransition(
                    "Terminal",
                    "WebView2Renderer",
                    "Retired",
                    "Initializing",
                    "Created a fresh dynamic WebView2 renderer instance.",
                    new Dictionary<string, object?>
                    {
                        ["rendererInstanceGeneration"] = _rendererInstanceGeneration,
                        ["replacementRequested"] = replacementRequested,
                        ["replayPersistentHistory"] = _rendererRecovery.ReplacementPending,
                        ["recoveryCycle"] = _rendererRecovery.Cycle
                    });
            }

            try
            {
                WebViewHost.Children.Insert(0, renderer);
                renderer.PreviewMouseDown += WebView_PreviewMouseDown;
                renderer.GotKeyboardFocus += WebView_GotKeyboardFocus;
                renderer.LostKeyboardFocus += WebView_LostKeyboardFocus;
                FallbackBanner.Visibility = Visibility.Collapsed;
                FallbackDetailsText.Visibility = Visibility.Collapsed;
                return true;
            }
            catch (Exception ex)
            {
                RetireWebView2Renderer("RendererAttachFailed", ex, renderer, lifecycle);
                return false;
            }
        }

        private async Task InitializeRendererAsync(
            WebView2 renderer,
            TerminalWebView2LifecyclePolicy lifecycle)
        {
            try
            {
                TerminalStartupTrace.Write("WEBVIEW2_INIT_START", $"controlId={GetHashCode():X8}");
                AppLogger.Debug("Terminal", "Initializing WebView2 terminal host.");
                StartupLifecycleTrace.Write("TerminalControl.WebView2", "INITIALIZE_ENTER");
                await renderer.EnsureCoreWebView2Async().ConfigureAwait(true);
                TerminalStartupTrace.Write("WEBVIEW2_INIT_SUCCESS");
                StartupLifecycleTrace.Write("TerminalControl.WebView2", "CORE_READY");
                if (!IsCurrentRenderer(renderer, lifecycle) ||
                    !lifecycle.CanAcceptRendererCallback ||
                    Dispatcher.HasShutdownStarted ||
                    Dispatcher.HasShutdownFinished)
                {
                    RetireWebView2Renderer("InitializationAbandoned", null, renderer, lifecycle);
                    return;
                }

                var coreWebView2 = renderer.CoreWebView2;
                if (coreWebView2 is null)
                {
                    RetireWebView2Renderer("InitializationCompletedWithoutCore", null, renderer, lifecycle);
                    return;
                }

                coreWebView2.Settings.IsStatusBarEnabled               = false;
                coreWebView2.Settings.AreDefaultContextMenusEnabled    = false;
                coreWebView2.Settings.IsZoomControlEnabled             = false;
                coreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;

                // Map virtual hostname → terminal/ so xterm.js files can be loaded via
                // https://terminal.local/... Production builds have terminal/ next to the
                // exe (copied by build). Development builds may not — walk up the tree to
                // find the source copy so the app works without a Clean+Rebuild.
                var assemblyDir = System.IO.Path.GetDirectoryName(
                    System.Reflection.Assembly.GetExecutingAssembly().Location)!;
                var terminalDir = System.IO.Path.Combine(assemblyDir, "terminal");

                if (!System.IO.Directory.Exists(terminalDir) ||
                    !System.IO.File.Exists(System.IO.Path.Combine(terminalDir, "xterm.min.js")))
                {
                    var searchDir = assemblyDir;
                    for (var i = 0; i < 8; i++)
                    {
                        var candidate = System.IO.Path.Combine(searchDir, "terminal");
                        if (System.IO.Directory.Exists(candidate) &&
                            System.IO.File.Exists(System.IO.Path.Combine(candidate, "xterm.min.js")))
                        {
                            terminalDir = candidate;
                            break;
                        }
                        var parent = System.IO.Path.GetDirectoryName(searchDir);
                        if (parent is null || parent == searchDir) break;
                        searchDir = parent;
                    }
                }

                System.Diagnostics.Debug.WriteLine(
                    $"[TerminalControl] Terminal assets: {terminalDir} (exists={System.IO.Directory.Exists(terminalDir)})");

                coreWebView2.SetVirtualHostNameToFolderMapping(
                    "terminal.local", terminalDir,
                    CoreWebView2HostResourceAccessKind.Allow);

                // Keep WebView2 lifecycle diagnostics out of the visible terminal.
                // A normal PowerShell console should begin with PowerShell output/prompt,
                // not app-host debug lines.

                if (!IsCurrentRenderer(renderer, lifecycle))
                {
                    RetireWebView2Renderer("InitializationSuperseded", null, renderer, lifecycle);
                    return;
                }

                _subscribedCoreWebView2 = coreWebView2;
                coreWebView2.WebMessageReceived += OnWebMessageReceived;
                coreWebView2.NavigationStarting += OnNavigationStarting;
                coreWebView2.NewWindowRequested += OnNewWindowRequested;
                coreWebView2.NavigationCompleted += OnNavigationCompleted;

                _pendingTerminalBootstrapNavigationCoreWebView2 = coreWebView2;
                _pendingTerminalBootstrapNavigationGeneration = _rendererInstanceGeneration;
                var bootstrapNonce = Guid.NewGuid().ToString("N");
                _pendingTerminalBootstrapNonce = bootstrapNonce;
                try
                {
                    var bootstrapHtml = TerminalHtml
                        .Replace("__PS7_RENDERER_GENERATION__", _rendererInstanceGeneration.ToString(CultureInfo.InvariantCulture))
                        .Replace("__PS7_TERMINAL_BOOTSTRAP_NONCE__", bootstrapNonce);
                _pendingTerminalBootstrapDocument = bootstrapHtml;
                    coreWebView2.NavigateToString(bootstrapHtml);
                }
                catch
                {
                    ClearPendingTerminalBootstrapNavigation(coreWebView2);
                    throw;
                }
                lifecycle.MarkReady();
                TerminalStartupTrace.Write("XTERM_INIT_START", "NavigateToString completed; waiting for xterm ready signal");
                StartupLifecycleTrace.Write("TerminalControl.WebView2", "NAVIGATION_STARTED");
                System.Diagnostics.Debug.WriteLine("[TerminalControl] WebView2 initialized — navigating to terminal page");
                AppLogger.Debug("Terminal", "WebView2 terminal page navigation started.");
            }
            catch (Exception ex)
            {
                TerminalStartupTrace.Write("WEBVIEW2_INIT_FAILURE", $"exception={ex.GetType().Name}; message={ex.Message}; stack={ex.StackTrace}");
                StartupLifecycleTrace.Write("TerminalControl.WebView2", "FAULT", $"exception={ex.GetType().Name}: {ex.Message}");
                RetireWebView2Renderer(
                    IsWebView2RuntimeAvailable()
                        ? "InitializationFailed"
                        : "RuntimeUnavailable",
                    ex,
                    renderer,
                    lifecycle);
                System.Diagnostics.Debug.WriteLine(
                    $"[TerminalControl] WebView2 initialization failed: {ex.Message}");
            }
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _outputAcknowledgmentTimer.Stop();
            RetireWebView2Renderer("TerminalControlUnloaded", null);
        }

        private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs navigation)
        {
            if (sender is not CoreWebView2 coreWebView2 || !IsCurrentCoreWebView2(coreWebView2))
            {
                navigation.Cancel = true;
                return;
            }

            if (string.Equals(navigation.Uri, TrustedTerminalDocumentSource, StringComparison.OrdinalIgnoreCase))
            {
                if (ReferenceEquals(_pendingTerminalBootstrapNavigationCoreWebView2, coreWebView2) &&
                    _pendingTerminalBootstrapNavigationGeneration == _rendererInstanceGeneration)
                {
                    // A direct about:blank navigation is trusted as a terminal source,
                    // but it is not the one-use NavigateToString bootstrap. Consume any
                    // pending allowance so a later data navigation cannot reuse it.
                    ClearPendingTerminalBootstrapNavigation(coreWebView2);
                }
                return;
            }

            var hasPendingBootstrap = ReferenceEquals(_pendingTerminalBootstrapNavigationCoreWebView2, coreWebView2) &&
                                      _pendingTerminalBootstrapNavigationGeneration == _rendererInstanceGeneration;
            if (hasPendingBootstrap)
            {
                var expectedDocument = _pendingTerminalBootstrapDocument;
                var isHostBootstrap = TerminalWebView2BootstrapPolicy.IsAuthorizedNavigation(navigation.Uri, expectedDocument);
                ClearPendingTerminalBootstrapNavigation(coreWebView2);
                if (isHostBootstrap)
                {
                    return;
                }
            }

            navigation.Cancel = true;
            _intentionallyBlockedNavigationId = navigation.NavigationId;
            var blockedScheme = Uri.TryCreate(navigation.Uri, UriKind.Absolute, out var blockedUri)
                ? blockedUri.Scheme
                : "invalid";
            TerminalStartupTrace.Write(
                "WEBVIEW2_NAVIGATION_BLOCKED",
                $"navigationId={navigation.NavigationId}; scheme={blockedScheme}; rendererGeneration={_rendererInstanceGeneration}; contentOmitted=True");
            if (!TryOpenExternalWebUri(navigation.Uri, navigation.IsUserInitiated))
            {
                DeveloperDiagnostics.LogWarning(
                    "Terminal",
                    "Blocked a terminal renderer navigation outside its trusted document.",
                    new Dictionary<string, object?> { ["contentOmitted"] = true });
            }
        }

        private void ClearPendingTerminalBootstrapNavigation(CoreWebView2 coreWebView2)
        {
            if (!ReferenceEquals(_pendingTerminalBootstrapNavigationCoreWebView2, coreWebView2))
            {
                return;
            }

            _pendingTerminalBootstrapNavigationCoreWebView2 = null;
            _pendingTerminalBootstrapNavigationGeneration = 0;
            _pendingTerminalBootstrapNonce = null;
            _pendingTerminalBootstrapDocument = null;
        }

        private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            e.Handled = true;
            if (!TryOpenExternalWebUri(e.Uri, e.IsUserInitiated))
            {
                DeveloperDiagnostics.LogDebug(
                    "Terminal",
                    "Blocked a terminal renderer popup request.",
                    new Dictionary<string, object?> { ["contentOmitted"] = true });
            }
        }

        private static bool TryOpenExternalWebUri(string? value, bool userInitiated)
        {
            if (!userInitiated || !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return false;
            }

            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri)
                {
                    UseShellExecute = true
                });
                DeveloperDiagnostics.LogInfo(
                    "Terminal",
                    "Opened a user-initiated terminal hyperlink in the system browser.",
                    new Dictionary<string, object?> { ["scheme"] = uri.Scheme, ["contentOmitted"] = true });
                return true;
            }
            catch (Exception ex)
            {
                DeveloperDiagnostics.LogException("Terminal", ex, "A user-initiated terminal hyperlink could not be opened externally.", new Dictionary<string, object?>
                {
                    ["scheme"] = uri.Scheme,
                    ["contentOmitted"] = true
                });
                return false;
            }
        }

        private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs navigation)
        {
            if (sender is not CoreWebView2 coreWebView2 ||
                !IsCurrentCoreWebView2(coreWebView2) ||
                !TryGetCurrentRenderer(out var renderer, out var lifecycle) ||
                !lifecycle.CanAcceptRendererCallback)
            {
                return;
            }

            if (!navigation.IsSuccess &&
                navigation.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled &&
                _intentionallyBlockedNavigationId == navigation.NavigationId)
            {
                _intentionallyBlockedNavigationId = null;
                TerminalStartupTrace.Write(
                    "WEBVIEW2_BLOCKED_NAVIGATION_CANCELED",
                    $"navigationId={navigation.NavigationId}; rendererGeneration={_rendererInstanceGeneration}");
                return;
            }

            if (navigation.IsSuccess)
            {
                TerminalStartupTrace.Write("WEBVIEW2_NAVIGATION_COMPLETED", "success=true");
                if (!TryGetCoreWebView2("NavigationCompleted", out var currentCoreWebView2, renderer, lifecycle))
                {
                    return;
                }

                try
                {
                    var title = currentCoreWebView2.DocumentTitle;
                    string interactionState;
                    bool nativeInputOwned;
                    string interactionToken;
                    long contextVersion;
                    lock (_interactionContextSync)
                    {
                        interactionState = _interactionDebuggerState;
                        nativeInputOwned = _interactionNativeInputOwned;
                        interactionToken = _interactionContextToken;
                        contextVersion = _interactionRoutingVersion;
                    }
                    var stateJson = JsonSerializer.Serialize(interactionState);
                    var nativeInputOwnedJson = JsonSerializer.Serialize(nativeInputOwned);
                    var tokenJson = JsonSerializer.Serialize(interactionToken);
                    _ = currentCoreWebView2.ExecuteScriptAsync($"window.ps7SetInteractionContext && window.ps7SetInteractionContext({contextVersion}, {stateJson}, {nativeInputOwnedJson}, {tokenJson});");
                    System.Diagnostics.Debug.WriteLine(
                        $"[TerminalControl] NavigationCompleted — success | title={title}");
                }
                catch (Exception ex) when (IsWebView2LifecycleException(ex))
                {
                    RetireWebView2Renderer("NavigationCompletedDocumentTitle", ex, renderer, lifecycle);
                }
                return;
            }

            var dispatcherShutdownStarted = Dispatcher.HasShutdownStarted;
            var dispatcherShutdownFinished = Dispatcher.HasShutdownFinished;
            if (dispatcherShutdownStarted || dispatcherShutdownFinished || !IsLoaded)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[TerminalControl] Ignored NavigationCompleted failure during terminal lifecycle shutdown ({navigation.WebErrorStatus}).");
                return;
            }

            RetireWebView2Renderer("NavigationFailed", null, renderer, lifecycle);

            var metadata = new Dictionary<string, object?>
            {
                ["webErrorStatus"] = navigation.WebErrorStatus.ToString(),
                ["navigationStage"] = "TerminalHtmlBootstrap",
                ["navigationOrigin"] = "NavigateToString",
                ["rendererAvailable"] = _webView2Available,
                ["isReady"] = _isReady,
                ["isLoaded"] = IsLoaded,
                ["dispatcherHasShutdownStarted"] = dispatcherShutdownStarted,
                ["dispatcherHasShutdownFinished"] = dispatcherShutdownFinished,
                ["terminalContentOmitted"] = true
            };
            AppLogger.Error(
                "Terminal",
                $"WebView2 terminal bootstrap navigation failed. WebErrorStatus={navigation.WebErrorStatus}.");
            DeveloperDiagnostics.LogError(
                "Terminal",
                "WebView2 terminal bootstrap navigation failed.",
                metadata);
        }

        private bool TryGetCoreWebView2(
            string source,
            out CoreWebView2 coreWebView2,
            WebView2? expectedRenderer = null,
            TerminalWebView2LifecyclePolicy? expectedLifecycle = null)
        {
            coreWebView2 = null!;
            if (!_webView2Available ||
                Dispatcher.HasShutdownStarted ||
                Dispatcher.HasShutdownFinished)
            {
                return false;
            }

            if (!TryGetCurrentRenderer(expectedRenderer, expectedLifecycle, out var renderer, out var lifecycle) ||
                !lifecycle.CanUseRenderer)
            {
                return false;
            }

            try
            {
                if (renderer.CoreWebView2 is not { } currentCoreWebView2)
                {
                    return false;
                }

                coreWebView2 = currentCoreWebView2;
                return true;
            }
            catch (Exception ex) when (IsWebView2LifecycleException(ex))
            {
                RetireWebView2Renderer(source, ex, renderer, lifecycle);
                return false;
            }
        }

        private bool IsCurrentRenderer(
            WebView2 renderer,
            TerminalWebView2LifecyclePolicy lifecycle)
        {
            lock (_rendererSyncRoot)
            {
                return ReferenceEquals(_webView, renderer) &&
                       ReferenceEquals(_webViewLifecycle, lifecycle) &&
                       !_webViewDetachedFromLayout;
            }
        }

        private bool TryGetCurrentRenderer(
            WebView2? expectedRenderer,
            TerminalWebView2LifecyclePolicy? expectedLifecycle,
            out WebView2 renderer,
            out TerminalWebView2LifecyclePolicy lifecycle)
        {
            lock (_rendererSyncRoot)
            {
                if (_webView is null ||
                    _webViewDetachedFromLayout ||
                    (expectedRenderer is not null && !ReferenceEquals(_webView, expectedRenderer)) ||
                    (expectedLifecycle is not null && !ReferenceEquals(_webViewLifecycle, expectedLifecycle)))
                {
                    renderer = null!;
                    lifecycle = null!;
                    return false;
                }

                renderer = _webView;
                lifecycle = _webViewLifecycle;
                return true;
            }
        }

        private bool TryGetCurrentRenderer(
            WebView2 renderer,
            out TerminalWebView2LifecyclePolicy lifecycle)
        {
            return TryGetCurrentRenderer(renderer, null, out _, out lifecycle);
        }

        private bool TryGetCurrentRenderer(
            out WebView2 renderer,
            out TerminalWebView2LifecyclePolicy lifecycle)
        {
            return TryGetCurrentRenderer(null, null, out renderer, out lifecycle);
        }

        private bool IsCurrentCoreWebView2(CoreWebView2 coreWebView2)
        {
            lock (_rendererSyncRoot)
            {
                return _webView is not null &&
                       !_webViewDetachedFromLayout &&
                       _webViewLifecycle.CanAcceptRendererCallback &&
                       ReferenceEquals(_subscribedCoreWebView2, coreWebView2);
            }
        }

        private void RetireWebView2Renderer(
            string reason,
            Exception? exception,
            WebView2? expectedRenderer = null,
            TerminalWebView2LifecyclePolicy? expectedLifecycle = null)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(
                    new Action(() => RetireWebView2Renderer(reason, exception, expectedRenderer, expectedLifecycle)),
                    DispatcherPriority.Send);
                return;
            }

            CancelResizeTransaction(reason);
            _outputAcknowledgmentTimer.Stop();
            TerminalCriticalTrace.LogStage(
                "TerminalRendererRecoveryBegin",
                new Dictionary<string, object?>
                {
                    ["reason"] = reason,
                    ["rendererGeneration"] = _rendererInstanceGeneration,
                    ["exceptionType"] = exception?.GetType().FullName,
                    ["contentOmitted"] = true
                });

            WebView2? retiredRenderer;
            TerminalWebView2LifecyclePolicy retiredLifecycle;
            CoreWebView2? subscribedCoreWebView2;
            lock (_rendererSyncRoot)
            {
                if (_webView is null ||
                    (expectedRenderer is not null && !ReferenceEquals(_webView, expectedRenderer)) ||
                    (expectedLifecycle is not null && !ReferenceEquals(_webViewLifecycle, expectedLifecycle)))
                {
                    return;
                }

                retiredRenderer = _webView;
                retiredLifecycle = _webViewLifecycle;
                subscribedCoreWebView2 = _subscribedCoreWebView2;
                _webView = null;
                _subscribedCoreWebView2 = null;
                _pendingTerminalBootstrapNavigationCoreWebView2 = null;
                _pendingTerminalBootstrapNavigationGeneration = 0;
                _pendingTerminalBootstrapNonce = null;
                _pendingTerminalBootstrapDocument = null;
                _webViewDetachedFromLayout = true;
                _webView2Available = false;
                _isReady = false;
                _rendererRecovery.RendererRetired(_rendererInstanceGeneration);
                _fallbackState = reason == "RuntimeUnavailable"
                    ? TerminalWebView2FallbackState.RuntimeUnavailable
                    : reason == "InitializationFailed" || reason == "InitializationCompletedWithoutCore"
                        ? TerminalWebView2FallbackState.InitializationFailed
                        : TerminalWebView2FallbackState.Faulted;
                retiredLifecycle.MarkFaulted();
                retiredLifecycle.TryBeginDisposal();
            }


            var firstTransition = retiredLifecycle.State == TerminalWebView2LifecycleState.Disposing;
            var discardedOutput = _outputFlowController.MarkRendererUnavailable();
            RecordDroppedTerminalOutput(discardedOutput.DiscardedCharacters);
            ReportDroppedTerminalOutputIfNeeded();

            if (subscribedCoreWebView2 is not null)
            {
                try
                {
                    subscribedCoreWebView2.WebMessageReceived -= OnWebMessageReceived;
                    subscribedCoreWebView2.NavigationStarting -= OnNavigationStarting;
                    subscribedCoreWebView2.NewWindowRequested -= OnNewWindowRequested;
                    subscribedCoreWebView2.NavigationCompleted -= OnNavigationCompleted;
                }
                catch (Exception ex) when (IsWebView2LifecycleException(ex))
                {
                    AppLogger.Warning("Terminal", $"WebView2 terminal event unsubscription hit a disposed controller. Reason={reason}; ExceptionType={ex.GetType().Name}.");
                }
            }

            try
            {
                System.Windows.Input.Keyboard.ClearFocus();
                Focus();
            }
            catch (Exception ex)
            {
                AppLogger.Warning("Terminal", $"Moving focus away from the retired WebView2 host failed. Reason={reason}; ExceptionType={ex.GetType().Name}.");
            }

            retiredRenderer.PreviewMouseDown -= WebView_PreviewMouseDown;
            retiredRenderer.GotKeyboardFocus -= WebView_GotKeyboardFocus;
            retiredRenderer.LostKeyboardFocus -= WebView_LostKeyboardFocus;
            try
            {
                if (WebViewHost.Children.Contains(retiredRenderer))
                {
                    WebViewHost.Children.Remove(retiredRenderer);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warning("Terminal", $"Removing the retired WebView2 host from the visual tree failed. Reason={reason}; ExceptionType={ex.GetType().Name}.");
            }

            ShowFallback(_fallbackState);

            void DisposeRetiredRenderer()
            {
                retiredLifecycle.MarkDisposed();
                try
                {
                    retiredRenderer.Dispose();
                }
                catch (Exception ex) when (IsWebView2LifecycleException(ex))
                {
                    AppLogger.Warning("Terminal", $"Disposing the retired WebView2 host hit a stale controller. Reason={reason}; ExceptionType={ex.GetType().Name}.");
                }
            }

            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                DisposeRetiredRenderer();
            }
            else
            {
                Dispatcher.BeginInvoke(new Action(DisposeRetiredRenderer), DispatcherPriority.ContextIdle);
            }

            if (!firstTransition)
            {
                return;
            }

            try
            {
                TerminalRendererUnavailable?.Invoke(reason);
            }
            catch (Exception ex)
            {
                AppLogger.Warning("Terminal", $"Terminal renderer-unavailable notification failed. Reason={reason}; ExceptionType={ex.GetType().Name}.");
            }

            var metadata = new Dictionary<string, object?>
            {
                ["reason"] = reason,
                ["exceptionType"] = exception?.GetType().FullName,
                ["hResult"] = exception?.HResult,
                ["discardedOutputCharacters"] = discardedOutput.DiscardedCharacters,
                ["webViewDetachedFromLayout"] = true,
                ["rendererInstanceGeneration"] = _rendererInstanceGeneration,
                ["terminalContentOmitted"] = true
            };
            if (exception is not null)
            {
                AppLogger.Error("Terminal", $"WebView2 terminal renderer disabled. Reason={reason}; DiscardedOutputCharacters={discardedOutput.DiscardedCharacters}.", exception);
                DeveloperDiagnostics.LogException("Terminal", exception, "WebView2 terminal renderer disabled after lifecycle failure.", metadata);
            }
            else
            {
                AppLogger.Info("Terminal", $"WebView2 terminal renderer disabled. Reason={reason}; DiscardedOutputCharacters={discardedOutput.DiscardedCharacters}.");
                DeveloperDiagnostics.LogInfo("Terminal", "WebView2 terminal renderer disabled.", metadata);
            }
        }

        private void ShowFallback(TerminalWebView2FallbackState state)
        {
            FallbackMessageText.Text = TerminalWebView2FallbackPolicy.GetMessage(state);
            RetryDisplayButton.Visibility = _presentationDegraded ? Visibility.Collapsed : Visibility.Visible;
            RetryDisplayButton.IsEnabled = !_applicationShutdownInProgress;
            FallbackDetailsText.Visibility = TerminalWebView2FallbackPolicy.ShowsRuntimeInstallDetails(state)
                ? Visibility.Visible
                : Visibility.Collapsed;
            FallbackBanner.Visibility = Visibility.Visible;
        }

        private static bool IsWebView2RuntimeAvailable()
        {
            try
            {
                return !string.IsNullOrWhiteSpace(
                    CoreWebView2Environment.GetAvailableBrowserVersionString(null));
            }
            catch (WebView2RuntimeNotFoundException)
            {
                return false;
            }
            catch
            {
                // An unrelated probe failure is not proof that the runtime is
                // missing; keep the fallback message honest and report an init
                // failure instead.
                return true;
            }
        }

        private static bool IsWebView2LifecycleException(Exception exception)
        {
            return exception is InvalidComObjectException ||
                   exception is COMException ||
                   exception is ObjectDisposedException ||
                   exception is InvalidOperationException;
        }

        private bool TryGetWebViewKeyboardFocusWithin()
        {
            if (!_webView2Available ||
                !TryGetCurrentRenderer(out var renderer, out var lifecycle) ||
                lifecycle.IsRetired)
            {
                return false;
            }

            try
            {
                return renderer.IsKeyboardFocusWithin;
            }
            catch (Exception ex) when (IsWebView2LifecycleException(ex))
            {
                RetireWebView2Renderer("ReadWebViewKeyboardFocus", ex, renderer, lifecycle);
                return false;
            }
        }

        // ── Public API ────────────────────────────────────────────────────────────

        /// <summary>
        /// Writes raw VT100/ANSI data to xterm.js. ANSI escape sequences are
        /// preserved so xterm.js renders colors, cursor movement, etc.
        /// Thread-safe — may be called from any thread.
        /// </summary>
        public void BeginTerminalOutputGeneration(int generation)
        {
            // PSES can emit its initial prompt before its session-available
            // notification reaches the UI. If the first output chunk already
            // bootstrapped this generation, do not reset the flow controller or
            // session-owned history and discard that startup output.
            var activeGeneration = _outputFlowController.ActiveGeneration;
            if (activeGeneration is { } currentGeneration && generation < currentGeneration)
            {
                DeveloperDiagnostics.LogDecision(
                    "Terminal",
                    "TerminalOutputGeneration",
                    "Ignored a stale session-start notification.",
                    "StaleGeneration",
                    new Dictionary<string, object?>
                    {
                        ["requestedGeneration"] = generation,
                        ["activeGeneration"] = currentGeneration,
                        ["contentOmitted"] = true
                    });
                return;
            }

            if (activeGeneration == generation)
            {
                return;
            }

            CancelResizeTransaction("session-start");
            TerminalOutputGenerationInvalidationResult result;
            lock (_resizeOutputIntegrationSyncRoot)
            {
                _firstInputObservedForDiagnostics = false;
                _firstOutputAfterInputLogged = false;
                _terminalProtocolOutputFilter.Reset();
                _persistentOutputHistory.ActivateGeneration(generation);
                result = _outputFlowController.ActivateGeneration(generation);
                PulseCoordinatedOutputAvailability();
            }
            QueuePresentationDegradedResetForNewGeneration(generation);
            ReportDiscardedTerminalOutput(result, "session-start");
            QueueTerminalGeometryResynchronization(generation);
        }

        private void QueuePresentationDegradedResetForNewGeneration(int generation)
        {
            void Reset()
            {
                if (_outputFlowController.ActiveGeneration != generation ||
                    _presentationDegradedSessionGeneration == generation)
                {
                    return;
                }

                _presentationDegraded = false;
                _presentationDegradedSessionGeneration = null;
                if (_webView2Available && _fallbackState == TerminalWebView2FallbackState.None)
                {
                    FallbackBanner.Visibility = Visibility.Collapsed;
                }
                else
                {
                    ShowFallback(_fallbackState);
                }
            }

            if (Dispatcher.CheckAccess())
            {
                Reset();
            }
            else if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                Dispatcher.BeginInvoke(new Action(Reset), DispatcherPriority.Send);
            }
        }

        private void QueueTerminalGeometryResynchronization(int sessionGeneration)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(
                    new Action(() => QueueTerminalGeometryResynchronization(sessionGeneration)),
                    DispatcherPriority.Background);
                return;
            }

            if (_outputFlowController.ActiveGeneration != sessionGeneration)
            {
                TerminalCriticalTrace.LogStage(
                    "TerminalGeometry.ResynchronizationSkipped",
                    new Dictionary<string, object?>
                    {
                        ["reason"] = "session-generation-no-longer-active",
                        ["requestedSessionGeneration"] = sessionGeneration,
                        ["activeSessionGeneration"] = _outputFlowController.ActiveGeneration,
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["contentOmitted"] = true
                    });
                return;
            }

            var synchronizationDecision = _terminalResizePolicy.Resynchronize(_rendererInstanceGeneration);
            if (!synchronizationDecision.Accepted)
            {
                DeveloperDiagnostics.LogDebug(
                    "Terminal",
                    "Session geometry resynchronization skipped because no current renderer geometry is available.",
                    new Dictionary<string, object?>
                    {
                        ["sessionGeneration"] = sessionGeneration,
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["reason"] = synchronizationDecision.Reason,
                        ["contentOmitted"] = true
                    });
                return;
            }

            _pendingResizeDecision = synchronizationDecision;
            var metadata = new Dictionary<string, object?>
            {
                ["sessionGeneration"] = sessionGeneration,
                ["rendererGeneration"] = _rendererInstanceGeneration,
                ["resizeGeneration"] = synchronizationDecision.ResizeGeneration,
                ["columns"] = synchronizationDecision.Columns,
                ["rows"] = synchronizationDecision.Rows,
                ["reason"] = synchronizationDecision.Reason,
                ["contentOmitted"] = true
            };
            TerminalCriticalTrace.LogStage("TerminalGeometry.ResynchronizationRequested", metadata);
            DeveloperDiagnostics.LogInfo(
                "Terminal",
                "Reapplying the latest measured terminal geometry after session activation.",
                metadata);
            TryStartPendingResizeIfRendererIdle();
        }

        /// <summary>Invalidates pending output from a terminal session that is stopping.</summary>
        public void InvalidateTerminalOutputGeneration(int generation)
        {
            CancelResizeTransaction("session-stop");
            TerminalOutputGenerationInvalidationResult result;
            lock (_resizeOutputIntegrationSyncRoot)
            {
                _terminalProtocolOutputFilter.Reset();
                _persistentOutputHistory.InvalidateGeneration(generation);
                result = _outputFlowController.InvalidateGeneration(generation);
                PulseCoordinatedOutputAvailability();
            }
            ReportDiscardedTerminalOutput(result, "session-stop");
        }

        public void WriteRaw(int generation, string data)
        {
            if (string.IsNullOrEmpty(data))
            {
                return;
            }

            using var performanceScope = PerformanceTrace.Begin(
                "Terminal",
                "RendererWriteRaw",
                generation: generation,
                properties: PerformanceTrace.IsEnabled ? new Dictionary<string, object?>
                {
                    ["payloadCharacters"] = data.Length
                } : null);
            TerminalOutputCorrelationTrace.Record("TerminalControlWriteRaw", generation, data);

            if (_outputFlowController.ActiveGeneration is null)
            {
                BeginTerminalOutputGeneration(generation);
                TerminalStartupTrace.Write(
                    "TERMINAL_OUTPUT_GENERATION_BOOTSTRAPPED_FROM_OUTPUT",
                    $"generation={generation}; chars={data.Length}; reason=output-arrived-before-session-start-notification; contentOmitted=true");
                DeveloperDiagnostics.LogInfo(
                    "Terminal",
                    "Bootstrapped terminal output generation from the first authoritative session output because the session-start notification had not arrived yet.",
                    new Dictionary<string, object?>
                    {
                        ["sessionGeneration"] = generation,
                        ["length"] = data.Length,
                        ["contentOmitted"] = true
                    });
            }

            if (TerminalCriticalTrace.IsVerboseEnabled)
                TerminalCriticalTrace.LogStage(
                    "TerminalControl.WriteRaw.Begin",
                    new Dictionary<string, object?>
                    {
                        ["terminalSessionGeneration"] = generation,
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["outputCharacterLength"] = data.Length,
                        ["rawControlSummary"] = TerminalOutputControlClassifier.Summarize(data).ToDiagnosticString(),
                        ["contentOmitted"] = true
                    });
            var filteredOutput = _terminalProtocolOutputFilter.Process(data);
            if (filteredOutput.FilteredRecordCount > 0)
            {
                var visibleControlSummary = TerminalOutputControlClassifier
                    .Summarize(filteredOutput.VisibleText)
                    .ToDiagnosticString();
                DeveloperDiagnostics.LogDebug(
                    "Terminal",
                    "Removed ScriptDesk protocol records before terminal renderer submission.",
                    new Dictionary<string, object?>
                    {
                        ["rawOutputCharacterLength"] = data.Length,
                        ["visibleOutputCharacterLength"] = filteredOutput.VisibleText.Length,
                        ["filteredCharacters"] = filteredOutput.FilteredCharacters,
                        ["filteredRecordCount"] = filteredOutput.FilteredRecordCount,
                        ["sessionGeneration"] = generation,
                        ["rawControlSummary"] = TerminalOutputControlClassifier.Summarize(data).ToDiagnosticString(),
                        ["visibleControlSummary"] = visibleControlSummary,
                        ["removedProtocolControlSummary"] = filteredOutput.RemovedProtocolControlSummary.ToDiagnosticString(),
                        ["preservedProtocolControlSummary"] = filteredOutput.PreservedProtocolControlSummary.ToDiagnosticString(),
                        ["contentOmitted"] = true
                    });
                if (TerminalCriticalTrace.IsVerboseEnabled)
                    TerminalCriticalTrace.LogStage(
                    "TerminalControl.ProtocolFilter.Characterized",
                    new Dictionary<string, object?>
                    {
                        ["terminalSessionGeneration"] = generation,
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["rawOutputCharacterLength"] = data.Length,
                        ["visibleOutputCharacterLength"] = filteredOutput.VisibleText.Length,
                        ["filteredCharacters"] = filteredOutput.FilteredCharacters,
                        ["filteredRecordCount"] = filteredOutput.FilteredRecordCount,
                        ["rawControlSummary"] = TerminalOutputControlClassifier.Summarize(data).ToDiagnosticString(),
                        ["visibleControlSummary"] = visibleControlSummary,
                        ["removedProtocolControlSummary"] = filteredOutput.RemovedProtocolControlSummary.ToDiagnosticString(),
                        ["preservedProtocolControlSummary"] = filteredOutput.PreservedProtocolControlSummary.ToDiagnosticString(),
                        ["contentOmitted"] = true
                    });
            }

            data = filteredOutput.VisibleText;
            WriteVisibleOutput(generation, data, "ConPTY");
            if (TerminalCriticalTrace.IsVerboseEnabled)
                TerminalCriticalTrace.LogStage(
                    "TerminalControl.WriteRaw.End",
                    new Dictionary<string, object?>
                    {
                        ["terminalSessionGeneration"] = generation,
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["outputCharacterLength"] = data.Length,
                        ["filteredRecordCount"] = filteredOutput.FilteredRecordCount,
                        ["visibleControlSummary"] = TerminalOutputControlClassifier.Summarize(data).ToDiagnosticString(),
                        ["contentOmitted"] = true
                    });
        }

        /// <summary>
        /// Awaitable ConPTY ingress for an explicitly guarded PSES presentation route.
        /// It uses the same protocol filter, history, flow controller, renderer
        /// submission, and output_ack accounting as <see cref="WriteRaw"/>. During a
        /// resize it waits for the existing barrier to release before admission.
        /// </summary>
        public async Task<bool> WriteRawAwaitableAsync(
            int generation,
            string data,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(data))
            {
                return true;
            }

            if (_outputFlowController.ActiveGeneration is null)
            {
                BeginTerminalOutputGeneration(generation);
            }

            if (TerminalCriticalTrace.IsVerboseEnabled)
            {
                TerminalCriticalTrace.LogStage(
                    "TerminalControl.WriteRawAwaitable.Begin",
                    new Dictionary<string, object?>
                    {
                        ["terminalSessionGeneration"] = generation,
                        ["outputCharacterLength"] = data.Length,
                        ["contentOmitted"] = true
                    });
            }

            var filteredOutput = _terminalProtocolOutputFilter.Process(data);
            if (filteredOutput.VisibleText.Length > 0)
            {
                DateTimeOffset? rendererWaitStarted = null;
                while (true)
                {
                    Task<bool>? resizeRelease = null;
                    bool rendererAvailable;
                    lock (_resizeOutputIntegrationSyncRoot)
                    {
                        if (_outputFlowController.ActiveGeneration != generation ||
                            Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                            return false;

                        rendererAvailable = _isReady && _webView2Available;
                        if (rendererAvailable && _resizeOutputBarrier.IsActive)
                        {
                            resizeRelease = _resizeOutputBarrier.WaitForReleaseAsync(
                                _rendererInstanceGeneration,
                                generation,
                                cancellationToken);
                        }
                    }

                    if (!rendererAvailable)
                    {
                        rendererWaitStarted ??= DateTimeOffset.UtcNow;
                        var elapsed = DateTimeOffset.UtcNow - rendererWaitStarted.Value;
                        var remaining = TimeSpan.FromSeconds(10) - elapsed;
                        if (remaining <= TimeSpan.Zero)
                        {
                            throw new TimeoutException(
                                $"Terminal renderer recovery did not complete within 10 seconds for session generation {generation}.");
                        }
                        using var recoveryTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        recoveryTimeout.CancelAfter(remaining);
                        try
                        {
                            var recovered = await WaitUntilOutputCanBePostedForGenerationAsync(
                                generation, recoveryTimeout.Token).ConfigureAwait(false);
                            if (!recovered) return false;
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            if (_outputFlowController.ActiveGeneration != generation) return false;
                            throw new TimeoutException(
                                $"Terminal renderer recovery did not complete within 10 seconds for session generation {generation}.");
                        }
                        continue;
                    }

                    if (resizeRelease is not null)
                    {
                        try
                        {
                            var resizeReleased = await resizeRelease.WaitAsync(
                                TerminalResizeOutputBarrier.DefaultMaximumDuration + TimeSpan.FromMilliseconds(250),
                                cancellationToken).ConfigureAwait(false);
                            if (!resizeReleased)
                            {
                                if (_outputFlowController.ActiveGeneration != generation ||
                                    Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                                {
                                    return false;
                                }

                                // A false result can mean the renderer identity changed while
                                // this wait was pending. Keep the filtered chunk and observe the
                                // current renderer/resize transaction on the next loop pass.
                                continue;
                            }
                        }
                        catch (TimeoutException)
                        {
                            // The dispatcher timer normally expires the resize. This
                            // independent bound also covers a stalled dispatcher.
                            TerminalCriticalTrace.LogStage(
                                "TerminalControl.WriteRawAwaitable.ResizeWaitTimeout",
                                new Dictionary<string, object?>
                                {
                                    ["terminalSessionGeneration"] = generation,
                                    ["rendererGeneration"] = _rendererInstanceGeneration,
                                    ["contentOmitted"] = true
                                });
                            DeveloperDiagnostics.LogWarning(
                                "Terminal",
                                "Awaitable terminal output admission timed out waiting for resize release.",
                                new Dictionary<string, object?>
                                {
                                    ["sessionGeneration"] = generation,
                                    ["rendererGeneration"] = _rendererInstanceGeneration,
                                    ["contentOmitted"] = true
                                });
                            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                            {
                                // Cancellation is intentionally queued after the timeout path yields to the dispatcher.
                                _ = Dispatcher.BeginInvoke(
                                    new Action(() => CancelResizeTransaction("awaitable-admission-timeout")),
                                    DispatcherPriority.Send);
                            }
                            return false;
                        }

                        continue;
                    }

                    var hasCapacity = await _outputFlowController.WaitForCapacityAsync(
                        generation,
                        filteredOutput.VisibleText.Length,
                        cancellationToken).ConfigureAwait(false);
                    if (_outputFlowController.ActiveGeneration != generation ||
                        Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                    {
                        return false;
                    }
                    if (!hasCapacity || !_webView2Available || !_isReady)
                        continue;

                    lock (_resizeOutputIntegrationSyncRoot)
                    {
                        if (_outputFlowController.ActiveGeneration != generation ||
                            Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                        {
                            return false;
                        }

                        if (!_webView2Available || !_isReady)
                            continue;

                        if (_resizeOutputBarrier.IsActive)
                        {
                            continue;
                        }

                        if (_outputFlowController.HasCapacity(generation, filteredOutput.VisibleText.Length))
                        {
                            var admitted = WriteVisibleOutputCore(generation, filteredOutput.VisibleText, "ConPTY");
                            if (admitted) return true;
                            // A renderer retirement can race the availability check, but
                            // WriteVisibleOutputCore rejects before enqueue in that case.
                            // Retry only when the renderer is now known unavailable.
                            if (!_webView2Available || !_isReady) continue;
                            return false;
                        }
                    }
                }
            }

            // Keep all established renderer policy in one path after admission.
            // The PSES awaitable source serializes callbacks for this generation.
            if (filteredOutput.VisibleText.Length == 0)
            {
                return _outputFlowController.ActiveGeneration == generation &&
                    !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished;
            }

            return _outputFlowController.ActiveGeneration == generation &&
                !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished;
        }

        public void WriteStructuredOutput(int generation, string data)
        {
            if (string.IsNullOrEmpty(data))
            {
                return;
            }

            if (TerminalCriticalTrace.IsVerboseEnabled)
                TerminalCriticalTrace.LogStage(
                    "TerminalControl.WriteStructuredOutput.Begin",
                    new Dictionary<string, object?>
                    {
                        ["terminalSessionGeneration"] = generation,
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["outputCharacterLength"] = data.Length,
                        ["contentOmitted"] = true
                    });
            if (TerminalOutputMultiplexer.ContainsPrivateProtocol(data))
            {
                AppLogger.Error("Terminal", $"Structured editor output contained private ScriptDesk terminal protocol. SessionGeneration={generation}, Length={data.Length}, ContentOmitted=True.");
                DeveloperDiagnostics.LogWarning(
                    "Terminal",
                    "Rejected structured editor output containing private terminal protocol.",
                    new Dictionary<string, object?>
                    {
                        ["sessionGeneration"] = generation,
                        ["length"] = data.Length,
                        ["contentOmitted"] = true
                    });
                return;
            }

            WriteVisibleOutput(generation, data, "StructuredEditor");
            if (TerminalCriticalTrace.IsVerboseEnabled)
                TerminalCriticalTrace.LogStage(
                    "TerminalControl.WriteStructuredOutput.End",
                    new Dictionary<string, object?>
                    {
                        ["terminalSessionGeneration"] = generation,
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["outputCharacterLength"] = data.Length,
                        ["contentOmitted"] = true
                    });
        }

        private void WriteVisibleOutput(int generation, string data, string source)
        {
            // Keep the capture-to-render enqueue boundary atomic with resize-ack release.
            // This prevents a reader callback from overtaking bytes released for the
            // completed grid.
            lock (_resizeOutputIntegrationSyncRoot)
            {
                WriteVisibleOutputCore(generation, data, source);
            }
        }

        private bool WriteVisibleOutputCore(int generation, string data, string source)
        {
            if (string.IsNullOrEmpty(data))
            {
                return _outputFlowController.ActiveGeneration == generation;
            }

            if (_outputFlowController.ActiveGeneration != generation)
            {
                return false;
            }

            if (TerminalCriticalTrace.IsVerboseEnabled)
                TerminalCriticalTrace.LogStage(
                "TerminalControl.WriteVisibleOutput.Begin",
                new Dictionary<string, object?>
                {
                    ["terminalSessionGeneration"] = generation,
                    ["rendererGeneration"] = _rendererInstanceGeneration,
                    ["source"] = source,
                    ["outputCharacterLength"] = data.Length,
                    ["rendererReady"] = _isReady,
                    ["rendererAvailable"] = _webView2Available,
                    ["contentOmitted"] = true
                });
            if (DeveloperDiagnostics.IsEnabled && DeveloperDiagnostics.IsVerboseTerminalEnabled())
            {
                DeveloperDiagnostics.LogDebug(
                    "Terminal",
                    "Terminal output received for WebView dispatch.",
                    new Dictionary<string, object?>(DeveloperDiagnostics.CreatePrivateTextMetadata(data))
                    {
                        ["isReady"] = _isReady,
                        ["rendererAvailable"] = _webView2Available,
                        ["sessionGeneration"] = generation,
                        ["source"] = source
                    });
            }

            if (!_webView2Available)
            {
                RecordDroppedTerminalOutput(data.Length);
                TerminalCriticalTrace.LogStage(
                    "TerminalControl.WriteVisibleOutput.RendererUnavailableDrop",
                    new Dictionary<string, object?>
                    {
                        ["terminalSessionGeneration"] = generation,
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["source"] = source,
                        ["outputCharacterLength"] = data.Length,
                        ["contentOmitted"] = true
                    });
                return false;
            }

            var barrierCapture = _resizeOutputBarrier.Capture(
                _rendererInstanceGeneration,
                generation,
                source,
                data);
            if (barrierCapture.Status == TerminalResizeBarrierCaptureStatus.Buffered)
            {
                TerminalCriticalTrace.LogStage(
                    "ResizeTransaction.OutputBuffered",
                    new Dictionary<string, object?>
                    {
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["terminalSessionGeneration"] = generation,
                        ["source"] = source,
                        ["outputCharacterLength"] = data.Length,
                        ["bufferedCharacters"] = barrierCapture.TotalBufferedCharacters,
                        ["contentOmitted"] = true
                    });
                return true;
            }

            if (barrierCapture.Status == TerminalResizeBarrierCaptureStatus.BoundedLimitExceeded)
            {
                TerminalCriticalTrace.LogStage(
                    "ResizeOutputBarrierLimitExceeded",
                    new Dictionary<string, object?>
                    {
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["terminalSessionGeneration"] = generation,
                        ["bufferedCharacters"] = barrierCapture.TotalBufferedCharacters,
                        ["contentOmitted"] = true
                    });
                AppLogger.Error(
                    "Terminal",
                    $"Resize output barrier exceeded its bounded policy. SessionGeneration={generation}, Length={data.Length}, BufferedCharacters={barrierCapture.TotalBufferedCharacters}, Source={source}, ContentOmitted=True.");
                DeveloperDiagnostics.LogError(
                    "Terminal",
                    "Resize output barrier exceeded its bounded policy; cancelling the transient resize without retiring the renderer.",
                    new Dictionary<string, object?>
                    {
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["terminalSessionGeneration"] = generation,
                        ["source"] = source,
                        ["outputCharacterLength"] = data.Length,
                        ["bufferedCharacters"] = barrierCapture.TotalBufferedCharacters,
                        ["contentOmitted"] = true
                    });
                var cancelled = CancelResizeTransaction("buffer-limit-exceeded");
                RequeueCancelledResizeOutput(cancelled, generation);
                var currentChunkAccepted = EnqueueVisibleOutputAfterResizeCancellation(generation, data);
                RequestOutputFlush(scheduleFlush: true);
                return currentChunkAccepted;
            }

            if (!_isReady && !_firstOutputQueuedLogged)
            {
                _firstOutputQueuedLogged = true;
                AppLogger.Info("Terminal", $"Queued terminal output before xterm.js was ready. Length={data.Length}, Source={source}.");
                DeveloperDiagnostics.LogInfo(
                    "Terminal",
                    "First terminal output observed before xterm.js was ready.",
                    new Dictionary<string, object?>
                    {
                        ["length"] = data.Length,
                        ["source"] = source,
                        ["vtControlSummary"] = SummarizeVtControls(data)
                    });
            }

            var flowEnqueueStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            var enqueueResult = _outputFlowController.Enqueue(generation, data);
            TerminalCriticalTrace.RecordTiming("TerminalFlowEnqueue", flowEnqueueStartedAt,
                generation, _rendererInstanceGeneration);
            ResizeForensicsTrace.Record(
                "BridgeEnqueue",
                generation,
                data,
                parentSequence: null,
                resizeGeneration: _terminalResizePolicy.ResizeGeneration,
                rendererGeneration: _rendererInstanceGeneration,
                file: "bridge-fingerprints.jsonl");
            TerminalOutputCorrelationTrace.Record(
                "TerminalBridgeEnqueued",
                generation,
                data,
                pendingCharacters: enqueueResult.PendingCharacters);
            if (TerminalCriticalTrace.IsVerboseEnabled)
                TerminalCriticalTrace.LogStage(
                    "TerminalOutputFlowController.Enqueue.Result",
                    new Dictionary<string, object?>
                    {
                        ["terminalSessionGeneration"] = generation,
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["source"] = source,
                        ["outputCharacterLength"] = data.Length,
                        ["scheduleFlush"] = enqueueResult.ScheduleFlush,
                        ["acceptedCharacters"] = enqueueResult.AcceptedCharacters,
                        ["droppedCharacters"] = enqueueResult.DroppedCharacters,
                        ["pendingCharacters"] = enqueueResult.PendingCharacters,
                        ["rejectedStaleCharacters"] = enqueueResult.RejectedStaleCharacters,
                        ["contentOmitted"] = true
                    });
            if (enqueueResult.RejectedStaleCharacters > 0)
            {
                DeveloperDiagnostics.LogDebug("Terminal", "Stale terminal output was rejected before WebView dispatch.", new Dictionary<string, object?>
                {
                    ["sessionGeneration"] = generation,
                    ["length"] = enqueueResult.RejectedStaleCharacters,
                    ["contentOmitted"] = true
                });
                return false;
            }
            if (enqueueResult.DroppedCharacters > 0)
            {
                RecordDroppedTerminalOutput(enqueueResult.DroppedCharacters);
                return false;
            }

            if (enqueueResult.AcceptedCharacters == data.Length)
            {
                _persistentOutputHistory.Append(generation, data);
            }

            if (_isReady && !_firstOutputPostedLogged)
            {
                _firstOutputPostedLogged = true;
                AppLogger.Info("Terminal", $"Posting first terminal output chunk to xterm.js. Length={data.Length}.");
                DeveloperDiagnostics.LogInfo(
                    "Terminal",
                    "First terminal output chunk posted to xterm.js.",
                    new Dictionary<string, object?>
                    {
                        ["length"] = data.Length,
                        ["vtControlSummary"] = SummarizeVtControls(data)
                    });
            }

            if (_firstInputObservedForDiagnostics && !_firstOutputAfterInputLogged)
            {
                _firstOutputAfterInputLogged = true;
                DeveloperDiagnostics.LogInfo(
                    "Terminal",
                    "First terminal output after the first xterm input was observed.",
                    new Dictionary<string, object?>
                    {
                        ["length"] = data.Length,
                        ["vtControlSummary"] = SummarizeVtControls(data),
                        ["contentOmitted"] = true
                    });
            }

            RequestOutputFlush(enqueueResult.ScheduleFlush);
            TerminalCriticalTrace.LogStage(
                "TerminalControl.WriteVisibleOutput.End",
                new Dictionary<string, object?>
                {
                    ["terminalSessionGeneration"] = generation,
                    ["rendererGeneration"] = _rendererInstanceGeneration,
                    ["source"] = source,
                    ["outputCharacterLength"] = data.Length,
                    ["scheduleFlush"] = enqueueResult.ScheduleFlush,
                    ["contentOmitted"] = true
                });
            return enqueueResult.AcceptedCharacters == data.Length;
        }

        /// <summary>Clears the xterm.js terminal display and returns keyboard focus to it.</summary>
        public void Clear()
        {
            if (!_webView2Available) return;
            DeveloperDiagnostics.LogUserAction("Terminal", "TerminalClearRequested", "Terminal clear requested.");
            PostToWebView("clear", string.Empty);
        }

        /// <summary>
        /// Restores the visible xterm cursor and repaints the terminal after a command
        /// completes, without changing WPF or browser keyboard focus.
        /// </summary>
        public void NormalizeInteractiveState()
        {
            if (!_webView2Available) return;
            DeveloperDiagnostics.LogInfo(
                "Terminal",
                "Terminal interactive display normalization requested without changing focus.");
            PostToWebView("normalize_interactive_state", string.Empty);
        }

        /// <summary>
        /// Reconciles xterm.js with a PowerShell/ConPTY clear without resetting
        /// the session or removing the terminal's scrollback buffer.
        /// </summary>
        public void ReconcileAuthoritativeClear()
        {
            if (!_webView2Available) return;
            DeveloperDiagnostics.LogInfo(
                "Terminal",
                "Reconciling xterm viewport after an authoritative PowerShell clear.",
                new Dictionary<string, object?>
                {
                    ["preservesSession"] = true,
                    ["preservesScrollback"] = true,
                    ["contentOmitted"] = true
                });
            PostToWebView("reconcile_authoritative_clear", string.Empty);
        }

        public async Task ClearNativeRemoteAsync(Guid requestId, Func<CancellationToken, Task<bool>> requestNative)
        {
            if (!_webView2Available || _nativeClearRendered is not null)
                throw new InvalidOperationException("The terminal renderer is unavailable or busy.");

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var rendered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _nativeClearRequest = requestId;
            _nativeClearRendered = rendered;
            try
            {
                if (!TryGetCoreWebView2("NativeClear", out var coreWebView2) ||
                    await coreWebView2.ExecuteScriptAsync(
                        $"window.__ps7ScriptDeskArmNativeClear && window.__ps7ScriptDeskArmNativeClear('{requestId:N}')").ConfigureAwait(true) != "true")
                    throw new InvalidOperationException("The terminal renderer could not arm native clear.");
                if (!await requestNative(timeout.Token).ConfigureAwait(true))
                    throw new InvalidOperationException("Native ClearScreen was not admitted.");
                if (!await rendered.Task.WaitAsync(timeout.Token).ConfigureAwait(true))
                    throw new InvalidOperationException("The terminal could not remove scrollback.");
            }
            finally
            {
                _nativeClearRequest = Guid.Empty;
                _nativeClearRendered = null;
                if (TryGetCoreWebView2("NativeClearDisarm", out var currentCore))
                {
                    try { await currentCore.ExecuteScriptAsync("window.__ps7ScriptDeskArmNativeClear && window.__ps7ScriptDeskArmNativeClear(null)").ConfigureAwait(true); }
                    catch (Exception ex) when (IsWebView2LifecycleException(ex)) { RetireWebView2Renderer("NativeClearDisarm", ex); }
                    catch (Exception ex)
                    {
                        DeveloperDiagnostics.LogException("Terminal", ex, "Native clear disarm failed.",
                            new Dictionary<string, object?> { ["contentOmitted"] = true });
                    }
                }
            }
        }

        /// <summary>Focuses the xterm.js terminal so keystrokes are captured immediately.</summary>
        public void FocusTerminal()
        {
            if (!_webView2Available) return;
            DeveloperDiagnostics.LogUserAction("Terminal", "TerminalFocusRequested", "Terminal focus requested.");
            ActivateTerminalHost("FocusTerminal");
        }

        /// <summary>Requests a bounded renderer snapshot at an authoritative backend prompt boundary.</summary>
        public void ObservePromptBoundary(int generation)
        {
            if (!_webView2Available)
            {
                return;
            }

            void Send()
            {
                if (!TryGetCoreWebView2("ObservePromptBoundary", out var coreWebView2))
                {
                    return;
                }

                try
                {
                    coreWebView2.PostWebMessageAsString(
                        TerminalWebMessageSerializer.SerializePromptBoundary(generation));
                }
                catch (Exception ex) when (IsWebView2LifecycleException(ex))
                {
                    RetireWebView2Renderer("ObservePromptBoundary", ex);
                }
                catch (Exception ex)
                {
                    DeveloperDiagnostics.LogException(
                        "Terminal",
                        ex,
                        "Posting prompt-boundary screen-state request failed.",
                        new Dictionary<string, object?>
                        {
                            ["generation"] = generation,
                            ["contentOmitted"] = true
                        });
                }
            }

            if (Dispatcher.CheckAccess()) Send();
            else Dispatcher.BeginInvoke(Send);
        }

        /// <summary>
        /// Focuses the WPF host, WebView2, and the live xterm helper textarea, then
        /// verifies the browser-side active element. The caller owns session-generation
        /// validation; the generation is recorded only as safe diagnostic metadata here.
        /// </summary>
        public Task<TerminalFocusRestoreResult> RestoreTerminalFocusAsync(
            int generation,
            CancellationToken cancellationToken = default)
        {
            if (Dispatcher.CheckAccess())
            {
                return RestoreTerminalFocusCoreAsync(generation, cancellationToken);
            }

            return Dispatcher.InvokeAsync(
                    () => RestoreTerminalFocusCoreAsync(generation, cancellationToken),
                    DispatcherPriority.Input)
                .Task
                .Unwrap();
        }

        /// <summary>Updates the xterm.js colour theme to match the active application theme.</summary>
        public void ApplyAppTheme(string themeName)
        {
            PostToWebView("settheme", themeName);
        }

        // ── Private helpers ───────────────────────────────────────────────────────

        private async Task<TerminalFocusRestoreResult> RestoreTerminalFocusCoreAsync(
            int generation,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_webView2Available ||
                !_isReady ||
                !TryGetCurrentRenderer(out var renderer, out var lifecycle) ||
                !TryGetCoreWebView2("RestoreTerminalFocus", out var coreWebView2, renderer, lifecycle))
            {
                AppLogger.Info("Terminal", $"Skipped verified terminal focus because the WebView2 renderer is not ready. Generation={generation}, RendererReady={_isReady}.");
                return new TerminalFocusRestoreResult(false, false, false, false, null, "renderer-not-ready");
            }

            bool wpfHostFocused;
            bool webViewFocused;
            try
            {
                wpfHostFocused = renderer.Focus();
                webViewFocused = renderer.IsKeyboardFocused || renderer.IsKeyboardFocusWithin;
            }
            catch (Exception ex) when (IsWebView2LifecycleException(ex))
            {
                RetireWebView2Renderer("RestoreTerminalFocusWpfFocus", ex, renderer, lifecycle);
                return new TerminalFocusRestoreResult(false, false, false, false, null, "renderer-lifecycle-fault");
            }

            AppLogger.Debug(
                "Terminal",
                $"Verified terminal focus requested. Generation={generation}, WpfHostFocusResult={wpfHostFocused}, WebViewFocused={webViewFocused}.");
            DeveloperDiagnostics.LogUiThreadDispatch(
                "Terminal",
                "VerifiedTerminalFocus",
                "Requested WPF and WebView2 terminal focus before browser-side xterm verification.",
                Dispatcher.CheckAccess(),
                new Dictionary<string, object?>
                {
                    ["generation"] = generation,
                    ["wpfHostFocusResult"] = wpfHostFocused,
                    ["webViewFocused"] = webViewFocused
                });

            if (!wpfHostFocused || !webViewFocused)
            {
                return new TerminalFocusRestoreResult(
                    wpfHostFocused,
                    webViewFocused,
                    false,
                    false,
                    null,
                    "webview-focus-failed");
            }

            try
            {
                const string focusScript = "window.__ps7ScriptDeskFocusTerminal ? window.__ps7ScriptDeskFocusTerminal() : ({ terminalAvailable: false, inputActive: false, activeElement: '', failureReason: 'focus-bridge-unavailable' });";
                var scriptResult = await coreWebView2.ExecuteScriptAsync(focusScript).ConfigureAwait(true);
                cancellationToken.ThrowIfCancellationRequested();
                using var resultDocument = JsonDocument.Parse(scriptResult);
                var root = resultDocument.RootElement;
                var terminalAvailable = root.TryGetProperty("terminalAvailable", out var terminalAvailableProperty) &&
                                        terminalAvailableProperty.ValueKind == JsonValueKind.True;
                var inputActive = root.TryGetProperty("inputActive", out var inputActiveProperty) &&
                                  inputActiveProperty.ValueKind == JsonValueKind.True;
                var activeElement = root.TryGetProperty("activeElement", out var activeElementProperty)
                    ? activeElementProperty.GetString()
                    : null;
                var failureReason = root.TryGetProperty("failureReason", out var failureReasonProperty)
                    ? failureReasonProperty.GetString()
                    : null;
                var browserFocusCommandExecuted = terminalAvailable;

                AppLogger.Info(
                    "Terminal",
                    $"Verified browser xterm focus result. Generation={generation}, BrowserFocusCommandExecuted={browserFocusCommandExecuted}, XtermInputActive={inputActive}, ActiveElement={activeElement ?? "(none)"}.");
                DeveloperDiagnostics.LogDecision(
                    "Terminal",
                    "VerifiedTerminalFocus",
                    "Browser-side xterm focus command completed.",
                    inputActive ? "InputActive" : "InputInactive",
                    new Dictionary<string, object?>
                    {
                        ["generation"] = generation,
                        ["browserFocusCommandExecuted"] = browserFocusCommandExecuted,
                        ["xtermInputActive"] = inputActive,
                        ["activeElement"] = activeElement,
                        ["failureReason"] = failureReason
                    });
                return new TerminalFocusRestoreResult(
                    wpfHostFocused,
                    webViewFocused,
                    browserFocusCommandExecuted,
                    inputActive,
                    activeElement,
                    failureReason);
            }
            catch (Exception ex) when (IsWebView2LifecycleException(ex))
            {
                RetireWebView2Renderer("RestoreTerminalFocusBrowserScript", ex, renderer, lifecycle);
                return new TerminalFocusRestoreResult(
                    wpfHostFocused,
                    webViewFocused,
                    false,
                    false,
                    null,
                    "renderer-lifecycle-fault");
            }
            catch (Exception ex)
            {
                AppLogger.Warning("Terminal", $"Verified browser xterm focus failed. Generation={generation}, ExceptionType={ex.GetType().Name}.");
                DeveloperDiagnostics.LogException(
                    "Terminal",
                    ex,
                    "Browser-side xterm focus verification failed.",
                    new Dictionary<string, object?> { ["generation"] = generation });
                return new TerminalFocusRestoreResult(
                    wpfHostFocused,
                    webViewFocused,
                    false,
                    false,
                    null,
                    "browser-focus-exception");
            }
        }

        private void RequestOutputFlush(bool scheduleFlush)
        {
            if (!scheduleFlush)
            {
                return;
            }

            TerminalCriticalTrace.LogStage(
                "TerminalControl.RequestOutputFlush.Scheduled",
                new Dictionary<string, object?>
                {
                    ["rendererGeneration"] = _rendererInstanceGeneration,
                    ["terminalSessionGeneration"] = _outputFlowController.ActiveGeneration
                });
            Dispatcher.BeginInvoke(
                new Action(FlushPendingOutputToWebView),
                System.Windows.Threading.DispatcherPriority.Background);
        }

        private RendererOutputDiagnostics CreateRendererOutputDiagnostics(TerminalOutputBatch outputBatch)
        {
            var resizeGeneration = _lastResizeCommitAcknowledgedGeneration;
            var elapsed = resizeGeneration > 0
                ? DateTimeOffset.UtcNow - _lastResizeCommitAcknowledgedUtc
                : TimeSpan.MaxValue;
            var resizeAdjacent = resizeGeneration > 0 &&
                elapsed >= TimeSpan.Zero &&
                elapsed <= ResizeAdjacentOutputTraceWindow;
            var elapsedMilliseconds = resizeAdjacent ? elapsed.TotalMilliseconds : -1;
            var controlSummary = TerminalOutputControlClassifier
                .Summarize(outputBatch.Data)
                .ToDiagnosticString();

            return new RendererOutputDiagnostics(
                resizeAdjacent,
                resizeGeneration,
                elapsedMilliseconds,
                _lastResizeCommitAcknowledgedColumns,
                _lastResizeCommitAcknowledgedRows,
                controlSummary);
        }

        private void FlushPendingOutputToWebView()
        {
            TerminalCriticalTrace.LogStage(
                "TerminalControl.FlushPendingOutputToWebView.Begin",
                new Dictionary<string, object?>
                {
                    ["rendererGeneration"] = _rendererInstanceGeneration,
                    ["terminalSessionGeneration"] = _outputFlowController.ActiveGeneration
                });
            ReportDroppedTerminalOutputIfNeeded();
            if (_resizeOutputBarrier.IsActive)
            {
                TerminalCriticalTrace.LogStage(
                    "ResizeTransaction.RendererDeliveryBlocked",
                    new Dictionary<string, object?>
                    {
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["terminalSessionGeneration"] = _outputFlowController.ActiveGeneration,
                        ["contentOmitted"] = true
                    });
                return;
            }

            var batch = _outputFlowController.TryBeginDelivery();
            if (batch is not { } outputBatch)
            {
                if (TerminalCriticalTrace.IsVerboseEnabled)
                    TerminalCriticalTrace.LogStage(
                        "TerminalOutputFlowController.TryBeginDelivery.Empty",
                        new Dictionary<string, object?>
                        {
                            ["rendererGeneration"] = _rendererInstanceGeneration,
                            ["terminalSessionGeneration"] = _outputFlowController.ActiveGeneration
                        });
                return;
            }

            if (_rendererReadyReplayPending)
            {
                _rendererReadyReplayPending = false;
                TerminalStartupTrace.Write("REPLAY_OUTPUT", $"sequence={outputBatch.Sequence}; chars={outputBatch.Data.Length}; contentOmitted=true");
            }

            if (TerminalCriticalTrace.IsVerboseEnabled)
                TerminalCriticalTrace.LogStage(
                    "TerminalOutputFlowController.TryBeginDelivery.Batch",
                    new Dictionary<string, object?>
                    {
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["terminalSessionGeneration"] = outputBatch.Generation,
                        ["outputSequence"] = outputBatch.Sequence,
                        ["outputCharacterLength"] = outputBatch.Data.Length,
                        ["contentOmitted"] = true
                    });
            if (!TryGetCoreWebView2("FlushPendingOutput", out var coreWebView2))
            {
                RecordDroppedTerminalOutput(
                    _outputFlowController.DiscardInFlight(outputBatch.Generation, outputBatch.Sequence));
                ReportDroppedTerminalOutputIfNeeded();
                TerminalCriticalTrace.LogStage(
                    "TerminalControl.FlushPendingOutputToWebView.NoCoreWebView2",
                    new Dictionary<string, object?>
                    {
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["terminalSessionGeneration"] = outputBatch.Generation,
                        ["outputSequence"] = outputBatch.Sequence,
                        ["outputCharacterLength"] = outputBatch.Data.Length,
                        ["contentOmitted"] = true
                    });
                return;
            }

            try
            {
                var submissionId = System.Threading.Interlocked.Increment(ref _nextOutputSubmissionId);
                var outputDiagnostics = CreateRendererOutputDiagnostics(outputBatch);
                var webViewPostStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                coreWebView2.PostWebMessageAsString(
                    TerminalWebMessageSerializer.SerializeOutput(
                        outputBatch.Generation,
                        outputBatch.Sequence,
                        outputBatch.Data,
                        _rendererInstanceGeneration,
                        submissionId,
                        outputDiagnostics.ResizeAdjacent,
                        outputDiagnostics.ResizeGeneration,
                        outputDiagnostics.ResizeElapsedMilliseconds,
                        outputDiagnostics.ControlSummary,
                        TerminalScreenStateDiagnostics.ContainsInterruptMarker(outputBatch.Data)));
                _lastOutputPostTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                _lastOutputPostSequence = outputBatch.Sequence;
                _lastOutputPostGeneration = outputBatch.Generation;
                _lastOutputPostRendererGeneration = _rendererInstanceGeneration;
                _outputAcknowledgmentTimer.Start();
                TerminalCriticalTrace.RecordTiming("WebViewOutputPost", webViewPostStartedAt,
                    outputBatch.Generation, _rendererInstanceGeneration, outputBatch.Sequence);

                ResizeForensicsTrace.Record(
                    "BridgeDispatch",
                    outputBatch.Generation,
                    outputBatch.Data,
                    submissionId: submissionId,
                    resizeGeneration: outputDiagnostics.ResizeGeneration,
                    rendererGeneration: _rendererInstanceGeneration,
                    cols: outputDiagnostics.ResizeColumns,
                    rows: outputDiagnostics.ResizeRows,
                    file: "bridge-fingerprints.jsonl");
                TerminalOutputCorrelationTrace.Record(
                    "WebView2OutputSubmitted",
                    outputBatch.Generation,
                    outputBatch.Data,
                    rendererSequence: outputBatch.Sequence);
                if (TerminalCriticalTrace.IsVerboseEnabled)
                    TerminalCriticalTrace.LogStage(
                        "TerminalControl.WebView2.PostOutput",
                        new Dictionary<string, object?>
                        {
                            ["submissionId"] = submissionId,
                            ["rendererGeneration"] = _rendererInstanceGeneration,
                            ["terminalSessionGeneration"] = outputBatch.Generation,
                            ["outputSequence"] = outputBatch.Sequence,
                            ["outputCharacterLength"] = outputBatch.Data.Length,
                            ["resizeAdjacent"] = outputDiagnostics.ResizeAdjacent,
                            ["resizeGeneration"] = outputDiagnostics.ResizeGeneration,
                            ["resizeElapsedMilliseconds"] = outputDiagnostics.ResizeElapsedMilliseconds,
                            ["resizeColumns"] = outputDiagnostics.ResizeColumns,
                            ["resizeRows"] = outputDiagnostics.ResizeRows,
                            ["visibleControlSummary"] = outputDiagnostics.ControlSummary,
                            ["contentOmitted"] = true
                        });
                DeveloperDiagnostics.LogDebug(
                    "Terminal",
                    "Submitted terminal output batch to xterm.js.",
                    new Dictionary<string, object?>
                    {
                        ["submissionId"] = submissionId,
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["sessionGeneration"] = outputBatch.Generation,
                        ["length"] = outputBatch.Data.Length,
                        ["source"] = "ConPTY",
                        ["replayOrRecovery"] = false,
                        ["containsCR"] = outputBatch.Data.Contains('\r'),
                        ["containsLF"] = outputBatch.Data.Contains('\n'),
                        ["resizeGeneration"] = _terminalResizePolicy.ResizeGeneration,
                        ["resizeAdjacent"] = outputDiagnostics.ResizeAdjacent,
                        ["resizeAdjacentGeneration"] = outputDiagnostics.ResizeGeneration,
                        ["resizeElapsedMilliseconds"] = outputDiagnostics.ResizeElapsedMilliseconds,
                        ["resizeColumns"] = outputDiagnostics.ResizeColumns,
                        ["resizeRows"] = outputDiagnostics.ResizeRows,
                        ["visibleControlSummary"] = outputDiagnostics.ControlSummary,
                        ["resizeCausedSubmission"] = false,
                        ["contentOmitted"] = true
                    });
            }
            catch (Exception ex) when (IsWebView2LifecycleException(ex))
            {
                TerminalCriticalTrace.LogException(
                    "TerminalControl.WebView2.PostOutputLifecycleException",
                    ex,
                    new Dictionary<string, object?>
                    {
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["terminalSessionGeneration"] = outputBatch.Generation,
                        ["outputSequence"] = outputBatch.Sequence,
                        ["outputCharacterLength"] = outputBatch.Data.Length,
                        ["contentOmitted"] = true
                    });
                RetireWebView2Renderer("FlushPendingOutput", ex);
                RecordDroppedTerminalOutput(
                    _outputFlowController.DiscardInFlight(outputBatch.Generation, outputBatch.Sequence));
                ReportDroppedTerminalOutputIfNeeded();
            }
            catch (Exception ex)
            {
                RecordDroppedTerminalOutput(
                    _outputFlowController.DiscardInFlight(outputBatch.Generation, outputBatch.Sequence));
                ReportDroppedTerminalOutputIfNeeded();
                TerminalCriticalTrace.LogException(
                    "TerminalControl.WebView2.PostOutputException",
                    ex,
                    new Dictionary<string, object?>
                    {
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["terminalSessionGeneration"] = outputBatch.Generation,
                        ["outputSequence"] = outputBatch.Sequence,
                        ["outputCharacterLength"] = outputBatch.Data.Length,
                        ["contentOmitted"] = true
                    });
                System.Diagnostics.Debug.WriteLine(
                    $"[TerminalControl] PostWebMessageAsString failed: {ex.Message}");
                DeveloperDiagnostics.LogException(
                    "Terminal",
                    ex,
                    "Posting terminal output batch to WebView2 failed.",
                    new Dictionary<string, object?>
                    {
                        ["generation"] = outputBatch.Generation,
                        ["sequence"] = outputBatch.Sequence,
                        ["length"] = outputBatch.Data.Length,
                        ["contentOmitted"] = true
                    });
            }
        }

        private void RecordDroppedTerminalOutput(int characterCount)
        {
            if (characterCount <= 0)
            {
                return;
            }

            System.Threading.Interlocked.Add(ref _droppedOutputCharacters, characterCount);
        }

        private static void ReportDiscardedTerminalOutput(
            TerminalOutputGenerationInvalidationResult result,
            string reason)
        {
            if (result.DiscardedCharacters <= 0)
            {
                return;
            }

            AppLogger.Info("Terminal", $"Discarded queued terminal output during generation transition. Reason={reason}, SessionGeneration={result.Generation}, Length={result.DiscardedCharacters}, ContentOmitted=True.");
            DeveloperDiagnostics.LogInfo("Terminal", "Queued terminal output discarded during generation transition.", new Dictionary<string, object?>
            {
                ["reason"] = reason,
                ["sessionGeneration"] = result.Generation,
                ["length"] = result.DiscardedCharacters,
                ["contentOmitted"] = true
            });
        }

        private void ReportDroppedTerminalOutputIfNeeded()
        {
            var totalDroppedCharacters = System.Threading.Interlocked.Read(ref _droppedOutputCharacters);
            var previouslyReported = System.Threading.Interlocked.Exchange(
                ref _reportedDroppedOutputCharacters,
                totalDroppedCharacters);
            var newlyDroppedCharacters = totalDroppedCharacters - previouslyReported;
            if (newlyDroppedCharacters <= 0)
            {
                return;
            }

            AppLogger.Warning(
                "Terminal",
                $"Terminal renderer output was dropped under bounded flow control. NewlyDroppedCharacters={newlyDroppedCharacters}, TotalDroppedCharacters={totalDroppedCharacters}, ContentOmitted=True.");
            DeveloperDiagnostics.LogInfo(
                "Terminal",
                "Terminal renderer output was dropped under the bounded flow-control policy.",
                new Dictionary<string, object?>
                {
                    ["newlyDroppedCharacters"] = newlyDroppedCharacters,
                    ["totalDroppedCharacters"] = totalDroppedCharacters,
                    ["contentOmitted"] = true
                });
        }

        private void PostToWebView(string type, string data)
        {
            if (!_webView2Available) return;

            void Send()
            {
                if (!TryGetCoreWebView2($"PostToWebView:{type}", out var coreWebView2))
                {
                    return;
                }

                try
                {
                    if (DeveloperDiagnostics.IsEnabled && DeveloperDiagnostics.IsVerboseTerminalEnabled())
                    {
                        DeveloperDiagnostics.LogDebug(
                            "Terminal",
                            $"Posting host message to terminal. Type={type}.",
                            new Dictionary<string, object?>(DeveloperDiagnostics.CreatePrivateTextMetadata(data))
                            {
                                ["type"] = type
                            });
                    }
                    var msg = TerminalWebMessageSerializer.Serialize(type, data);
                    coreWebView2.PostWebMessageAsString(msg);
                }
                catch (Exception ex) when (IsWebView2LifecycleException(ex))
                {
                    RetireWebView2Renderer($"PostToWebView:{type}", ex);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[TerminalControl] PostWebMessageAsString failed: {ex.Message}");
                    DeveloperDiagnostics.LogException("Terminal", ex, "Posting host message to WebView2 terminal failed.", new Dictionary<string, object?> { ["type"] = type });
                }
            }

            if (Dispatcher.CheckAccess())
                Send();
            else
                Dispatcher.BeginInvoke(Send);
        }

        private void PostResizeCommitToWebView(
            TerminalResizeDecision resizeDecision,
            int terminalSessionGeneration)
        {
            if (!_webView2Available)
            {
                return;
            }

            void Send()
            {
                if (!TryGetCoreWebView2("PostResizeCommitToWebView", out var coreWebView2))
                {
                    return;
                }

                try
                {
                    coreWebView2.PostWebMessageAsString(
                        TerminalWebMessageSerializer.SerializeResizeCommit(
                            _rendererInstanceGeneration,
                            terminalSessionGeneration,
                            resizeDecision.ResizeGeneration,
                            resizeDecision.Columns,
                            resizeDecision.Rows));
                    TerminalCriticalTrace.LogStage(
                        "ResizeCommit.Posted",
                        new Dictionary<string, object?>
                        {
                            ["resizeGeneration"] = resizeDecision.ResizeGeneration,
                            ["rendererGeneration"] = _rendererInstanceGeneration,
                            ["terminalSessionGeneration"] = terminalSessionGeneration,
                            ["committedColumns"] = resizeDecision.Columns,
                            ["committedRows"] = resizeDecision.Rows,
                            ["outputSubmissionOccurred"] = false,
                            ["contentOmitted"] = true
                        });
                    DeveloperDiagnostics.LogInfo(
                        "Terminal",
                        "Resize commit posted to the browser renderer.",
                        new Dictionary<string, object?>
                        {
                            ["resizeGeneration"] = resizeDecision.ResizeGeneration,
                            ["rendererGeneration"] = _rendererInstanceGeneration,
                            ["terminalSessionGeneration"] = terminalSessionGeneration,
                            ["cols"] = resizeDecision.Columns,
                            ["rows"] = resizeDecision.Rows,
                            ["contentOmitted"] = true
                        });
                }
                catch (Exception ex) when (IsWebView2LifecycleException(ex))
                {
                    RetireWebView2Renderer("PostResizeCommitToWebView", ex);
                }
                catch (Exception ex)
                {
                    TerminalCriticalTrace.LogException(
                        "ResizeCommit.PostException",
                        ex,
                        new Dictionary<string, object?>
                        {
                            ["resizeGeneration"] = resizeDecision.ResizeGeneration,
                            ["rendererGeneration"] = _rendererInstanceGeneration,
                            ["terminalSessionGeneration"] = terminalSessionGeneration,
                            ["committedColumns"] = resizeDecision.Columns,
                            ["committedRows"] = resizeDecision.Rows,
                            ["contentOmitted"] = true
                        });
                    DeveloperDiagnostics.LogException(
                        "Terminal",
                        ex,
                        "Posting terminal resize commit to WebView2 failed.",
                        new Dictionary<string, object?>
                        {
                            ["resizeGeneration"] = resizeDecision.ResizeGeneration,
                            ["rendererGeneration"] = _rendererInstanceGeneration,
                            ["contentOmitted"] = true
                        });
                }
            }

            if (Dispatcher.CheckAccess())
                Send();
            else
                Dispatcher.BeginInvoke(Send);
        }

        private void LogXtermResizeTrace(JsonElement root)
        {
            var stage = GetStringProperty(root, "stage", "Xterm.ResizeTrace");
            var source = GetStringProperty(root, "source", "unknown");
            var metadata = CreateResizeTraceMetadata(root, source);
            TerminalCriticalTrace.LogStage(stage, metadata);
            DeveloperDiagnostics.LogDebug(
                "Terminal",
                $"Browser resize stage observed: {stage}.",
                metadata);
            var conceptualStage = stage switch
            {
                "Xterm.BeforeFit" => "TerminalFitBegin",
                "Xterm.AfterFit" => "TerminalFitCompleted",
                "ResizeObserver.Observed" => "TerminalViewportChanged",
                "Xterm.BeforeHostResizeCommit" => "TerminalResizeRequested",
                "Xterm.AfterHostResizeCommit" => "TerminalResizeApplied",
                "Xterm.ViewportRestored" => "TerminalViewportChanged",
                _ => null
            };
            if (conceptualStage is not null)
            {
                TerminalCriticalTrace.LogStage(conceptualStage, metadata);
            }
        }

        private void HandleResizeRequest(JsonElement root)
        {
            var cols = GetIntProperty(root, "proposedCols", GetIntProperty(root, "cols", 0));
            var rows = GetIntProperty(root, "proposedRows", GetIntProperty(root, "rows", 0));
            var source = GetStringProperty(root, "source", "unknown");
            var resizeDecision = _terminalResizePolicy.Evaluate(
                cols,
                rows,
                _rendererInstanceGeneration);
            ResizeForensicsTrace.RecordResizeEvent(
                "ResizeRequest",
                _outputFlowController.ActiveGeneration ?? 0,
                resizeDecision.ResizeGeneration,
                cols,
                rows,
                _rendererInstanceGeneration,
                GetIntProperty(root, "cursorX", 0),
                GetIntProperty(root, "cursorY", 0),
                GetIntProperty(root, "baseY", 0),
                GetIntProperty(root, "viewportY", 0));

            var metadata = CreateResizeTraceMetadata(root, source);
            metadata["resizeGeneration"] = resizeDecision.ResizeGeneration;
            metadata["rendererGeneration"] = _rendererInstanceGeneration;
            metadata["terminalSessionGeneration"] = _outputFlowController.ActiveGeneration;
            metadata["requestedColumns"] = cols;
            metadata["requestedRows"] = rows;
            metadata["accepted"] = resizeDecision.Accepted;
            metadata["reason"] = resizeDecision.Reason;
            metadata["conptyColumns"] = resizeDecision.Accepted ? resizeDecision.Columns : 0;
            metadata["conptyRows"] = resizeDecision.Accepted ? resizeDecision.Rows : 0;
            metadata["outputSubmissionOccurred"] = false;
            metadata["filterFlushOccurred"] = false;

            TerminalCriticalTrace.LogStage("ResizeMessage.Received", metadata);
            TerminalCriticalTrace.LogStage("TerminalResizeRequested", metadata);
            TerminalCriticalTrace.LogStage(
                resizeDecision.Accepted ? "ResizePolicy.Accepted" : "ResizePolicy.Rejected",
                metadata);

            AppLogger.Debug(
                "Terminal",
                $"xterm resize requested. Cols={cols}, Rows={rows}, Accepted={resizeDecision.Accepted}, Reason={resizeDecision.Reason}.");
            DeveloperDiagnostics.LogInfo(
                "Terminal",
                "xterm terminal geometry evaluated.",
                metadata);
            if (DeveloperDiagnostics.IsEnabled)
            {
                DeveloperDiagnostics.LogInfo("Terminal", "TerminalResizeDiagnosticRequest", new Dictionary<string, object?>
                {
                    ["resizeGeneration"] = resizeDecision.ResizeGeneration,
                    ["rendererGeneration"] = _rendererInstanceGeneration,
                    ["terminalSessionGeneration"] = _outputFlowController.ActiveGeneration,
                    ["requestedColumns"] = cols,
                    ["requestedRows"] = rows,
                    ["previousAcknowledgedColumns"] = _lastResizeCommitAcknowledgedColumns,
                    ["previousAcknowledgedRows"] = _lastResizeCommitAcknowledgedRows,
                    ["cursorX"] = GetIntProperty(root, "cursorX", 0),
                    ["cursorY"] = GetIntProperty(root, "cursorY", 0),
                    ["baseY"] = GetIntProperty(root, "baseY", 0),
                    ["viewportY"] = GetIntProperty(root, "viewportY", 0),
                    ["atBottom"] = GetBooleanProperty(root, "atBottom"),
                    ["policyAccepted"] = resizeDecision.Accepted,
                    ["reason"] = resizeDecision.Reason,
                    ["contentOmitted"] = true
                });
            }
            DeveloperDiagnostics.LogInfo(
                "Terminal",
                resizeDecision.Accepted ? "Resize request accepted for ConPTY transaction." : "Resize request rejected by terminal resize policy.",
                metadata);

            if (!resizeDecision.Accepted)
            {
                return;
            }

            if (_outputFlowController.ActiveGeneration is not { } terminalSessionGeneration)
            {
                TerminalCriticalTrace.LogStage(
                    "ResizeTransaction.RejectedNoSession",
                    new Dictionary<string, object?>
                    {
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["resizeGeneration"] = resizeDecision.ResizeGeneration,
                        ["requestedColumns"] = resizeDecision.Columns,
                        ["requestedRows"] = resizeDecision.Rows,
                        ["contentOmitted"] = true
                    });
                return;
            }

            if (_resizeOutputBarrier.IsActive)
            {
                _pendingResizeDecision = resizeDecision;
                TerminalCriticalTrace.LogStage(
                    "ResizeTransaction.Coalesced",
                    new Dictionary<string, object?>
                    {
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["terminalSessionGeneration"] = terminalSessionGeneration,
                        ["resizeGeneration"] = resizeDecision.ResizeGeneration,
                        ["committedColumns"] = resizeDecision.Columns,
                        ["committedRows"] = resizeDecision.Rows,
                        ["contentOmitted"] = true
                    });
                return;
            }

            if (_outputFlowController.HasOutstandingOutput)
            {
                _pendingResizeDecision = resizeDecision;
                TerminalCriticalTrace.LogStage(
                    "ResizeTransaction.DeferredUntilRendererIdle",
                    new Dictionary<string, object?>
                    {
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["terminalSessionGeneration"] = terminalSessionGeneration,
                        ["resizeGeneration"] = resizeDecision.ResizeGeneration,
                        ["committedColumns"] = resizeDecision.Columns,
                        ["committedRows"] = resizeDecision.Rows,
                        ["contentOmitted"] = true
                    });
                RequestOutputFlush(scheduleFlush: true);
                return;
            }

            StartResizeTransaction(resizeDecision, terminalSessionGeneration);
        }

        private void StartResizeTransaction(
            TerminalResizeDecision resizeDecision,
            int terminalSessionGeneration)
        {
            TerminalResizeBarrierBeginResult beginResult;
            lock (_resizeOutputIntegrationSyncRoot)
            {
                beginResult = _resizeOutputBarrier.Begin(
                    _rendererInstanceGeneration,
                    terminalSessionGeneration,
                    resizeDecision.ResizeGeneration,
                    resizeDecision.Columns,
                    resizeDecision.Rows);
            }

            if (!beginResult.Accepted)
            {
                _pendingResizeDecision = resizeDecision;
                return;
            }

            _resizeOutputBarrierTimer.Start();
            TerminalCriticalTrace.LogStage(
                "ResizeTransaction.Started",
                new Dictionary<string, object?>
                {
                    ["rendererGeneration"] = _rendererInstanceGeneration,
                    ["terminalSessionGeneration"] = terminalSessionGeneration,
                    ["resizeGeneration"] = resizeDecision.ResizeGeneration,
                    ["committedColumns"] = resizeDecision.Columns,
                    ["committedRows"] = resizeDecision.Rows,
                    ["contentOmitted"] = true
                });
            TerminalCriticalTrace.LogStage(
                "TerminalResizeBarrierBegin",
                new Dictionary<string, object?>
                {
                    ["rendererGeneration"] = _rendererInstanceGeneration,
                    ["terminalSessionGeneration"] = terminalSessionGeneration,
                    ["resizeGeneration"] = resizeDecision.ResizeGeneration,
                    ["committedColumns"] = resizeDecision.Columns,
                    ["committedRows"] = resizeDecision.Rows,
                    ["contentOmitted"] = true
                });

            try
            {
                TerminalResized?.Invoke(resizeDecision.Columns, resizeDecision.Rows);
            TerminalCriticalTrace.LogStage(
                "ResizePseudoConsole.CompletedBeforeXtermCommit",
                new Dictionary<string, object?>
                {
                    ["resizeGeneration"] = resizeDecision.ResizeGeneration,
                    ["rendererGeneration"] = _rendererInstanceGeneration,
                    ["terminalSessionGeneration"] = terminalSessionGeneration,
                    ["committedColumns"] = resizeDecision.Columns,
                    ["committedRows"] = resizeDecision.Rows,
                    ["contentOmitted"] = true
                });
                PostResizeCommitToWebView(resizeDecision, terminalSessionGeneration);
            }
            catch
            {
                CancelResizeTransaction("resize-handler-failed");
                throw;
            }
        }

        private void HandleResizeCommitAcknowledgement(JsonElement root)
        {
            if (!TryReadResizeCommitAcknowledgement(root, out var rendererGeneration, out var sessionGeneration, out var resizeGeneration, out var columns, out var rows))
            {
                TerminalCriticalTrace.LogStage(
                    "ResizeCommit.AckRejected",
                    new Dictionary<string, object?>
                    {
                        ["reason"] = "invalid-ack-payload",
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["contentOmitted"] = true
                    });
                return;
            }

            TerminalResizeBarrierAcknowledgementResult acknowledgement;
            lock (_resizeOutputIntegrationSyncRoot)
            {
                acknowledgement = _resizeOutputBarrier.Acknowledge(
                    rendererGeneration,
                    sessionGeneration,
                    resizeGeneration,
                    columns,
                    rows);
                if (acknowledgement.Accepted)
                {
                    foreach (var bufferedOutput in acknowledgement.ReleasedOutput)
                    {
                        var enqueueResult = _outputFlowController.Enqueue(
                            bufferedOutput.TerminalSessionGeneration,
                            bufferedOutput.Data);
                        if (enqueueResult.AcceptedCharacters == bufferedOutput.Data.Length)
                        {
                            _persistentOutputHistory.Append(
                                bufferedOutput.TerminalSessionGeneration,
                                bufferedOutput.Data);
                        }
                        if (enqueueResult.DroppedCharacters > 0)
                        {
                            RecordDroppedTerminalOutput(enqueueResult.DroppedCharacters);
                        }
                    }

                }
            }

            TerminalCriticalTrace.LogStage(
                acknowledgement.Accepted ? "ResizeCommit.AckAccepted" : "ResizeCommit.AckRejected",
                new Dictionary<string, object?>
                {
                    ["rendererGeneration"] = rendererGeneration,
                    ["terminalSessionGeneration"] = sessionGeneration,
                    ["resizeGeneration"] = resizeGeneration,
                    ["actualColumns"] = columns,
                    ["actualRows"] = rows,
                    ["releasedCharacters"] = acknowledgement.BufferedCharacters,
                    ["reason"] = acknowledgement.Reason,
                    ["contentOmitted"] = true
                });
            DeveloperDiagnostics.LogInfo(
                "Terminal",
                acknowledgement.Accepted ? "Resize commit acknowledgement received; output barrier evaluated." : "Resize commit acknowledgement rejected.",
                new Dictionary<string, object?>
                {
                    ["rendererGeneration"] = rendererGeneration,
                    ["terminalSessionGeneration"] = sessionGeneration,
                    ["resizeGeneration"] = resizeGeneration,
                    ["cols"] = columns,
                    ["rows"] = rows,
                    ["releasedCharacters"] = acknowledgement.BufferedCharacters,
                    ["contentOmitted"] = true
                });
            if (DeveloperDiagnostics.IsEnabled)
            {
                DeveloperDiagnostics.LogInfo("Terminal", "TerminalResizeDiagnosticRendererAcknowledgement", new Dictionary<string, object?>
                {
                    ["resizeGeneration"] = resizeGeneration,
                    ["rendererGeneration"] = rendererGeneration,
                    ["terminalSessionGeneration"] = sessionGeneration,
                    ["requestedColumns"] = columns,
                    ["requestedRows"] = rows,
                    ["resultingXtermColumns"] = columns,
                    ["resultingXtermRows"] = rows,
                    ["cursorX"] = GetIntProperty(root, "cursorX", 0),
                    ["cursorY"] = GetIntProperty(root, "cursorY", 0),
                    ["baseY"] = GetIntProperty(root, "baseY", 0),
                    ["viewportY"] = GetIntProperty(root, "viewportY", 0),
                    ["rendererAcknowledged"] = acknowledgement.Accepted,
                    ["rendererRefreshObserved"] = acknowledgement.Accepted,
                    ["alternateScreen"] = "See correlated xterm screen snapshot when available",
                    ["contentOmitted"] = true
                });
            }

            if (acknowledgement.Accepted)
            {
                TerminalCriticalTrace.LogStage(
                    "TerminalResizeBarrierCompleted",
                    new Dictionary<string, object?>
                    {
                        ["rendererGeneration"] = rendererGeneration,
                        ["terminalSessionGeneration"] = sessionGeneration,
                        ["resizeGeneration"] = resizeGeneration,
                        ["actualColumns"] = columns,
                        ["actualRows"] = rows,
                        ["releasedCharacters"] = acknowledgement.BufferedCharacters,
                        ["contentOmitted"] = true
                    });
            }

            if (!acknowledgement.Accepted)
            {
                return;
            }

            _lastResizeCommitAcknowledgedUtc = DateTimeOffset.UtcNow;
            _lastResizeCommitAcknowledgedGeneration = resizeGeneration;
            _lastResizeCommitAcknowledgedColumns = columns;
            _lastResizeCommitAcknowledgedRows = rows;
            _resizeOutputBarrierTimer.Stop();
            PulseCoordinatedOutputAvailability();
            // The release is deliberately posted after the host commit message. A queued
            // resize waits until those released bytes have also drained and been acked.
            RequestOutputFlush(scheduleFlush: true);
            TryStartPendingResizeIfRendererIdle();
        }

        private void TryStartPendingResizeIfRendererIdle()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(
                    new Action(TryStartPendingResizeIfRendererIdle),
                    DispatcherPriority.Background);
                return;
            }

            if (_resizeOutputBarrier.IsActive ||
                _pendingResizeDecision is not { } pendingDecision ||
                _outputFlowController.HasOutstandingOutput)
            {
                return;
            }

            _pendingResizeDecision = null;
            if (_outputFlowController.ActiveGeneration is not { } sessionGeneration)
            {
                return;
            }

            StartResizeTransaction(pendingDecision, sessionGeneration);
        }

        private void OnOutputAcknowledgmentTimerTick(object? sender, EventArgs e)
        {
            if (!_outputFlowController.HasInFlightBatch || _lastOutputPostTimestamp == 0)
            {
                _outputAcknowledgmentTimer.Stop();
                return;
            }

            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_lastOutputPostTimestamp);
            if (!TerminalOutputFlowController.HasAcknowledgmentTimedOut(elapsed))
            {
                return;
            }

            TerminalCriticalTrace.LogStage(
                "TerminalOutputAcknowledgmentTimeout",
                new Dictionary<string, object?>
                {
                    ["rendererGeneration"] = _rendererInstanceGeneration,
                    ["terminalSessionGeneration"] = _outputFlowController.ActiveGeneration,
                    ["elapsedMilliseconds"] = elapsed.TotalMilliseconds,
                    ["contentOmitted"] = true
                });
            DeveloperDiagnostics.LogError(
                "Terminal",
                "xterm.js did not acknowledge terminal output within the bounded recovery interval; retiring the renderer.",
                new Dictionary<string, object?>
                {
                    ["rendererGeneration"] = _rendererInstanceGeneration,
                    ["sessionGeneration"] = _outputFlowController.ActiveGeneration,
                    ["elapsedMilliseconds"] = elapsed.TotalMilliseconds,
                    ["contentOmitted"] = true
                });
            _outputAcknowledgmentTimer.Stop();
            RetireWebView2Renderer("OutputAcknowledgmentTimeout", null);
        }

        private void OnResizeOutputBarrierTimerTick(object? sender, EventArgs e)
        {
            TerminalResizeBarrierExpirationResult expiration;
            TerminalResizeBarrierCancellationResult cancelled;
            lock (_resizeOutputIntegrationSyncRoot)
            {
                expiration = _resizeOutputBarrier.Expire();
                if (!expiration.Expired)
                {
                    return;
                }

                cancelled = _resizeOutputBarrier.Cancel();
            }

            _resizeOutputBarrierTimer.Stop();
            _pendingResizeDecision = null;
            TerminalCriticalTrace.LogStage(
                "ResizeOutputBarrierTimeout",
                new Dictionary<string, object?>
                {
                    ["rendererGeneration"] = _rendererInstanceGeneration,
                    ["terminalSessionGeneration"] = _outputFlowController.ActiveGeneration,
                    ["bufferedCharacters"] = cancelled.BufferedCharacters,
                    ["bufferedChunks"] = cancelled.BufferedChunks,
                    ["contentOmitted"] = true
                });
            TerminalCriticalTrace.LogStage(
                "TerminalResizeBarrierTimeout",
                new Dictionary<string, object?>
                {
                    ["rendererGeneration"] = _rendererInstanceGeneration,
                    ["terminalSessionGeneration"] = _outputFlowController.ActiveGeneration,
                    ["bufferedCharacters"] = cancelled.BufferedCharacters,
                    ["bufferedChunks"] = cancelled.BufferedChunks,
                    ["contentOmitted"] = true
                });
            AppLogger.Error(
                "Terminal",
                $"Resize output barrier timed out before xterm.js acknowledged the exact grid. BufferedCharacters={cancelled.BufferedCharacters}, BufferedChunks={cancelled.BufferedChunks}, ContentOmitted=True.");
            DeveloperDiagnostics.LogError(
                "Terminal",
                "Resize output barrier timed out; retiring the renderer instead of releasing bytes under an unknown grid.",
                new Dictionary<string, object?>
                {
                    ["bufferedCharacters"] = cancelled.BufferedCharacters,
                    ["bufferedChunks"] = cancelled.BufferedChunks,
                    ["contentOmitted"] = true
                });
            RequeueCancelledResizeOutput(cancelled, _outputFlowController.ActiveGeneration);
            RequestOutputFlush(scheduleFlush: true);
        }

        private TerminalResizeBarrierCancellationResult CancelResizeTransaction(string reason)
        {
            TerminalResizeBarrierCancellationResult cancelled;
            lock (_resizeOutputIntegrationSyncRoot)
            {
                cancelled = _resizeOutputBarrier.Cancel();
            }

            PulseCoordinatedOutputAvailability();
            _pendingResizeDecision = null;
            if (Dispatcher.CheckAccess())
            {
                _resizeOutputBarrierTimer.Stop();
            }
            else if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                Dispatcher.BeginInvoke(
                    new Action(() => _resizeOutputBarrierTimer.Stop()),
                    DispatcherPriority.Send);
            }

            if (cancelled.BufferedCharacters > 0)
            {
                TerminalCriticalTrace.LogStage(
                    "ResizeTransaction.Cancelled",
                    new Dictionary<string, object?>
                    {
                        ["reason"] = reason,
                        ["bufferedCharacters"] = cancelled.BufferedCharacters,
                        ["bufferedChunks"] = cancelled.BufferedChunks,
                        ["contentOmitted"] = true
                    });
            }

            return cancelled;
        }

        private void RequeueCancelledResizeOutput(
            TerminalResizeBarrierCancellationResult cancelled,
            int? expectedSessionGeneration)
        {
            if (expectedSessionGeneration is not { } sessionGeneration ||
                cancelled.ReleasedOutput.Count == 0)
            {
                return;
            }

            foreach (var bufferedOutput in cancelled.ReleasedOutput)
            {
                if (bufferedOutput.TerminalSessionGeneration != sessionGeneration)
                {
                    continue;
                }

                var enqueueResult = _outputFlowController.Enqueue(
                    bufferedOutput.TerminalSessionGeneration,
                    bufferedOutput.Data);
                if (enqueueResult.AcceptedCharacters == bufferedOutput.Data.Length)
                {
                    _persistentOutputHistory.Append(
                        bufferedOutput.TerminalSessionGeneration,
                        bufferedOutput.Data);
                }
                if (enqueueResult.DroppedCharacters > 0)
                {
                    RecordDroppedTerminalOutput(enqueueResult.DroppedCharacters);
                }
            }
        }

        private bool EnqueueVisibleOutputAfterResizeCancellation(int generation, string data)
        {
            if (string.IsNullOrEmpty(data))
            {
                return true;
            }

            var enqueueResult = _outputFlowController.Enqueue(generation, data);
            if (enqueueResult.DroppedCharacters > 0)
            {
                RecordDroppedTerminalOutput(enqueueResult.DroppedCharacters);
            }
            var accepted = enqueueResult.AcceptedCharacters == data.Length;
            if (accepted)
            {
                _persistentOutputHistory.Append(generation, data);
            }
            return accepted;
        }

        private static bool TryReadResizeCommitAcknowledgement(
            JsonElement root,
            out int rendererGeneration,
            out int sessionGeneration,
            out long resizeGeneration,
            out int columns,
            out int rows)
        {
            rendererGeneration = GetIntProperty(root, "rendererGeneration", 0);
            sessionGeneration = GetIntProperty(root, "terminalSessionGeneration", 0);
            resizeGeneration = GetLongProperty(root, "resizeGeneration", 0);
            columns = GetIntProperty(root, "actualCols", 0);
            rows = GetIntProperty(root, "actualRows", 0);
            return rendererGeneration > 0 && sessionGeneration > 0 && resizeGeneration > 0 && columns > 0 && rows > 0;
        }

        private static Dictionary<string, object?> CreateResizeTraceMetadata(JsonElement root, string? source)
        {
            return new Dictionary<string, object?>
            {
                ["source"] = source ?? "unknown",
                ["cols"] = GetIntProperty(root, "cols", 0),
                ["rows"] = GetIntProperty(root, "rows", 0),
                ["cursorX"] = GetIntProperty(root, "cursorX", 0),
                ["cursorY"] = GetIntProperty(root, "cursorY", 0),
                ["baseY"] = GetIntProperty(root, "baseY", 0),
                ["viewportY"] = GetIntProperty(root, "viewportY", 0),
                ["absoluteCursorY"] = GetIntProperty(root, "absoluteCursorY", 0),
                ["scrollbackLength"] = GetIntProperty(root, "scrollbackLength", 0),
                ["scrollback"] = GetIntProperty(root, "scrollback", 0),
                ["alternateBuffer"] = GetBooleanProperty(root, "alternateBuffer"),
                ["clientWidth"] = GetIntProperty(root, "clientWidth", 0),
                ["clientHeight"] = GetIntProperty(root, "clientHeight", 0),
                ["canvasWidth"] = GetIntProperty(root, "canvasWidth", 0),
                ["canvasHeight"] = GetIntProperty(root, "canvasHeight", 0),
                ["viewportAnchorAtBottom"] = GetBooleanProperty(root, "viewportAnchorAtBottom"),
                ["viewportAnchorDistanceFromBottom"] = GetIntProperty(root, "viewportAnchorDistanceFromBottom", 0),
                ["viewportRestoreTarget"] = GetIntProperty(root, "viewportRestoreTarget", 0),
                ["proposedColumns"] = GetIntProperty(root, "proposedCols", 0),
                ["proposedRows"] = GetIntProperty(root, "proposedRows", 0),
                ["reportedColumns"] = GetIntProperty(root, "reportedCols", 0),
                ["reportedRows"] = GetIntProperty(root, "reportedRows", 0),
                ["committedColumns"] = GetIntProperty(root, "committedCols", 0),
                ["committedRows"] = GetIntProperty(root, "committedRows", 0),
                ["messageRendererGeneration"] = GetIntProperty(root, "rendererGeneration", 0),
                ["messageResizeGeneration"] = GetLongProperty(root, "resizeGeneration", 0),
                ["fitCommitted"] = GetBooleanProperty(root, "fitCommitted"),
                ["hostResizeCommit"] = GetBooleanProperty(root, "hostResizeCommit"),
                ["contentOmitted"] = true
            };
        }

        private void LogXtermOutputCursorTrace(JsonElement root)
        {
            var metadata = new Dictionary<string, object?>
            {
                ["stage"] = GetStringProperty(root, "stage", "unknown"),
                ["source"] = GetStringProperty(root, "source", "unknown"),
                ["rendererGeneration"] = GetIntProperty(root, "rendererGeneration", 0),
                ["terminalSessionGeneration"] = GetIntProperty(root, "terminalSessionGeneration", 0),
                ["outputSequence"] = GetLongProperty(root, "outputSequence", 0),
                ["submissionId"] = GetLongProperty(root, "submissionId", 0),
                ["resizeAdjacent"] = GetBooleanProperty(root, "resizeAdjacent"),
                ["resizeGeneration"] = GetLongProperty(root, "resizeGeneration", 0),
                ["resizeElapsedMilliseconds"] = GetDoubleProperty(root, "resizeElapsedMilliseconds", -1),
                ["outputCharacterLength"] = GetIntProperty(root, "outputCharacterLength", 0),
                ["hostControlSummary"] = GetStringProperty(root, "hostControlSummary", string.Empty),
                ["classificationSummary"] = GetStringProperty(root, "classificationSummary", string.Empty),
                ["carriageReturnCount"] = GetIntProperty(root, "carriageReturnCount", 0),
                ["lineFeedCount"] = GetIntProperty(root, "lineFeedCount", 0),
                ["carriageReturnLineFeedPairCount"] = GetIntProperty(root, "carriageReturnLineFeedPairCount", 0),
                ["escapeCount"] = GetIntProperty(root, "escapeCount", 0),
                ["csiCount"] = GetIntProperty(root, "csiCount", 0),
                ["csiCursorUpCount"] = GetIntProperty(root, "csiCursorUpCount", 0),
                ["csiCursorDownCount"] = GetIntProperty(root, "csiCursorDownCount", 0),
                ["csiCursorForwardCount"] = GetIntProperty(root, "csiCursorForwardCount", 0),
                ["csiCursorBackwardCount"] = GetIntProperty(root, "csiCursorBackwardCount", 0),
                ["csiCursorPositionCount"] = GetIntProperty(root, "csiCursorPositionCount", 0),
                ["csiEraseLineCount"] = GetIntProperty(root, "csiEraseLineCount", 0),
                ["csiEraseDisplayCount"] = GetIntProperty(root, "csiEraseDisplayCount", 0),
                ["csiSaveCursorCount"] = GetIntProperty(root, "csiSaveCursorCount", 0),
                ["csiRestoreCursorCount"] = GetIntProperty(root, "csiRestoreCursorCount", 0),
                ["csiInsertLineCount"] = GetIntProperty(root, "csiInsertLineCount", 0),
                ["csiDeleteLineCount"] = GetIntProperty(root, "csiDeleteLineCount", 0),
                ["csiScrollUpCount"] = GetIntProperty(root, "csiScrollUpCount", 0),
                ["csiScrollDownCount"] = GetIntProperty(root, "csiScrollDownCount", 0),
                ["csiSgrCount"] = GetIntProperty(root, "csiSgrCount", 0),
                ["csiOtherCount"] = GetIntProperty(root, "csiOtherCount", 0),
                ["oscCount"] = GetIntProperty(root, "oscCount", 0),
                ["otherEscapeCount"] = GetIntProperty(root, "otherEscapeCount", 0),
                ["otherControlCount"] = GetIntProperty(root, "otherControlCount", 0),
                ["printableCharacterCount"] = GetIntProperty(root, "printableCharacterCount", 0),
                ["csiCommandsJson"] = GetBoundedJsonArrayProperty(root, "csiCommands"),
                ["cursorDestinationsJson"] = GetBoundedJsonArrayProperty(root, "cursorDestinations"),
                ["cols"] = GetIntProperty(root, "cols", 0),
                ["rows"] = GetIntProperty(root, "rows", 0),
                ["cursorX"] = GetIntProperty(root, "cursorX", 0),
                ["cursorY"] = GetIntProperty(root, "cursorY", 0),
                ["baseY"] = GetIntProperty(root, "baseY", 0),
                ["viewportY"] = GetIntProperty(root, "viewportY", 0),
                ["absoluteCursorY"] = GetIntProperty(root, "absoluteCursorY", 0),
                ["scrollbackLength"] = GetIntProperty(root, "scrollbackLength", 0),
                ["beforeCursorX"] = GetIntProperty(root, "beforeCursorX", 0),
                ["beforeCursorY"] = GetIntProperty(root, "beforeCursorY", 0),
                ["beforeBaseY"] = GetIntProperty(root, "beforeBaseY", 0),
                ["beforeViewportY"] = GetIntProperty(root, "beforeViewportY", 0),
                ["beforeAbsoluteCursorY"] = GetIntProperty(root, "beforeAbsoluteCursorY", 0),
                ["deltaCursorX"] = GetIntProperty(root, "deltaCursorX", 0),
                ["deltaCursorY"] = GetIntProperty(root, "deltaCursorY", 0),
                ["deltaBaseY"] = GetIntProperty(root, "deltaBaseY", 0),
                ["deltaViewportY"] = GetIntProperty(root, "deltaViewportY", 0),
                ["deltaAbsoluteCursorY"] = GetIntProperty(root, "deltaAbsoluteCursorY", 0),
                ["contentOmitted"] = true
            };

            TerminalCriticalTrace.LogStage("Xterm.OutputCursorTrace", metadata);
            DeveloperDiagnostics.LogDebug(
                "Terminal",
                "Captured xterm cursor state around resize-adjacent renderer output write.",
                metadata);
        }

        private void LogXtermScreenStateSnapshot(JsonElement root)
        {
            var captureEvent = GetStringProperty(root, "reason", "unknown");
            var metadata = CreateResizeTraceMetadata(root, captureEvent);
            metadata["event"] = "TerminalScreenStateSnapshot";
            metadata["captureEvent"] = captureEvent;
            metadata["captureTimestampUtc"] = GetStringProperty(root, "captureTimestampUtc", string.Empty);
            metadata["diagnosticSessionId"] = GetStringProperty(root, "diagnosticSessionId", string.Empty);
            metadata["rendererIdentity"] = GetStringProperty(root, "rendererIdentity", "unknown");
            metadata["bufferType"] = GetStringProperty(root, "bufferType", "unknown");
            metadata["bufferLength"] = GetIntProperty(root, "bufferLength", 0);
            metadata["scrollbackExtent"] = GetIntProperty(root, "scrollbackExtent", 0);
            metadata["scrollPosition"] = GetIntProperty(root, "scrollPosition", 0);
            metadata["atBottom"] = GetBooleanProperty(root, "atBottom");
            metadata["selectionPresent"] = GetBooleanProperty(root, "selectionPresent");
            metadata["rendererDisposed"] = GetBooleanProperty(root, "rendererDisposed");
            metadata["promptBoundary"] = GetBooleanProperty(root, "promptBoundary");
            metadata["outputSequence"] = GetLongProperty(root, "outputSequence", 0);
            metadata["submissionId"] = GetLongProperty(root, "submissionId", 0);
            metadata["clearWriteId"] = GetStringProperty(root, "clearWriteId", string.Empty);
            metadata["clearSequenceClassification"] = GetStringProperty(root, "clearSequenceClassification", string.Empty);
            metadata["clearSourceWriteIds"] = GetBoundedJsonArrayProperty(root, "clearSourceWriteIds");
            metadata["promptObservationId"] = GetLongProperty(root, "promptObservationId", 0);
            metadata["promptObservationSource"] = GetStringProperty(root, "promptObservationSource", string.Empty);
            metadata["correlationStatus"] = GetStringProperty(root, "correlationStatus", string.Empty);
            metadata["terminalSessionGeneration"] = GetIntProperty(root, "terminalSessionGeneration", 0);
            metadata["visibleRowCount"] = GetIntProperty(root, "visibleRowCount", 0);
            metadata["nonBlankVisibleRowCount"] = GetIntProperty(root, "nonBlankVisibleRowCount", 0);
            metadata["visibleScreenBlank"] = GetBooleanProperty(root, "visibleScreenBlank");

            var markerRowsJson = root.TryGetProperty("markerRowsJson", out var markerRowsJsonProperty) &&
                markerRowsJsonProperty.ValueKind == JsonValueKind.String
                ? markerRowsJsonProperty.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(markerRowsJson) &&
                root.TryGetProperty("markerRows", out var legacyRows) &&
                legacyRows.ValueKind == JsonValueKind.Array)
            {
                markerRowsJson = legacyRows.GetRawText();
            }

            if (!TerminalMarkerSnapshotDiagnostics.TryNormalize(
                    markerRowsJson,
                    out var normalizedMarkerRowsJson,
                    out var markerSummary))
            {
                normalizedMarkerRowsJson = "[]";
                markerSummary = TerminalMarkerSnapshotDiagnostics.MarkerSnapshotSummary.Empty;
            }

            // Keep the normalized payload as a string. Passing a nested .NET
            // collection through diagnostic metadata collapses it to a type name.
            metadata["markerRowsJson"] = normalizedMarkerRowsJson;
            metadata["hasStart"] = markerSummary.HasStart;
            metadata["lowestNumberedMarker"] = markerSummary.LowestNumberedMarker;
            metadata["highestNumberedMarker"] = markerSummary.HighestNumberedMarker;
            metadata["numberedMarkerCount"] = markerSummary.NumberedMarkerCount;
            metadata["numberedSequenceJson"] = markerSummary.NumberedSequenceJson;
            metadata["hasEnd"] = markerSummary.HasEnd;
            metadata["markerRowCount"] = markerSummary.MarkerRowCount;
            metadata["visibleRowsJson"] = GetBoundedJsonArrayProperty(root, "visibleRows");
            metadata["contentOmitted"] = true;
            TerminalCriticalTrace.LogStage("TerminalScreenStateSnapshot", metadata);
            DeveloperDiagnostics.LogDebug("Terminal", "Captured bounded xterm screen-state snapshot.", metadata);
            ResizeForensicsTrace.RecordScreenSnapshot(
                GetStringProperty(root, "reason", "unknown"),
                GetIntProperty(root, "terminalSessionGeneration", 0),
                root.Clone());
        }

        private static string GetStringProperty(JsonElement root, string name, string fallback)
        {
            return root.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
                ? property.GetString() ?? fallback
                : fallback;
        }

        private static string GetBoundedJsonArrayProperty(JsonElement root, string name)
        {
            if (!root.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Array)
            {
                return "[]";
            }

            var raw = property.GetRawText();
            return raw.Length <= 8_192 ? raw : "[]";
        }

        private static int GetIntProperty(JsonElement root, string name, int fallback)
        {
            return root.TryGetProperty(name, out var property) &&
                   property.ValueKind == JsonValueKind.Number &&
                   property.TryGetInt32(out var value)
                ? value
                : fallback;
        }

        private static long GetLongProperty(JsonElement root, string name, long fallback)
        {
            return root.TryGetProperty(name, out var property) &&
                   property.ValueKind == JsonValueKind.Number &&
                   property.TryGetInt64(out var value)
                ? value
                : fallback;
        }

        private static double GetDoubleProperty(JsonElement root, string name, double fallback)
        {
            return root.TryGetProperty(name, out var property) &&
                   property.ValueKind == JsonValueKind.Number &&
                   property.TryGetDouble(out var value)
                ? value
                : fallback;
        }

        private static bool? GetBooleanProperty(JsonElement root, string name)
        {
            if (!root.TryGetProperty(name, out var property))
            {
                return null;
            }

            return property.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            };
        }

        private static string GetWindowsPtyBuildNumber()
        {
            if (!OperatingSystem.IsWindows())
            {
                return "0";
            }

            var buildNumber = Environment.OSVersion.Version.Build;
            return buildNumber > 0
                ? buildNumber.ToString(CultureInfo.InvariantCulture)
                : "0";
        }

        private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (sender is not CoreWebView2 coreWebView2)
            {
                return;
            }

            if (!IsCurrentCoreWebView2(coreWebView2))
            {
                DeveloperDiagnostics.LogDebug(
                    "Terminal",
                    "Ignored stale WebView2 terminal callback.",
                    new Dictionary<string, object?>
                    {
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["staleCallbackIgnored"] = true,
                        ["contentOmitted"] = true
                    });
                return;
            }

            if (!string.Equals(e.Source, TrustedTerminalDocumentSource, StringComparison.OrdinalIgnoreCase))
            {
                DeveloperDiagnostics.LogWarning(
                    "Terminal",
                    "Ignored a WebView2 terminal message from an untrusted document source.",
                    new Dictionary<string, object?> { ["contentOmitted"] = true });
                return;
            }

            try
            {
                var json = e.TryGetWebMessageAsString();
                if (string.IsNullOrEmpty(json) || json.Length > MaximumTerminalWebMessageCharacters) return;

                using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
                var root = doc.RootElement;
                if (!root.TryGetProperty("rendererGeneration", out var messageRendererProp) ||
                    !messageRendererProp.TryGetInt32(out var messageRendererGeneration) ||
                    messageRendererGeneration != _rendererInstanceGeneration)
                {
                    return;
                }

                if (!root.TryGetProperty("type", out var typeProp)) return;
                var type = typeProp.GetString();

                switch (type)
                {
                    case "native_clear_rendered":
                        if (root.TryGetProperty("requestId", out var nativeClearId) &&
                            Guid.TryParseExact(nativeClearId.GetString(), "N", out var parsedNativeClearId) &&
                            parsedNativeClearId == _nativeClearRequest)
                        {
                            _nativeClearRendered?.TrySetResult(root.TryGetProperty("success", out var nativeClearSuccess) &&
                                nativeClearSuccess.ValueKind == JsonValueKind.True);
                        }
                        break;

                    case "ready":
                        StartupLifecycleTrace.Write("TerminalControl.Xterm", "READY");
                        var readySource = root.TryGetProperty("source", out var readySourceProp)
                            ? readySourceProp.GetString()
                            : "unknown";
                        TerminalStartupTrace.Write("XTERM_READY", $"source={readySource}; uiThread={Dispatcher.CheckAccess()}");
                        var readyCols = root.TryGetProperty("cols", out var readyColsProp) ? readyColsProp.GetInt32() : 0;
                        var readyRows = root.TryGetProperty("rows", out var readyRowsProp) ? readyRowsProp.GetInt32() : 0;
                        var readyClientWidth = root.TryGetProperty("clientWidth", out var readyClientWidthProp) ? readyClientWidthProp.GetInt32() : 0;
                        var readyClientHeight = root.TryGetProperty("clientHeight", out var readyClientHeightProp) ? readyClientHeightProp.GetInt32() : 0;
                        System.Diagnostics.Debug.WriteLine("[TerminalControl] Received 'ready' from xterm.js — flushing output queue");
                        AppLogger.Info("Terminal", $"xterm.js signaled ready. Source={readySource}, Cols={readyCols}, Rows={readyRows}, ClientWidth={readyClientWidth}, ClientHeight={readyClientHeight}.");
                        DeveloperDiagnostics.LogStateTransition(
                            "Terminal",
                            "TerminalReady",
                            "Initializing",
                            "Ready",
                            "xterm.js signaled ready.",
                            new Dictionary<string, object?>
                            {
                                ["source"] = readySource,
                                ["cols"] = readyCols,
                                ["rows"] = readyRows,
                                ["clientWidth"] = readyClientWidth,
                                ["clientHeight"] = readyClientHeight
                            });
                        FlushOutputQueue();
                        break;

                    case "output_ack":
                        if (root.TryGetProperty("rendererGeneration", out var outputAckRendererProp) &&
                            outputAckRendererProp.TryGetInt32(out var outputAckRendererGeneration) &&
                            outputAckRendererGeneration == _rendererInstanceGeneration &&
                            root.TryGetProperty("generation", out var generationProp) &&
                            generationProp.TryGetInt32(out var generation) &&
                            root.TryGetProperty("sequence", out var sequenceProp) &&
                            sequenceProp.TryGetInt64(out var sequence))
                        {
                            if (sequence == _lastOutputPostSequence &&
                                generation == _lastOutputPostGeneration &&
                                outputAckRendererGeneration == _lastOutputPostRendererGeneration)
                            {
                                TerminalCriticalTrace.RecordTiming("WebViewOutputPostToAck",
                                    _lastOutputPostTimestamp, generation, outputAckRendererGeneration, sequence);
                                _lastOutputPostTimestamp = 0;
                            }
                            var scheduleFlush = _outputFlowController.Acknowledge(generation, sequence);
                            if (!_outputFlowController.HasInFlightBatch)
                            {
                                _outputAcknowledgmentTimer.Stop();
                            }
                            TerminalOutputCorrelationTrace.RecordRendererAcknowledgement(generation, outputAckRendererGeneration, sequence);
                            PerformanceTrace.Record(
                                "instant",
                                "TerminalC2CCorrelation",
                                "RendererAcknowledged",
                                generation: generation,
                                properties: new Dictionary<string, object?>
                                {
                                    ["rendererSequence"] = sequence,
                                    ["rendererGeneration"] = _rendererInstanceGeneration,
                                    ["scheduleFlush"] = scheduleFlush,
                                    ["hasOutstandingOutput"] = _outputFlowController.HasOutstandingOutput,
                                    ["contentOmitted"] = true
                                });

                            if (TerminalCriticalTrace.IsVerboseEnabled)
                                TerminalCriticalTrace.LogStage(
                                    "TerminalControl.RendererAcknowledgement",
                                    new Dictionary<string, object?>
                                    {
                                        ["rendererGeneration"] = _rendererInstanceGeneration,
                                        ["terminalSessionGeneration"] = generation,
                                        ["outputSequence"] = sequence,
                                        ["scheduleFlush"] = scheduleFlush
                                });
                            RequestOutputFlush(scheduleFlush);
                            if (!_outputFlowController.HasOutstandingOutput &&
                                _rendererRecovery.ReplayCompleted(_rendererInstanceGeneration))
                            {
                                TerminalCriticalTrace.LogStage(
                                    "RendererRecovery.ReplayCompleted",
                                    new Dictionary<string, object?>
                                    {
                                        ["rendererGeneration"] = _rendererInstanceGeneration,
                                        ["terminalSessionGeneration"] = generation,
                                        ["recoveryCycle"] = _rendererRecovery.Cycle,
                                        ["recoveryPhase"] = _rendererRecovery.Phase.ToString(),
                                        ["contentOmitted"] = true
                                    });
                            }
                            TryStartPendingResizeIfRendererIdle();
                        }
                        else
                        {
                            TerminalCriticalTrace.LogStage(
                                "TerminalControl.RendererAcknowledgement.Rejected",
                                new Dictionary<string, object?>
                                {
                                    ["rendererGeneration"] = _rendererInstanceGeneration,
                                    ["ackRendererGeneration"] = root.TryGetProperty("rendererGeneration", out var rejectedRendererProp) && rejectedRendererProp.TryGetInt32(out var rejectedRenderer) ? rejectedRenderer : 0,
                                    ["terminalSessionGeneration"] = root.TryGetProperty("generation", out var rejectedGenerationProp) && rejectedGenerationProp.TryGetInt32(out var rejectedGeneration) ? rejectedGeneration : 0,
                                    ["reason"] = "stale-or-invalid-renderer-generation",
                                    ["contentOmitted"] = true
                                });
                        }
                        break;

                    case "resize_commit_ack":
                        HandleResizeCommitAcknowledgement(root);
                        break;

                    case "terminal_compatibility":
                        {
                            var screenReaderMode = root.TryGetProperty("screenReaderMode", out var screenReaderProp) &&
                                screenReaderProp.ValueKind == JsonValueKind.True;
                            var unicodeWidthProvider = root.TryGetProperty("unicodeWidthProvider", out var unicodeWidthProp)
                                ? unicodeWidthProp.GetString()
                                : "unknown";
                            var binaryInputBridge = root.TryGetProperty("binaryInputBridge", out var binaryInputProp) &&
                                binaryInputProp.ValueKind == JsonValueKind.True;
                            var mousePasteGesture = root.TryGetProperty("mousePasteGesture", out var mousePasteProp)
                                ? mousePasteProp.GetString()
                                : "unknown";
                            var leaveTerminalShortcut = root.TryGetProperty("leaveTerminalShortcut", out var leaveShortcutProp)
                                ? leaveShortcutProp.GetString()
                                : "unknown";
                            var xtermVersion = root.TryGetProperty("xtermVersion", out var xtermVersionProp)
                                ? xtermVersionProp.GetString()
                                : "unknown";
                            var windowsPtyBackend = root.TryGetProperty("windowsPtyBackend", out var windowsPtyBackendProp)
                                ? windowsPtyBackendProp.GetString()
                                : "unknown";
                            var windowsPtyBuildNumber = root.TryGetProperty("windowsPtyBuildNumber", out var windowsPtyBuildProp) &&
                                windowsPtyBuildProp.TryGetInt32(out var parsedWindowsPtyBuildNumber)
                                ? parsedWindowsPtyBuildNumber
                                : 0;
                            AppLogger.Info(
                                "Terminal",
                                $"xterm compatibility configured. Version={xtermVersion}, WindowsPtyBackend={windowsPtyBackend}, WindowsPtyBuildNumber={windowsPtyBuildNumber}, ScreenReaderMode={screenReaderMode}, UnicodeWidthProvider={unicodeWidthProvider}, BinaryInputBridge={binaryInputBridge}, MousePasteGesture={mousePasteGesture}, LeaveTerminalShortcut={leaveTerminalShortcut}.");
                            DeveloperDiagnostics.LogInfo(
                                "Terminal",
                                "xterm compatibility capabilities were configured.",
                                new Dictionary<string, object?>
                                {
                                    ["screenReaderMode"] = screenReaderMode,
                                    ["unicodeWidthProvider"] = unicodeWidthProvider,
                                    ["binaryInputBridge"] = binaryInputBridge,
                                    ["mousePasteGesture"] = mousePasteGesture,
                                    ["leaveTerminalShortcut"] = leaveTerminalShortcut,
                                    ["xtermVersion"] = xtermVersion,
                                    ["windowsPtyBackend"] = windowsPtyBackend,
                                    ["windowsPtyBuildNumber"] = windowsPtyBuildNumber
                                });
                        }
                        break;

                    case "terminal_theme_applied":
                        {
                            var themeName = root.TryGetProperty("theme", out var themeProp)
                                ? themeProp.GetString()
                                : "unknown";
                            var background = root.TryGetProperty("background", out var backgroundProp)
                                ? backgroundProp.GetString()
                                : "unknown";
                            var foreground = root.TryGetProperty("foreground", out var foregroundProp)
                                ? foregroundProp.GetString()
                                : "unknown";
                            var selectionBackground = root.TryGetProperty("selectionBackground", out var selectionProp)
                                ? selectionProp.GetString()
                                : "unknown";
                            AppLogger.Info(
                                "Terminal",
                                $"xterm visual theme applied. Theme={themeName}, Background={background}, Foreground={foreground}, SelectionBackground={selectionBackground}.");
                            DeveloperDiagnostics.LogInfo(
                                "Terminal",
                                "xterm visual theme was applied.",
                                new Dictionary<string, object?>
                                {
                                    ["theme"] = themeName,
                                    ["background"] = background,
                                    ["foreground"] = foreground,
                                    ["selectionBackground"] = selectionBackground
                                });
                        }
                        break;

                    case "xterm_init_error":
                        var reason = root.TryGetProperty("message", out var msgProp) ? msgProp.GetString() : "unknown";
                        System.Diagnostics.Debug.WriteLine($"[TerminalControl] xterm.js init error: {reason}");
                        AppLogger.Error("Terminal", $"xterm.js initialization failed inside WebView2. Reason={reason}");
                        DeveloperDiagnostics.LogError("Terminal", "xterm.js initialization failed inside WebView2.", new Dictionary<string, object?> { ["reason"] = reason });
                        break;

                    case "xterm_fit_error":
                        var fitReason = root.TryGetProperty("message", out var fitMsgProp) ? fitMsgProp.GetString() : "unknown";
                        var fitSource = root.TryGetProperty("source", out var fitSourceProp) ? fitSourceProp.GetString() : "unknown";
                        AppLogger.Error("Terminal", $"xterm.js fit failed inside WebView2. Source={fitSource}, Reason={fitReason}");
                        DeveloperDiagnostics.LogError("Terminal", "xterm.js fit failed inside WebView2.", new Dictionary<string, object?> { ["source"] = fitSource, ["reason"] = fitReason });
                        break;

                    case "xterm_write_error":
                    case "xterm_host_message_error":
                        {
                            var writeReason = root.TryGetProperty("message", out var writeMsgProp) ? writeMsgProp.GetString() : "unknown";
                            AppLogger.Error("Terminal", $"xterm.js message/write failed inside WebView2. Type={type}, Reason={writeReason}");
                            DeveloperDiagnostics.LogError("Terminal", "xterm.js message/write failed inside WebView2.", new Dictionary<string, object?> { ["type"] = type, ["reason"] = writeReason });
                        }
                        break;

                    case "xterm_resize_trace_error":
                        {
                            var traceReason = root.TryGetProperty("message", out var traceMsgProp) ? traceMsgProp.GetString() : "unknown";
                            var traceSource = root.TryGetProperty("source", out var traceSourceProp) ? traceSourceProp.GetString() : "unknown";
                            var traceStage = root.TryGetProperty("stage", out var traceStageProp) ? traceStageProp.GetString() : "unknown";
                            AppLogger.Warning("Terminal", $"xterm.js resize trace failed but resize commit handling continued. Source={traceSource}, Stage={traceStage}, Reason={traceReason}");
                            DeveloperDiagnostics.LogWarning(
                                "Terminal",
                                "xterm.js resize trace failed but resize commit handling continued.",
                                new Dictionary<string, object?>
                                {
                                    ["source"] = traceSource,
                                    ["stage"] = traceStage,
                                    ["reason"] = traceReason,
                                    ["contentOmitted"] = true
                                });
                        }
                        break;

                    case "xterm_output_cursor_trace":
                        LogXtermOutputCursorTrace(root);
                        break;

                    case "xterm_screen_state_snapshot":
                        LogXtermScreenStateSnapshot(root);
                        break;

                    case "resize_forensics_xterm_write":
                        if (ResizeForensicsTrace.Enabled &&
                            root.TryGetProperty("payloadBase64", out var payloadBase64) &&
                            payloadBase64.ValueKind == JsonValueKind.String)
                        {
                            try
                            {
                                var payload = Encoding.UTF8.GetString(Convert.FromBase64String(payloadBase64.GetString() ?? string.Empty));
                                ResizeForensicsTrace.Record(
                                    "XtermWrite",
                                    GetIntProperty(root, "generation", 0),
                                    payload,
                                    submissionId: GetLongProperty(root, "submissionId", 0),
                                    resizeGeneration: GetLongProperty(root, "resizeGeneration", 0),
                                    rendererGeneration: GetIntProperty(root, "rendererGeneration", 0),
                                    cols: GetIntProperty(root, "cols", 0),
                                    rows: GetIntProperty(root, "rows", 0),
                                    cursorX: GetIntProperty(root, "cursorX", 0),
                                    cursorY: GetIntProperty(root, "cursorY", 0),
                                    baseY: GetIntProperty(root, "baseY", 0),
                                    viewportY: GetIntProperty(root, "viewportY", 0),
                                    file: "xterm-writes.jsonl");
                            }
                            catch (FormatException)
                            {
                                DeveloperDiagnostics.LogWarning("Terminal", "Resize forensics xterm payload was not valid base64.");
                            }
                        }
                        break;

                    case "bug006_vt_capture_sequence":
                        CaptureBug006VtSequence(root);
                        break;

                    case "bug006_vt_capture_status":
                        if (Bug006VtCaptureEnabled &&
                            string.Equals(GetStringProperty(root, "diagnosticSessionId", string.Empty), ResizeForensicsTrace.CurrentSessionGuid, StringComparison.Ordinal))
                        {
                            DeveloperDiagnostics.LogWarning(
                                "Terminal",
                                "Opt-in BUG-006 VT capture stopped before a complete sequence was saved.",
                                new Dictionary<string, object?>
                                {
                                    ["state"] = GetStringProperty(root, "state", "unknown"),
                                    ["reason"] = GetStringProperty(root, "reason", "unknown"),
                                    ["capturedWriteCount"] = GetIntProperty(root, "capturedWriteCount", 0),
                                    ["capturedUtf8Bytes"] = GetIntProperty(root, "capturedUtf8Bytes", 0),
                                    ["terminalSessionGeneration"] = GetIntProperty(root, "terminalSessionGeneration", 0),
                                    ["rendererGeneration"] = GetIntProperty(root, "rendererGeneration", 0),
                                    ["contentOmitted"] = true
                                });
                        }
                        break;

                    case "xterm_screen_state_snapshot_error":
                        DeveloperDiagnostics.LogWarning(
                            "Terminal",
                            "xterm screen-state snapshot failed; terminal behavior continued.",
                            new Dictionary<string, object?>
                            {
                                ["reason"] = GetStringProperty(root, "reason", "unknown"),
                                ["exception"] = GetStringProperty(root, "message", "unknown"),
                                ["contentOmitted"] = true
                            });
                        break;

                    case "xterm_output_cursor_trace_error":
                        {
                            var traceReason = root.TryGetProperty("message", out var traceMsgProp) ? traceMsgProp.GetString() : "unknown";
                            var traceSource = root.TryGetProperty("source", out var traceSourceProp) ? traceSourceProp.GetString() : "unknown";
                            var traceStage = root.TryGetProperty("stage", out var traceStageProp) ? traceStageProp.GetString() : "unknown";
                            AppLogger.Warning("Terminal", $"xterm.js output cursor trace failed but terminal output handling continued. Source={traceSource}, Stage={traceStage}, Reason={traceReason}");
                            DeveloperDiagnostics.LogWarning(
                                "Terminal",
                                "xterm.js output cursor trace failed but terminal output handling continued.",
                                new Dictionary<string, object?>
                                {
                                    ["source"] = traceSource,
                                    ["stage"] = traceStage,
                                    ["reason"] = traceReason,
                                    ["contentOmitted"] = true
                                });
                        }
                        break;

                    case "layout":
                        {
                            var source = root.TryGetProperty("source", out var layoutSourceProp)
                                ? layoutSourceProp.GetString()
                                : "unknown";
                            var cols = root.TryGetProperty("cols", out var layoutColsProp) ? layoutColsProp.GetInt32() : 0;
                            var rows = root.TryGetProperty("rows", out var layoutRowsProp) ? layoutRowsProp.GetInt32() : 0;
                            var clientWidth = root.TryGetProperty("clientWidth", out var clientWidthProp) ? clientWidthProp.GetInt32() : 0;
                            var clientHeight = root.TryGetProperty("clientHeight", out var clientHeightProp) ? clientHeightProp.GetInt32() : 0;

                            if (cols <= 1 || rows <= 1 || clientWidth <= 0 || clientHeight <= 0)
                            {
                                AppLogger.Warning("Terminal", $"xterm layout reported a suspicious size. Source={source}, Cols={cols}, Rows={rows}, ClientWidth={clientWidth}, ClientHeight={clientHeight}.");
                            }
                            else if (AppLogger.IsDebugEnabled)
                            {
                                AppLogger.Debug("Terminal", $"xterm layout reported. Source={source}, Cols={cols}, Rows={rows}, ClientWidth={clientWidth}, ClientHeight={clientHeight}.");
                            }
                        }
                        break;

                    case "activated":
                        {
                            var source = root.TryGetProperty("source", out var activatedSourceProp)
                                ? activatedSourceProp.GetString()
                                : "unknown";
                            AppLogger.Debug("Terminal", $"xterm activation message received. Source={source}, WebViewFocused={TryGetWebViewKeyboardFocusWithin()}.");
                            DeveloperDiagnostics.LogUserAction("Terminal", "TerminalActivated", "xterm activation message received.", new Dictionary<string, object?> { ["source"] = source });
                            RaiseTerminalActivated(source ?? "unknown");
                        }
                        break;

                    case "focus":
                        {
                            var source = root.TryGetProperty("source", out var focusSourceProp)
                                ? focusSourceProp.GetString()
                                : "unknown";
                            var activeElement = root.TryGetProperty("activeElement", out var activeElementProp)
                                ? activeElementProp.GetString()
                                : null;
                            var documentHasFocus = root.TryGetProperty("documentHasFocus", out var documentHasFocusProp) &&
                                documentHasFocusProp.ValueKind == JsonValueKind.True;
                            AppLogger.Debug(
                                "Terminal",
                                $"xterm focus reported. Source={source}, DocumentHasFocus={documentHasFocus}, ActiveElement={activeElement}, WebViewFocused={TryGetWebViewKeyboardFocusWithin()}.");
                            if (DeveloperDiagnostics.IsVerboseTerminalEnabled())
                            {
                                DeveloperDiagnostics.LogDebug("Terminal", "xterm focus reported.", new Dictionary<string, object?> { ["source"] = source, ["documentHasFocus"] = documentHasFocus, ["activeElement"] = activeElement });
                            }
                            RaiseTerminalActivated(source ?? "unknown");
                        }
                        break;

                    case "blur":
                        {
                            var source = root.TryGetProperty("source", out var blurSourceProp)
                                ? blurSourceProp.GetString()
                                : "unknown";
                            AppLogger.Debug("Terminal", $"xterm blur reported. Source={source}, WebViewFocused={TryGetWebViewKeyboardFocusWithin()}.");
                        }
                        break;

                    case "app_shortcut":
                        {
                            var command = root.TryGetProperty("command", out var commandProp)
                                ? commandProp.GetString()
                                : null;
                            if (!string.IsNullOrWhiteSpace(command))
                            {
                                AppLogger.Debug("Terminal", $"xterm requested host shortcut. Command={command}.");
                                DeveloperDiagnostics.LogUserAction(
                                    "Terminal",
                                    "AppShortcutRequested",
                                    "xterm requested a host-level shortcut.",
                                    new Dictionary<string, object?> { ["command"] = command });
                                AppShortcutRequested?.Invoke(command);
                            }
                        }
                        break;

                    case "copy":
                        // JavaScript requests that selected text be copied to the clipboard.
                        // Must run on the UI thread (already here — WebMessageReceived fires on UI thread).
                        var copySucceeded = false;
                        var copyRequestId = root.TryGetProperty("requestId", out var copyRequestIdProp) &&
                                            copyRequestIdProp.TryGetInt32(out var parsedCopyRequestId)
                            ? parsedCopyRequestId
                            : (int?)null;
                        if (root.TryGetProperty("text", out var copyTextProp))
                        {
                            var copyText = copyTextProp.GetString();
                            var copyLength = copyText?.Length ?? 0;
                            var copyLineCount = copyText is null ? 0 : copyText.Split('\n').Length;
                            DeveloperDiagnostics.LogUserAction(
                                "Terminal",
                                "TerminalSelectionCopyRequested",
                                "xterm requested clipboard copy for its current selection.",
                                new Dictionary<string, object?>
                                {
                                    ["selectionLength"] = copyLength,
                                    ["selectionLineCount"] = copyLineCount,
                                    ["contentOmitted"] = true
                                });

                            if (copyText is not null)
                            {
                                try
                                {
                                    System.Windows.Clipboard.SetText(copyText, System.Windows.TextDataFormat.UnicodeText);
                                    copySucceeded = true;
                                    ResetClipboardFailureEpisode(ClipboardCopyOperation);
                                    AppLogger.Debug("Terminal", $"Terminal selection copied to the Windows clipboard. Length={copyLength}, Lines={copyLineCount}, ContentOmitted=True.");
                                    DeveloperDiagnostics.LogStateTransition(
                                        "Terminal",
                                        "TerminalSelectionClipboard",
                                        "Requested",
                                        "Copied",
                                        "xterm selection was accepted by the host clipboard bridge.",
                                        new Dictionary<string, object?>
                                        {
                                            ["selectionLength"] = copyLength,
                                            ["selectionLineCount"] = copyLineCount,
                                            ["contentOmitted"] = true
                                        });
                                }
                                catch (Exception ex)
                                {
                                    System.Diagnostics.Debug.WriteLine("[TerminalControl] Clipboard.SetText failed.");
                                    LogClipboardFailure(ClipboardCopyOperation, ex);
                                }
                            }
                        }
                        if (copyRequestId is not null)
                        {
                            PostToWebView("copy_result", $"{copyRequestId.Value}:{(copySucceeded ? 1 : 0)}");
                        }
                        break;

                    case "paste_request":
                        // JavaScript requests clipboard text for explicit host-driven paste
                        // flows such as right-click paste. Keyboard paste stays on xterm.js'
                        // native textarea path so the clipboard payload is not injected twice.
                        {
                            AppLogger.Debug("Terminal", "Paste requested by xterm.js.");
                            DeveloperDiagnostics.LogUserAction("Terminal", "PasteRequest", "Paste requested by xterm.js.");
                            string pasteText = string.Empty;
                            try
                            {
                                if (System.Windows.Clipboard.ContainsText())
                                    pasteText = System.Windows.Clipboard.GetText();
                                ResetClipboardFailureEpisode(ClipboardPasteReadOperation);
                            }
                            catch (Exception ex)
                            {
                                System.Diagnostics.Debug.WriteLine("[TerminalControl] Clipboard paste read failed.");
                                LogClipboardFailure(ClipboardPasteReadOperation, ex);
                            }
                            if (!string.IsNullOrEmpty(pasteText))
                                PostToWebView("paste", pasteText);
                        }
                        break;

                    case "input":
                        if (root.TryGetProperty("data", out var dataProp))
                        {
                            var data = dataProp.GetString();
                            if (!string.IsNullOrEmpty(data))
                            {
                                if (!_firstInputReceivedLogged)
                                {
                                    _firstInputReceivedLogged = true;
                                    _firstInputObservedForDiagnostics = true;
                                    AppLogger.Info("Terminal", $"Received first xterm.js input message from WebView2. Length={data.Length}, ContentOmitted=True.");
                                }
                                else if (_inputInfoLogCount < 4)
                                {
                                    _inputInfoLogCount++;
                                    AppLogger.Info("Terminal", $"Received additional xterm.js input message from WebView2. Index={_inputInfoLogCount + 1}, Length={data.Length}, ContentOmitted=True.");
                                }

                                AppLogger.Debug("Terminal", $"xterm input received from WebView2. Length={data.Length}, ContentOmitted=True.");
                                DeveloperDiagnostics.LogUserAction(
                                    "Terminal",
                                    "TerminalInput",
                                    "xterm input received from WebView2.",
                                    new Dictionary<string, object?>(DeveloperDiagnostics.CreatePrivateTextMetadata(data)));
                                RaiseTerminalActivated("xterm.onData");
                                var inputHandlers = UserInput;
                                if (inputHandlers is null)
                                {
                                    DeveloperDiagnostics.LogWarning("Terminal", "xterm input had no host forwarding subscriber.", new Dictionary<string, object?>
                                    {
                                        ["inputLength"] = data.Length,
                                        ["rendererGeneration"] = _rendererInstanceGeneration,
                                        ["contentOmitted"] = true
                                    });
                                }
                                else
                                {
                                    inputHandlers.Invoke(data);
                                }
                            }
                        }
                        break;

                    case "xterm_resize_trace":
                        LogXtermResizeTrace(root);
                        break;

                    case "resize":
                    case "resize_request":
                        HandleResizeRequest(root);
                        break;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[TerminalControl] WebMessage parse error: {ex.Message}");
                AppLogger.Error("Terminal", "WebView2 terminal message parsing failed.", ex);
                DeveloperDiagnostics.LogException("Terminal", ex, "WebView2 terminal message parsing failed.");
            }
        }

        private static void CaptureBug006VtSequence(JsonElement root)
        {
            if (!Bug006VtCaptureEnabled || !ResizeForensicsTrace.Enabled)
            {
                return;
            }

            try
            {
                var diagnosticSessionId = GetStringProperty(root, "diagnosticSessionId", string.Empty);
                var markerObserved = root.TryGetProperty("armMarkerObserved", out var markerObservedElement) && markerObservedElement.ValueKind == JsonValueKind.True;
                var clearMarkerObserved = root.TryGetProperty("clearMarkerObserved", out var clearMarkerObservedElement) && clearMarkerObservedElement.ValueKind == JsonValueKind.True;
                var sequenceComplete = root.TryGetProperty("sequenceComplete", out var sequenceCompleteElement) && sequenceCompleteElement.ValueKind == JsonValueKind.True;
                if (!string.Equals(diagnosticSessionId, ResizeForensicsTrace.CurrentSessionGuid, StringComparison.Ordinal) ||
                    !string.Equals(GetStringProperty(root, "armMarker", string.Empty), Bug006VtCaptureArmMarker, StringComparison.Ordinal) ||
                    !markerObserved ||
                    !clearMarkerObserved ||
                    !string.Equals(GetStringProperty(root, "clearMarker", string.Empty), "R29_BUG006_VT_CAPTURE_CLEAR_NEXT", StringComparison.Ordinal) ||
                    !sequenceComplete ||
                    !root.TryGetProperty("writes", out var writesElement) || writesElement.ValueKind != JsonValueKind.Array)
                {
                    DeveloperDiagnostics.LogWarning("Terminal", "Opt-in BUG-006 VT capture rejected an incomplete or uncorrelated event.", new Dictionary<string, object?>
                    {
                        ["diagnosticSessionMatches"] = string.Equals(diagnosticSessionId, ResizeForensicsTrace.CurrentSessionGuid, StringComparison.Ordinal),
                        ["sequenceComplete"] = sequenceComplete,
                        ["contentOmitted"] = true
                    });
                    return;
                }

                var writeCount = writesElement.GetArrayLength();
                if (writeCount is <= 0 or > Bug006VtCaptureMaxWrites)
                {
                    throw new InvalidDataException("BUG-006 capture write count exceeded its configured bound.");
                }

                var expectedGeneration = GetIntProperty(root, "terminalSessionGeneration", -1);
                var expectedRendererGeneration = GetIntProperty(root, "rendererGeneration", -1);
                if (expectedGeneration < 0 || expectedRendererGeneration < 0)
                {
                    throw new InvalidDataException("BUG-006 capture omitted its terminal or renderer generation.");
                }

                var utf8 = new UTF8Encoding(false, true);
                var totalBytes = 0;
                var previousCompletionUtc = DateTimeOffset.MinValue;
                long previousSubmissionId = 0;
                var writeIds = new HashSet<string>(StringComparer.Ordinal);
                var capturedWrites = new List<Dictionary<string, object?>>(writeCount);
                foreach (var write in writesElement.EnumerateArray())
                {
                    var writeId = GetStringProperty(write, "writeId", string.Empty);
                    var generation = GetIntProperty(write, "generation", -1);
                    var rendererGeneration = GetIntProperty(write, "rendererGeneration", -1);
                    var sourceBoundary = GetStringProperty(write, "sourceBoundary", string.Empty);
                    var payloadBase64 = GetStringProperty(write, "payloadUtf8Base64", string.Empty);
                    if (string.IsNullOrWhiteSpace(writeId) ||
                        !writeIds.Add(writeId) ||
                        generation != expectedGeneration ||
                        rendererGeneration != expectedRendererGeneration ||
                        !sourceBoundary.StartsWith("decoded JavaScript output string passed to xterm.js term.write", StringComparison.Ordinal) ||
                        string.IsNullOrEmpty(payloadBase64) ||
                        !write.TryGetProperty("payloadUtf8ByteLength", out var byteLengthElement) || !byteLengthElement.TryGetInt32(out var expectedByteLength) ||
                        !write.TryGetProperty("payloadUtf16Length", out var utf16LengthElement) || !utf16LengthElement.TryGetInt32(out var expectedUtf16Length) ||
                        !write.TryGetProperty("beforeState", out var beforeState) || beforeState.ValueKind != JsonValueKind.Object ||
                        !write.TryGetProperty("afterState", out var afterState) || afterState.ValueKind != JsonValueKind.Object ||
                        string.IsNullOrWhiteSpace(GetStringProperty(write, "writeSubmittedUtc", string.Empty)) ||
                        string.IsNullOrWhiteSpace(GetStringProperty(write, "writeCompletedUtc", string.Empty)))
                    {
                        throw new InvalidDataException("BUG-006 capture contained a missing, duplicate, or cross-generation write boundary.");
                    }

                    var payloadBytes = Convert.FromBase64String(payloadBase64);
                    totalBytes = checked(totalBytes + payloadBytes.Length);
                    if (payloadBytes.Length != expectedByteLength ||
                        payloadBytes.Length > Bug006VtCaptureMaxWriteBytes ||
                        totalBytes > Bug006VtCaptureMaxTotalBytes)
                    {
                        throw new InvalidDataException("BUG-006 capture payload length exceeded its declared or configured bound.");
                    }

                    var decodedPayload = utf8.GetString(payloadBytes);
                    if (decodedPayload.Length != expectedUtf16Length)
                    {
                        throw new InvalidDataException("BUG-006 capture UTF-8 payload did not round-trip to the recorded JavaScript string length.");
                    }

                    var submittedUtc = DateTimeOffset.Parse(GetStringProperty(write, "writeSubmittedUtc", string.Empty), CultureInfo.InvariantCulture);
                    var completedUtc = DateTimeOffset.Parse(GetStringProperty(write, "writeCompletedUtc", string.Empty), CultureInfo.InvariantCulture);
                    var submissionId = GetLongProperty(write, "submissionId", 0);
                    if (completedUtc < submittedUtc ||
                        submittedUtc < previousCompletionUtc ||
                        submissionId <= previousSubmissionId)
                    {
                        throw new InvalidDataException("BUG-006 capture write ordering or submission identifiers were not monotonic.");
                    }
                    previousCompletionUtc = completedUtc;
                    previousSubmissionId = submissionId;

                    capturedWrites.Add(new Dictionary<string, object?>
                    {
                        ["write"] = write.Clone(),
                        ["payloadSha256"] = Convert.ToHexString(SHA256.HashData(payloadBytes)),
                        ["payloadUtf8ByteLengthVerified"] = payloadBytes.Length,
                        ["payloadUtf16LengthVerified"] = decodedPayload.Length
                    });
                }

                if (!root.TryGetProperty("totalUtf8Bytes", out var totalElement) ||
                    !totalElement.TryGetInt32(out var reportedTotalBytes) || reportedTotalBytes != totalBytes ||
                    !root.TryGetProperty("clearSourceWriteIds", out var sourceIdsElement) ||
                    sourceIdsElement.ValueKind != JsonValueKind.Array ||
                    sourceIdsElement.GetArrayLength() < 2 || sourceIdsElement.GetArrayLength() > 8 ||
                    !string.Equals(GetStringProperty(root, "clearClassification", string.Empty), "cursor-home-plus-multiple-line-erase", StringComparison.Ordinal))
                {
                    throw new InvalidDataException("BUG-006 capture total length or source-write correlation was missing.");
                }

                foreach (var sourceId in sourceIdsElement.EnumerateArray())
                {
                    if (sourceId.ValueKind != JsonValueKind.String || !writeIds.Contains(sourceId.GetString() ?? string.Empty))
                    {
                        throw new InvalidDataException("BUG-006 capture did not include every clear-classified source write.");
                    }
                }

                var configuredDirectory = Bug006VtCaptureDirectory;
                if (string.IsNullOrWhiteSpace(configuredDirectory) || !Path.IsPathFullyQualified(configuredDirectory))
                {
                    throw new InvalidDataException("BUG-006 capture directory must be an explicit absolute local path.");
                }

                var localAppData = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
                var captureDirectory = Path.GetFullPath(configuredDirectory);
                var relativeDirectory = Path.GetRelativePath(localAppData, captureDirectory);
                if (Path.IsPathRooted(relativeDirectory) ||
                    string.Equals(relativeDirectory, "..", StringComparison.Ordinal) ||
                    relativeDirectory.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    throw new InvalidDataException("BUG-006 VT payloads may only be written beneath LocalAppData.");
                }

                var captureArtifact = new Dictionary<string, object?>
                {
                    ["schemaVersion"] = 1,
                    ["privacyClassification"] = "PRIVATE_UNREDACTED_TERMINAL_OUTPUT; do not place in ordinary evidence ZIPs",
                    ["diagnosticSessionId"] = diagnosticSessionId,
                    ["resizeForensicsRunId"] = ResizeForensicsTrace.CurrentRunId,
                    ["captureTimestampUtc"] = DateTimeOffset.UtcNow,
                    ["armMarker"] = Bug006VtCaptureArmMarker,
                    ["clearMarker"] = "R29_BUG006_VT_CAPTURE_CLEAR_NEXT",
                    ["armedAtUtc"] = GetStringProperty(root, "armedAtUtc", string.Empty),
                    ["terminalSessionGeneration"] = expectedGeneration,
                    ["rendererGeneration"] = expectedRendererGeneration,
                    ["clearClassification"] = GetStringProperty(root, "clearClassification", "unknown"),
                    ["clearSourceWriteIds"] = sourceIdsElement.Clone(),
                    ["sourceBoundary"] = GetStringProperty(root, "sourceBoundary", string.Empty),
                    ["payloadEncoding"] = "Base64 of UTF-8 bytes re-encoded from the exact decoded JavaScript string passed to xterm.js term.write; not raw ConPTY bytes.",
                    ["totalUtf8Bytes"] = totalBytes,
                    ["writeCount"] = writeCount,
                    ["writes"] = capturedWrites
                };

                var artifactBytes = JsonSerializer.SerializeToUtf8Bytes(captureArtifact, new JsonSerializerOptions { WriteIndented = true });
                var captureFileName = $"{DateTimeOffset.Now:yyyyMMdd_HHmmss_fff}_{diagnosticSessionId}_BUG006_VT_SEQUENCE_PRIVATE.json";
                var capturePath = Path.Combine(captureDirectory, captureFileName);
                lock (Bug006VtCaptureSync)
                {
                    if (_bug006VtCaptureCompleted != 0)
                    {
                        return;
                    }

                    Directory.CreateDirectory(captureDirectory);
                    using var fileStream = new FileStream(capturePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 8192, FileOptions.WriteThrough);
                    fileStream.Write(artifactBytes);
                    fileStream.Flush(flushToDisk: true);
                    _bug006VtCaptureCompleted = 1;
                }

                DeveloperDiagnostics.LogInfo("Terminal", "Opt-in BUG-006 xterm-boundary VT sequence capture saved locally.", new Dictionary<string, object?>
                {
                    ["capturePath"] = DeveloperDiagnostics.SanitizePath(capturePath),
                    ["captureSha256"] = Convert.ToHexString(SHA256.HashData(artifactBytes)),
                    ["writeCount"] = writeCount,
                    ["payloadBytes"] = totalBytes,
                    ["terminalSessionGeneration"] = expectedGeneration,
                    ["rendererGeneration"] = expectedRendererGeneration,
                    ["clearClassification"] = GetStringProperty(root, "clearClassification", "unknown"),
                    ["contentOmitted"] = true
                });
            }
            catch (Exception ex)
            {
                DeveloperDiagnostics.LogException("Terminal", ex, "Opt-in BUG-006 xterm-boundary VT capture failed; terminal output handling continued.", new Dictionary<string, object?>
                {
                    ["captureDirectory"] = DeveloperDiagnostics.SanitizePath(Bug006VtCaptureDirectory ?? string.Empty),
                    ["contentOmitted"] = true
                });
            }
        }

        private void LogClipboardFailure(string operation, Exception exception)
        {
            if (!TryBeginClipboardFailureEpisode(operation))
            {
                return;
            }

            var message = operation == ClipboardCopyOperation
                ? "Terminal clipboard copy failed; clipboard content was omitted."
                : "Terminal clipboard paste read failed; clipboard content was omitted.";
            var metadata = new Dictionary<string, object?>
            {
                ["operation"] = operation,
                ["exceptionType"] = exception.GetType().FullName,
                ["hResult"] = exception.HResult,
                ["dispatcherCheckAccess"] = Dispatcher.CheckAccess(),
                ["managedThreadId"] = Environment.CurrentManagedThreadId,
                ["contentOmitted"] = true
            };

            AppLogger.Warning("Terminal", message);
            DeveloperDiagnostics.LogWarning("Terminal", message, metadata);
        }

        private bool TryBeginClipboardFailureEpisode(string operation)
        {
            if (operation == ClipboardCopyOperation)
            {
                if (_clipboardCopyFailureEpisodeActive)
                {
                    return false;
                }

                _clipboardCopyFailureEpisodeActive = true;
                return true;
            }

            if (_clipboardPasteReadFailureEpisodeActive)
            {
                return false;
            }

            _clipboardPasteReadFailureEpisodeActive = true;
            return true;
        }

        private void ResetClipboardFailureEpisode(string operation)
        {
            if (operation == ClipboardCopyOperation)
            {
                _clipboardCopyFailureEpisodeActive = false;
                return;
            }

            _clipboardPasteReadFailureEpisodeActive = false;
        }

        private void FlushOutputQueue()
        {
            var activeGeneration = _outputFlowController.ActiveGeneration;
            var replayedHistoryCharacters = 0;
            var replacingRenderer = _rendererRecovery.RendererReady(_rendererInstanceGeneration);
            if (replacingRenderer)
            {
                TerminalCriticalTrace.LogStage(
                    "TerminalReplayBegin",
                    new Dictionary<string, object?>
                    {
                        ["rendererGeneration"] = _rendererInstanceGeneration,
                        ["terminalSessionGeneration"] = activeGeneration,
                        ["recoveryCycle"] = _rendererRecovery.Cycle,
                        ["contentOmitted"] = true
                    });
                lock (_resizeOutputIntegrationSyncRoot)
                {
                    _outputFlowController.RestoreRenderer();
                    if (activeGeneration is { } generation)
                    {
                        foreach (var historyChunk in _persistentOutputHistory.Snapshot(generation))
                        {
                            var replayResult = _outputFlowController.Enqueue(generation, historyChunk);
                            replayedHistoryCharacters += replayResult.AcceptedCharacters;
                        }
                    }
                }

                if (activeGeneration is { } replayGeneration && !_outputFlowController.HasOutstandingOutput)
                {
                    _rendererRecovery.ReplayCompleted(_rendererInstanceGeneration);
                    TerminalCriticalTrace.LogStage(
                        "TerminalReplayEnd",
                        new Dictionary<string, object?>
                        {
                            ["rendererGeneration"] = _rendererInstanceGeneration,
                            ["terminalSessionGeneration"] = replayGeneration,
                            ["replayedHistoryCharacters"] = replayedHistoryCharacters,
                            ["rawOutputNotReplayed"] = true,
                            ["contentOmitted"] = true
                        });
                }
            }

            // Availability is published only after the replacement queue has been
            // rebuilt from confirmed, filtered persistent history. Pending admissions
            // therefore cannot overtake replay data.
            _isReady = true;
            PulseCoordinatedOutputAvailability();
            var scheduleFlush = _outputFlowController.SetRendererReady();
            _rendererReadyReplayPending = scheduleFlush;
            TerminalStartupTrace.Write("RENDERER_READY", $"controlId={GetHashCode():X8}; uiThread={Dispatcher.CheckAccess()}");
            TerminalStartupTrace.Write("RENDERER_READY_REPLAY_START", $"controlId={GetHashCode():X8}; replayScheduled={scheduleFlush}; outstandingOutput={_outputFlowController.HasOutstandingOutput}");

            AppLogger.Info("Terminal", $"xterm.js renderer is ready; bounded terminal output delivery is enabled. ReplayedHistoryCharacters={replayedHistoryCharacters}.");
            DeveloperDiagnostics.LogInfo("Terminal", "xterm.js renderer is ready; bounded terminal output delivery is enabled.", new Dictionary<string, object?>
            {
                ["rendererGeneration"] = _rendererInstanceGeneration,
                ["sessionGeneration"] = activeGeneration,
                ["replayedHistoryCharacters"] = replayedHistoryCharacters,
                ["historyOwnership"] = "terminal-session",
                ["recoveryPhase"] = _rendererRecovery.Phase.ToString(),
                ["recoveryCycle"] = _rendererRecovery.Cycle,
                ["contentOmitted"] = true
            });
            RequestOutputFlush(scheduleFlush);
            TerminalStartupTrace.Write("RENDERER_READY_REPLAY_END", $"controlId={GetHashCode():X8}; replayScheduled={scheduleFlush}");

            // Auto-focus so the user can type immediately.
            ActivateTerminalHost("FlushOutputQueue");

            // Notify subscribers (e.g. MainWindow) that the terminal is ready.
            // This is the signal to start the ConPTY session so output has
            // somewhere to go as soon as it arrives.
            TerminalReady?.Invoke();
        }

        private void PulseCoordinatedOutputAvailability()
        {
            try
            {
                if (_coordinatedOutputAvailabilityPulse.CurrentCount == 0)
                    _coordinatedOutputAvailabilityPulse.Release();
            }
            catch (SemaphoreFullException)
            {
            }
        }

        private void WebView_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (sender is not WebView2 renderer ||
                !TryGetCurrentRenderer(renderer, out var lifecycle) ||
                lifecycle.IsRetired)
            {
                return;
            }

            AppLogger.Debug("Terminal", $"Terminal host received mouse activation. Button={e.ChangedButton}, WebViewFocused={TryGetWebViewKeyboardFocusWithin()}.");
            DeveloperDiagnostics.LogUserAction("Terminal", "TerminalMouseActivation", "Terminal host received mouse activation.", new Dictionary<string, object?> { ["button"] = e.ChangedButton.ToString() });
            RaiseTerminalActivated($"WebView.{e.ChangedButton}MouseDown");
            ActivateTerminalHost($"WebView.{e.ChangedButton}MouseDown");
        }

        private void WebView_GotKeyboardFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
        {
            if (sender is not WebView2 renderer ||
                !TryGetCurrentRenderer(renderer, out var lifecycle) ||
                lifecycle.IsRetired)
            {
                return;
            }

            AppLogger.Debug("Terminal", $"WebView2 host received keyboard focus. NewFocus={e.NewFocus?.GetType().Name ?? "(null)"}.");
            DeveloperDiagnostics.LogUserAction("Terminal", "TerminalKeyboardFocus", "WebView2 host received keyboard focus.", new Dictionary<string, object?> { ["newFocus"] = e.NewFocus?.GetType().FullName });
            RaiseTerminalActivated("WebView.GotKeyboardFocus");
        }

        private void WebView_LostKeyboardFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
        {
            if (sender is not WebView2 renderer ||
                !TryGetCurrentRenderer(renderer, out var lifecycle) ||
                lifecycle.IsRetired)
            {
                return;
            }

            AppLogger.Debug("Terminal", $"WebView2 host lost keyboard focus. NewFocus={e.NewFocus?.GetType().Name ?? "(null)"}.");
        }

        private void ActivateTerminalHost(string source)
        {
            if (!_webView2Available)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_webView2Available ||
                    !TryGetCurrentRenderer(out var renderer, out var lifecycle) ||
                    !TryGetCoreWebView2($"ActivateTerminalHost:{source}", out _, renderer, lifecycle))
                {
                    return;
                }

                bool focusResult;
                bool isKeyboardFocused;
                bool isKeyboardFocusWithin;
                try
                {
                    focusResult = renderer.Focus();
                    isKeyboardFocused = renderer.IsKeyboardFocused;
                    isKeyboardFocusWithin = renderer.IsKeyboardFocusWithin;
                }
                catch (Exception ex) when (IsWebView2LifecycleException(ex))
                {
                    RetireWebView2Renderer($"ActivateTerminalHost:{source}", ex, renderer, lifecycle);
                    return;
                }

                AppLogger.Debug(
                    "Terminal",
                    $"Terminal host focus requested. Source={source}, FocusResult={focusResult}, IsKeyboardFocused={isKeyboardFocused}, IsKeyboardFocusWithin={isKeyboardFocusWithin}, CoreReady=True.");
                DeveloperDiagnostics.LogUiThreadDispatch("Terminal", "TerminalFocusDispatch", "Terminal host focus requested.", Dispatcher.CheckAccess(), new Dictionary<string, object?> { ["source"] = source, ["focusResult"] = focusResult });
                PostToWebView("focus", string.Empty);
            }), System.Windows.Threading.DispatcherPriority.Input);
        }

        private void RaiseTerminalActivated(string source)
        {
            TerminalActivated?.Invoke(source);
        }

        private static string SummarizeVtControls(string data)
        {
            if (string.IsNullOrEmpty(data))
            {
                return "(none)";
            }

            var controls = new List<string>();
            for (var index = 0; index + 2 < data.Length && controls.Count < 12; index++)
            {
                if (data[index] != '\x1b' || data[index + 1] != '[')
                {
                    continue;
                }

                var end = index + 2;
                while (end < data.Length && (data[end] < '@' || data[end] > '~'))
                {
                    end++;
                }

                if (end >= data.Length)
                {
                    break;
                }

                controls.Add($"CSI {data[(index + 2)..(end + 1)]}");
                index = end;
            }

            return controls.Count == 0 ? "(none)" : string.Join(", ", controls);
        }

    }
}
