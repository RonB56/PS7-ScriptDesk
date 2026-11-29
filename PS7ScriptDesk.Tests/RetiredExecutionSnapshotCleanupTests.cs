using PS7ScriptDesk.PowerShell.Services;

namespace PS7ScriptDesk.Tests;

public sealed class RetiredExecutionSnapshotCleanupTests
{
    private static readonly string[] TerminalPrefixes =
    [
        "psstudio-terminal-",
        "pss-",
        "psd-",
        "psi-",
        "psh-"
    ];

    [Fact]
    public void ExecutionSnapshots_DeletesOnlyExecutionContractFiles()
    {
        WithTemporaryRoots((roots, files) =>
        {
            var executionEligible = CreateFile(roots["ExecutionSnapshots"], "PSSTUDIO-EXEC-test.ps1");
            var legacyEligible = CreateFile(roots["ExecutionSnapshots"], "20261129_120000_123_old-run.ps1");
            var terminalOnly = CreateFile(roots["ExecutionSnapshots"], "pss-terminal.ps1");
            var unrecognized = CreateFile(roots["ExecutionSnapshots"], "notes.ps1");
            var unrelatedExtension = CreateFile(roots["ExecutionSnapshots"], "psstudio-exec-not-script.txt");

            RunCleanup(roots);

            AssertDeleted(files, executionEligible, legacyEligible);
            AssertKept(files, terminalOnly, unrecognized, unrelatedExtension);
        });
    }

    [Fact]
    public void TerminalSnapshots_DeletesOnlyTerminalContractFiles()
    {
        WithTemporaryRoots((roots, files) =>
        {
            var terminalEligible = TerminalPrefixes
                .Select((prefix, index) => CreateFile(
                    roots["TerminalSnapshots"],
                    (index == 0 ? prefix.ToUpperInvariant() : prefix) + "test.ps1"))
                .ToArray();
            var legacyEligible = CreateFile(roots["TerminalSnapshots"], "20261129_120000_123_old-console.ps1");
            var executionOnly = CreateFile(roots["TerminalSnapshots"], "psstudio-exec-test.ps1");
            var unrecognized = CreateFile(roots["TerminalSnapshots"], "notes.ps1");

            RunCleanup(roots);

            AssertDeleted(files, terminalEligible.Append(legacyEligible).ToArray());
            AssertKept(files, executionOnly, unrecognized);
        });
    }

    [Fact]
    public void CrossDirectoryProtection_PreservesExclusivePrefixesInTheOtherStore()
    {
        WithTemporaryRoots((roots, files) =>
        {
            var terminalPrefixInExecutionStore = CreateFile(roots["ExecutionSnapshots"], "psstudio-terminal-old.ps1");
            var executionPrefixInTerminalStore = CreateFile(roots["TerminalSnapshots"], "psstudio-exec-old.ps1");

            RunCleanup(roots);

            AssertKept(files, terminalPrefixInExecutionStore, executionPrefixInTerminalStore);
        });
    }

    [Theory]
    [InlineData("ExecutionSnapshots", "resolution")]
    [InlineData("TerminalSnapshots", "resolution")]
    [InlineData("ExecutionSnapshots", "enumeration")]
    [InlineData("TerminalSnapshots", "enumeration")]
    public void DirectoryFailure_DoesNotPreventCleanupOfOtherStore(string failingArea, string failureStage)
    {
        WithTemporaryRoots((roots, files) =>
        {
            var executionFile = CreateFile(roots["ExecutionSnapshots"], "psstudio-exec-test.ps1");
            var terminalFile = CreateFile(roots["TerminalSnapshots"], "psstudio-terminal-test.ps1");
            files.AddRange([executionFile, terminalFile]);

            RetiredExecutionSnapshotCleanup.CleanupStaleExecutionSnapshots(
                (area, _) =>
                {
                    if (area == failingArea && failureStage == "resolution")
                    {
                        throw new IOException("deterministic root resolution failure");
                    }

                    return roots[area];
                },
                root =>
                {
                    if (Path.GetFileName(root) == failingArea && failureStage == "enumeration")
                    {
                        throw new IOException("deterministic enumeration failure");
                    }

                    return Directory.EnumerateFiles(root, "*.ps1", SearchOption.TopDirectoryOnly);
                },
                ValidateSyntheticManagedPath,
                File.Delete);

            var otherFile = failingArea == "ExecutionSnapshots" ? terminalFile : executionFile;
            Assert.False(File.Exists(otherFile));
            var failedAreaFile = failingArea == "ExecutionSnapshots" ? executionFile : terminalFile;
            Assert.True(File.Exists(failedAreaFile));
            Assert.Equal(new[] { otherFile }, files.Where(file => !File.Exists(file)).ToArray());
        });
    }

    private static void RunCleanup(IReadOnlyDictionary<string, string> roots)
    {
        RetiredExecutionSnapshotCleanup.CleanupStaleExecutionSnapshots(
            (area, _) => roots[area],
            root => Directory.EnumerateFiles(root, "*.ps1", SearchOption.TopDirectoryOnly),
            ValidateSyntheticManagedPath,
            File.Delete);
    }

    private static string? ValidateSyntheticManagedPath(string _, string root, string path)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(path);
        return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) ? fullPath : null;
    }

    private static void WithTemporaryRoots(Action<IReadOnlyDictionary<string, string>, List<string>> action)
    {
        var taskRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_CLEANUP_TEST_ROOT");
        var fixtureParent = string.IsNullOrWhiteSpace(taskRoot) ? Path.GetTempPath() : taskRoot;
        var fixtureRoot = Path.Combine(Path.GetFullPath(fixtureParent), Guid.NewGuid().ToString("N"));
        var roots = new Dictionary<string, string>
        {
            ["ExecutionSnapshots"] = Path.Combine(fixtureRoot, "ExecutionSnapshots"),
            ["TerminalSnapshots"] = Path.Combine(fixtureRoot, "TerminalSnapshots")
        };
        var files = new List<string>();
        try
        {
            foreach (var root in roots.Values)
            {
                Directory.CreateDirectory(root);
            }

            action(roots, files);
        }
        finally
        {
            if (Directory.Exists(fixtureRoot))
            {
                Directory.Delete(fixtureRoot, recursive: true);
            }
        }
    }

    private static string CreateFile(string root, string fileName)
    {
        var path = Path.Combine(root, fileName);
        File.WriteAllText(path, "synthetic cleanup fixture");
        return path;
    }

    private static void AssertDeleted(List<string> allFiles, params string[] expectedDeleted)
    {
        foreach (var file in expectedDeleted)
        {
            allFiles.Add(file);
            Assert.False(File.Exists(file), $"Expected cleanup to delete {Path.GetFileName(file)}.");
        }
    }

    private static void AssertKept(List<string> allFiles, params string[] expectedKept)
    {
        foreach (var file in expectedKept)
        {
            allFiles.Add(file);
            Assert.True(File.Exists(file), $"Expected cleanup to preserve {Path.GetFileName(file)}.");
        }
    }
}
