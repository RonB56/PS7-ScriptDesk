using System.Reflection;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Wpf;
using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.PowerShell.Services;
using PS7ScriptDesk.Shell.Controls;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class NativeClearWebViewProductionIntegrationTests
{
    [Fact(Timeout = 300_000)]
    public async Task NativeConsoleAndRendererStaySynchronizedAcrossMixedCycles()
    {
        var executable = Environment.GetEnvironmentVariable("PS7SCRIPT_DESK_TEST_PWSH")
            ?? throw new InvalidOperationException("An identity-verified PowerShell runtime is required.");
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER")))
            throw new InvalidOperationException("Task-local WebView2 storage is required.");

        TerminalControl? terminal = null;
        Window? window = null;
        WebView2? browser = null;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await WpfTestDispatcher.RunAsync(async () =>
        {
            terminal = new TerminalControl();
            terminal.TerminalReady += () => ready.TrySetResult();
            terminal.TerminalRendererUnavailable += reason =>
                ready.TrySetException(new InvalidOperationException("Renderer unavailable: " + reason));
            window = new Window { Content = terminal, Width = 560, Height = 350, ShowActivated = false, ShowInTaskbar = false };
            window.Show();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(45));
            browser = (WebView2?)typeof(TerminalControl).GetField("_webView", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(terminal);
            Assert.NotNull(browser?.CoreWebView2);
            // Observe only the public xterm API from the test. Restore the method as soon
            // as the live instance is captured.
            await browser!.CoreWebView2.ExecuteScriptAsync("""
                (() => {
                  const write = Terminal.prototype.write;
                  Terminal.prototype.write = function(...args) {
                    window.__sdTestTerminal = this;
                    Terminal.prototype.write = write;
                    return write.apply(this, args);
                  };
                  return true;
                })()
                """);
        });

        var runtime = new PowerShellRuntimeInfo("PowerShell 7", "Core", "7.x", new Version(7, 0),
            "x64", executable, "NativeClearWebViewIntegration", true, false, true, true);
        using var service = new PsesOwnedInteractiveSessionService(
            new ExperimentalRunFileBridgeFeatureGate(false),
            new ExperimentalRunSelectionBridgeFeatureGate(true),
            editorBridgeFeatureGate: null, loadProfilesAtStartup: false,
            externalProcessDataRootResolver: TestRepositoryPaths.CreatePsesDataRoot);
        service.VisibleOutputPublishingAsync += async (generation, _, text) =>
        {
            if (!await terminal!.WriteRawAwaitableAsync(generation, text))
                throw new InvalidOperationException("Renderer rejected native output.");
        };

        async Task<JsonElement> State(bool scrollTop = false)
        {
            JsonElement state = default;
            await WpfTestDispatcher.RunAsync(async () =>
            {
                var json = await browser!.CoreWebView2.ExecuteScriptAsync("""
                    (() => {
                      const t = window.__sdTestTerminal;
                      if (!t) return null;
                      SCROLL
                      const b = t.buffer.active;
                      const lines = [];
                      for (let i = b.baseY; i < b.baseY + t.rows; i++)
                        lines.push(b.getLine(i)?.translateToString(true) || '');
                      return { base: b.baseY, viewport: b.viewportY, x: b.cursorX, y: b.cursorY,
                        rows: t.rows, cols: t.cols, screen: lines.join('\n') };
                    })()
                    """.Replace("SCROLL", scrollTop ? "t.scrollToTop();" : ""));
                using var document = JsonDocument.Parse(json);
                state = document.RootElement.Clone();
            });
            return state;
        }

        async Task<JsonElement> Observe(Func<JsonElement, bool> predicate)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            JsonElement state = default;
            try
            {
                while (true)
                {
                    state = await State();
                    if (state.ValueKind == JsonValueKind.Object && predicate(state)) return state;
                    await Task.Delay(50, timeout.Token);
                }
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                var metadata = state.ValueKind == JsonValueKind.Object
                    ? $"base={state.GetProperty("base")}, viewport={state.GetProperty("viewport")}, x={state.GetProperty("x")}, y={state.GetProperty("y")}, prompt={state.GetProperty("screen").GetString()!.Contains("SD_PROMPT>", StringComparison.Ordinal)}, history={state.GetProperty("screen").GetString()!.Contains("HIST_", StringComparison.Ordinal)}"
                    : "renderer unavailable";
                throw new TimeoutException("Expected terminal observation was not reached. " + metadata);
            }
        }

        async Task Clear()
        {
            var id = Guid.NewGuid();
            await WpfTestDispatcher.RunAsync(() => terminal!.ClearNativeRemoteAsync(id,
                token => service.RequestNativeClearAsync(id, service.SessionGeneration, token)));
        }

        async Task Command(string command)
        {
            var id = Guid.NewGuid();
            var done = new TaskCompletionSource<LiveConsoleCommandCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Complete(LiveConsoleCommandCompletion value) { if (value.RequestId == id) done.TrySetResult(value); }
            service.InteractiveCommandCompleted += Complete;
            try
            {
                var result = await service.ExecuteConsoleCommandAsync(command, _ => { }, id);
                Assert.Equal(LiveConsoleCommandOutcome.Submitted, result.Outcome);
                await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
            }
            finally { service.InteractiveCommandCompleted -= Complete; }
        }

        try
        {
            await service.StartSessionAsync(runtime, _ => { }, Environment.CurrentDirectory).WaitAsync(TimeSpan.FromSeconds(45));
            var pid = service.ProcessId;
            var generation = service.SessionGeneration;
            await Command("function global:prompt { 'SD_PROMPT> ' }; $global:clearValue = 73; $global:clearDir = (Get-Location).Path");
            foreach (var diagnostics in new[] { false, true })
            {
                if (diagnostics) DeveloperDiagnostics.Enable(reason: "R5 native clear integration");
                else DeveloperDiagnostics.Disable("R5 native clear integration");
                for (var cycle = 0; cycle < 6; cycle++)
                {
                    await Command("1..100 | ForEach-Object { 'HIST_' + $_ }");
                    await Observe(s => s.GetProperty("base").GetInt32() > 0);
                    var scrolled = await State(scrollTop: true);
                    Assert.True(scrolled.GetProperty("viewport").GetInt32() < scrolled.GetProperty("base").GetInt32());
                    await Clear();
                    var cleared = await Observe(s => s.GetProperty("base").GetInt32() == 0 &&
                        s.GetProperty("viewport").GetInt32() == 0 &&
                        s.GetProperty("screen").GetString()!.Contains("SD_PROMPT>", StringComparison.Ordinal));
                    var screen = cleared.GetProperty("screen").GetString()!;
                    Assert.DoesNotContain("HIST_", screen);
                    Assert.Equal(1, screen.Split("SD_PROMPT>", StringSplitOptions.None).Length - 1);
                    await Clear();

                    // Position the native cursor inside a wrapped, unfinished command.
                    var padding = new string(' ', cleared.GetProperty("cols").GetInt32() + 12);
                    await service.WriteRawInputAsync("Write-Output" + padding + "('EDIT_' + 'AC')");
                    var typed = await Observe(s => s.GetProperty("screen").GetString()!.Replace(Environment.NewLine, "", StringComparison.Ordinal)
                        .Replace((char)10, ' ').Replace(" ", "", StringComparison.Ordinal)
                        .Contains("('EDIT_'+'AC')", StringComparison.Ordinal));
                    await service.WriteRawInputAsync("\u001b[D\u001b[D\u001b[D");
                    var moved = await Observe(s => s.GetProperty("x").GetInt32() != typed.GetProperty("x").GetInt32() ||
                        s.GetProperty("y").GetInt32() != typed.GetProperty("y").GetInt32());
                    await Clear();
                    var after = await State();
                    Assert.Equal(moved.GetProperty("x").GetInt32(), after.GetProperty("x").GetInt32());
                    await service.WriteRawInputAsync("B\r");
                    await Observe(s => s.GetProperty("screen").GetString()!.Contains("EDIT_ABC", StringComparison.Ordinal));
                    // Native keyboard clear remains separately bound to PSReadLine.
                    await service.WriteRawInputAsync("\u000c");
                    await Observe(s => s.GetProperty("screen").GetString()!.Contains("SD_PROMPT>", StringComparison.Ordinal));
                    var editor = await service.ExecuteStructuredScriptAsync(Guid.NewGuid(), generation, "R5 selection",
                        "Write-Output ('EDITOR_' + $global:clearValue)", true, _ => { }, CancellationToken.None,
                        mode: EditorExecutionMode.RunSelection, directRunSelectionApproved: true).WaitAsync(TimeSpan.FromSeconds(30));
                    Assert.Equal(EditorExecutionStatus.Completed, editor.Status);
                    await Observe(s => s.GetProperty("screen").GetString()!.Contains("EDITOR_73", StringComparison.Ordinal));
                    await Clear();
                    await Command("Write-Output ('STATE_' + $global:clearValue + '|' + ((Get-Location).Path -eq $global:clearDir))");
                    await Observe(s => s.GetProperty("screen").GetString()!.Contains("STATE_73|True", StringComparison.Ordinal));
                    Assert.Equal(pid, service.ProcessId);
                    Assert.Equal(generation, service.SessionGeneration);
                }
            }

            // A toolbar clear must leave unrelated native input operations alone.
            foreach (var secure in new[] { false, true })
            {
                var prompt = secure ? "SECURE_INPUT_READY>" : "PLAIN_INPUT_READY>";
                var command = Command("$null = Read-Host " + (secure ? "-AsSecureString " : "") + "'" + prompt + "'");
                await Observe(s => s.GetProperty("screen").GetString()!.Contains(prompt, StringComparison.Ordinal));
                await Assert.ThrowsAsync<InvalidOperationException>(Clear);
                await service.WriteRawInputAsync("test-input" + "\r");
                await command.WaitAsync(TimeSpan.FromSeconds(20));
            }

            // Native Ctrl+L clears the screen while retaining historical scrollback.
            await Command("Write-Output ('KEY_' + (Get-PSReadLineKeyHandler -Chord Ctrl+l).Function)");
            await Observe(s => s.GetProperty("screen").GetString()!.Contains("KEY_ClearScreen", StringComparison.Ordinal));
            await Command("1..100 | ForEach-Object { 'HIST_' + $_ }");
            await Observe(s => s.GetProperty("base").GetInt32() > 0 &&
                s.GetProperty("screen").GetString()!.Contains("HIST_100", StringComparison.Ordinal) &&
                s.GetProperty("screen").GetString()!.Contains("SD_PROMPT>", StringComparison.Ordinal));
            await service.WriteRawInputAsync("\u000c");
            var keyboardClear = await Observe(s => s.GetProperty("base").GetInt32() > 0 &&
                !s.GetProperty("screen").GetString()!.Contains("HIST_", StringComparison.Ordinal) &&
                s.GetProperty("screen").GetString()!.Contains("SD_PROMPT>", StringComparison.Ordinal));
            Assert.True(keyboardClear.GetProperty("base").GetInt32() > 0);
            await Clear();
            await Observe(s => s.GetProperty("base").GetInt32() == 0);

            // The toolbar invokes the function directly and leaves custom bindings intact.
            await Command("Set-PSReadLineKeyHandler -Chord Ctrl+l -Function BeginningOfLine");
            await service.WriteRawInputAsync("Write-Output ('BIND_' + 'AC')");
            await Observe(s => s.GetProperty("screen").GetString()!.Contains("Write-Output ('BIND_' + 'AC')", StringComparison.Ordinal));
            await service.WriteRawInputAsync("\u000c");
            var atBeginning = await Observe(s => s.GetProperty("x").GetInt32() == "SD_PROMPT> ".Length);
            await Clear();
            var afterBindingClear = await State();
            Assert.Equal(atBeginning.GetProperty("x").GetInt32(), afterBindingClear.GetProperty("x").GetInt32());
            await service.WriteRawInputAsync("\u001b[C");
            await Observe(s => s.GetProperty("x").GetInt32() > atBeginning.GetProperty("x").GetInt32());
            await service.WriteRawInputAsync("\u000c");
            await Observe(s => s.GetProperty("x").GetInt32() == atBeginning.GetProperty("x").GetInt32());
            await service.WriteRawInputAsync("\u0003");
            await Observe(s => s.GetProperty("screen").GetString()!.Contains("SD_PROMPT>", StringComparison.Ordinal));
            await Command("Set-PSReadLineKeyHandler -Chord Ctrl+l -Function ClearScreen");


        }
        finally
        {
            DeveloperDiagnostics.Disable("R5 native clear integration complete");
            await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(20));
            WpfTestDispatcher.Run(() => window?.Close());
        }
    }
}
