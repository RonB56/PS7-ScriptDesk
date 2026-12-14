using PS7ScriptDesk.Shell.Features.PowerShellProfiles;

namespace PS7ScriptDesk.Tests;

public sealed class NativeProfileEditorWorkflowTests
{
    [Fact]
    public async Task ExistingProfileOpensWithoutPromptOrModification()
    {
        using var fixture = new ProfileFixture();
        var path = fixture.ProfilePath("existing", createParent: true);
        const string original = "# existing profile\r\n$global:KeepMe = 'unchanged'\r\n";
        await File.WriteAllTextAsync(path, original);
        var opened = new List<string>();
        var promptCount = 0;

        var result = await NativeProfileEditorWorkflow.OpenOrCreateAsync(
            path,
            () => { promptCount++; return Task.FromResult(false); },
            (_, ex) => throw new InvalidOperationException("Creation unexpectedly failed.", ex),
            editorPath => { opened.Add(editorPath); return Task.FromResult(true); });

        Assert.True(result);
        Assert.Equal(0, promptCount);
        Assert.Equal([Path.GetFullPath(path)], opened);
        Assert.Equal(original, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task MissingProfileIsCreatedWhenParentExists()
    {
        using var fixture = new ProfileFixture();
        var path = fixture.ProfilePath("existing-parent", createParent: true);
        var result = await RunApprovedOpenAsync(path);

        Assert.True(result.Result);
        Assert.True(File.Exists(path));
        Assert.Empty(await File.ReadAllTextAsync(path));
        Assert.Equal([Path.GetFullPath(path)], result.OpenedPaths);
    }

    [Fact]
    public async Task MissingParentHierarchyAndProfileAreCreated()
    {
        using var fixture = new ProfileFixture();
        var path = fixture.ProfilePath("missing-parent", createParent: false);
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)!));

        var result = await RunApprovedOpenAsync(path);

