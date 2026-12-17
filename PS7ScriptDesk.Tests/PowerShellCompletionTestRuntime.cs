using PS7ScriptDesk.Shell.Editor;

namespace PS7ScriptDesk.Tests;

internal static class PowerShellCompletionTestRuntime
{
    internal static string? ResolveExecutable()
    {
        var configured = Environment.GetEnvironmentVariable("PS7SCRIPT_DESK_TEST_PWSH")
            ?? Environment.GetEnvironmentVariable("PWSH");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (!File.Exists(configured))
                throw new FileNotFoundException("Configured PowerShell test runtime is missing.", configured);
            return Path.GetFullPath(configured);
        }

        const string installed = @"C:\Program Files\PowerShell\7\pwsh.exe";
        return File.Exists(installed) ? installed : null;
    }

    internal static PowerShellCompletionService CreateService()
    {
        var configured = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_TEST_APPLICATION_DATA_ROOT");
        if (string.IsNullOrWhiteSpace(configured))
            return new PowerShellCompletionService();

        var root = Path.GetFullPath(TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work"));
        var dataRoot = Path.GetFullPath(configured);
        if (!dataRoot.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Completion test data must remain beneath Codex_Work.");
        return new PowerShellCompletionService(dataRoot);
    }
}