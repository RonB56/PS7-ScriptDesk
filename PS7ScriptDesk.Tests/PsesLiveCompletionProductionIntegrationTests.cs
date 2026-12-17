using System.Collections.Concurrent;
using System.Diagnostics;
using ICSharpCode.AvalonEdit;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.Shell;
using PS7ScriptDesk.Shell.Editor;
using PS7ScriptDesk.PowerShell.Services;
using Xunit.Abstractions;

namespace PS7ScriptDesk.Tests;

[Collection(PsesOwnedSessionEnvironmentCollection.Name)]
public sealed class PsesLiveCompletionProductionIntegrationTests
{
    private readonly ITestOutputHelper _output;

    public PsesLiveCompletionProductionIntegrationTests(ITestOutputHelper output) => _output = output;

    [Fact(Timeout = 90_000)]
    public async Task QualifiedTypeCompletionCapturesActualPsesItemsAndReplacementContract()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        if (runtime is null || string.IsNullOrWhiteSpace(psesRoot) ||
            !File.Exists(Path.Combine(psesRoot, "PowerShellEditorServices", "Start-EditorServices.ps1")))
        {
            throw Xunit.Sdk.SkipException.ForSkip("Qualified type probe requires PowerShell 7 and the maintained PSES runtime root.");
        }

        using var service = CreateTaskLocalService();
        await service.StartSessionAsync(runtime, _ => { }, Environment.CurrentDirectory).WaitAsync(TimeSpan.FromSeconds(45));
        try
        {
            const string script = "[System.IO.fi]";
            var caretOffset = script.Length - 1;
            var result = await service.GetLiveCompletionsAsync(
                "untitled:ps7scriptdesk/qualified-type-probe.ps1",
                script,
                caretOffset).WaitAsync(TimeSpan.FromSeconds(20));

            Assert.NotNull(result);
            var fileInfo = Assert.Single(result!.Items, item =>
                item.CompletionText.Equals("System.IO.FileInfo", StringComparison.OrdinalIgnoreCase));
            _output.WriteLine($"Provider=PsesOwnedInteractiveSessionService -> PsesLanguageServiceClient; RequestContext=qualified-type; Document={script}; CaretOffset={caretOffset}; ReplacementIndex={result.ReplacementIndex}; ReplacementLength={result.ReplacementLength}");
            foreach (var item in result.Items)
            {
                _output.WriteLine($"Kind={item.Kind}; Label={item.ListItemText}; InsertionText={item.CompletionText}; Tooltip={item.Tooltip}");
            }

            Assert.Equal(CompletionItemKind.Type, PowerShellIntelliSenseService.MapCompletionKindForTesting(fileInfo.Kind));
            Assert.True(result.ReplacementIndex >= 1);
            Assert.True(result.ReplacementIndex + result.ReplacementLength <= caretOffset);
        }
        finally
        {
            await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    [Fact(Timeout = 90_000)]
    public async Task StructuredTerminatingError_IsReportedFailedAndSessionRecovers()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        if (runtime is null || string.IsNullOrWhiteSpace(psesRoot) ||
            !File.Exists(Path.Combine(psesRoot, "PowerShellEditorServices", "Start-EditorServices.ps1")))
        {
            throw Xunit.Sdk.SkipException.ForSkip("Structured error integration requires PowerShell 7 and the recovered PSES root.");
        }

        using var service = CreateTaskLocalService();
        var output = new ConcurrentQueue<string>();
        await service.StartSessionAsync(runtime, record => output.Enqueue(record.Text), Environment.CurrentDirectory)
            .WaitAsync(TimeSpan.FromSeconds(45));
        try
        {
            var readiness = await service.GetEditorExecutionReadinessAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));
            _output.WriteLine($"EditorReadiness={readiness.IsReady}; DebugServerActive={readiness.DebugServerActive}; DebuggerContextActive={readiness.DebuggerContextActive}; DebugExecutionActive={readiness.DebugExecutionActive}; DebuggerStopped={readiness.DebuggerStopped}; ForegroundExecutionActive={readiness.ForegroundExecutionActive}");
            Assert.True(readiness.IsReady,
                "The authenticated PSES bridge should admit editor execution when no debugger owns the runspace, even if the DAP transport is not active.");

            var failure = await service.ExecuteStructuredScriptAsync(
                Guid.NewGuid(), service.SessionGeneration, "terminating-error-fixture",
                "throw 'PS7SD_EXPECTED_TERMINATING_ERROR'",
                executeInCurrentScope: false,
                record => output.Enqueue(record.Text))
                .WaitAsync(TimeSpan.FromSeconds(20));

            var recovery = await service.ExecuteStructuredScriptAsync(
                Guid.NewGuid(), service.SessionGeneration, "after-error-fixture",
                "$global:PS7SD_AfterErrorRecovery = 'ready'; Write-Output ('PS7SD_RECOVERY_' + 'SUCCESS')",
                executeInCurrentScope: false,
                record => output.Enqueue(record.Text))
                .WaitAsync(TimeSpan.FromSeconds(20));

