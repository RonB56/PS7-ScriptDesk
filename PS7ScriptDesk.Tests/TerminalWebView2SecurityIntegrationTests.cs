using System.Reflection;
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using PS7ScriptDesk.Shell.Controls;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class TerminalWebView2SecurityIntegrationTests
{
    [Fact(Timeout = 45_000)]
    public async Task HostBootstrapIsBoundToItsDocumentAndUntrustedNavigationCannotUseTheBridge()
    {
        var profilePath = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_WEBVIEW2_USER_DATA");
        if (string.IsNullOrWhiteSpace(profilePath) || !Path.IsPathFullyQualified(profilePath))
            throw new InvalidOperationException("The WebView2 security test requires task-local PS7SCRIPTDESK_WEBVIEW2_USER_DATA.");

        Directory.CreateDirectory(profilePath);
        var previousProfilePath = Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER");
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", profilePath);

        try
        {
            await WpfTestDispatcher.RunAsync(async () =>
            {
                var terminal = new TerminalControl();
                var acceptedInput = new List<string>();
                var initialReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                terminal.UserInput += acceptedInput.Add;
                terminal.TerminalReady += () => initialReady.TrySetResult(true);

                var window = new Window
                {
                    Content = terminal,
                    Width = 800,
                    Height = 480,
                    ShowInTaskbar = false,
                    WindowStyle = WindowStyle.ToolWindow
                };

                try
                {
                    window.Show();
                    await initialReady.Task.WaitAsync(TimeSpan.FromSeconds(20));

                    var generation = terminal.RendererGeneration;
                    Assert.True(generation > 0);
                    var core = GetCurrentCoreWebView2(terminal);
                    Assert.Equal("about:blank", core.Source);
                    Assert.Null(GetField(terminal, "_pendingTerminalBootstrapNavigationCoreWebView2"));
                    Assert.Null(GetField(terminal, "_pendingTerminalBootstrapNonce"));

                    var expectedNonce = Guid.NewGuid().ToString("N");
                    SetField(terminal, "_pendingTerminalBootstrapNavigationCoreWebView2", core);
                    SetField(terminal, "_pendingTerminalBootstrapNavigationGeneration", generation);
                    SetField(terminal, "_pendingTerminalBootstrapNonce", expectedNonce);

                    var hostileHtml = BuildSyntheticInputDocument("UNTRUSTED_DATA_NAVIGATION", generation);
                    var hostileAttempt = TrackNextNavigation(core);
                    core.NavigateToString(hostileHtml);
                    var blockedHostile = await hostileAttempt.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.True(blockedHostile.Cancelled, "A data document without the host bootstrap nonce must be canceled.");
                    var hostileCompletion = await hostileAttempt.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.False(hostileCompletion.IsSuccess);
                    Assert.Equal(CoreWebView2WebErrorStatus.OperationCanceled, hostileCompletion.WebErrorStatus);
                    Assert.Empty(acceptedInput);
                    Assert.Equal(generation, terminal.RendererGeneration);
                    Assert.True((bool)GetField(terminal, "_isReady")!);
                    Assert.Null(GetField(terminal, "_pendingTerminalBootstrapNavigationCoreWebView2"));
                    Assert.Null(GetField(terminal, "_pendingTerminalBootstrapNonce"));

                    var laterAttempt = TrackNextNavigation(core);
                    core.NavigateToString(BuildSyntheticInputDocument("UNTRUSTED_AFTER_BOOTSTRAP", generation));
                    var blockedLater = await laterAttempt.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.True(blockedLater.Cancelled, "A subsequent data navigation must be canceled after the one-use allowance is cleared.");
                    var laterCompletion = await laterAttempt.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.False(laterCompletion.IsSuccess);
                    Assert.Empty(acceptedInput);
                    Assert.Equal(generation, terminal.RendererGeneration);
                    Assert.True((bool)GetField(terminal, "_isReady")!);

                    await core.ExecuteScriptAsync(BuildInputPostMessage("STALE_RENDERER_INPUT", generation - 1));
                    await Task.Delay(100);
                    Assert.Empty(acceptedInput);

                    const string currentInput = "CURRENT_RENDERER_INPUT";
                    await core.ExecuteScriptAsync(BuildInputPostMessage(currentInput, generation));
                    await WaitUntilAsync(() => acceptedInput.Count == 1, TimeSpan.FromSeconds(3));
                    Assert.Equal(currentInput, Assert.Single(acceptedInput));

                    var replacementReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    terminal.TerminalReady += () =>
                    {
                        if (terminal.RendererGeneration > generation)
                            replacementReady.TrySetResult(true);
                    };
                    RetireCurrentRenderer(terminal);
                    terminal.ResetRendererForRetry();
                    await replacementReady.Task.WaitAsync(TimeSpan.FromSeconds(15));

                    Assert.Equal(generation + 1, terminal.RendererGeneration);
                    var replacementCore = GetCurrentCoreWebView2(terminal);
                    await replacementCore.ExecuteScriptAsync(BuildInputPostMessage("STALE_AFTER_RECREATION", generation));
                    await Task.Delay(100);
                    Assert.Equal(new[] { currentInput }, acceptedInput);

                    var pendingNonce = Guid.NewGuid().ToString("N");
                    SetField(terminal, "_pendingTerminalBootstrapNavigationCoreWebView2", replacementCore);
                    SetField(terminal, "_pendingTerminalBootstrapNavigationGeneration", generation + 1);
                    SetField(terminal, "_pendingTerminalBootstrapNonce", pendingNonce);
                    SetField(terminal, "_pendingTerminalBootstrapDocument", BuildSyntheticInputDocument("PENDING_HOST_BOOTSTRAP", generation + 1));
                    var directBlankStarted = new TaskCompletionSource<NavigationStart>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var directBlankCompleted = new TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
                    ulong? directBlankNavigationId = null;
                    replacementCore.NavigationStarting += (_, args) =>
                    {
                        if (string.Equals(args.Uri, "about:blank", StringComparison.OrdinalIgnoreCase))
                        {
                            directBlankNavigationId = args.NavigationId;
                            directBlankStarted.TrySetResult(new NavigationStart(args.NavigationId, args.Cancel));
                        }
                    };
                    replacementCore.NavigationCompleted += (_, args) =>
                    {
                        if (directBlankNavigationId == args.NavigationId)
                            directBlankCompleted.TrySetResult(args);
                    };
                    replacementCore.Navigate("about:blank");
                    var directBlank = await directBlankStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.False(directBlank.Cancelled, "Direct about:blank remains an allowed terminal document source.");
                    var directBlankResult = await directBlankCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.True(directBlankResult.IsSuccess);
                    Assert.Null(GetField(terminal, "_pendingTerminalBootstrapNavigationCoreWebView2"));
                    Assert.Null(GetField(terminal, "_pendingTerminalBootstrapNonce"));
                    Assert.Null(GetField(terminal, "_pendingTerminalBootstrapDocument"));
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", previousProfilePath);
        }
    }

    private static (TaskCompletionSource<NavigationStart> Started, TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs> Completed)
        TrackNextNavigation(CoreWebView2 core)
    {
        var started = new TaskCompletionSource<NavigationStart>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong? navigationId = null;
        core.NavigationStarting += (_, args) =>
        {
            if (!args.Uri.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase)) return;
            navigationId = args.NavigationId;
            started.TrySetResult(new NavigationStart(args.NavigationId, args.Cancel));
        };
        core.NavigationCompleted += (_, args) =>
        {
            if (navigationId == args.NavigationId)
                completed.TrySetResult(args);
        };
        return (started, completed);
    }

    private static string BuildSyntheticInputDocument(string marker, int rendererGeneration)
        => "<!doctype html><meta charset='utf-8'><script>window.chrome.webview.postMessage(JSON.stringify({type:'input',data:'" +
           marker + "',rendererGeneration:" + rendererGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture) +
           "}));</script>";

    private static string BuildInputPostMessage(string input, int rendererGeneration)
        => "window.chrome.webview.postMessage(JSON.stringify(" + JsonSerializer.Serialize(new
        {
            type = "input",
            data = input,
            rendererGeneration
        }) + "));";

    private static CoreWebView2 GetCurrentCoreWebView2(TerminalControl terminal)
        => ((WebView2)GetField(terminal, "_webView")!).CoreWebView2
           ?? throw new InvalidOperationException("Terminal renderer has no CoreWebView2 instance.");

    private static object? GetField(TerminalControl terminal, string name)
        => typeof(TerminalControl).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(terminal);

    private static void SetField(TerminalControl terminal, string name, object? value)
        => typeof(TerminalControl).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(terminal, value);

    private static void RetireCurrentRenderer(TerminalControl terminal)
    {
        var method = typeof(TerminalControl).GetMethod("RetireWebView2Renderer", BindingFlags.Instance | BindingFlags.NonPublic)!;
        method.Invoke(terminal, new object?[] { "SecurityIntegrationTest", null, null, null });
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < deadline)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        Assert.True(condition(), "The expected WebView2 behavior was not observed before the timeout.");
    }

    private sealed record NavigationStart(ulong NavigationId, bool Cancelled);
}
