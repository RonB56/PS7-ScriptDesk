using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.PowerShell.Services;
using PS7ScriptDesk.Shell.Debug;
using PS7ScriptDesk.Shell.Editor;

namespace PS7ScriptDesk.Tests;

[Collection(PsesOwnedSessionEnvironmentCollection.Name)]
public sealed class PowerShellProfilesProductionIntegrationTests
{
    [Fact(Timeout = 180_000)]
    public async Task NativeProfilesLoadInOrderOnceAndDotSourceInTheSameSession()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        var fixtureRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY");
        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        Assert.NotNull(runtime);
        Assert.False(string.IsNullOrWhiteSpace(psesRoot));
        Assert.True(File.Exists(Path.Combine(psesRoot!, "PowerShellEditorServices", "Start-EditorServices.ps1")));
        Assert.False(string.IsNullOrWhiteSpace(fixtureRoot));
        Assert.False(string.IsNullOrWhiteSpace(userProfile));
        Assert.True(Path.IsPathFullyQualified(fixtureRoot));

        var taskRoot = Path.GetFullPath(TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work"));
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(fixtureRoot!), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(userProfile!), StringComparison.OrdinalIgnoreCase);

        var userProfileDirectory = Path.Combine(userProfile!, "Documents", "PowerShell");
        var powerShellHome = Path.GetDirectoryName(runtime!.LaunchExecutablePath)!;
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(powerShellHome), StringComparison.OrdinalIgnoreCase);
        var allUsersAllHostsProfile = Path.Combine(powerShellHome, "profile.ps1");
        var allUsersCurrentHostProfile = Path.Combine(powerShellHome, "PS7ScriptDesk_profile.ps1");
        var previousAllUsersCurrentHostProfile = Path.Combine(powerShellHome, "Microsoft.PS7ScriptDesk_profile.ps1");
        var otherHostAllUsersProfile = Path.Combine(powerShellHome, "Microsoft.PowerShell_profile.ps1");
        var allHostsProfile = Path.Combine(userProfileDirectory, "profile.ps1");
        var currentHostProfile = Path.Combine(userProfileDirectory, "PS7ScriptDesk_profile.ps1");
        var previousCurrentUserCurrentHostProfile = Path.Combine(userProfileDirectory, "Microsoft.PS7ScriptDesk_profile.ps1");
        var otherHostCurrentUserProfile = Path.Combine(userProfileDirectory, "Microsoft.PowerShell_profile.ps1");
        const string previousAllUsersContent = "$global:SDPreviousAllUsersScriptDeskProfileRan = $true\n# preserve prior all-users host profile\n";
        const string previousCurrentUserContent = "$global:SDPreviousCurrentUserScriptDeskProfileRan = $true\n# preserve prior current-user host profile\n";
        var referencedProfile = Path.Combine(fixtureRoot!, "compatible-shared-profile.ps1");
        var profileModuleRoot = Path.Combine(fixtureRoot!, "SDProfileModule");
        var profileModule = Path.Combine(profileModuleRoot, "SDProfileModule.psm1");
        var stages = new List<object>();
        try
        {
        Directory.CreateDirectory(userProfileDirectory);
        Assert.False(File.Exists(allUsersAllHostsProfile));
        Assert.False(File.Exists(allUsersCurrentHostProfile));
        Assert.False(File.Exists(previousAllUsersCurrentHostProfile));
        Assert.False(File.Exists(otherHostAllUsersProfile));
        Assert.False(File.Exists(allHostsProfile));
        Assert.False(File.Exists(currentHostProfile));
        Assert.False(File.Exists(previousCurrentUserCurrentHostProfile));
        Assert.False(File.Exists(otherHostCurrentUserProfile));

        await File.WriteAllTextAsync(previousAllUsersCurrentHostProfile, previousAllUsersContent);
        await File.WriteAllTextAsync(previousCurrentUserCurrentHostProfile, previousCurrentUserContent);
        await File.WriteAllTextAsync(otherHostAllUsersProfile, "$global:SDOtherHostProfileRan = $true\n");
        await File.WriteAllTextAsync(otherHostCurrentUserProfile, "$global:SDOtherHostProfileRan = $true\n");
        await File.WriteAllTextAsync(referencedProfile,
            "$global:SDReferencedCompatibleProfileLoaded = $true\n" +
            "function Get-SDReferencedProfileValue { 'ReferencedProfileLoaded' }\n");
        Directory.CreateDirectory(profileModuleRoot);
        await File.WriteAllTextAsync(profileModule,
            "function Get-SDProfileModuleValue { 'NativeProfileModuleLoaded' }\n" +
            "Export-ModuleMember -Function Get-SDProfileModuleValue\n");

        await File.WriteAllTextAsync(allUsersAllHostsProfile,
            "$global:SDProfileAllUsersAllHostsCount = 1 + [int]$global:SDProfileAllUsersAllHostsCount\n" +
            "$global:SDProfileOrder = @($global:SDProfileOrder | Where-Object { $_ }) + 'AllUsersAllHosts'\n" +
            "$global:SDProfileScopePrecedence = 'AllUsersAllHosts'\n");
        await File.WriteAllTextAsync(allUsersCurrentHostProfile,
            "$global:SDProfileAllUsersCurrentHostCount = 1 + [int]$global:SDProfileAllUsersCurrentHostCount\n" +
            "$global:SDProfileOrder = @($global:SDProfileOrder | Where-Object { $_ }) + 'AllUsersCurrentHost'\n" +
            "$global:SDProfileScopePrecedence = 'AllUsersCurrentHost'\n");

        await File.WriteAllTextAsync(allHostsProfile,
            "$global:SDProfileAllHostsCount = 1 + [int]$global:SDProfileAllHostsCount\n" +
            "$global:SDProfileOrder = @($global:SDProfileOrder | Where-Object { $_ }) + 'CurrentUserAllHosts'\n" +
            "$global:SDProfileScopePrecedence = 'CurrentUserAllHosts'\n" +
            "$env:SD_PROFILE_ENVIRONMENT = 'CurrentUserAllHosts'\n" +
            $"New-PSDrive -Name SDProfile -PSProvider FileSystem -Root '{fixtureRoot!.Replace("'", "''", StringComparison.Ordinal)}' -Scope Global | Out-Null\n" +
            $"Import-Module '{profileModule.Replace("'", "''", StringComparison.Ordinal)}' -Force\n" +
            $". '{referencedProfile.Replace("'", "''", StringComparison.Ordinal)}'\n");
        var currentHostProfileText =
            "$global:SDProfileHostCount = 1 + [int]$global:SDProfileHostCount\n" +
            "$global:SDProfileOrder = @($global:SDProfileOrder | Where-Object { $_ }) + 'CurrentUserCurrentHost'\n" +
            "$global:SDProfileScopePrecedence = 'CurrentUserCurrentHost'\n" +
            "function prompt { 'SD_PROFILE_PROMPT> ' }\n" +
            "Set-PSReadLineOption -ContinuationPrompt 'SD_PROFILE_CONT> '\n" +
            "Set-PSReadLineKeyHandler -Chord 'Ctrl+Alt+D7' -ScriptBlock { }\n" +
            "Write-Output 'PS C:\\false-profile-prompt> '\n" +
            "function Get-SDProfileValue {\n" +
            "    param([string]$Mode)\n" +
            "    return ('NativeProfileLoaded:' + $Mode)\n" +
            "}\n" +
            "Register-ArgumentCompleter -CommandName Get-SDProfileValue -ParameterName Mode -ScriptBlock { param($commandName, $parameterName, $wordToComplete, $commandAst, $fakeBoundParameters) 'ProfileArgument' }\n" +
            "Set-Alias -Name sdprofile -Value Get-SDProfileValue\n";
        await File.WriteAllTextAsync(currentHostProfile, currentHostProfileText);

        var output = new ConcurrentQueue<string>();
        var profileStatuses = new ConcurrentQueue<string>();
        var localProcessData = Path.Combine(fixtureRoot!, "application-data");
        Directory.CreateDirectory(localProcessData);
        using var service = new PsesOwnedInteractiveSessionService(
            experimentalRunFileBridge: null,
            experimentalRunSelectionBridge: null,
            editorBridgeFeatureGate: null,
            loadProfilesAtStartup: false,
            externalProcessDataRootResolver: () => localProcessData);
        service.ProfileStartupStatusChanged += (_, status) => profileStatuses.Enqueue(status);
        service.SetRuntimeSessionIdentity(Guid.NewGuid(), generation: 1);
        var fixture = new PowerShellRuntimeInfo("Profile test runtime", "Core", "7.7.1",
            new Version(7, 7, 1), "x64", runtime!.LaunchExecutablePath, "PowerShellProfiles", true, false, true, true);

            await service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot)
                .WaitAsync(TimeSpan.FromSeconds(45));
            var disabledPath = await service.GetCurrentUserCurrentHostProfilePathAsync()
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(Path.GetFullPath(currentHostProfile), Path.GetFullPath(disabledPath), ignoreCase: true);
            var disabledOutput = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('PROFILE_DISABLED=' + [string]($null -eq $global:SDProfileHostCount))",
                "PROFILE_DISABLED=");
            Assert.Contains("PROFILE_DISABLED=True", disabledOutput, StringComparison.OrdinalIgnoreCase);
            stages.Add(new { stage = "disabled-path-and-no-execution", profilePath = disabledPath, output = disabledOutput });

            var inheritedPolicy = Environment.GetEnvironmentVariable("PSExecutionPolicyPreference");
            var processPolicy = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('PROFILE_NATIVE_PROCESS_POLICY=' + ((Get-ExecutionPolicy -List | Where-Object Scope -eq 'Process').ExecutionPolicy) + '|' + (Get-ExecutionPolicy))",
                "PROFILE_NATIVE_PROCESS_POLICY=");
            var expectedProcessPolicy = string.IsNullOrWhiteSpace(inheritedPolicy) ? "Undefined" : inheritedPolicy;
            Assert.StartsWith("PROFILE_NATIVE_PROCESS_POLICY=" + expectedProcessPolicy + "|", processPolicy, StringComparison.OrdinalIgnoreCase);
            stages.Add(new { stage = "native-inherited-process-policy-restored-with-profile-loading-disabled", expectedProcessPolicy, output = processPolicy });

            var runtimeIdentity = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('PROFILE_RUNTIME=' + $PSVersionTable.PSVersion.ToString() + '|' + $PID + '|' + (Get-Process -Id $PID).Path)",
                "PROFILE_RUNTIME=");
            Assert.Contains("PROFILE_RUNTIME=7.7.1|", runtimeIdentity, StringComparison.Ordinal);
            Assert.Contains(runtime!.LaunchExecutablePath, runtimeIdentity, StringComparison.OrdinalIgnoreCase);
            stages.Add(new { stage = "execution-boundary-runtime", pid = service.ProcessId, path = runtime.LaunchExecutablePath, output = runtimeIdentity });

            var systemProfiles = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('PROFILE_PATHS=' + [string]($PROFILE.AllUsersAllHosts -eq '" + allUsersAllHostsProfile.Replace("'", "''", StringComparison.Ordinal) + "') + ',' + [string]($PROFILE.AllUsersCurrentHost -eq '" + allUsersCurrentHostProfile.Replace("'", "''", StringComparison.Ordinal) + "') + ',' + [string]($PROFILE.CurrentUserAllHosts -eq '" + allHostsProfile.Replace("'", "''", StringComparison.Ordinal) + "') + ',' + [string]($PROFILE.CurrentUserCurrentHost -eq '" + currentHostProfile.Replace("'", "''", StringComparison.Ordinal) + "') + ',' + [string]([string]$PROFILE -eq $PROFILE.CurrentUserCurrentHost))",
                "PROFILE_PATHS=");
            Assert.Contains("PROFILE_PATHS=True,True,True,True,True", systemProfiles, StringComparison.OrdinalIgnoreCase);
            stages.Add(new { stage = "native-profile-object-exposes-all-four-task-local-scope-paths", output = systemProfiles });

            await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(20));
            service.LoadProfilesAtStartup = true;
            await service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot)
                .WaitAsync(TimeSpan.FromSeconds(45));

            var generation = service.CurrentSessionGeneration;
            var processId = service.ProcessId;
            var loaded = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('PROFILE_STATE=' + $global:SDProfileAllUsersAllHostsCount + '|' + $global:SDProfileAllUsersCurrentHostCount + '|' + $global:SDProfileAllHostsCount + '|' + $global:SDProfileHostCount + '|' + ($global:SDProfileOrder -join ',') + '|' + $global:SDProfileScopePrecedence + '|' + [string]($null -ne (Get-Command Get-SDProfileValue -ErrorAction SilentlyContinue)) + '|' + [string]($null -ne (Get-Alias sdprofile -ErrorAction SilentlyContinue)) + '|' + [string]($null -ne (Get-Command Get-SDProfileModuleValue -ErrorAction SilentlyContinue)) + '|' + [string]($env:SD_PROFILE_ENVIRONMENT -eq 'CurrentUserAllHosts') + '|' + [string]($null -ne (Get-PSDrive SDProfile -ErrorAction SilentlyContinue)) + '|' + [string]($null -ne (Get-Command Get-SDReferencedProfileValue -ErrorAction SilentlyContinue)) + '|' + [string]($null -eq $global:SDOtherHostProfileRan) + '|' + [string]($null -eq $global:SDPreviousAllUsersScriptDeskProfileRan) + '|' + [string]($null -eq $global:SDPreviousCurrentUserScriptDeskProfileRan))",
                "PROFILE_STATE=");
            Assert.Equal("PROFILE_STATE=1|1|1|1|AllUsersAllHosts,AllUsersCurrentHost,CurrentUserAllHosts,CurrentUserCurrentHost|CurrentUserCurrentHost|True|True|True|True|True|True|True|True|True", loaded);
            Assert.Equal(previousAllUsersContent, await File.ReadAllTextAsync(previousAllUsersCurrentHostProfile));
            Assert.Equal(previousCurrentUserContent, await File.ReadAllTextAsync(previousCurrentUserCurrentHostProfile));
            stages.Add(new { stage = "native-four-scope-load-order-precedence-and-imported-state", generation, processId, output = loaded });

            var readLineOptionState = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('PROFILE_READLINE_OPTION=' + (Get-PSReadLineOption).ContinuationPrompt)",
                "PROFILE_READLINE_OPTION=");
            var readLineHandlerState = await RunConsoleMarkerAsync(service, output,
                "$handlerStatus = 'False'; try { $handlerStatus = [string]($null -ne (Get-PSReadLineKeyHandler -Chord 'Ctrl+Alt+D7')) } catch { $handlerStatus = 'Error:' + $_.FullyQualifiedErrorId }; Write-Output ('PROFILE_READLINE_HANDLER=' + $handlerStatus)",
                "PROFILE_READLINE_HANDLER=");
            Assert.Contains("PROFILE_READLINE_OPTION=SD_PROFILE_CONT> ", readLineOptionState, StringComparison.Ordinal);
            Assert.Equal("PROFILE_READLINE_HANDLER=True", readLineHandlerState);
            Assert.Contains(profileStatuses, status => status.Contains("ready after profile startup", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(profileStatuses, status => status.Contains("profile loading is disabled", StringComparison.OrdinalIgnoreCase));
            stages.Add(new { stage = "supported-psreadline-and-provider-readiness-status", generation, optionOutput = readLineOptionState, handlerOutput = readLineHandlerState, statuses = profileStatuses.ToArray() });

            var completion = await service.GetLiveCompletionsAsync(
                "untitled:ps7scriptdesk/profile-probe.ps1", "Get-SDProfile", "Get-SDProfile".Length)
                .WaitAsync(TimeSpan.FromSeconds(15));
            Assert.NotNull(completion);
            Assert.Contains(completion!.Items, item => item.CompletionText.Equals("Get-SDProfileValue", StringComparison.OrdinalIgnoreCase));
            stages.Add(new { stage = "live-completion", generation, functionCompletion = true });

            var parameterCompletion = await service.GetLiveCompletionsAsync(
                "untitled:ps7scriptdesk/profile-parameter-probe.ps1", "Get-SDProfileValue -", "Get-SDProfileValue -".Length)
                .WaitAsync(TimeSpan.FromSeconds(15));
            Assert.NotNull(parameterCompletion);
            Assert.Contains(parameterCompletion!.Items, item => item.CompletionText.TrimStart('-').Equals("Mode", StringComparison.OrdinalIgnoreCase));
            var argumentText = "Get-SDProfileValue -Mode Profile";
            var argumentCompletion = await service.GetLiveCompletionsAsync(
                "untitled:ps7scriptdesk/profile-argument-probe.ps1", argumentText, argumentText.Length)
                .WaitAsync(TimeSpan.FromSeconds(15));
            Assert.NotNull(argumentCompletion);
            Assert.Contains(argumentCompletion!.Items, item => item.CompletionText.Equals("ProfileArgument", StringComparison.Ordinal));
            stages.Add(new { stage = "parameter-and-custom-argument-completion", generation, parameterCompletion = true, customArgumentCompletion = true });

            var executionGate = new EditorExecutionFeatureGate(true);
            var executionAdapter = new AuthoritativeSessionStructuredExecutionAdapter(service, executionGate);
            var executionBackend = new AuthoritativeSessionStructuredExecutionBackend(executionAdapter);
            var executionCoordinator = new EditorExecutionCoordinator(new IEditorExecutionBackend[] { executionBackend }, executionGate,
                ExecutionBackendAvailability.Available, new PowerShellExecutionRequestClassifier());
            var runFilePath = Path.Combine(fixtureRoot!, "profile-run-file.ps1");
            var runFileScript = "$global:SDProfileRunFile = Get-SDProfileValue -Mode 'RunFile'";
            await File.WriteAllTextAsync(runFilePath, runFileScript);
            var runFile = new EditorExecutionRequest(Guid.NewGuid(), generation, EditorExecutionMode.ScriptCall,
                "profile-run-file.ps1", runFileScript, SavedScriptPath: runFilePath, IsSavedClean: true,
                WorkingDirectory: fixtureRoot, ExecuteInCurrentScope: false);
            var runFileResult = await executionCoordinator.ExecuteAsync(runFile).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(EditorExecutionStatus.Completed, runFileResult.Status);

            var selectionPath = Path.Combine(fixtureRoot!, "profile-run-selection.ps1");
            var selectionScript = "$global:SDProfileRunSelection = Get-SDProfileValue -Mode 'RunSelection'";
            await File.WriteAllTextAsync(selectionPath, selectionScript);
            var runSelection = new EditorExecutionRequest(Guid.NewGuid(), generation, EditorExecutionMode.RunSelection,
                "profile-run-selection.ps1", selectionScript, SavedScriptPath: selectionPath, IsSavedClean: true,
                WorkingDirectory: fixtureRoot, ExecuteInCurrentScope: true);
            var runSelectionResult = await executionCoordinator.ExecuteAsync(runSelection).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(EditorExecutionStatus.Completed, runSelectionResult.Status);
            var editorRunState = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('PROFILE_EDITOR_RUNS=' + $global:SDProfileRunFile + '|' + $global:SDProfileRunSelection)", "PROFILE_EDITOR_RUNS=");
            Assert.Equal("PROFILE_EDITOR_RUNS=NativeProfileLoaded:RunFile|NativeProfileLoaded:RunSelection", editorRunState);
            stages.Add(new { stage = "run-file-and-run-selection-share-profile-state", generation, processId, runFile = runFileResult.Status.ToString(), runSelection = runSelectionResult.Status.ToString(), output = editorRunState });

            var debuggerCycles = new List<object>();
            for (var cycle = 1; cycle <= 5; cycle++)
            {
                var debugScriptPath = Path.Combine(fixtureRoot!, $"profile-debug-probe-{cycle}.ps1");
                var cycleMarker = $"PROFILE_DEBUGGER_FUNCTION_RAN_{cycle}_{Guid.NewGuid():N}";
                await File.WriteAllTextAsync(debugScriptPath,
                    "$global:SDProfileDebugResult = Get-SDProfileValue -Mode 'Debugger'\n" +
                    $"Write-Output '{cycleMarker}'\n");

                Guid debuggerSessionId;
                DebugTerminationInfo termination;
                bool endpointRecovered;
                AuthoritativePsesExecutionReadinessSnapshot recoveredReadiness;
                using (var debugger = new PsesDapDebugSession(service))
                {
                    debuggerSessionId = debugger.SessionId;
                    var terminationObserved = new TaskCompletionSource<DebugTerminationInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
                    debugger.Terminated += value =>
                    {
                        if (value.SessionId == debugger.SessionId) terminationObserved.TrySetResult(value);
                    };
                    await debugger.StartAsync(fixture, debugScriptPath, new[] { new DebugBreakpointInfo(debugScriptPath, 1) })
                        .WaitAsync(TimeSpan.FromSeconds(30));
                    await WaitForAsync(() => debugger.CurrentState == DebugSessionState.Paused, TimeSpan.FromSeconds(30));

                    if (cycle == 1)
                    {
                        var initialPauseGeneration = debugger.PauseGeneration;
                        await debugger.StepIntoAsync().WaitAsync(TimeSpan.FromSeconds(15));
                        await WaitForAsync(() => debugger.CurrentState == DebugSessionState.Paused && debugger.PauseGeneration > initialPauseGeneration,
                            TimeSpan.FromSeconds(20));
                        var stack = await debugger.GetCallStackAsync().WaitAsync(TimeSpan.FromSeconds(15));
                        Assert.Contains(stack, frame => frame.FunctionName.Equals("Get-SDProfileValue", StringComparison.OrdinalIgnoreCase));

                        var functionPauseGeneration = debugger.PauseGeneration;
                        await debugger.StepOverAsync().WaitAsync(TimeSpan.FromSeconds(15));
                        await WaitForAsync(() => debugger.CurrentState == DebugSessionState.Paused && debugger.PauseGeneration > functionPauseGeneration,
                            TimeSpan.FromSeconds(20));
                        var callerPauseGeneration = debugger.PauseGeneration;
                        await debugger.StepOutAsync().WaitAsync(TimeSpan.FromSeconds(15));
                        await WaitForAsync(() => debugger.CurrentState == DebugSessionState.Paused && debugger.PauseGeneration > callerPauseGeneration,
                            TimeSpan.FromSeconds(20));
                    }

                    await debugger.ContinueAsync().WaitAsync(TimeSpan.FromSeconds(15));
                    termination = await terminationObserved.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    Assert.Equal(DebugTerminationReason.NormalCompletion, termination.Reason);
                    Assert.Equal(debuggerSessionId, termination.SessionId);
                    await WaitForAsync(() => TerminalContainsMarkerLine(output, cycleMarker), TimeSpan.FromSeconds(20));
                    endpointRecovered = await debugger.StopAsync().WaitAsync(TimeSpan.FromSeconds(30));
                }

                Assert.True(endpointRecovered, $"DAP cycle {cycle} confirms authenticated reusable-endpoint recovery.");
                Assert.Equal(processId, service.ProcessId);
                Assert.Equal(generation, service.CurrentSessionGeneration);
                var ownership = service.GetDebuggerOwnershipSnapshot();
                Assert.True(ownership.IsValid);
                Assert.Equal(DebuggerLifecycleObservation.Terminated, ownership.State);
                Assert.Equal(debuggerSessionId, ownership.DebuggerSessionId);
                recoveredReadiness = await service.GetEditorExecutionReadinessAsync(CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(recoveredReadiness.IsReady && recoveredReadiness.DebugServerActive &&
                    !recoveredReadiness.DebuggerContextActive && !recoveredReadiness.DebugExecutionActive &&
                    !recoveredReadiness.DebuggerStopped && !recoveredReadiness.ForegroundExecutionActive);
                var loadCount = await RunConsoleMarkerAsync(service, output,
                    "Write-Output ('PROFILE_DEBUGGER_LOAD_COUNT=' + $global:SDProfileHostCount)", "PROFILE_DEBUGGER_LOAD_COUNT=");
                Assert.Equal("PROFILE_DEBUGGER_LOAD_COUNT=1", loadCount);
                debuggerCycles.Add(new
                {
                    cycle,
                    debuggerSessionId,
                    reason = termination.Reason.ToString(),
                    terminationUtc = termination.TimestampUtc,
                    processId,
                    generation,
                    ownership = ownership.State.ToString(),
                    endpointRecovered,
                    debugServerGeneration = recoveredReadiness.DebugServerGeneration,
                    profileLoadCount = loadCount
                });
            }
            stages.Add(new { stage = "five-correlated-debugger-cycles-recover-same-endpoint-and-preserve-profile-state", generation, processId, debuggerCycles });

            await File.WriteAllTextAsync(currentHostProfile, currentHostProfileText + "$global:SDProfileDiskSaveMarker = 'SavedButNotReloaded'\n");
            var savedWithoutReload = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('PROFILE_SAVE_NO_RELOAD=' + $global:SDProfileHostCount + '|' + [string]($null -eq $global:SDProfileDiskSaveMarker) + '|' + (Get-SDProfileValue -Mode 'StillLoaded'))",
                "PROFILE_SAVE_NO_RELOAD=");
            Assert.Equal("PROFILE_SAVE_NO_RELOAD=1|True|NativeProfileLoaded:StillLoaded", savedWithoutReload);
            stages.Add(new { stage = "profile-file-save-does-not-auto-reload", generation, processId, output = savedWithoutReload });

            var reload = await RunConsoleMarkerAsync(service, output,
                ". $PROFILE; Write-Output ('PROFILE_RELOAD=' + $global:SDProfileHostCount + '|' + $global:SDProfileDiskSaveMarker)", "PROFILE_RELOAD=");
            Assert.Equal("PROFILE_RELOAD=2|SavedButNotReloaded", reload);
            Assert.Equal(generation, service.CurrentSessionGeneration);
            Assert.Equal(processId, service.ProcessId);
            stages.Add(new { stage = "native-dot-source-same-session", generation, processId, output = reload });

            await service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot)
                .WaitAsync(TimeSpan.FromSeconds(45));
            var nextGenerationState = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('PROFILE_NEXT_GENERATION=' + $global:SDProfileAllUsersAllHostsCount + '|' + $global:SDProfileAllUsersCurrentHostCount + '|' + $global:SDProfileAllHostsCount + '|' + $global:SDProfileHostCount + '|' + ($global:SDProfileOrder -join ','))",
                "PROFILE_NEXT_GENERATION=");
            Assert.Contains("PROFILE_NEXT_GENERATION=1|1|1|1|AllUsersAllHosts,AllUsersCurrentHost,CurrentUserAllHosts,CurrentUserCurrentHost", nextGenerationState, StringComparison.Ordinal);
            Assert.True(service.CurrentSessionGeneration > generation);
            stages.Add(new { stage = "next-generation-one-load", generation = service.CurrentSessionGeneration, processId = service.ProcessId, output = nextGenerationState });
        }
        finally
        {
            try
            {
                var evidencePath = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PROFILE_EVIDENCE_PATH");
                if (!string.IsNullOrWhiteSpace(evidencePath))
                {
                    File.WriteAllText(evidencePath, JsonSerializer.Serialize(new
                    {
                        test = nameof(NativeProfilesLoadInOrderOnceAndDotSourceInTheSameSession),
                        runtimePath = runtime!.LaunchExecutablePath,
                        psesRoot,
                        processDataRoot = Path.Combine(fixtureRoot!, "application-data"),
                        userProfileRoot = userProfile,
                        stages
                    }, new JsonSerializerOptions { WriteIndented = true }));
                }
            }
            finally
            {
                try { File.Delete(currentHostProfile); } catch { }
                try { File.Delete(previousAllUsersCurrentHostProfile); } catch { }
                try { File.Delete(previousCurrentUserCurrentHostProfile); } catch { }
                try { File.Delete(allHostsProfile); } catch { }
                try { File.Delete(allUsersCurrentHostProfile); } catch { }
                try { File.Delete(allUsersAllHostsProfile); } catch { }
                try { File.Delete(otherHostAllUsersProfile); } catch { }
                try { File.Delete(otherHostCurrentUserProfile); } catch { }
                try { File.Delete(referencedProfile); } catch { }
                try { if (Directory.Exists(profileModuleRoot)) Directory.Delete(profileModuleRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact(Timeout = 120_000)]
    public async Task NativeRemoteSignedPolicyBlocksAnUntrustedCurrentHostProfile()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        var fixtureRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY");
        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        Assert.NotNull(runtime);
        Assert.False(string.IsNullOrWhiteSpace(psesRoot));
        Assert.False(string.IsNullOrWhiteSpace(fixtureRoot));
        Assert.False(string.IsNullOrWhiteSpace(userProfile));

        var taskRoot = Path.GetFullPath(TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work"));
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(fixtureRoot!), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(userProfile!), StringComparison.OrdinalIgnoreCase);

        var profileDirectory = Path.Combine(userProfile!, "Documents", "PowerShell");
        var allHostsProfile = Path.Combine(profileDirectory, "profile.ps1");
        var currentHostProfile = Path.Combine(profileDirectory, "PS7ScriptDesk_profile.ps1");
        var zoneIdentifier = currentHostProfile + ":Zone.Identifier";
        var evidencePath = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PROFILE_POLICY_EVIDENCE_PATH");
        var output = new ConcurrentQueue<string>();
        var stages = new List<object>();
        var originalProcessPolicy = Environment.GetEnvironmentVariable("PSExecutionPolicyPreference");
        Environment.SetEnvironmentVariable("PSExecutionPolicyPreference", "RemoteSigned");
        Directory.CreateDirectory(profileDirectory);
        try
        {
            await File.WriteAllTextAsync(allHostsProfile, "$global:SDPolicyAllHostsRan = $true\n");
            await File.WriteAllTextAsync(currentHostProfile, "$global:SDPolicyCurrentHostRan = $true\n");
            await File.WriteAllTextAsync(zoneIdentifier, "[ZoneTransfer]\r\nZoneId=3\r\n");

            var localProcessData = Path.Combine(fixtureRoot!, "application-data-policy");
            Directory.CreateDirectory(localProcessData);
            using var service = new PsesOwnedInteractiveSessionService(
                experimentalRunFileBridge: null,
                experimentalRunSelectionBridge: null,
                editorBridgeFeatureGate: null,
                loadProfilesAtStartup: true,
                externalProcessDataRootResolver: () => localProcessData);
            var fixture = new PowerShellRuntimeInfo("Profile policy test runtime", "Core", "7.7.1",
                new Version(7, 7, 1), "x64", runtime!.LaunchExecutablePath, "PowerShellProfiles", true, false, true, true);

            await service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot)
                .WaitAsync(TimeSpan.FromSeconds(45));
            var state = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('PROFILE_POLICY=' + (Get-ExecutionPolicy).ToString() + '|' + [string]$global:SDPolicyAllHostsRan + '|' + [string]($null -eq $global:SDPolicyCurrentHostRan))",
                "PROFILE_POLICY=");
            stages.Add(new { stage = "native-remote-signed-policy-and-untrusted-profile", generation = service.CurrentSessionGeneration, processId = service.ProcessId, output = state });
            Assert.Equal("PROFILE_POLICY=RemoteSigned|True|True", state);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PSExecutionPolicyPreference", originalProcessPolicy);
            if (!string.IsNullOrWhiteSpace(evidencePath))
                File.WriteAllText(evidencePath, JsonSerializer.Serialize(new { test = nameof(NativeRemoteSignedPolicyBlocksAnUntrustedCurrentHostProfile), runtimePath = runtime!.LaunchExecutablePath, psesRoot, stages }, new JsonSerializerOptions { WriteIndented = true }));
            try { File.Delete(zoneIdentifier); } catch { }
            try { File.Delete(currentHostProfile); } catch { }
            try { File.Delete(allHostsProfile); } catch { }
        }
    }

    [Fact(Timeout = 120_000)]
    public async Task NativeAllSignedPolicyBlocksUnsignedProfilesAndProcessScopeTakesPrecedence()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        var fixtureRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY");
        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        Assert.NotNull(runtime);
        Assert.False(string.IsNullOrWhiteSpace(psesRoot));
        Assert.False(string.IsNullOrWhiteSpace(fixtureRoot));
        Assert.False(string.IsNullOrWhiteSpace(userProfile));

        var taskRoot = Path.GetFullPath(TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work"));
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(fixtureRoot!), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(userProfile!), StringComparison.OrdinalIgnoreCase);

        var profileDirectory = Path.Combine(userProfile!, "Documents", "PowerShell");
        var allHostsProfile = Path.Combine(profileDirectory, "profile.ps1");
        var currentHostProfile = Path.Combine(profileDirectory, "PS7ScriptDesk_profile.ps1");
        var evidencePath = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PROFILE_POLICY_EVIDENCE_PATH");
        var originalProcessPolicy = Environment.GetEnvironmentVariable("PSExecutionPolicyPreference");
        var localProcessData = Path.Combine(fixtureRoot!, "application-data-all-signed-policy");
        var output = new ConcurrentQueue<string>();
        var stages = new List<object>();
        Environment.SetEnvironmentVariable("PSExecutionPolicyPreference", "AllSigned");
        Directory.CreateDirectory(profileDirectory);
        try
        {
            Assert.False(File.Exists(allHostsProfile), "Refusing to overwrite the task-local all-host profile fixture.");
            Assert.False(File.Exists(currentHostProfile), "Refusing to overwrite the task-local current-host profile fixture.");
            await File.WriteAllTextAsync(allHostsProfile, "$global:SDAllSignedAllHostsRan = $true\n");
            await File.WriteAllTextAsync(currentHostProfile, "$global:SDAllSignedCurrentHostRan = $true\n");
            Directory.CreateDirectory(localProcessData);
            using var service = new PsesOwnedInteractiveSessionService(
                experimentalRunFileBridge: null,
                experimentalRunSelectionBridge: null,
                editorBridgeFeatureGate: null,
                loadProfilesAtStartup: true,
                externalProcessDataRootResolver: () => localProcessData);
            var fixture = new PowerShellRuntimeInfo("Profile AllSigned policy test runtime", "Core", "7.7.1",
                new Version(7, 7, 1), "x64", runtime!.LaunchExecutablePath, "PowerShellProfiles", true, false, true, true);

            await service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot!)
                .WaitAsync(TimeSpan.FromSeconds(45));
            var state = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('PROFILE_ALLSIGNED=' + ((Get-ExecutionPolicy -List | Where-Object Scope -eq 'Process').ExecutionPolicy) + '|' + (Get-ExecutionPolicy) + '|' + [string]($null -eq $global:SDAllSignedAllHostsRan) + '|' + [string]($null -eq $global:SDAllSignedCurrentHostRan))",
                "PROFILE_ALLSIGNED=");
            Assert.Equal("PROFILE_ALLSIGNED=AllSigned|AllSigned|True|True", state);
            stages.Add(new { stage = "native-process-policy-precedence-and-unsigned-profile-block", generation = service.CurrentSessionGeneration, processId = service.ProcessId, output = state });
        }
        finally
        {
            Environment.SetEnvironmentVariable("PSExecutionPolicyPreference", originalProcessPolicy);
            if (!string.IsNullOrWhiteSpace(evidencePath))
                File.WriteAllText(evidencePath, JsonSerializer.Serialize(new { test = nameof(NativeAllSignedPolicyBlocksUnsignedProfilesAndProcessScopeTakesPrecedence), runtimePath = runtime!.LaunchExecutablePath, psesRoot, stages }, new JsonSerializerOptions { WriteIndented = true }));
            try { File.Delete(currentHostProfile); } catch { }
            try { File.Delete(allHostsProfile); } catch { }
        }
    }

    [Fact(Timeout = 120_000)]
    public async Task NativeRestrictedPolicyBlocksAutomaticAndManualProfileInvocation()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        var fixtureRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY");
        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        Assert.NotNull(runtime);
        Assert.False(string.IsNullOrWhiteSpace(psesRoot));
        Assert.False(string.IsNullOrWhiteSpace(fixtureRoot));
        Assert.False(string.IsNullOrWhiteSpace(userProfile));

        var taskRoot = Path.GetFullPath(TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work"));
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(fixtureRoot!), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(userProfile!), StringComparison.OrdinalIgnoreCase);

        var profileDirectory = Path.Combine(userProfile!, "Documents", "PowerShell");
        var currentHostProfile = Path.Combine(profileDirectory, "PS7ScriptDesk_profile.ps1");
        var evidencePath = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PROFILE_RESTRICTED_EVIDENCE_PATH");
        var profileLoadMode = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PROFILE_LOAD_MODE");
        var loadProfilesAtStartup = !string.Equals(profileLoadMode, "disabled", StringComparison.OrdinalIgnoreCase);
        var localProcessData = Path.Combine(fixtureRoot!, "application-data-restricted-policy");
        var output = new ConcurrentQueue<string>();
        var stages = new List<object>();
        var originalProcessPolicy = Environment.GetEnvironmentVariable("PSExecutionPolicyPreference");
        var originalR8TraceId = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_R8_SHUTDOWN_TRACE_ID");
        var originalR8TraceDirectory = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_R8_SHUTDOWN_TRACE_DIRECTORY");
        void RecordStage(object stage)
        {
            stages.Add(stage);
            if (!string.IsNullOrWhiteSpace(evidencePath))
                File.WriteAllText(evidencePath, JsonSerializer.Serialize(new
                {
                    test = nameof(NativeRestrictedPolicyBlocksAutomaticAndManualProfileInvocation),
                    profileLoadMode = loadProfilesAtStartup ? "enabled" : "disabled",
                    runtimePath = runtime!.LaunchExecutablePath,
                    psesRoot,
                    stages
                }, new JsonSerializerOptions { WriteIndented = true }));
        }

        Directory.CreateDirectory(profileDirectory);
        try
        {
            RecordStage(new { stage = "test-started" });
            Environment.SetEnvironmentVariable("PSExecutionPolicyPreference", "Restricted");
            var traceDirectory = Path.Combine(userProfile!, "AppData", "Local", "PS7ScriptDesk", "PSES", "R1RestrictedStartupTrace");
            Directory.CreateDirectory(traceDirectory);
            Environment.SetEnvironmentVariable("PS7SCRIPTDESK_R8_SHUTDOWN_TRACE_ID", Guid.NewGuid().ToString("D"));
            Environment.SetEnvironmentVariable("PS7SCRIPTDESK_R8_SHUTDOWN_TRACE_DIRECTORY", traceDirectory);
            DeveloperDiagnostics.ConfigureFromSettings(new ApplicationSettings
            {
                IsDeveloperDiagnosticsEnabled = true,
                IsDeveloperDiagnosticsVerbosePowerShellExecutionEnabled = true
            }, "IFAA-PROFILE-01 Restricted-policy startup evidence");
            await File.WriteAllTextAsync(currentHostProfile, "$global:SDRestrictedProfileRan = $true\n");
            Directory.CreateDirectory(localProcessData);
            RecordStage(new { stage = "profile-fixture-ready", profileLoadMode = loadProfilesAtStartup ? "enabled" : "disabled", processExecutionPolicyPreference = Environment.GetEnvironmentVariable("PSExecutionPolicyPreference") });
            using var service = new PsesOwnedInteractiveSessionService(
                experimentalRunFileBridge: null,
                experimentalRunSelectionBridge: null,
                editorBridgeFeatureGate: null,
                loadProfilesAtStartup: loadProfilesAtStartup,
                externalProcessDataRootResolver: () => localProcessData);
            var fixture = new PowerShellRuntimeInfo("Restricted policy test runtime", "Core", "7.7.1",
                new Version(7, 7, 1), "x64", runtime!.LaunchExecutablePath, "PowerShellProfiles", true, false, true, true);

            using var startupCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var startup = service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot, startupCancellation.Token);
            RecordStage(new { stage = "session-start-requested", profileLoadMode = loadProfilesAtStartup ? "enabled" : "disabled", timeoutSeconds = 45 });
            try
            {
                await startup;
            }
            catch (Exception exception)
            {
                RecordStage(new { stage = "session-start-failed", exceptionType = exception.GetType().FullName, exceptionMessage = exception.Message, startupCancellationRequested = startupCancellation.IsCancellationRequested });
                throw;
            }
            RecordStage(new { stage = "session-started", generation = service.CurrentSessionGeneration, processId = service.ProcessId });
            var automatic = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('PROFILE_RESTRICTED_AUTOMATIC=' + (Get-ExecutionPolicy) + '|' + [string]($null -eq $global:SDRestrictedProfileRan))",
                "PROFILE_RESTRICTED_AUTOMATIC=");
            Assert.Equal("PROFILE_RESTRICTED_AUTOMATIC=Restricted|True", automatic);
            RecordStage(new { stage = "native-restricted-policy-blocked-profile-autoload", generation = service.CurrentSessionGeneration, output = automatic });

            var manual = await RunConsoleMarkerAsync(service, output,
                "try { . $PROFILE } catch {}; Write-Output ('PROFILE_RESTRICTED_MANUAL=' + [string]($null -eq $global:SDRestrictedProfileRan))",
                "PROFILE_RESTRICTED_MANUAL=");
            Assert.Equal("PROFILE_RESTRICTED_MANUAL=True", manual);
            RecordStage(new { stage = "native-restricted-policy-blocked-manual-dot-source", generation = service.CurrentSessionGeneration, output = manual });
        }
        finally
        {
            DeveloperDiagnostics.ConfigureFromSettings(new ApplicationSettings(), "IFAA-PROFILE-01 Restricted-policy evidence cleanup");
            Environment.SetEnvironmentVariable("PSExecutionPolicyPreference", originalProcessPolicy);
            Environment.SetEnvironmentVariable("PS7SCRIPTDESK_R8_SHUTDOWN_TRACE_ID", originalR8TraceId);
            Environment.SetEnvironmentVariable("PS7SCRIPTDESK_R8_SHUTDOWN_TRACE_DIRECTORY", originalR8TraceDirectory);
            if (!string.IsNullOrWhiteSpace(evidencePath))
                RecordStage(new { stage = "cleanup" });
            try { File.Delete(currentHostProfile); } catch { }
        }
    }

    [Fact(Timeout = 180_000)]
    public async Task ProfileFreeRecoveryCancelsHangingProfileStartupAndStartsExactlyOneReplacement()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        var fixtureRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY");
        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        Assert.NotNull(runtime);
        Assert.False(string.IsNullOrWhiteSpace(psesRoot));
        Assert.False(string.IsNullOrWhiteSpace(fixtureRoot));
        Assert.False(string.IsNullOrWhiteSpace(userProfile));

        var taskRoot = Path.GetFullPath(TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work"));
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(fixtureRoot!), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(userProfile!), StringComparison.OrdinalIgnoreCase);

        var profileDirectory = Path.Combine(userProfile!, "Documents", "PowerShell");
        var currentHostProfile = Path.Combine(profileDirectory, "PS7ScriptDesk_profile.ps1");
        var enteredPath = Path.Combine(fixtureRoot!, "hanging-profile-entered.marker");
        var evidencePath = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PROFILE_ACTIVE_RECOVERY_EVIDENCE_PATH");
        var localProcessData = Path.Combine(fixtureRoot!, "application-data-active-recovery");
        var originalPsesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        var output = new ConcurrentQueue<string>();
        var stages = new List<object>();
        var profileStatuses = new ConcurrentQueue<string>();
        PsesOwnedInteractiveSessionService? service = null;
        Task? hangingStartup = null;
        Directory.CreateDirectory(profileDirectory);
        Directory.CreateDirectory(localProcessData);
        try
        {
            var markerPath = enteredPath.Replace("'", "''", StringComparison.Ordinal);
            await File.WriteAllTextAsync(currentHostProfile,
                $"Write-Output 'SD_FALSE_PROMPT> '\n[IO.File]::WriteAllText('{markerPath}', 'entered')\nStart-Sleep -Seconds 300\n");
            service = new PsesOwnedInteractiveSessionService(
                experimentalRunFileBridge: null,
                experimentalRunSelectionBridge: null,
                editorBridgeFeatureGate: null,
                loadProfilesAtStartup: true,
                externalProcessDataRootResolver: () => localProcessData);
            service.ProfileStartupStatusChanged += (_, status) => profileStatuses.Enqueue(status);
            var fixture = new PowerShellRuntimeInfo("Active profile recovery test runtime", "Core", "7.7.1",
                new Version(7, 7, 1), "x64", runtime!.LaunchExecutablePath, "PowerShellProfiles", true, false, true, true);

            hangingStartup = service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot);
            await WaitForAsync(() => File.Exists(enteredPath), TimeSpan.FromSeconds(30));
            await Task.Delay(250);
            var blockedGeneration = service.CurrentSessionGeneration;
            var blockedProcess = service.ProcessId;
            Assert.True(service.IsSessionStartupInProgress);
            Assert.False(hangingStartup.IsCompleted);
            Assert.DoesNotContain(profileStatuses, status => status.Contains("ready after profile startup", StringComparison.OrdinalIgnoreCase));
            Assert.True(service.CancelStartupAndSuppressProfilesForNextSession());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hangingStartup.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.False(service.IsSessionStartupInProgress);
            stages.Add(new { stage = "hanging-profile-startup-cancelled", generation = blockedGeneration, processId = blockedProcess, startupTaskSettled = hangingStartup.IsCompleted });

            await service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot)
                .WaitAsync(TimeSpan.FromSeconds(45));
            var recoveryGeneration = service.CurrentSessionGeneration;
            var recovery = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('PROFILE_ACTIVE_RECOVERY=' + [string]($null -eq $global:SDActiveRecoveryProfileCount) + '|' + [string]([string]$PROFILE -ne '') + '|' + [string][IO.File]::Exists($PROFILE))",
                "PROFILE_ACTIVE_RECOVERY=");
            Assert.Equal("PROFILE_ACTIVE_RECOVERY=True|True|True", recovery);
            Assert.True(service.LoadProfilesAtStartup);
            Assert.Equal(blockedGeneration + 1, recoveryGeneration);
            Assert.NotEqual(blockedProcess, service.ProcessId);
            Assert.Contains(profileStatuses, status => status.Contains("startup was cancelled", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(profileStatuses, status => status.Contains("profile loading is disabled", StringComparison.OrdinalIgnoreCase));
            stages.Add(new { stage = "single-profile-free-replacement", generation = recoveryGeneration, processId = service.ProcessId, output = recovery, savedPreference = service.LoadProfilesAtStartup });

            await File.WriteAllTextAsync(currentHostProfile,
                "$global:SDActiveRecoveryProfileCount = 1 + [int]$global:SDActiveRecoveryProfileCount\n");
            await service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot)
                .WaitAsync(TimeSpan.FromSeconds(45));
            var resumed = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('PROFILE_ACTIVE_RECOVERY_RESUMED=' + $global:SDActiveRecoveryProfileCount)",
                "PROFILE_ACTIVE_RECOVERY_RESUMED=");
            Assert.Equal("PROFILE_ACTIVE_RECOVERY_RESUMED=1", resumed);
            Assert.Equal(recoveryGeneration + 1, service.CurrentSessionGeneration);
            stages.Add(new { stage = "ordinary-reset-resumed-autoload", generation = service.CurrentSessionGeneration, output = resumed });
        }
        finally
        {
            Environment.SetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT", originalPsesRoot);
            if (service is not null && service.IsSessionStartupInProgress)
                service.CancelStartupAndSuppressProfilesForNextSession();
            if (hangingStartup is not null && !hangingStartup.IsCompleted)
            {
                try { await hangingStartup.WaitAsync(TimeSpan.FromSeconds(30)); } catch { }
            }
            service?.Dispose();
            if (!string.IsNullOrWhiteSpace(evidencePath))
                File.WriteAllText(evidencePath, JsonSerializer.Serialize(new { test = nameof(ProfileFreeRecoveryCancelsHangingProfileStartupAndStartsExactlyOneReplacement), runtimePath = runtime!.LaunchExecutablePath, psesRoot, processDataRoot = localProcessData, userProfileRoot = userProfile, stages }, new JsonSerializerOptions { WriteIndented = true }));
            try { File.Delete(enteredPath); } catch { }
            try { File.Delete(currentHostProfile); } catch { }
        }
    }

    [Fact(Timeout = 180_000)]
    public async Task ProfileFreeRestartSuppressesOnlyOneGeneration()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        var fixtureRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY");
        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        Assert.NotNull(runtime);
        Assert.False(string.IsNullOrWhiteSpace(psesRoot));
        Assert.False(string.IsNullOrWhiteSpace(fixtureRoot));
        Assert.False(string.IsNullOrWhiteSpace(userProfile));

        var taskRoot = Path.GetFullPath(TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work"));
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(fixtureRoot!), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(userProfile!), StringComparison.OrdinalIgnoreCase);

        var profileDirectory = Path.Combine(userProfile!, "Documents", "PowerShell");
        var currentHostProfile = Path.Combine(profileDirectory, "PS7ScriptDesk_profile.ps1");
        var evidencePath = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PROFILE_RECOVERY_EVIDENCE_PATH");
        var localProcessData = Path.Combine(fixtureRoot!, "application-data-recovery");
        var output = new ConcurrentQueue<string>();
        var stages = new List<object>();
        Directory.CreateDirectory(profileDirectory);
        try
        {
            await File.WriteAllTextAsync(currentHostProfile,
                "$global:SDRecoveryProfileCount = 1 + [int]$global:SDRecoveryProfileCount\n");
            Directory.CreateDirectory(localProcessData);
            using var service = new PsesOwnedInteractiveSessionService(
                experimentalRunFileBridge: null,
                experimentalRunSelectionBridge: null,
                editorBridgeFeatureGate: null,
                loadProfilesAtStartup: true,
                externalProcessDataRootResolver: () => localProcessData);
            var fixture = new PowerShellRuntimeInfo("Profile recovery test runtime", "Core", "7.7.1",
                new Version(7, 7, 1), "x64", runtime!.LaunchExecutablePath, "PowerShellProfiles", true, false, true, true);

            await service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot)
                .WaitAsync(TimeSpan.FromSeconds(45));
            var initialGeneration = service.CurrentSessionGeneration;
            var first = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('PROFILE_RESTART_INITIAL=' + $global:SDRecoveryProfileCount)", "PROFILE_RESTART_INITIAL=");
            Assert.Equal("PROFILE_RESTART_INITIAL=1", first);
            stages.Add(new { stage = "normal-autoload", generation = initialGeneration, output = first });

            service.CancelStartupAndSuppressProfilesForNextSession();
            await service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot)
                .WaitAsync(TimeSpan.FromSeconds(45));
            var recoveryGeneration = service.CurrentSessionGeneration;
            var suppressed = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('PROFILE_RESTART_SUPPRESSED=' + [string]($null -eq $global:SDRecoveryProfileCount) + '|' + [string]([string]$PROFILE -ne '') + '|' + [string][IO.File]::Exists($PROFILE))",
                "PROFILE_RESTART_SUPPRESSED=");
            Assert.Equal("PROFILE_RESTART_SUPPRESSED=True|True|True", suppressed);
            Assert.True(service.LoadProfilesAtStartup);
            Assert.True(recoveryGeneration > initialGeneration);
            stages.Add(new { stage = "one-generation-profile-free-recovery", generation = recoveryGeneration, output = suppressed, savedPreference = service.LoadProfilesAtStartup, profileFilePreserved = File.Exists(currentHostProfile) });

            service.LoadProfilesAtStartup = false;
            service.CancelStartupAndSuppressProfilesForNextSession();
            await service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot)
                .WaitAsync(TimeSpan.FromSeconds(45));
            var disabledGeneration = service.CurrentSessionGeneration;
            var disabledAfterSuppression = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('PROFILE_DISABLED_SUPPRESSION=' + [string]($null -eq $global:SDRecoveryProfileCount))",
                "PROFILE_DISABLED_SUPPRESSION=");
            Assert.Equal("PROFILE_DISABLED_SUPPRESSION=True", disabledAfterSuppression);
            Assert.False(service.LoadProfilesAtStartup);
            stages.Add(new { stage = "suppression-consumed-while-persistent-loading-disabled", generation = disabledGeneration, output = disabledAfterSuppression, savedPreference = service.LoadProfilesAtStartup });

            service.LoadProfilesAtStartup = true;
            var originalPsesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
            var invalidPsesRoot = Path.Combine(fixtureRoot!, "missing-pses-root");
            Directory.CreateDirectory(invalidPsesRoot);
            service.CancelStartupAndSuppressProfilesForNextSession();
            try
            {
                Environment.SetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT", invalidPsesRoot);
                var invalidRootFailure = await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot)
                    .WaitAsync(TimeSpan.FromSeconds(15)));
                Assert.Contains("PSES bridge runtime contract", invalidRootFailure.Message, StringComparison.Ordinal);
            }
            finally
            {
                Environment.SetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT", originalPsesRoot);
            }
            await service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot)
                .WaitAsync(TimeSpan.FromSeconds(45));
            var afterFailedReplacement = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('PROFILE_FAILED_REPLACEMENT=' + $global:SDRecoveryProfileCount)",
                "PROFILE_FAILED_REPLACEMENT=");
            Assert.Equal("PROFILE_FAILED_REPLACEMENT=1", afterFailedReplacement);
            stages.Add(new { stage = "failed-profile-free-replacement-does-not-leak-suppression", generation = service.CurrentSessionGeneration, output = afterFailedReplacement });

            await service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot)
                .WaitAsync(TimeSpan.FromSeconds(45));
            var resumedGeneration = service.CurrentSessionGeneration;
            var resumed = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('PROFILE_RESTART_RESUMED=' + $global:SDRecoveryProfileCount)", "PROFILE_RESTART_RESUMED=");
            Assert.Equal("PROFILE_RESTART_RESUMED=1", resumed);
            Assert.True(resumedGeneration > recoveryGeneration);
            stages.Add(new { stage = "automatic-loading-resumed-on-normal-restart", generation = resumedGeneration, output = resumed });
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(evidencePath))
                File.WriteAllText(evidencePath, JsonSerializer.Serialize(new { test = nameof(ProfileFreeRestartSuppressesOnlyOneGeneration), runtimePath = runtime!.LaunchExecutablePath, psesRoot, processDataRoot = localProcessData, userProfileRoot = userProfile, stages }, new JsonSerializerOptions { WriteIndented = true }));
            try { File.Delete(currentHostProfile); } catch { }
        }
    }

    [Fact(Timeout = 240_000)]
    public async Task NativeProfileSyntaxAndRuntimeErrorsAreVisibleAndSessionRemainsUsable()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        var fixtureRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY");
        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        Assert.NotNull(runtime);
        Assert.False(string.IsNullOrWhiteSpace(psesRoot));
        Assert.False(string.IsNullOrWhiteSpace(fixtureRoot));
        Assert.False(string.IsNullOrWhiteSpace(userProfile));

        var taskRoot = Path.GetFullPath(TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work"));
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(fixtureRoot!), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(userProfile!), StringComparison.OrdinalIgnoreCase);
        var profileDirectory = Path.Combine(userProfile!, "Documents", "PowerShell");
        var currentHostProfile = Path.Combine(profileDirectory, "PS7ScriptDesk_profile.ps1");
        var evidencePath = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PROFILE_ERRORS_EVIDENCE_PATH");
        var processDataRoot = Path.Combine(fixtureRoot!, "application-data-profile-errors");
        var output = new ConcurrentQueue<string>();
        var statuses = new ConcurrentQueue<string>();
        var stages = new List<object>();
        Directory.CreateDirectory(profileDirectory);
        Assert.False(File.Exists(currentHostProfile), "Refusing to overwrite the task-local profile fixture.");

        using var service = new PsesOwnedInteractiveSessionService(
            experimentalRunFileBridge: null,
            experimentalRunSelectionBridge: null,
            editorBridgeFeatureGate: null,
            loadProfilesAtStartup: true,
            externalProcessDataRootResolver: () => processDataRoot);
        service.ProfileStartupStatusChanged += (_, status) => statuses.Enqueue(status);
        service.SetRuntimeSessionIdentity(Guid.NewGuid(), generation: 1);
        var fixture = new PowerShellRuntimeInfo("Profile error test runtime", "Core", "7.7.1",
            new Version(7, 7, 1), "x64", runtime!.LaunchExecutablePath, "PowerShellProfiles", true, false, true, true);

        var missingDependency = Path.Combine(fixtureRoot!, "profile-fixture-dependencies", "MissingDependency.psm1");
        var cases = new[]
        {
            ("syntax", "$global:IFAA_P15_SyntaxFixture = 'IFAA_P15_SYNTAX_MARKER'; if (", "IFAA_P15_SYNTAX_MARKER"),
            ("non-terminating", "Write-Error -Message 'IFAA_P15_NONTERMINATING_MARKER'", "IFAA_P15_NONTERMINATING_MARKER"),
            ("terminating", "throw 'IFAA_P15_TERMINATING_MARKER'", "IFAA_P15_TERMINATING_MARKER"),
            ("dependency", "Import-Module -Name '" + missingDependency.Replace("'", "''", StringComparison.Ordinal) + "' -ErrorAction Stop", Path.GetFileName(missingDependency))
        };

        void RecordStage(object stage)
        {
            stages.Add(stage);
            if (!string.IsNullOrWhiteSpace(evidencePath))
                File.WriteAllText(evidencePath, JsonSerializer.Serialize(new
                {
                    test = nameof(NativeProfileSyntaxAndRuntimeErrorsAreVisibleAndSessionRemainsUsable),
                    runtimePath = runtime!.LaunchExecutablePath,
                    psesRoot,
                    processDataRoot,
                    userProfileRoot = userProfile,
                    stages,
                    statuses = statuses.ToArray()
                }, new JsonSerializerOptions { WriteIndented = true }));
        }

        try
        {
            Directory.CreateDirectory(processDataRoot);
            foreach (var (name, profileScript, expectedErrorMarker) in cases)
            {
                output.Clear();
                var marker = $"IFAA_P15_SESSION_READY_{name.ToUpperInvariant()}=";
                await File.WriteAllTextAsync(currentHostProfile, profileScript + Environment.NewLine);
                using var startupCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                try
                {
                    await service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot!, startupCancellation.Token);
                }
                catch (Exception exception)
                {
                    RecordStage(new
                    {
                        profileCase = name,
                        boundary = "startup-failed",
                        exceptionType = exception.GetType().FullName,
                        startupCancellationRequested = startupCancellation.IsCancellationRequested,
                        processId = service.ProcessId,
                        generation = service.CurrentSessionGeneration
                    });
                    throw;
                }
                var generation = service.CurrentSessionGeneration;
                var processId = service.ProcessId;
                RecordStage(new { profileCase = name, boundary = "startup-returned", generation, processId });
                var errorState = await RunConsoleMarkerAsync(service, output,
                    "$profileErrorText = $Error | Out-String; Write-Output ('IFAA_P15_ERROR_OBSERVED=' + [string]$profileErrorText.Contains('" + expectedErrorMarker.Replace("'", "''", StringComparison.Ordinal) + "'))",
                    "IFAA_P15_ERROR_OBSERVED=").WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Equal("IFAA_P15_ERROR_OBSERVED=True", errorState);
                var followup = await RunConsoleMarkerAsync(service, output,
                    $"Write-Output ('{marker}' + 'usable')", marker).WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Equal(marker + "usable", followup);
                RecordStage(new
                {
                    profileCase = name,
                    profilePath = currentHostProfile,
                    generation,
                    processId,
                    expectedErrorMarker,
                    errorState,
                    followupOutput = followup,
                    sessionRunningAfterFollowup = service.IsSessionRunning,
                    readyStatuses = statuses.Where(status => status.Contains("ready after profile startup", StringComparison.OrdinalIgnoreCase)).ToArray()
                });
                await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(20));
            }
        }
        finally
        {
            try { await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(20)); } catch { }
            try { File.Delete(currentHostProfile); } catch { }
            RecordStage(new { boundary = "cleanup-completed", processRunning = service.IsSessionRunning });
        }
    }

    [Fact(Timeout = 180_000)]
    public async Task NativeProfileLoadsAgainAfterSwitchingToAnExistingPowerShellRuntime()
    {
        var runtimeA = FindRuntime();
        var runtimeBPath = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PROFILE_SECOND_RUNTIME");
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        var fixtureRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY");
        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        Assert.NotNull(runtimeA);
        Assert.False(string.IsNullOrWhiteSpace(runtimeBPath));
        Assert.True(File.Exists(runtimeBPath));
        Assert.False(string.IsNullOrWhiteSpace(psesRoot));
        Assert.False(string.IsNullOrWhiteSpace(fixtureRoot));
        Assert.False(string.IsNullOrWhiteSpace(userProfile));

        var taskRoot = Path.GetFullPath(TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work"));
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(fixtureRoot!), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(userProfile!), StringComparison.OrdinalIgnoreCase);
        var profileDirectory = Path.Combine(userProfile!, "Documents", "PowerShell");
        var currentHostProfile = Path.Combine(profileDirectory, "PS7ScriptDesk_profile.ps1");
        var profileCountPath = Path.Combine(fixtureRoot!, "runtime-switch-profile-count.txt");
        var evidencePath = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PROFILE_RUNTIME_SWITCH_EVIDENCE_PATH");
        var processDataRoot = Path.Combine(fixtureRoot!, "application-data-runtime-switch");
        var output = new ConcurrentQueue<string>();
        var stages = new List<object>();
        Directory.CreateDirectory(profileDirectory);
        Directory.CreateDirectory(processDataRoot);
        Assert.False(File.Exists(currentHostProfile), "Refusing to overwrite the task-local profile fixture.");
        Assert.False(File.Exists(profileCountPath), "Refusing to reuse the task-local runtime-switch counter.");

        var escapedCountPath = profileCountPath.Replace("'", "''", StringComparison.Ordinal);
        await File.WriteAllTextAsync(currentHostProfile,
            $"$count = if (Test-Path -LiteralPath '{escapedCountPath}') {{ [int][IO.File]::ReadAllText('{escapedCountPath}') }} else {{ 0 }}\n" +
            $"[IO.File]::WriteAllText('{escapedCountPath}', [string]($count + 1))\n" +
            "$global:SDProfileSwitchCount = $count + 1\n");

        using var service = new PsesOwnedInteractiveSessionService(
            experimentalRunFileBridge: null,
            experimentalRunSelectionBridge: null,
            editorBridgeFeatureGate: null,
            loadProfilesAtStartup: true,
            externalProcessDataRootResolver: () => processDataRoot);
        service.SetRuntimeSessionIdentity(Guid.NewGuid(), generation: 1);
        var runtimeB = new PowerShellRuntimeInfo("Existing PowerShell 7.6.11", "Core", "7.6.11",
            new Version(7, 6, 11), "x64", runtimeBPath!, "InstalledPowerShell", true, false, true, true);
        var firstProcessId = (int?)null;
        try
        {
            await service.StartSessionAsync(runtimeA!, record => output.Enqueue(record.Text), fixtureRoot!)
                .WaitAsync(TimeSpan.FromSeconds(45));
            firstProcessId = service.ProcessId;
            var first = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('P12_RUNTIME_A=' + $global:SDProfileSwitchCount + '|' + $PSVersionTable.PSVersion.ToString())",
                "P12_RUNTIME_A=");
            Assert.Equal("P12_RUNTIME_A=1|7.7.1", first);
            var firstGeneration = service.CurrentSessionGeneration;
            stages.Add(new { stage = "runtime-a-profile-loaded-once", runtime = runtimeA.LaunchExecutablePath, generation = firstGeneration, processId = firstProcessId, output = first });

            await service.StartSessionAsync(runtimeB, record => output.Enqueue(record.Text), fixtureRoot!)
                .WaitAsync(TimeSpan.FromSeconds(45));
            var second = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('P12_RUNTIME_B=' + $global:SDProfileSwitchCount + '|' + $PSVersionTable.PSVersion.ToString())",
                "P12_RUNTIME_B=");
            Assert.Equal("P12_RUNTIME_B=2|7.6.11", second);
            Assert.True(service.CurrentSessionGeneration > firstGeneration);
            Assert.NotEqual(firstProcessId, service.ProcessId);
            Assert.Equal("2", await File.ReadAllTextAsync(profileCountPath));
            Assert.True(service.LoadProfilesAtStartup);
            stages.Add(new { stage = "runtime-b-profile-loaded-once", runtime = runtimeBPath, generation = service.CurrentSessionGeneration, processId = service.ProcessId, output = second, persistentProfileLoadCount = 2 });
        }
        finally
        {
            try { await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(30)); } catch { }
            try { File.Delete(currentHostProfile); } catch { }
            try { File.Delete(profileCountPath); } catch { }
            if (!string.IsNullOrWhiteSpace(evidencePath))
                File.WriteAllText(evidencePath, JsonSerializer.Serialize(new { test = nameof(NativeProfileLoadsAgainAfterSwitchingToAnExistingPowerShellRuntime), runtimeA = runtimeA!.LaunchExecutablePath, runtimeB = runtimeBPath, psesRoot, userProfileRoot = userProfile, processDataRoot, stages }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    [Fact(Timeout = 90_000)]
    public async Task NativeInteractiveReadHostProfileCanReceiveInputBeforeStartupCompletes()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        var fixtureRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY");
        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        Assert.NotNull(runtime);
        Assert.False(string.IsNullOrWhiteSpace(psesRoot));
        Assert.False(string.IsNullOrWhiteSpace(fixtureRoot));
        Assert.False(string.IsNullOrWhiteSpace(userProfile));

        var profileDirectory = Path.Combine(userProfile!, "Documents", "PowerShell");
        var currentHostProfile = Path.Combine(profileDirectory, "PS7ScriptDesk_profile.ps1");
        var enteredPath = Path.Combine(fixtureRoot!, "interactive-profile-entered.marker");
        var evidencePath = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PROFILE_INTERACTIVE_EVIDENCE_PATH");
        var profileLoadMode = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PROFILE_LOAD_MODE");
        var loadProfilesAtStartup = !string.Equals(profileLoadMode, "disabled", StringComparison.OrdinalIgnoreCase);
        var processDataRoot = Path.Combine(fixtureRoot!, "application-data-interactive-profile");
        var output = new ConcurrentQueue<string>();
        var stages = new List<object>();
        Directory.CreateDirectory(profileDirectory);
        Directory.CreateDirectory(processDataRoot);
        Assert.False(File.Exists(currentHostProfile), "Refusing to overwrite the task-local profile fixture.");
        Assert.False(File.Exists(enteredPath), "Refusing to reuse the task-local profile entry marker.");
        var escapedEnteredPath = enteredPath.Replace("'", "''", StringComparison.Ordinal);
        await File.WriteAllTextAsync(currentHostProfile,
            $"[IO.File]::WriteAllText('{escapedEnteredPath}', 'entered')\n" +
            "$global:SDInteractiveProfileBefore = 'before'\n" +
            "$global:SDInteractiveProfileAnswer = Read-Host 'P16_INTERACTIVE_PROFILE_INPUT'\n" +
            "$global:SDInteractiveProfileAfter = 'after'\n");

        using var service = new PsesOwnedInteractiveSessionService(
            experimentalRunFileBridge: null,
            experimentalRunSelectionBridge: null,
            editorBridgeFeatureGate: null,
            loadProfilesAtStartup: loadProfilesAtStartup,
            externalProcessDataRootResolver: () => processDataRoot);
        service.SetRuntimeSessionIdentity(Guid.NewGuid(), generation: 1);
        var fixture = new PowerShellRuntimeInfo("Interactive profile test runtime", "Core", "7.7.1",
            new Version(7, 7, 1), "x64", runtime!.LaunchExecutablePath, "PowerShellProfiles", true, false, true, true);
        try
        {
            var startup = service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot!);
            string? inputWriteFailure = null;
            if (loadProfilesAtStartup)
            {
                await WaitForAsync(() => File.Exists(enteredPath), TimeSpan.FromSeconds(30));
                var pending = !startup.IsCompleted;
                var sessionRunning = service.IsSessionRunning;
                var inputAvailable = service.IsProfileStartupInputAvailable;
                stages.Add(new { stage = "profile-waiting-for-interactive-input", generation = service.CurrentSessionGeneration, processId = service.ProcessId, startupPending = pending, sessionRunning, profileStartupInputAvailable = inputAvailable, ordinaryInputWritable = service.IsInputWritable });
                try
                {
                    await service.WriteRawInputAsync("profile-answer\r").WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (Exception exception)
                {
                    inputWriteFailure = exception.GetType().FullName;
                    stages.Add(new { stage = "profile-input-write-rejected", exceptionType = inputWriteFailure, sessionRunning, profileStartupInputAvailable = inputAvailable, ordinaryInputWritable = service.IsInputWritable });
                }
                Assert.True(inputWriteFailure is null, "The owned ConPTY input path rejected input needed by an active profile.");
                await startup.WaitAsync(TimeSpan.FromSeconds(45));
            }
            else
            {
                await startup.WaitAsync(TimeSpan.FromSeconds(45));
                var inputMarker = "P16_INTERACTIVE_PROFILE_DISABLED_CONSOLE_READY";
                await service.WriteRawInputAsync($"Write-Output '{inputMarker}'\r").WaitAsync(TimeSpan.FromSeconds(10));
                await WaitForAsync(() => TerminalContainsMarkerLine(output, inputMarker), TimeSpan.FromSeconds(15));
                stages.Add(new { stage = "profile-disabled-console-input-remains-available", generation = service.CurrentSessionGeneration, processId = service.ProcessId, inputWritable = service.IsInputWritable, marker = inputMarker });
            }
            var result = await RunConsoleMarkerAsync(service, output,
                loadProfilesAtStartup
                    ? "Write-Output ('P16_INTERACTIVE_PROFILE_RESULT=' + $global:SDInteractiveProfileBefore + '|' + $global:SDInteractiveProfileAnswer + '|' + $global:SDInteractiveProfileAfter)"
                    : "Write-Output ('P16_INTERACTIVE_PROFILE_RESULT=' + [string]($null -eq $global:SDInteractiveProfileAnswer))",
                "P16_INTERACTIVE_PROFILE_RESULT=");
            Assert.Equal(loadProfilesAtStartup
                ? "P16_INTERACTIVE_PROFILE_RESULT=before|profile-answer|after"
                : "P16_INTERACTIVE_PROFILE_RESULT=True", result);
            stages.Add(new { stage = "profile-startup-and-session-ready", profileLoadMode = loadProfilesAtStartup ? "enabled" : "disabled", generation = service.CurrentSessionGeneration, processId = service.ProcessId, result });
        }
        finally
        {
            try { await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(30)); } catch { }
            try { File.Delete(currentHostProfile); } catch { }
            try { File.Delete(enteredPath); } catch { }
            if (!string.IsNullOrWhiteSpace(evidencePath))
                File.WriteAllText(evidencePath, JsonSerializer.Serialize(new { test = nameof(NativeInteractiveReadHostProfileCanReceiveInputBeforeStartupCompletes), profileLoadMode = loadProfilesAtStartup ? "enabled" : "disabled", runtimePath = runtime!.LaunchExecutablePath, psesRoot, processDataRoot, userProfileRoot = userProfile, stages, processRunningAfterCleanup = service.IsSessionRunning }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    [Fact(Timeout = 150_000)]
    public async Task NativeSecureReadHostProfileReceivesInputBeforeReadinessWithoutDisclosure()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        var fixtureRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY");
        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        Assert.NotNull(runtime);
        Assert.False(string.IsNullOrWhiteSpace(psesRoot));
        Assert.False(string.IsNullOrWhiteSpace(fixtureRoot));
        Assert.False(string.IsNullOrWhiteSpace(userProfile));

        var taskRoot = Path.GetFullPath(TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work"));
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(fixtureRoot!), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(userProfile!), StringComparison.OrdinalIgnoreCase);

        var profileDirectory = Path.Combine(userProfile!, "Documents", "PowerShell");
        var currentHostProfile = Path.Combine(profileDirectory, "PS7ScriptDesk_profile.ps1");
        var enteredPath = Path.Combine(fixtureRoot!, "secure-interactive-profile-entered.marker");
        var secureResultPath = Path.Combine(fixtureRoot!, "secure-interactive-profile-result.marker");
        var evidencePath = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PROFILE_SECURE_INTERACTIVE_EVIDENCE_PATH");
        var processDataRoot = Path.Combine(fixtureRoot!, "application-data-secure-interactive-profile");
        var secretVariable = "PS7SCRIPTDESK_P16_EXPECTED_SECRET";
        var previousSecret = Environment.GetEnvironmentVariable(secretVariable);
        var syntheticSecret = "synthetic-p16-" + Guid.NewGuid().ToString("N");
        var output = new ConcurrentQueue<string>();
        var stages = new List<object>();
        PsesOwnedInteractiveSessionService? service = null;
        Task? startup = null;
        Directory.CreateDirectory(profileDirectory);
        Directory.CreateDirectory(processDataRoot);
        Assert.False(File.Exists(currentHostProfile), "Refusing to overwrite the task-local profile fixture.");
        Assert.False(File.Exists(enteredPath), "Refusing to reuse the task-local secure profile marker.");
        Assert.False(File.Exists(secureResultPath), "Refusing to reuse the task-local secure result marker.");

        Environment.SetEnvironmentVariable(secretVariable, syntheticSecret);
        try
        {
            await File.WriteAllTextAsync(currentHostProfile, CreateSecureProfileScript(enteredPath, secureResultPath, secretVariable));

            service = new PsesOwnedInteractiveSessionService(
                experimentalRunFileBridge: null,
                experimentalRunSelectionBridge: null,
                editorBridgeFeatureGate: null,
                loadProfilesAtStartup: true,
                externalProcessDataRootResolver: () => processDataRoot);
            service.SetRuntimeSessionIdentity(Guid.NewGuid(), generation: 1);
            var fixture = new PowerShellRuntimeInfo("Secure interactive profile test runtime", "Core", "7.7.1",
                new Version(7, 7, 1), "x64", runtime!.LaunchExecutablePath, "PowerShellProfiles", true, false, true, true);

            startup = service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot!);
            await WaitForAsync(() => File.Exists(enteredPath), TimeSpan.FromSeconds(30));
            Assert.False(startup.IsCompleted, "Secure profile input must be requested before session readiness.");
            Assert.True(service.IsProfileStartupInputAvailable, "Secure profile input must be admitted during profile startup.");
            Assert.False(service.IsInputWritable, "Ordinary command input must remain gated during profile startup.");
            stages.Add(new { stage = "secure-profile-input-available-before-readiness", generation = service.CurrentSessionGeneration, processId = service.ProcessId, startupPending = !startup.IsCompleted, profileStartupInputAvailable = service.IsProfileStartupInputAvailable, ordinaryInputWritable = service.IsInputWritable });

            await service.WriteRawInputAsync(syntheticSecret + "\r").WaitAsync(TimeSpan.FromSeconds(10));
            await startup.WaitAsync(TimeSpan.FromSeconds(45));
            Assert.True(File.Exists(secureResultPath));
            Assert.Equal("True", await File.ReadAllTextAsync(secureResultPath));
            Assert.DoesNotContain(syntheticSecret, string.Concat(output), StringComparison.Ordinal);
            var secureState = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('P16_SECURE_PROFILE_RESULT=' + [string]$global:SDP16SecureProfileAnswer + '|' + [string]$global:SDP16SecureProfileAnswer.GetType().Name)",
                "P16_SECURE_PROFILE_RESULT=");
            Assert.Equal("P16_SECURE_PROFILE_RESULT=True|Boolean", secureState);
            Assert.DoesNotContain(syntheticSecret, string.Concat(output), StringComparison.Ordinal);
            stages.Add(new { stage = "secure-profile-value-verified-without-disclosure", generation = service.CurrentSessionGeneration, processId = service.ProcessId, inputMatches = true, outputContainsSecret = false, result = secureState });

        }
        finally
        {
            if (service is not null && service.IsSessionStartupInProgress)
                service.CancelStartupAndSuppressProfilesForNextSession();
            if (startup is not null && !startup.IsCompleted)
            {
                try { await startup.WaitAsync(TimeSpan.FromSeconds(30)); } catch { }
            }
            if (service is not null)
            {
                try { await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(30)); } catch { }
                service.Dispose();
            }
            Environment.SetEnvironmentVariable(secretVariable, previousSecret);
            try { File.Delete(currentHostProfile); } catch { }
            try { File.Delete(enteredPath); } catch { }
            try { File.Delete(secureResultPath); } catch { }
            if (!string.IsNullOrWhiteSpace(evidencePath))
            {
                var evidence = JsonSerializer.Serialize(new { test = nameof(NativeSecureReadHostProfileReceivesInputBeforeReadinessWithoutDisclosure), runtimePath = runtime!.LaunchExecutablePath, psesRoot, processDataRoot, userProfileRoot = userProfile, stages, outputContainsSecret = false, processRunningAfterCleanup = service?.IsSessionRunning }, new JsonSerializerOptions { WriteIndented = true });
                if (evidence.Contains(syntheticSecret, StringComparison.Ordinal))
                    throw new InvalidOperationException("Synthetic secure input unexpectedly appeared in profile test evidence.");
                File.WriteAllText(evidencePath, evidence);
            }
        }
    }

    [Fact(Timeout = 120_000)]
    public async Task NativeSecureProfileStartupCancellationRecoversWithProfileFreeGeneration()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        var fixtureRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY");
        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        Assert.NotNull(runtime);
        Assert.False(string.IsNullOrWhiteSpace(psesRoot));
        Assert.False(string.IsNullOrWhiteSpace(fixtureRoot));
        Assert.False(string.IsNullOrWhiteSpace(userProfile));

        var taskRoot = Path.GetFullPath(TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work"));
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(fixtureRoot!), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, Path.GetFullPath(userProfile!), StringComparison.OrdinalIgnoreCase);
        var profileDirectory = Path.Combine(userProfile!, "Documents", "PowerShell");
        var currentHostProfile = Path.Combine(profileDirectory, "PS7ScriptDesk_profile.ps1");
        var enteredPath = Path.Combine(fixtureRoot!, "secure-cancel-profile-entered.marker");
        var evidencePath = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PROFILE_SECURE_CANCEL_EVIDENCE_PATH");
        var processDataRoot = Path.Combine(fixtureRoot!, "application-data-secure-cancel-profile");
        var output = new ConcurrentQueue<string>();
        var stages = new List<object>();
        PsesOwnedInteractiveSessionService? service = null;
        Task? startup = null;
        Directory.CreateDirectory(profileDirectory);
        Directory.CreateDirectory(processDataRoot);
        Assert.False(File.Exists(currentHostProfile), "Refusing to overwrite the task-local secure cancellation profile.");
        Assert.False(File.Exists(enteredPath), "Refusing to reuse the task-local secure cancellation marker.");

        try
        {
            await File.WriteAllTextAsync(currentHostProfile,
                $"[IO.File]::WriteAllText('{enteredPath.Replace("'", "''", StringComparison.Ordinal)}', 'entered')\n" +
                "Read-Host 'P16_SECURE_PROFILE_CANCEL_INPUT' -AsSecureString | Out-Null\n");
            service = new PsesOwnedInteractiveSessionService(
                experimentalRunFileBridge: null,
                experimentalRunSelectionBridge: null,
                editorBridgeFeatureGate: null,
                loadProfilesAtStartup: true,
                externalProcessDataRootResolver: () => processDataRoot);
            service.SetRuntimeSessionIdentity(Guid.NewGuid(), generation: 1);
            var fixture = new PowerShellRuntimeInfo("Secure profile cancellation test runtime", "Core", "7.7.1",
                new Version(7, 7, 1), "x64", runtime!.LaunchExecutablePath, "PowerShellProfiles", true, false, true, true);

            startup = service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot!);
            await WaitForAsync(() => File.Exists(enteredPath), TimeSpan.FromSeconds(30));
            Assert.False(startup.IsCompleted, "The cancellation fixture must be blocked in secure profile input.");
            Assert.True(service.IsProfileStartupInputAvailable);
            var cancelledGeneration = service.CurrentSessionGeneration;
            var cancelledProcessId = service.ProcessId;
            Assert.True(service.CancelStartupAndSuppressProfilesForNextSession());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startup.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.False(service.IsSessionStartupInProgress);
            Assert.True(service.LoadProfilesAtStartup, "Canceling this generation must preserve the saved profile-loading preference.");
            stages.Add(new { stage = "secure-profile-startup-cancelled", generation = cancelledGeneration, processId = cancelledProcessId, startupSettled = startup.IsCompleted, profilePreferencePreserved = service.LoadProfilesAtStartup });

            await service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot!)
                .WaitAsync(TimeSpan.FromSeconds(45));
            var recovery = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('P16_SECURE_PROFILE_RECOVERY=' + [string]($null -eq $global:SDP16SecureProfileAnswer))",
                "P16_SECURE_PROFILE_RECOVERY=");
            Assert.Equal("P16_SECURE_PROFILE_RECOVERY=True", recovery);
            stages.Add(new { stage = "profile-free-recovery-and-normal-console-input", generation = service.CurrentSessionGeneration, processId = service.ProcessId, savedProfilePreference = service.LoadProfilesAtStartup, result = recovery });
        }
        finally
        {
            if (service is not null && service.IsSessionStartupInProgress)
                service.CancelStartupAndSuppressProfilesForNextSession();
            if (startup is not null && !startup.IsCompleted)
            {
                try { await startup.WaitAsync(TimeSpan.FromSeconds(30)); } catch { }
            }
            if (service is not null)
            {
                try { await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(30)); } catch { }
                service.Dispose();
            }
            try { File.Delete(currentHostProfile); } catch { }
            try { File.Delete(enteredPath); } catch { }
            if (!string.IsNullOrWhiteSpace(evidencePath))
                File.WriteAllText(evidencePath, JsonSerializer.Serialize(new { test = nameof(NativeSecureProfileStartupCancellationRecoversWithProfileFreeGeneration), runtimePath = runtime!.LaunchExecutablePath, psesRoot, processDataRoot, userProfileRoot = userProfile, stages, processRunningAfterCleanup = service?.IsSessionRunning }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    [Fact(Timeout = 90_000)]
    public async Task NativeSlowProfileKeepsStartupPendingUntilTheProfileCompletes()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        var fixtureRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY");
        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        Assert.NotNull(runtime);
        Assert.False(string.IsNullOrWhiteSpace(psesRoot));
        Assert.False(string.IsNullOrWhiteSpace(fixtureRoot));
        Assert.False(string.IsNullOrWhiteSpace(userProfile));

        var profileDirectory = Path.Combine(userProfile!, "Documents", "PowerShell");
        var currentHostProfile = Path.Combine(profileDirectory, "PS7ScriptDesk_profile.ps1");
        var evidencePath = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PROFILE_SLOW_EVIDENCE_PATH");
        var processDataRoot = Path.Combine(fixtureRoot!, "application-data-slow-profile");
        var output = new ConcurrentQueue<string>();
        var statuses = new ConcurrentQueue<string>();
        var stages = new List<object>();
        Directory.CreateDirectory(profileDirectory);
        Directory.CreateDirectory(processDataRoot);
        Assert.False(File.Exists(currentHostProfile), "Refusing to overwrite the task-local profile fixture.");

        await File.WriteAllTextAsync(currentHostProfile,
            "Start-Sleep -Seconds 3\n$global:SDSlowProfileCompleted = $true\n");
        using var service = new PsesOwnedInteractiveSessionService(
            experimentalRunFileBridge: null,
            experimentalRunSelectionBridge: null,
            editorBridgeFeatureGate: null,
            loadProfilesAtStartup: true,
            externalProcessDataRootResolver: () => processDataRoot);
        service.ProfileStartupStatusChanged += (_, status) => statuses.Enqueue(status);
        service.SetRuntimeSessionIdentity(Guid.NewGuid(), generation: 1);
        var fixture = new PowerShellRuntimeInfo("Slow profile test runtime", "Core", "7.7.1",
            new Version(7, 7, 1), "x64", runtime!.LaunchExecutablePath, "PowerShellProfiles", true, false, true, true);
        try
        {
            var startup = service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot!);
            await WaitForAsync(
                () => statuses.Any(status => status.Contains("Loading PowerShell profiles", StringComparison.OrdinalIgnoreCase)),
                TimeSpan.FromSeconds(20));
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            Assert.False(startup.IsCompleted, "Startup returned before the slow profile completed.");
            Assert.True(service.IsSessionStartupInProgress);
            Assert.Contains(statuses, status => status.Contains("Loading PowerShell profiles", StringComparison.OrdinalIgnoreCase));
            stages.Add(new { stage = "startup-pending-during-profile", generation = service.CurrentSessionGeneration, processId = service.ProcessId, readinessObserved = false });

            await startup.WaitAsync(TimeSpan.FromSeconds(30));
            var marker = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('P16_SLOW_PROFILE=' + [string]$global:SDSlowProfileCompleted)", "P16_SLOW_PROFILE=");
            Assert.Equal("P16_SLOW_PROFILE=True", marker);
            Assert.Contains(statuses, status => status.Contains("ready after profile startup", StringComparison.OrdinalIgnoreCase));
            stages.Add(new { stage = "profile-completed-and-session-ready", generation = service.CurrentSessionGeneration, processId = service.ProcessId, marker });
        }
        finally
        {
            try { await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(30)); } catch { }
            try { File.Delete(currentHostProfile); } catch { }
            if (!string.IsNullOrWhiteSpace(evidencePath))
                File.WriteAllText(evidencePath, JsonSerializer.Serialize(new { test = nameof(NativeSlowProfileKeepsStartupPendingUntilTheProfileCompletes), runtimePath = runtime!.LaunchExecutablePath, psesRoot, processDataRoot, userProfileRoot = userProfile, stages, statuses = statuses.ToArray() }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    [Fact(Timeout = 90_000)]
    public async Task ProfileExitDuringStartupSettlesAndReapsTheOwnedProcess()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        var fixtureRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY");
        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        Assert.NotNull(runtime);
        Assert.False(string.IsNullOrWhiteSpace(psesRoot));
        Assert.False(string.IsNullOrWhiteSpace(fixtureRoot));
        Assert.False(string.IsNullOrWhiteSpace(userProfile));

        var profileDirectory = Path.Combine(userProfile!, "Documents", "PowerShell");
        var currentHostProfile = Path.Combine(profileDirectory, "PS7ScriptDesk_profile.ps1");
        var evidencePath = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PROFILE_EXIT_EVIDENCE_PATH");
        var processDataRoot = Path.Combine(fixtureRoot!, "application-data-exit-profile");
        var output = new ConcurrentQueue<string>();
        Directory.CreateDirectory(profileDirectory);
        Directory.CreateDirectory(processDataRoot);
        Assert.False(File.Exists(currentHostProfile), "Refusing to overwrite the task-local profile fixture.");
        await File.WriteAllTextAsync(currentHostProfile, "exit\n");

        using var service = new PsesOwnedInteractiveSessionService(
            experimentalRunFileBridge: null,
            experimentalRunSelectionBridge: null,
            editorBridgeFeatureGate: null,
            loadProfilesAtStartup: true,
            externalProcessDataRootResolver: () => processDataRoot);
        service.SetRuntimeSessionIdentity(Guid.NewGuid(), generation: 1);
        var fixture = new PowerShellRuntimeInfo("Exit profile test runtime", "Core", "7.7.1",
            new Version(7, 7, 1), "x64", runtime!.LaunchExecutablePath, "PowerShellProfiles", true, false, true, true);
        var processId = (int?)null;
        var startupSettled = false;
        var startupExceptionType = string.Empty;
        var followup = string.Empty;
        try
        {
            var startup = service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot!);
            try
            {
                await startup.WaitAsync(TimeSpan.FromSeconds(20));
                startupSettled = true;
            }
            catch (Exception exception)
            {
                startupExceptionType = exception.GetType().FullName ?? exception.GetType().Name;
                startupSettled = startup.IsCompleted;
            }
            processId = service.ProcessId;
            Assert.True(startupSettled, "Profile exit left the startup operation pending.");
            var sessionRunningAfterProfile = service.IsSessionRunning;
            if (sessionRunningAfterProfile)
            {
                followup = await RunConsoleMarkerAsync(service, output,
                    "Write-Output 'P16_EXIT_PROFILE_FOLLOWUP=usable'", "P16_EXIT_PROFILE_FOLLOWUP=")
                    .WaitAsync(TimeSpan.FromSeconds(20));
                Assert.Equal("P16_EXIT_PROFILE_FOLLOWUP=usable", followup);
            }
            else
            {
                Assert.Null(service.ProcessId);
            }
        }
        finally
        {
            try { await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(20)); } catch { }
            try { File.Delete(currentHostProfile); } catch { }
            if (!string.IsNullOrWhiteSpace(evidencePath))
                File.WriteAllText(evidencePath, JsonSerializer.Serialize(new { test = nameof(ProfileExitDuringStartupSettlesAndReapsTheOwnedProcess), runtimePath = runtime!.LaunchExecutablePath, psesRoot, processDataRoot, userProfileRoot = userProfile, processId, startupSettled, startupExceptionType, processRunningAfterProfile = service.IsSessionRunning, followup }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    [Fact(Timeout = 90_000)]
    public async Task ShutdownDuringHangingProfileStartupReapsTheOwnedProcess()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        var fixtureRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY");
        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        Assert.NotNull(runtime);
        Assert.False(string.IsNullOrWhiteSpace(psesRoot));
        Assert.False(string.IsNullOrWhiteSpace(fixtureRoot));
        Assert.False(string.IsNullOrWhiteSpace(userProfile));

        var profileDirectory = Path.Combine(userProfile!, "Documents", "PowerShell");
        var currentHostProfile = Path.Combine(profileDirectory, "PS7ScriptDesk_profile.ps1");
        var enteredPath = Path.Combine(fixtureRoot!, "shutdown-during-profile-entered.marker");
        var evidencePath = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PROFILE_SHUTDOWN_EVIDENCE_PATH");
        var processDataRoot = Path.Combine(fixtureRoot!, "application-data-shutdown-profile");
        var profileLoadMode = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PROFILE_LOAD_MODE");
        var loadProfilesAtStartup = !string.Equals(profileLoadMode, "disabled", StringComparison.OrdinalIgnoreCase);
        var output = new ConcurrentQueue<string>();
        Directory.CreateDirectory(profileDirectory);
        Directory.CreateDirectory(processDataRoot);
        Assert.False(File.Exists(currentHostProfile), "Refusing to overwrite the task-local profile fixture.");
        var escapedEnteredPath = enteredPath.Replace("'", "''", StringComparison.Ordinal);
        await File.WriteAllTextAsync(currentHostProfile,
            $"[IO.File]::WriteAllText('{escapedEnteredPath}', 'entered')\nStart-Sleep -Seconds 300\n");

        using var service = new PsesOwnedInteractiveSessionService(
            experimentalRunFileBridge: null,
            experimentalRunSelectionBridge: null,
            editorBridgeFeatureGate: null,
            loadProfilesAtStartup: loadProfilesAtStartup,
            externalProcessDataRootResolver: () => processDataRoot);
        service.SetRuntimeSessionIdentity(Guid.NewGuid(), generation: 1);
        var fixture = new PowerShellRuntimeInfo("Shutdown during profile test runtime", "Core", "7.7.1",
            new Version(7, 7, 1), "x64", runtime!.LaunchExecutablePath, "PowerShellProfiles", true, false, true, true);
        Task? startup = null;
        Task<bool>? shutdown = null;
        var initialProcessId = (int?)null;
        var shutdownResult = false;
        var shutdownCompletedWithinBound = false;
        var shutdownStartedDuringStartup = false;
        try
        {
            startup = service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot!);
            await WaitForAsync(() => service.IsSessionStartupInProgress || startup.IsCompleted, TimeSpan.FromSeconds(10));
            Assert.True(service.IsSessionStartupInProgress, "The controlled shutdown scenario missed the startup window.");
            if (loadProfilesAtStartup)
                await WaitForAsync(() => File.Exists(enteredPath), TimeSpan.FromSeconds(30));
            initialProcessId = service.ProcessId;
            shutdownStartedDuringStartup = service.IsSessionStartupInProgress;
            shutdown = service.ShutdownAsync();
            shutdownCompletedWithinBound = await Task.WhenAny(shutdown, Task.Delay(TimeSpan.FromSeconds(30))) == shutdown;
            if (shutdownCompletedWithinBound)
                shutdownResult = await shutdown;
            else
            {
                service.CancelStartupAndSuppressProfilesForNextSession();
                try { await startup.WaitAsync(TimeSpan.FromSeconds(20)); } catch { }
                try { await shutdown.WaitAsync(TimeSpan.FromSeconds(20)); } catch { }
            }
            if (startup is { IsCompleted: false })
            {
                try { await startup.WaitAsync(TimeSpan.FromSeconds(20)); } catch { }
            }
            Assert.True(shutdownCompletedWithinBound, "Shutdown did not settle during the bounded profile-startup interval.");
            Assert.True(shutdownResult);
            Assert.True(startup!.IsCompleted, "Shutdown did not settle the profile startup task.");
            Assert.False(service.IsSessionRunning);
            Assert.Null(service.ProcessId);
        }
        finally
        {
            try { await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(20)); } catch { }
            if (startup is { IsCompleted: false })
            {
                service.CancelStartupAndSuppressProfilesForNextSession();
                try { await startup.WaitAsync(TimeSpan.FromSeconds(20)); } catch { }
            }
            if (shutdown is { IsCompleted: false })
            {
                try { await shutdown.WaitAsync(TimeSpan.FromSeconds(20)); } catch { }
            }
            try { File.Delete(currentHostProfile); } catch { }
            try { File.Delete(enteredPath); } catch { }
            if (!string.IsNullOrWhiteSpace(evidencePath))
                File.WriteAllText(evidencePath, JsonSerializer.Serialize(new { test = nameof(ShutdownDuringHangingProfileStartupReapsTheOwnedProcess), profileLoadMode = loadProfilesAtStartup ? "enabled" : "disabled", runtimePath = runtime!.LaunchExecutablePath, psesRoot, processDataRoot, userProfileRoot = userProfile, initialProcessId, shutdownStartedDuringStartup, shutdownCompletedWithinBound, shutdownResult, startupSettled = startup?.IsCompleted, processRunningAfterShutdown = service.IsSessionRunning }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    [Fact(Timeout = 90_000)]
    public async Task NativeProfilePathUnderProtectedInstallDoesNotBlockSessionStartup()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        var fixtureRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY");
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Assert.NotNull(runtime);
        Assert.False(string.IsNullOrWhiteSpace(psesRoot));
        Assert.False(string.IsNullOrWhiteSpace(fixtureRoot));
        Assert.False(string.IsNullOrWhiteSpace(programFiles));

        var protectedUserProfile = Path.Combine(programFiles, "PS7ScriptDesk Profile Fixture");
        var profileDirectory = Path.Combine(protectedUserProfile, "Documents", "PowerShell");
        var currentHostProfile = Path.Combine(profileDirectory, "PS7ScriptDesk_profile.ps1");
        var processDataRoot = Path.Combine(fixtureRoot!, "application-data-protected-profile");
        var evidencePath = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PROFILE_PROTECTED_PATH_EVIDENCE_PATH");
        var output = new ConcurrentQueue<string>();
        Directory.CreateDirectory(processDataRoot);
        Assert.False(Directory.Exists(profileDirectory), "The protected-path fixture must not create folders under Program Files.");
        Assert.False(File.Exists(currentHostProfile));

        var originalUserProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        var originalHome = Environment.GetEnvironmentVariable("HOME");
        Environment.SetEnvironmentVariable("USERPROFILE", protectedUserProfile);
        Environment.SetEnvironmentVariable("HOME", protectedUserProfile);
        using var service = new PsesOwnedInteractiveSessionService(
            experimentalRunFileBridge: null,
            experimentalRunSelectionBridge: null,
            editorBridgeFeatureGate: null,
            loadProfilesAtStartup: true,
            externalProcessDataRootResolver: () => processDataRoot);
        service.SetRuntimeSessionIdentity(Guid.NewGuid(), generation: 1);
        try
        {
            var fixture = new PowerShellRuntimeInfo("Protected profile path test runtime", "Core", "7.7.1",
                new Version(7, 7, 1), "x64", runtime!.LaunchExecutablePath, "PowerShellProfiles", true, false, true, true);
            await service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot!)
                .WaitAsync(TimeSpan.FromSeconds(45));
            var marker = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('P14_PROTECTED_PROFILE=' + $PROFILE + '|' + [string](-not (Test-Path -LiteralPath $PROFILE)) + '|' + [string]($null -eq $global:SDProtectedProfileRan))",
                "P14_PROTECTED_PROFILE=");
            Assert.Contains(currentHostProfile, marker, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("|True|True", marker, StringComparison.Ordinal);
            Assert.True(service.IsSessionRunning);
            Assert.False(Directory.Exists(profileDirectory));
            Assert.False(File.Exists(currentHostProfile));
            if (!string.IsNullOrWhiteSpace(evidencePath))
                File.WriteAllText(evidencePath, JsonSerializer.Serialize(new
                {
                    test = nameof(NativeProfilePathUnderProtectedInstallDoesNotBlockSessionStartup),
                    runtimePath = runtime!.LaunchExecutablePath,
                    psesRoot,
                    processDataRoot,
                    protectedUserProfile,
                    protectedProfilePath = currentHostProfile,
                    output = marker,
                    sessionRunning = service.IsSessionRunning,
                    protectedDirectoryCreated = Directory.Exists(profileDirectory)
                }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            try { await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(30)); } catch { }
            Environment.SetEnvironmentVariable("USERPROFILE", originalUserProfile);
            Environment.SetEnvironmentVariable("HOME", originalHome);
        }
    }

    [Fact(Timeout = 90_000)]
    public async Task NativeProfilePathWithAnUnreachableParentDoesNotBlockSessionStartup()
    {
        var runtime = FindRuntime();
        var psesRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PSES_ROOT");
        var fixtureRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY");
        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        Assert.NotNull(runtime);
        Assert.False(string.IsNullOrWhiteSpace(psesRoot));
        Assert.False(string.IsNullOrWhiteSpace(fixtureRoot));
        Assert.False(string.IsNullOrWhiteSpace(userProfile));

        var unreachableUserProfile = Path.Combine(fixtureRoot!, "inaccessible-user-profile");
        var documentsPath = Path.Combine(unreachableUserProfile, "Documents");
        var profileDirectory = Path.Combine(documentsPath, "PowerShell");
        var currentHostProfile = Path.Combine(profileDirectory, "PS7ScriptDesk_profile.ps1");
        var evidencePath = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PROFILE_INACCESSIBLE_EVIDENCE_PATH");
        var processDataRoot = Path.Combine(fixtureRoot!, "application-data-inaccessible-profile");
        var output = new ConcurrentQueue<string>();
        Directory.CreateDirectory(unreachableUserProfile);
        Directory.CreateDirectory(processDataRoot);
        Assert.False(Directory.Exists(profileDirectory));
        await File.WriteAllTextAsync(documentsPath, "blocks the native profile parent path");

        var originalUserProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        var originalHome = Environment.GetEnvironmentVariable("HOME");
        Environment.SetEnvironmentVariable("USERPROFILE", unreachableUserProfile);
        Environment.SetEnvironmentVariable("HOME", unreachableUserProfile);
        using var service = new PsesOwnedInteractiveSessionService(
            experimentalRunFileBridge: null,
            experimentalRunSelectionBridge: null,
            editorBridgeFeatureGate: null,
            loadProfilesAtStartup: true,
            externalProcessDataRootResolver: () => processDataRoot);
        service.SetRuntimeSessionIdentity(Guid.NewGuid(), generation: 1);
        var fixture = new PowerShellRuntimeInfo("Inaccessible profile path test runtime", "Core", "7.7.1",
            new Version(7, 7, 1), "x64", runtime!.LaunchExecutablePath, "PowerShellProfiles", true, false, true, true);
        try
        {
            await service.StartSessionAsync(fixture, record => output.Enqueue(record.Text), fixtureRoot!)
                .WaitAsync(TimeSpan.FromSeconds(45));
            var marker = await RunConsoleMarkerAsync(service, output,
                "Write-Output ('P14_PROFILE_PATH=' + $PROFILE + '|' + [string](-not (Test-Path -LiteralPath $PROFILE)) + '|' + [string]($null -eq $global:SDInaccessibleProfileRan))",
                "P14_PROFILE_PATH=");
            Assert.Contains(currentHostProfile, marker, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("|True|True", marker, StringComparison.Ordinal);
            Assert.False(File.Exists(currentHostProfile));
            Assert.True(service.IsSessionRunning);
            if (!string.IsNullOrWhiteSpace(evidencePath))
                File.WriteAllText(evidencePath, JsonSerializer.Serialize(new { test = nameof(NativeProfilePathWithAnUnreachableParentDoesNotBlockSessionStartup), runtimePath = runtime!.LaunchExecutablePath, psesRoot, processDataRoot, unreachableUserProfile, unreachableProfilePath = currentHostProfile, output = marker, sessionRunning = service.IsSessionRunning }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            try { await service.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(30)); } catch { }
            Environment.SetEnvironmentVariable("USERPROFILE", originalUserProfile);
            Environment.SetEnvironmentVariable("HOME", originalHome);
            try { File.Delete(documentsPath); } catch { }
        }
    }

    private static async Task<string> RunConsoleMarkerAsync(
        PsesOwnedInteractiveSessionService service,
        ConcurrentQueue<string> output,
        string script,
        string marker)
    {
        var start = output.Count;
        var requestId = Guid.NewGuid();
        var completion = new TaskCompletionSource<LiveConsoleCommandCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCommandCompleted(LiveConsoleCommandCompletion result)
        {
            if (result.RequestId == requestId) completion.TrySetResult(result);
        }

        service.InteractiveCommandCompleted += OnCommandCompleted;
        try
        {
            var submitted = await service.ExecuteConsoleCommandAsync(script, record => output.Enqueue(record.Text), requestId)
                .WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(LiveConsoleCommandOutcome.Submitted, submitted.Outcome);
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await WaitForAsync(() => TerminalContainsMarkerLine(output.Skip(start), marker),
                TimeSpan.FromSeconds(15));
            return FindTerminalMarkerLine(output.Skip(start), marker)!;
        }
        finally
        {
            service.InteractiveCommandCompleted -= OnCommandCompleted;
        }
    }

    private static string CreateSecureProfileScript(string enteredPath, string secureResultPath, string secretVariable)
    {
        var escapedEnteredPath = enteredPath.Replace("'", "''", StringComparison.Ordinal);
        var escapedResultPath = secureResultPath.Replace("'", "''", StringComparison.Ordinal);
        return $"[IO.File]::WriteAllText('{escapedEnteredPath}', 'entered')\n" +
            "$secure = Read-Host 'P16_SECURE_PROFILE_INPUT' -AsSecureString\n" +
            "$plain = [System.Net.NetworkCredential]::new('', $secure).Password\n" +
            $"$matches = [string]::Equals($plain, $env:{secretVariable}, [StringComparison]::Ordinal)\n" +
            $"[IO.File]::WriteAllText('{escapedResultPath}', [string]$matches)\n" +
            "$global:SDP16SecureProfileAnswer = $matches\n";
    }

    private static bool TerminalContainsMarkerLine(IEnumerable<string> output, string marker)
        => FindTerminalMarkerLine(output, marker) is not null;

    private static string? FindTerminalMarkerLine(IEnumerable<string> output, string marker)
    {
        var terminalText = Regex.Replace(string.Concat(output), "\\x1B\\[[0-?]*[ -/]*[@-~]", string.Empty);
        return terminalText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimStart())
            .LastOrDefault(line => line.StartsWith(marker, StringComparison.Ordinal));
    }

    private static async Task WaitForAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var stopAt = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < stopAt)
        {
            if (predicate()) return;
            await Task.Delay(50);
        }
        Assert.True(predicate(), "Timed out waiting for the production PSES marker.");
    }

    private static PowerShellRuntimeInfo? FindRuntime()
    {
        var path = Environment.GetEnvironmentVariable("PS7SCRIPT_DESK_TEST_PWSH");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        return new PowerShellRuntimeInfo("Production PowerShell", "Core", "7.x", new Version(7, 0),
            "x64", path, "WindowsAppsPowerShell", true, false, true, true);
    }
}
