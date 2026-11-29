namespace PS7ScriptDesk.Tests;

public sealed class LiveConsoleRealSessionHardeningTests
{
    [Fact]
    public void ArchitectureBoundaries_PreservePsesOwnershipAndApiIsolation()
    {
        var root = FindRepositoryRoot();
        var app = File.ReadAllText(Path.Combine(root, "PS7ScriptDesk.Shell", "App.xaml.cs"));
        var bootstrapper = File.ReadAllText(Path.Combine(root, "PS7ScriptDesk.Shell", "Composition", "AppBootstrapper.cs"));
        var shell = File.ReadAllText(Path.Combine(root, "PS7ScriptDesk.Shell", "MainWindow.xaml.cs"));
        var shellXaml = File.ReadAllText(Path.Combine(root, "PS7ScriptDesk.Shell", "MainWindow.xaml"));
        var apiRunspace = File.ReadAllText(Path.Combine(root, "PS7ScriptDesk.RestApiProofHost", "PowerShell", "RunspacePoolManager.cs"));
        var apiInvoker = File.ReadAllText(Path.Combine(root, "PS7ScriptDesk.RestApiProofHost", "PowerShell", "PowerShellFunctionInvoker.cs"));

        Assert.Contains("RetiredExecutionSnapshotCleanup.CleanupStaleExecutionSnapshots();", app, StringComparison.Ordinal);
        Assert.DoesNotContain("LiveConsoleService", app, StringComparison.Ordinal);
        Assert.DoesNotContain("ConsolePrototypeWindow", app, StringComparison.Ordinal);
        Assert.DoesNotContain("ConsolePrototype", shell, StringComparison.Ordinal);
        Assert.DoesNotContain("Console Prototype", shellXaml, StringComparison.Ordinal);
        Assert.Contains("ILiveConsoleService liveConsoleService = new PsesOwnedInteractiveSessionService(", bootstrapper, StringComparison.Ordinal);
        Assert.Contains("new PsesDapDebugSession(authoritativeDebugEndpoint)", shell, StringComparison.Ordinal);
        Assert.DoesNotContain("new PsesDebugSession()", shell, StringComparison.Ordinal);
        Assert.Contains("RunspaceFactory.CreateRunspacePool", apiRunspace, StringComparison.Ordinal);
        Assert.Contains("InitialSessionState.CreateDefault2", apiRunspace, StringComparison.Ordinal);
        Assert.Contains("PowerShell.Create()", apiInvoker, StringComparison.Ordinal);
        Assert.DoesNotContain("ILiveConsoleService", apiRunspace + apiInvoker, StringComparison.Ordinal);
    }

    [Fact]
    public void StartupCleanup_CoversRetiredConsoleAndExecutionSnapshotStores()
    {
        var root = FindRepositoryRoot();
        var cleanup = File.ReadAllText(Path.Combine(root, "PS7ScriptDesk.PowerShell", "Services", "RetiredExecutionSnapshotCleanup.cs"));

        Assert.Contains("[\"ExecutionSnapshots\", \"TerminalSnapshots\"]", cleanup, StringComparison.Ordinal);
        Assert.Contains("ExecutionSnapshotFilePrefixes", cleanup, StringComparison.Ordinal);
        Assert.Contains("TerminalSnapshotFilePrefixes", cleanup, StringComparison.Ordinal);
        Assert.Contains("AppTemporaryStorage.TryValidateManagedPath(rootDirectory, snapshotPath", cleanup, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
        {
            if (File.Exists(Path.Combine(current.FullName, "PS7ScriptDesk.slnx"))) return current.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate the PowerShellStudio repository root.");
    }
}
