namespace PS7ScriptDesk.Tests;

internal static class TestRepositoryPaths
{
    public static string GetFilePath(params string[] relativeSegments)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "PS7ScriptDesk.slnx")) &&
                Directory.Exists(Path.Combine(current.FullName, "PS7ScriptDesk.Tests")))
            {
                return Path.Combine(new[] { current.FullName }.Concat(relativeSegments).ToArray());
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException(
            "Could not locate the PS7 ScriptDesk repository root from the test assembly location.");
    }

    public static string CreatePsesDataRoot()
    {
        var root = Path.GetFullPath(GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work"));
        var configured = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_TEST_APPLICATION_DATA_ROOT")
            ?? throw new InvalidOperationException("Task-local PSES data root is required.");
        var dataRoot = Path.GetFullPath(configured);
        if (!dataRoot.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("PSES data must remain beneath Codex_Work.");
        var sessionRoot = Path.Combine(dataRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sessionRoot);
        return sessionRoot;
    }

    public static string ReadFile(params string[] relativeSegments)
        => File.ReadAllText(GetFilePath(relativeSegments));
}
