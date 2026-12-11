using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace PS7ScriptDesk.Tests;

public sealed class RestApiProofHostPublicationIsolationTests
{
    [Fact]
    public void NestedProofHostPublishRemovesInheritedShellAndDesktopBridgePaths()
    {
        var project = XDocument.Load(Path.Combine(FindRepositoryRoot(), "PS7ScriptDesk.Shell", "PS7ScriptDesk.Shell.csproj"));
        XNamespace ns = project.Root!.Name.Namespace;
        var target = Assert.Single(project.Descendants(ns + "Target"), element =>
            (string?)element.Attribute("Name") == "PublishRestApiProofHostRuntimeCatalogs");
        var childPublish = Assert.Single(target.Elements(ns + "MSBuild"));
        var removedProperties = ((string?)childPublish.Attribute("RemoveProperties") ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var childProperties = (string?)childPublish.Attribute("Properties") ?? string.Empty;

        foreach (var property in new[]
                 {
                     "TargetFramework",
                     "OutDir",
                     "OutputPath",
                     "BaseOutputPath",
                     "BaseIntermediateOutputPath",
                     "IntermediateOutputPath",
                     "MSBuildProjectExtensionsPath"
                 })
        {
            Assert.Contains(property, removedProperties, StringComparer.OrdinalIgnoreCase);
        }

        foreach (var property in new[] { "RuntimeIdentifier", "Platform", "PlatformTarget", "SelfContained", "PublishDir" })
        {
            Assert.DoesNotContain(property, removedProperties, StringComparer.OrdinalIgnoreCase);
        }

        Assert.Contains("Platform=AnyCPU", childProperties, StringComparison.Ordinal);
        Assert.Contains("ScriptDeskExcludeEditorDependencies=true", childProperties, StringComparison.Ordinal);
        Assert.Contains("RuntimeIdentifier=%(RestApiProofHostBundledRuntime.Identity)", childProperties, StringComparison.Ordinal);
        Assert.Contains("PlatformTarget=%(RestApiProofHostBundledRuntime.RuntimePlatformTarget)", childProperties, StringComparison.Ordinal);
        Assert.Contains("SelfContained=true", childProperties, StringComparison.Ordinal);
        Assert.Contains("PublishDir=$(RestApiProofHostPublishRoot)catalog\\%(RestApiProofHostBundledRuntime.Identity)\\publish\\", childProperties, StringComparison.Ordinal);
    }

    [Fact]
    public void ShellPublicationRootIsConfigurationPlatformAndRuntimeSpecific()
    {
        var project = XDocument.Load(Path.Combine(FindRepositoryRoot(), "PS7ScriptDesk.Shell", "PS7ScriptDesk.Shell.csproj"));
        XNamespace ns = project.Root!.Name.Namespace;
        var property = Assert.Single(project.Descendants(ns + "RestApiProofHostPublishRoot"));
        var value = property.Value;

        Assert.Contains("$(Configuration)", value, StringComparison.Ordinal);
        Assert.Contains("$(Platform)", value, StringComparison.Ordinal);
        Assert.Contains("$(RuntimeIdentifier)", value, StringComparison.Ordinal);
    }

    [Fact]
    public void PublicationAndStagingInvalidationDetectEmptyOrObsoleteCatalogs()
    {
        var project = XDocument.Load(Path.Combine(FindRepositoryRoot(), "PS7ScriptDesk.Shell", "PS7ScriptDesk.Shell.csproj"));
        XNamespace ns = project.Root!.Name.Namespace;
        var catalogState = Assert.Single(project.Descendants(ns + "Target"), element =>
            (string?)element.Attribute("Name") == "PrepareRestApiProofHostCatalogPublicationState");
        var stageState = Assert.Single(project.Descendants(ns + "Target"), element =>
            (string?)element.Attribute("Name") == "PrepareRestApiProofHostShellStageState");
        var catalogInvalidation = Assert.Single(catalogState.Elements(ns + "Delete"));
        var stageInvalidation = Assert.Single(stageState.Elements(ns + "Delete"));

        Assert.Contains("Count()", (string?)catalogInvalidation.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("win-x64", (string?)catalogInvalidation.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("win-arm64", (string?)catalogInvalidation.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("Count()", (string?)stageInvalidation.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("_RestApiProofHostExistingShellStageFiles", string.Join(";", stageState.Descendants(ns + "ItemGroup").SelectMany(group => group.Elements()).Select(element => $"{element.Name.LocalName};{(string?)element.Attribute("Include")}")), StringComparison.Ordinal);
    }

    [Fact]
    public void DesktopBridgeRegistrationUsesTheStandardResolvedFileToPublishContract()
    {
        var project = XDocument.Load(Path.Combine(FindRepositoryRoot(), "PS7ScriptDesk.Shell", "PS7ScriptDesk.Shell.csproj"));
        XNamespace ns = project.Root!.Name.Namespace;
        var prepare = Assert.Single(project.Descendants(ns + "Target"), element =>
            (string?)element.Attribute("Name") == "PrepareRestApiProofHostCatalogsForDesktopBridge");
        var target = Assert.Single(project.Descendants(ns + "Target"), element =>
            (string?)element.Attribute("Name") == "RegisterRestApiProofHostRuntimeCatalogsForDesktopBridge");
        var resolvedRegistrations = target.Elements(ns + "ItemGroup").SelectMany(group => group.Elements(ns + "ResolvedFileToPublish")).ToArray();
        var sourceCollections = target.Elements(ns + "ItemGroup").SelectMany(group => group.Elements())
            .Where(element => element.Attribute("Include") is not null && element.Name.LocalName.StartsWith("_RestApiProofHostDesktopBridge", StringComparison.Ordinal))
            .ToArray();

        Assert.Equal("ComputeResolvedFilesToPublishList", (string?)prepare.Attribute("BeforeTargets"));
        Assert.Equal("PublishRestApiProofHostRuntimeCatalogs", (string?)prepare.Attribute("DependsOnTargets"));
        Assert.Equal("ComputeResolvedFilesToPublishList", (string?)target.Attribute("AfterTargets"));
        Assert.DoesNotContain("_IsGeneratingAppxPackage", (string?)prepare.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("_IsGeneratingAppxPackage", (string?)target.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("$(PublishDir)", (string?)prepare.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("$(PublishDir)", (string?)target.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("_IsGeneratingAppxPackage", (string?)prepare.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("_IsGeneratingAppxPackage", (string?)target.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("$(PublishDir)", (string?)prepare.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("$(PublishDir)", (string?)target.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("Both isolated REST API runtime catalogs must be published", string.Join(";", prepare.Descendants(ns + "Error").Select(error => (string?)error.Attribute("Text"))), StringComparison.Ordinal);
        Assert.Contains("must contain publishable files", string.Join(";", target.Descendants(ns + "Error").Select(error => (string?)error.Attribute("Text"))), StringComparison.Ordinal);
        Assert.Equal(2, sourceCollections.Length);
        Assert.Equal(2, resolvedRegistrations.Length);
        Assert.All(resolvedRegistrations, item => Assert.Contains("CopyToPublishDirectory", string.Join(";", item.Elements().Select(child => child.Name.LocalName)), StringComparison.Ordinal));
        Assert.Contains("%(_RestApiProofHostDesktopBridgeWinX64Files.RecursiveDir)", string.Join(";", resolvedRegistrations.SelectMany(item => item.Elements()).Select(element => element.Value)), StringComparison.Ordinal);
        Assert.Contains("%(_RestApiProofHostDesktopBridgeWinArm64Files.RecursiveDir)", string.Join(";", resolvedRegistrations.SelectMany(item => item.Elements()).Select(element => element.Value)), StringComparison.Ordinal);
        Assert.DoesNotContain(target.Descendants(), element => element.Name.LocalName.Contains("PublishItemsOutputGroupOutputs", StringComparison.Ordinal));
    }

    [Fact]
    public void StagedRuntimeCatalogExcludesDemonstratedShellPsesAndResourcePayloads()
    {
        var runtimeIdentifier = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "win-x64",
            Architecture.Arm64 => "win-arm64",
            _ => throw new Xunit.Sdk.XunitException($"Unsupported test process architecture: {RuntimeInformation.ProcessArchitecture}")
        };
        var catalog = Path.Combine(AppContext.BaseDirectory, "RestApi", runtimeIdentifier);

        Assert.True(File.Exists(Path.Combine(catalog, "PS7ScriptDesk.RestApiProofHost.exe")), $"Missing API host in {catalog}.");
        Assert.True(File.Exists(Path.Combine(catalog, "PS7ScriptDesk.RestApiProofHost.runtimeconfig.json")), $"Missing runtime config in {catalog}.");

        var files = Directory.EnumerateFiles(catalog, "*", SearchOption.AllDirectories).ToArray();
        var forbiddenFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PS7ScriptDesk.Shell.dll",
            "Microsoft.UI.pri",
            "Microsoft.WindowsAppRuntime.pri",
            "ICSharpCode.AvalonEdit.dll",
            "Microsoft.Web.WebView2.Core.dll",
            "Microsoft.PowerShell.EditorServices.dll"
        };

        Assert.DoesNotContain(files, path => forbiddenFileNames.Contains(Path.GetFileName(path)));
        Assert.DoesNotContain(files, path => Path.GetFileName(path).EndsWith("_core.json", StringComparison.OrdinalIgnoreCase)
                                             || Path.GetFileName(path).EndsWith("_framework.json", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(files, path => Path.GetExtension(path).Equals(".pri", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(files, path => path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment => segment.Equals("PSES", StringComparison.OrdinalIgnoreCase)
                            || segment.Equals("PSScriptAnalyzer", StringComparison.OrdinalIgnoreCase)));
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var solutionPath = Path.Combine(directory.FullName, "PS7ScriptDesk.slnx");
            var shellProjectPath = Path.Combine(directory.FullName, "PS7ScriptDesk.Shell", "PS7ScriptDesk.Shell.csproj");
            if (File.Exists(solutionPath) && File.Exists(shellProjectPath))
            {
                return directory.FullName;
            }
        }

        throw new Xunit.Sdk.XunitException("Could not locate the ScriptDesk repository root from the test output directory.");
    }
}
