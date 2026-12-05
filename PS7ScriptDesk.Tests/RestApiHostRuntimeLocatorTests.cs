using PS7ScriptDesk.PowerShell.Services;

namespace PS7ScriptDesk.Tests;

public sealed class RestApiHostRuntimeLocatorTests
{
    [Fact]
    public void Resolve_UsesOnlyTheRequestedRidSpecificBundledRuntime()
    {
        using var workspace = new RuntimeLocatorWorkspace();
        var expected = workspace.CreateRunnableLayout(Path.Combine("RestApi", "win-arm64"));
        workspace.CreateRunnableLayout(Path.Combine("RestApi"));
        workspace.CreateRunnableLayout(Path.Combine("PS7ScriptDesk.RestApiProofHost", "obj", "restapi-proofhost", "Release", "win-arm64", "publish"));

        var locator = new RestApiHostRuntimeLocator(workspace.Root);

        Assert.Equal(expected, locator.Resolve("win-arm64"));
    }

    [Fact]
    public void Resolve_DoesNotFallBackToFlatOrNestedBuildOutputWhenRidBundleIsMissing()
    {
        using var workspace = new RuntimeLocatorWorkspace();
        workspace.CreateRunnableLayout(Path.Combine("RestApi"));
        workspace.CreateRunnableLayout(Path.Combine("PS7ScriptDesk.RestApiProofHost", "bin", "Release", "net10.0", "win-x64", "publish"));

        var locator = new RestApiHostRuntimeLocator(workspace.Root);

        Assert.Null(locator.Resolve("win-x64"));
        Assert.Null(locator.Resolve("win-x86"));
    }

    private sealed class RuntimeLocatorWorkspace : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ScriptDeskRuntimeLocator", Guid.NewGuid().ToString("N"));

        public string CreateRunnableLayout(string relativePath)
        {
            var directory = Path.Combine(Root, relativePath);
            Directory.CreateDirectory(directory);
            foreach (var fileName in new[]
                     {
                         "PS7ScriptDesk.RestApiProofHost.exe",
                         "PS7ScriptDesk.RestApiProofHost.deps.json",
                         "System.DirectoryServices.dll"
                     })
            {
                File.WriteAllText(Path.Combine(directory, fileName), fileName);
            }

            return directory;
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }
}