        Assert.True(result.Result);
        Assert.True(Directory.Exists(Path.GetDirectoryName(path)!));
        Assert.True(File.Exists(path));
        Assert.Empty(await File.ReadAllTextAsync(path));
        Assert.Equal([Path.GetFullPath(path)], result.OpenedPaths);
    }

    [Fact]
    public async Task DecliningCreationLeavesParentAndProfileAbsent()
    {
        using var fixture = new ProfileFixture();
        var path = fixture.ProfilePath("declined", createParent: false);
        var openCount = 0;

        var result = await NativeProfileEditorWorkflow.OpenOrCreateAsync(
            path,
            () => Task.FromResult(false),
            (_, _) => throw new InvalidOperationException("No creation error was expected."),
            _ => { openCount++; return Task.FromResult(true); });

        Assert.False(result);
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)!));
        Assert.False(File.Exists(path));
        Assert.Equal(0, openCount);
    }

    [Fact]
    public async Task ExistingProfileContentIsPreserved()
    {
        using var fixture = new ProfileFixture();
        var path = fixture.ProfilePath("preserved", createParent: true);
        var content = string.Join(Environment.NewLine,
            "Set-StrictMode -Version Latest",
            "function Get-ProfileValue { 'do not replace' }",
            "# last line") + Environment.NewLine;
        await File.WriteAllTextAsync(path, content);

        var result = await RunApprovedOpenAsync(path);

        Assert.True(result.Result);
        Assert.Equal(content, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task CreatingNewHostProfileLeavesPriorScriptDeskProfileFileUnchanged()
    {
        using var fixture = new ProfileFixture();
        var path = fixture.ProfilePath("prior-name", createParent: false);
        var parent = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(parent);
        var priorPath = Path.Combine(parent, "Microsoft.PS7ScriptDesk_profile.ps1");
        const string priorContent = "function Get-PriorScriptDeskProfileValue { 'keep this file' }\r\n";
        await File.WriteAllTextAsync(priorPath, priorContent);

        var result = await RunApprovedOpenAsync(path);

        Assert.True(result.Result);
        Assert.Equal([Path.GetFullPath(path)], result.OpenedPaths);
        Assert.True(File.Exists(path));
        Assert.Equal(string.Empty, await File.ReadAllTextAsync(path));
        Assert.Equal(priorContent, await File.ReadAllTextAsync(priorPath));
    }

    [Fact]
    public async Task FilesystemFailureIsReportedAndDoesNotOpenMissingProfile()
    {
        using var fixture = new ProfileFixture();
        var conflictingFile = Path.Combine(fixture.Root, "parent-is-a-file");
        await File.WriteAllTextAsync(conflictingFile, "preserve");
        var path = Path.Combine(conflictingFile, "PS7ScriptDesk_profile.ps1");
        Exception? reported = null;
        string? reportedPath = null;
        var openCount = 0;

        var result = await NativeProfileEditorWorkflow.OpenOrCreateAsync(
            path,
            () => Task.FromResult(true),
            (failedPath, ex) => { reportedPath = failedPath; reported = ex; return Task.CompletedTask; },
            _ => { openCount++; return Task.FromResult(true); });

        Assert.False(result);
        Assert.NotNull(reported);
        Assert.Equal(Path.GetFullPath(path), reportedPath);
        Assert.False(File.Exists(path));
        Assert.Equal(0, openCount);
        Assert.Equal("preserve", await File.ReadAllTextAsync(conflictingFile));
    }

    [Fact]
    public async Task AbsoluteNativeResolvedPathIsUsedForCreateAndOpen()
    {
        using var fixture = new ProfileFixture();
        var nativeResolvedPath = Path.GetFullPath(fixture.ProfilePath("native", createParent: false));
        var result = await RunApprovedOpenAsync(nativeResolvedPath);

        Assert.True(result.Result);
        Assert.Equal([nativeResolvedPath], result.OpenedPaths);
        Assert.True(File.Exists(nativeResolvedPath));
    }

    [Fact]
    public async Task ProfileCreatedAfterConfirmationIsOpenedWithoutOverwritingIt()
    {
        using var fixture = new ProfileFixture();
        var path = fixture.ProfilePath("concurrent", createParent: false);
        const string concurrentContent = "# created by another process\r\n$global:RaceWinner = $true\r\n";
        var promptCount = 0;
        var opened = new List<string>();

        var result = await NativeProfileEditorWorkflow.OpenOrCreateAsync(
            path,
            async () =>
            {
                promptCount++;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, concurrentContent);
                return true;
            },
            (_, ex) => throw new InvalidOperationException("Concurrent creation unexpectedly failed.", ex),
            editorPath => { opened.Add(editorPath); return Task.FromResult(true); });

        Assert.True(result);
        Assert.Equal(1, promptCount);
        Assert.Equal([Path.GetFullPath(path)], opened);
        Assert.Equal(concurrentContent, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task OpeningProfileDoesNotExecuteIt()
    {
        using var fixture = new ProfileFixture();
        var path = fixture.ProfilePath("not-executed", createParent: false);
        const string sentinel = "execution-sentinel.txt";
        await NativeProfileEditorWorkflow.OpenOrCreateAsync(
            path,
            () => Task.FromResult(true),
            (_, ex) => throw new InvalidOperationException("Creation unexpectedly failed.", ex),
            editorPath =>
            {
                Assert.Equal(Path.GetFullPath(path), editorPath);
                Assert.True(File.Exists(editorPath));
                return Task.FromResult(true);
            });

        Assert.False(File.Exists(Path.Combine(fixture.Root, sentinel)));
        Assert.Empty(await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task RepeatedEditOperationsRemainReliable()
    {
        using var fixture = new ProfileFixture();
        var path = fixture.ProfilePath("repeated", createParent: false);
        var prompts = 0;
        var opens = 0;
        Func<Task<bool>> confirm = () => { prompts++; return Task.FromResult(true); };
        Func<string, Task<bool>> open = _ => { opens++; return Task.FromResult(true); };

        Assert.True(await NativeProfileEditorWorkflow.OpenOrCreateAsync(path, confirm, (_, _) => Task.CompletedTask, open));
        await File.WriteAllTextAsync(path, "# edit one\r\n");
        Assert.True(await NativeProfileEditorWorkflow.OpenOrCreateAsync(path, confirm, (_, _) => Task.CompletedTask, open));

        Assert.Equal(1, prompts);
        Assert.Equal(2, opens);
        Assert.Equal("# edit one\r\n", await File.ReadAllTextAsync(path));
    }

    private static async Task<(bool Result, List<string> OpenedPaths)> RunApprovedOpenAsync(string path)
    {
        var opened = new List<string>();
        var result = await NativeProfileEditorWorkflow.OpenOrCreateAsync(
            path,
            () => Task.FromResult(true),
            (_, ex) => throw new InvalidOperationException("Creation unexpectedly failed.", ex),
            editorPath => { opened.Add(editorPath); return Task.FromResult(true); });
        return (result, opened);
    }

    private sealed class ProfileFixture : IDisposable
    {
        private readonly string _taskRoot;

        public ProfileFixture()
        {
            var configuredRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY");
            Assert.False(string.IsNullOrWhiteSpace(configuredRoot), "Profile filesystem tests require a task-local fixture directory.");
            _taskRoot = Path.GetFullPath(TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work"));
            var fixtureRoot = Path.GetFullPath(configuredRoot!);
            Assert.StartsWith(_taskRoot + Path.DirectorySeparatorChar, fixtureRoot, StringComparison.OrdinalIgnoreCase);
            Root = Directory.CreateDirectory(Path.Combine(fixtureRoot, $"profile-editor-{Guid.NewGuid():N}")).FullName;
        }

        public string Root { get; }

        public string ProfilePath(string name, bool createParent)
        {
            var parent = Path.Combine(Root, name, "Documents", "PowerShell");
            if (createParent)
                Directory.CreateDirectory(parent);
            return Path.Combine(parent, "PS7ScriptDesk_profile.ps1");
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }
}
