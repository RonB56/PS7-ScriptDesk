using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.PowerShell.Services;

namespace PS7ScriptDesk.Tests;

[Collection(PsesOwnedSessionEnvironmentCollection.Name)]
public sealed class RunFileSnapshotBehaviorTests
{
    [Fact]
    public async Task UnsavedSnapshotUsesPrivateTempRegardlessOfConsoleWorkingDirectoryAndPreservesUtf8Text()
    {
        var requestId = Guid.NewGuid();
        var systemDirectory = OperatingSystem.IsWindows() ? Environment.SystemDirectory : "/";
        var expectedDirectory = Path.Combine(Path.GetTempPath(), "PS7ScriptDesk", "EditorExecution");

        var selectedDirectory = PsesOwnedInteractiveSessionService.GetRunFileSnapshotDirectory(null, systemDirectory);
        var afterWorkingDirectoryChange = PsesOwnedInteractiveSessionService.GetRunFileSnapshotDirectory(null, Path.GetTempPath());
        Assert.Equal(expectedDirectory, selectedDirectory);
        Assert.Equal(expectedDirectory, afterWorkingDirectoryChange);

        var text = "# π\r\nWrite-Output 'snapshot'\n";
        var path = await PsesOwnedInteractiveSessionService.CreateRunFileSnapshotAsync(
            selectedDirectory, applicationOwnedDirectory: true, requestId, text);
        try
        {
            Assert.Equal(Path.Combine(expectedDirectory, $".ps7sd-editor-{requestId:N}.ps1"), path);
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.False(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
            Assert.Equal(text, Encoding.UTF8.GetString(bytes));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task MatchingSavedFileUsesOriginalAndDirtyFileStagesBesideIt()
    {
        var directory = Path.Combine(Path.GetTempPath(), "PS7ScriptDesk-RunFileTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var savedPath = Path.Combine(directory, "saved.ps1");
        const string savedText = "Write-Output 'saved'";
        await File.WriteAllTextAsync(savedPath, savedText, new UTF8Encoding(false));
        try
        {
            var matchingPath = PsesOwnedInteractiveSessionService.TryOpenMatchingSavedScript(savedPath, savedText, out var readLock);
            using (readLock)
                Assert.Equal(Path.GetFullPath(savedPath), matchingPath);

            var adjacentDirectory = PsesOwnedInteractiveSessionService.GetRunFileSnapshotDirectory(savedPath, Environment.SystemDirectory);
            Assert.Equal(directory, adjacentDirectory);
            var snapshot = await PsesOwnedInteractiveSessionService.CreateRunFileSnapshotAsync(
                adjacentDirectory, applicationOwnedDirectory: false, Guid.NewGuid(), "Write-Output 'dirty'");
            try
            {
                Assert.Equal(directory, Path.GetDirectoryName(snapshot));
            }
            finally
            {
                File.Delete(snapshot);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task MissingAdjacentDirectoryFailsWithoutCreatingItOrFallingBackToTemp()
    {
        var root = Path.Combine(Path.GetTempPath(), "PS7ScriptDesk-RunFileTests", Guid.NewGuid().ToString("N"));
        var missingDirectory = Path.Combine(root, "missing");
        var savedPath = Path.Combine(missingDirectory, "dirty.ps1");

        var requestId = Guid.NewGuid();
        Assert.Throws<DirectoryNotFoundException>(() =>
            PsesOwnedInteractiveSessionService.GetRunFileSnapshotDirectory(savedPath, Environment.SystemDirectory));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            PsesOwnedInteractiveSessionService.CreateRunFileSnapshotAsync(
                missingDirectory, applicationOwnedDirectory: false, requestId, "Write-Output 'dirty'"));
        Assert.False(Directory.Exists(missingDirectory));
        Assert.False(File.Exists(Path.Combine(Path.GetTempPath(), "PS7ScriptDesk", "EditorExecution", $".ps7sd-editor-{requestId:N}.ps1")));
    }

    [Fact(Timeout = 180_000)]
    public async Task BridgeStagingRejectionPreservesSessionAndSuccessfulUnsavedRunCleansSnapshot()
    {
        var runtimePath = PowerShellCompletionTestRuntime.ResolveExecutable()
            ?? throw new InvalidOperationException("The selected PowerShell runtime is required.");
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT")
            ?? Path.Combine(AppContext.BaseDirectory, "PSES");
        Assert.True(File.Exists(Path.Combine(psesRoot, "PowerShellEditorServices", "Start-EditorServices.ps1")));
        var configuredRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_TEST_APPLICATION_DATA_ROOT")
            ?? throw new InvalidOperationException("Task-local PSES application-data root is required.");
        var evidenceRoot = Path.GetFullPath(TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work"));
        var root = Path.GetFullPath(configuredRoot);
        Assert.StartsWith(evidenceRoot + Path.DirectorySeparatorChar, root, StringComparison.OrdinalIgnoreCase);
        var fixture = Path.Combine(root, "run-file-" + Guid.NewGuid().ToString("N"));
        var startupDirectory = Path.Combine(fixture, "startup");
        var changedDirectory = Path.Combine(fixture, "changed");
        var documentDirectory = Path.Combine(fixture, "documents");
        var temp = Path.Combine(fixture, "temp");
        foreach (var directory in new[] { startupDirectory, changedDirectory, documentDirectory, temp })
            Directory.CreateDirectory(directory);

        var previousTemp = Environment.GetEnvironmentVariable("TEMP");
        var previousTmp = Environment.GetEnvironmentVariable("TMP");
        Environment.SetEnvironmentVariable("TEMP", temp);
        Environment.SetEnvironmentVariable("TMP", temp);
        var runtime = new PowerShellRuntimeInfo("PowerShell 7", "Core", "7.x", new Version(7, 7, 1),
            "x64", runtimePath, "R3-RunFile", true, false, true, true);
        using var service = new PsesOwnedInteractiveSessionService(
            experimentalRunFileBridge: null, experimentalRunSelectionBridge: null,
            editorBridgeFeatureGate: new PsesEditorBridgeFeatureGate(isEnabled: true),
            loadProfilesAtStartup: false, externalProcessDataRootResolver: () => fixture);
        var output = new ConcurrentQueue<string>();
        service.RawOutputReceived += (_, text) => output.Enqueue(text);
        try
        {
            Assert.False(string.Equals(Path.GetFullPath(Environment.CurrentDirectory), startupDirectory, StringComparison.OrdinalIgnoreCase));
            await service.StartSessionAsync(runtime, _ => { }, startupDirectory).WaitAsync(TimeSpan.FromSeconds(45));
            var processId = service.ProcessId;
            var generation = service.SessionGeneration;

            var initial = await ReadNativeLocationAsync(service, output, null);
            Assert.Equal(startupDirectory, initial.Directory, ignoreCase: true);

            var changed = await ReadNativeLocationAsync(service, output, changedDirectory);
            Assert.Equal(changedDirectory, changed.Directory, ignoreCase: true);

            var missing = Path.Combine(fixture, "missing", "dirty.ps1");
            var rejected = await service.ExecuteStructuredScriptAsync(Guid.NewGuid(), generation,
                "missing saved document", "Write-Output 'must not run'", false, _ => { },
                mode: EditorExecutionMode.ScriptCall, savedScriptPath: missing).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(EditorExecutionStatus.Rejected, rejected.Status);
            Assert.False(rejected.CompletionObserved);
            Assert.False(rejected.RecoveryRequired);
            Assert.True(service.IsInputWritable);
            Assert.False(service.IsCommandInProgress);

            var savedPath = Path.Combine(documentDirectory, "saved.ps1");
            var savedMarker = "R3_" + Guid.NewGuid().ToString("N")[..16];
            var savedScript = LocationScript(savedMarker);
            await File.WriteAllTextAsync(savedPath, savedScript, new UTF8Encoding(false));
            var saved = await ExecuteFileAndObserveAsync(service, output, generation, savedMarker, savedScript, savedPath);
            Assert.Equal(changedDirectory, saved.Directory, ignoreCase: true);
            Assert.Equal(documentDirectory, saved.Root, ignoreCase: true);
            Assert.Equal(savedPath, saved.Path, ignoreCase: true);
            Assert.True(File.Exists(savedPath));

            var dirtyMarker = "R3_" + Guid.NewGuid().ToString("N")[..16];
            var dirty = await ExecuteFileAndObserveAsync(service, output, generation, dirtyMarker,
                LocationScript(dirtyMarker), savedPath);
            Assert.Equal(changedDirectory, dirty.Directory, ignoreCase: true);
            Assert.Equal(documentDirectory, dirty.Root, ignoreCase: true);
            Assert.Equal(documentDirectory, Path.GetDirectoryName(dirty.Path), ignoreCase: true);
            Assert.StartsWith(".ps7sd-editor-", Path.GetFileName(dirty.Path), StringComparison.Ordinal);
            Assert.False(File.Exists(dirty.Path));

            var unsavedMarker = "R3_" + Guid.NewGuid().ToString("N")[..16];
            var unsaved = await ExecuteFileAndObserveAsync(service, output, generation, unsavedMarker,
                LocationScript(unsavedMarker), null);
            var privateDirectory = Path.Combine(temp, "PS7ScriptDesk", "EditorExecution");
            Assert.Equal(changedDirectory, unsaved.Directory, ignoreCase: true);
            Assert.Equal(privateDirectory, unsaved.Root, ignoreCase: true);
            Assert.Equal(privateDirectory, Path.GetDirectoryName(unsaved.Path), ignoreCase: true);
            Assert.False(File.Exists(unsaved.Path));

            var marker = "R3_" + Guid.NewGuid().ToString("N")[..16];
            var selection = await service.ExecuteStructuredScriptAsync(Guid.NewGuid(), generation,
                "selection", LocationScript(marker), true, _ => { }, mode: EditorExecutionMode.RunSelection)
                .WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(EditorExecutionStatus.Completed, selection.Status);
            var selectionLocation = await WaitForFrameAsync(output, marker);
            Assert.Equal(changedDirectory, selectionLocation.Directory, ignoreCase: true);
            Assert.Equal(processId, service.ProcessId);
            Assert.Equal(generation, service.SessionGeneration);
            Assert.True(service.IsSessionRunning);
            Assert.True(service.IsInputWritable);
        }
        finally
        {
            try { await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
            finally
            {
                Environment.SetEnvironmentVariable("TEMP", previousTemp);
                Environment.SetEnvironmentVariable("TMP", previousTmp);
            }
        }
    }

    private static string LocationScript(string marker) =>
        "$enc = [Text.Encoding]::UTF8; " +
        "$d = [Convert]::ToBase64String($enc.GetBytes((Get-Location).Path)); " +
        "$r = [Convert]::ToBase64String($enc.GetBytes([string]$PSScriptRoot)); " +
        "$p = [Convert]::ToBase64String($enc.GetBytes([string]$PSCommandPath)); " +
        "$v = $d + ':' + $r + ':' + $p; " +
        "for ($i = 0; $i -lt [Math]::Ceiling($v.Length / 32); $i++) { " +
        "$n = [Math]::Min(32, $v.Length - 32 * $i); " +
        "Write-Output ('" + marker + "|' + $i.ToString('D3') + '|' + $v.Substring(32 * $i, $n) + '|END') }; " +
        "Write-Output ('" + marker + "|DONE|' + $i + '|END')";
    private static async Task<(string Directory, string Root, string Path)> ReadNativeLocationAsync(
        PsesOwnedInteractiveSessionService service, ConcurrentQueue<string> output, string? changeTo)
    {
        var marker = "R3_" + Guid.NewGuid().ToString("N")[..16];
        var script = (changeTo is null ? "" : "Set-Location -LiteralPath '" + changeTo.Replace("'", "''") + "'; ") +
            LocationScript(marker);
        // Encode the submitted command so terminal input echo cannot satisfy the output frame.
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var command = "& ([scriptblock]::Create([Text.Encoding]::Unicode.GetString([Convert]::FromBase64String('" + encoded + "'))))";
        var result = await service.ExecuteConsoleCommandAsync(command, _ => { });
        Assert.Equal(LiveConsoleCommandOutcome.Submitted, result.Outcome);
        var frame = await WaitForFrameAsync(output, marker);
        var deadline = Stopwatch.StartNew();
        while (service.IsCommandInProgress && deadline.Elapsed < TimeSpan.FromSeconds(15))
            await Task.Delay(20);
        Assert.False(service.IsCommandInProgress);
        return frame;
    }

    private static async Task<(string Directory, string Root, string Path)> ExecuteFileAndObserveAsync(
        PsesOwnedInteractiveSessionService service, ConcurrentQueue<string> output, int generation,
        string marker, string script, string? savedPath)
    {
        var result = await service.ExecuteStructuredScriptAsync(Guid.NewGuid(), generation,
            "file", script, false, _ => { }, mode: EditorExecutionMode.ScriptCall, savedScriptPath: savedPath)
            .WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(EditorExecutionStatus.Completed, result.Status);
        Assert.True(result.CompletionObserved);
        return await WaitForFrameAsync(output, marker);
    }

    private static async Task<(string Directory, string Root, string Path)> WaitForFrameAsync(
        ConcurrentQueue<string> output, string marker)
    {
        var prefix = Regex.Escape(marker);
        var partPattern = prefix + @"\|(\d{3})\|([A-Za-z0-9+/=:]+)\|END";
        var donePattern = prefix + @"\|DONE\|(\d+)\|END";
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(15))
        {
            // Short frames avoid terminal line wrapping within encoded path values.
            var text = Regex.Replace(string.Concat(output), @"\x1B\[[0-?]*[ -/]*[@-~]", "");
            text = text.Replace("\r", "").Replace("\n", "");
            var done = Regex.Match(text, donePattern);
            if (done.Success && int.TryParse(done.Groups[1].Value, out var count) && count > 0)
            {
                var parts = Regex.Matches(text, partPattern).Cast<Match>()
                    .ToDictionary(m => int.Parse(m.Groups[1].Value), m => m.Groups[2].Value);
                if (parts.Count == count && Enumerable.Range(0, count).All(parts.ContainsKey))
                {
                    var fields = string.Concat(Enumerable.Range(0, count).Select(i => parts[i])).Split(':');
                    if (fields.Length != 3) throw new FormatException("Invalid correlated location field count.");
                    static string Decode(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value));
                    return (Decode(fields[0]), Decode(fields[1]), Decode(fields[2]));
                }
            }
            await Task.Delay(20);
        }        throw new TimeoutException("A complete correlated native location frame was not observed.");
    }

    private static async Task WaitForOutputAsync(
        ConcurrentQueue<string> output,
        string expectedText,
        TimeSpan timeout)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < deadline)
        {
            if (string.Concat(output).Contains(expectedText, StringComparison.Ordinal))
                return;
            await Task.Delay(20);
        }

        Assert.Contains(expectedText, string.Concat(output), StringComparison.Ordinal);
    }
}