            Assert.True(failure.Status == EditorExecutionStatus.Failed,
                $"Expected the PSES structured operation to report Failed; got {failure.Status}. ErrorMessage={failure.ErrorMessage ?? "<none>"}; outputTail={string.Join(" | ", output.TakeLast(8))}");
            Assert.True(recovery.Status == EditorExecutionStatus.Completed,
                $"Expected same-session recovery to complete; got {recovery.Status}. ErrorMessage={recovery.ErrorMessage ?? "<none>"}; outputTail={string.Join(" | ", output.TakeLast(12))}");
            Assert.True(service.IsSessionRunning);
            Assert.True(service.IsInputWritable);
        }
        finally
        {
            await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    [Fact(Timeout = 120_000)]
    public async Task ConsoleStateIsVisibleToAuthoritativeLiveCompletionAndPersistsAcrossExecution()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        if (runtime is null || string.IsNullOrWhiteSpace(psesRoot) ||
            !File.Exists(Path.Combine(psesRoot, "PowerShellEditorServices", "Start-EditorServices.ps1")))
        {
            throw Xunit.Sdk.SkipException.ForSkip("Live completion integration requires PowerShell 7 and the recovered PSES root.");
        }

        using var service = CreateTaskLocalService();
        var output = new ConcurrentQueue<string>();
        await service.StartSessionAsync(runtime, record => output.Enqueue(record.Text), Environment.CurrentDirectory)
            .WaitAsync(TimeSpan.FromSeconds(45));
        try
        {
            Assert.True(service.IsLiveCompletionAvailable);

            var variableToken = $"ISE_LIVE_{Guid.NewGuid():N}";
            await service.WriteRawInputAsync($"${variableToken} = 'SharedSessionVerified'; Write-Output 'LIVE_VARIABLE_READY'\r")
                .WaitAsync(TimeSpan.FromSeconds(10));
            await WaitForAsync(output, "LIVE_VARIABLE_READY", TimeSpan.FromSeconds(15));

            var variableResult = await service.GetLiveCompletionsAsync(
                "untitled:ps7scriptdesk/live-probe.ps1",
                "$" + variableToken[..12],
                variableToken[..12].Length + 1)
                .WaitAsync(TimeSpan.FromSeconds(15));
            Assert.NotNull(variableResult);
            Assert.Contains(variableResult!.Items, item => item.CompletionText.Contains(variableToken, StringComparison.OrdinalIgnoreCase));

            await service.WriteRawInputAsync("$Customer = [PSCustomObject]@{ Name = 'Ron'; AccountNumber = 123; Active = $true }; Write-Output 'LIVE_OBJECT_READY'\r")
                .WaitAsync(TimeSpan.FromSeconds(10));
            await WaitForAsync(output, "LIVE_OBJECT_READY", TimeSpan.FromSeconds(15));

            var objectResult = await service.GetLiveCompletionsAsync(
                "untitled:ps7scriptdesk/live-probe.ps1",
                "$Customer.",
                "$Customer.".Length)
                .WaitAsync(TimeSpan.FromSeconds(15));
            Assert.NotNull(objectResult);
            Assert.Contains(objectResult!.Items, item => string.Equals(item.CompletionText, "Name", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(objectResult.Items, item => string.Equals(item.CompletionText, "AccountNumber", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(objectResult.Items, item => string.Equals(item.CompletionText, "Active", StringComparison.OrdinalIgnoreCase));

            await service.WriteRawInputAsync("$Customer | Add-Member -NotePropertyName Region -NotePropertyValue 'North' -Force; Write-Output 'LIVE_OBJECT_MUTATED'\r")
                .WaitAsync(TimeSpan.FromSeconds(10));
            await WaitForAsync(output, "LIVE_OBJECT_MUTATED", TimeSpan.FromSeconds(15));
            var mutatedObjectResult = await service.GetLiveCompletionsAsync(
                "untitled:ps7scriptdesk/live-probe.ps1",
                "$Customer.",
                "$Customer.".Length)
                .WaitAsync(TimeSpan.FromSeconds(15));
            Assert.NotNull(mutatedObjectResult);
            Assert.Contains(mutatedObjectResult!.Items, item => string.Equals(item.CompletionText, "Region", StringComparison.OrdinalIgnoreCase));

            var editorVariable = $"$Orders = [PSCustomObject]@{{ Count = 42; Status = 'Ready' }}";
            await service.ExecuteScriptAsync("live completion probe", editorVariable, record => output.Enqueue(record.Text), executeInCurrentScope: true)
                .WaitAsync(TimeSpan.FromSeconds(20));
            await service.WriteRawInputAsync("$Orders.Count; Write-Output 'LIVE_EDITOR_STATE_READY'\r").WaitAsync(TimeSpan.FromSeconds(10));
            await WaitForAsync(output, "42", TimeSpan.FromSeconds(15));

            var functionName = "Get-SessionProbe";
            await service.WriteRawInputAsync("function Get-SessionProbe { 'SessionVerified' }; Write-Output 'LIVE_FUNCTION_READY'\r")
                .WaitAsync(TimeSpan.FromSeconds(10));
            await WaitForAsync(output, "LIVE_FUNCTION_READY", TimeSpan.FromSeconds(15));
            var functionResult = await service.GetLiveCompletionsAsync(
                "untitled:ps7scriptdesk/live-probe.ps1",
                "Get-Sess",
                "Get-Sess".Length)
                .WaitAsync(TimeSpan.FromSeconds(15));
            Assert.NotNull(functionResult);
            Assert.Contains(functionResult!.Items, item => string.Equals(item.CompletionText, functionName, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    [Fact(Timeout = 90_000)]
    public async Task GetChildItemParameterCompletionRetainsValidAndCommonParameters()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        if (runtime is null || string.IsNullOrWhiteSpace(psesRoot) ||
            !File.Exists(Path.Combine(psesRoot, "PowerShellEditorServices", "Start-EditorServices.ps1")))
        {
            throw Xunit.Sdk.SkipException.ForSkip("Get-ChildItem parameter completion integration requires PowerShell 7 and PSES.");
        }

        using var service = CreateTaskLocalService();
        await service.StartSessionAsync(runtime, _ => { }, Environment.CurrentDirectory).WaitAsync(TimeSpan.FromSeconds(45));
        try
        {
            const string script = "Get-ChildItem -Path C:\\ -Recurse -Force";
            var caretOffset = script.LastIndexOf("-Force", StringComparison.Ordinal) + 1;
            var result = await service.GetLiveCompletionsAsync(
                "untitled:ps7scriptdesk/get-childitem-parameters.ps1",
                script,
                caretOffset).WaitAsync(TimeSpan.FromSeconds(15));

            Assert.NotNull(result);
            var rawCompletions = result!.Items
                .Select(item => item.ListItemText)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Contains("-ErrorAction", rawCompletions);
            Assert.Contains("-WarningAction", rawCompletions);

            var dispatcherOperation = WpfTestDispatcher.Dispatcher.InvokeAsync(async () =>
            {
                var editor = new TextEditor { Document = new ICSharpCode.AvalonEdit.Document.TextDocument(script) };
                editor.CaretOffset = caretOffset;
                using var intelliSense = new PowerShellIntelliSenseService(service);
                var window = await intelliSense.ShowCompletionAsync(
                    editor,
                    runtime.ExecutablePath,
                    includeEngine: true,
                    engineWaitMilliseconds: 1500);
                try
                {
                    return window?.CompletionList.CompletionData
                        .Cast<PowerShellCompletionData>()
                        .Select(item => item.Text)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase)
                        ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }
                finally
                {
                    window?.Close();
                }
            });
            var displayTask = await dispatcherOperation.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var displayedCompletions = await displayTask.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Contains("-ErrorAction", displayedCompletions);
            Assert.Contains("-WarningAction", displayedCompletions);
            Assert.Contains("-Force", displayedCompletions);
            Assert.DoesNotContain("-Path", displayedCompletions);
            Assert.DoesNotContain("-Recurse", displayedCompletions);
        }
        finally
        {
            await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    private static async Task WaitForAsync(ConcurrentQueue<string> output, string expected, TimeSpan timeout)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < deadline)
        {
            if (output.Any(item => item.Contains(expected, StringComparison.OrdinalIgnoreCase))) return;
            await Task.Delay(50);
        }

        Assert.Contains(output, item => item.Contains(expected, StringComparison.OrdinalIgnoreCase));
    }

    private static PowerShellRuntimeInfo? FindRuntime()
    {
        var configured = Environment.GetEnvironmentVariable("PS7SCRIPT_DESK_TEST_PWSH");
        var candidates = new[] { configured, Environment.GetEnvironmentVariable("PS7SCRIPTDESK_POWERSHELL"), @"C:\Program Files\PowerShell\7\pwsh.exe", "pwsh" }
            .Where(item => !string.IsNullOrWhiteSpace(item));
        foreach (var candidate in candidates)
        {
            var path = candidate!;
            if (!Path.IsPathRooted(path))
            {
                try
                {
                    using var probe = Process.Start(new ProcessStartInfo("where.exe", path) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
                    path = probe?.StandardOutput.ReadToEnd().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? path;
                    probe?.WaitForExit(3000);
                }
                catch { }
            }

            if (!File.Exists(path)) continue;
            return new PowerShellRuntimeInfo("Live PowerShell", "Core", "7.x", new Version(7, 0), "x64", path, "LiveCompletion", true, false, true, true);
        }

        return null;
    }

    private static PsesOwnedInteractiveSessionService CreateTaskLocalService()
    {
        var taskRoot = Path.GetFullPath(TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work"));
        var configuredRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_TEST_APPLICATION_DATA_ROOT")
            ?? throw new InvalidOperationException("Task-local PSES application-data root must be configured.");
        var root = Path.GetFullPath(configuredRoot);
        if (!root.StartsWith(taskRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("PSES application-data root must remain beneath Codex_Work.");
        var sessionRoot = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sessionRoot);
        return new PsesOwnedInteractiveSessionService(
            experimentalRunFileBridge: null,
            experimentalRunSelectionBridge: null,
            editorBridgeFeatureGate: null,
            loadProfilesAtStartup: false,
            externalProcessDataRootResolver: () => sessionRoot);
    }
}
