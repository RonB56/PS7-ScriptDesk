using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace PS7ScriptDesk.Tests;

public sealed class RestApiPackageMapGuardTests : IDisposable
{
    private readonly string _fixtureRoot;

    public RestApiPackageMapGuardTests()
    {
        var configuredRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_PACKAGING_GUARD_TEST_ROOT");
        var root = string.IsNullOrWhiteSpace(configuredRoot) ? Path.GetTempPath() : configuredRoot;
        _fixtureRoot = Path.Combine(root, $"ScriptDeskPackageMapGuard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_fixtureRoot);
    }

    [Fact]
    public void GuardAcceptsCompleteCatalogsAndWritesSourceHashEvidence()
    {
        using var fixture = new GuardFixture(_fixtureRoot);

        var result = fixture.Run(fixture.ValidRows);

        Assert.Equal(0, result.ExitCode);
        var evidence = File.ReadAllText(fixture.OutputCsvPath);
        Assert.Contains("\"RuntimeIdentifier\",\"Destination\",\"MappedSource\",\"ExpectedSource\"", evidence, StringComparison.Ordinal);
        Assert.Contains("RestApi\\win-x64\\PS7ScriptDesk.RestApiProofHost.exe", evidence, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("RestApi\\win-arm64\\PS7ScriptDesk.RestApiProofHost.exe", evidence, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(",\"True\",", evidence, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("win-x64")]
    [InlineData("win-arm64")]
    public void GuardAcceptsResolvedManagedWebView2CoreForEachArchitecture(string runtimeIdentifier)
    {
        using var fixture = new GuardFixture(_fixtureRoot);

        var result = fixture.Run(fixture.CreateValidRows(runtimeIdentifier), runtimeIdentifier);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("managed WebView2 Core", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void GuardRejectsNativeUapWebView2CoreAtPackageRoot()
    {
        using var fixture = new GuardFixture(_fixtureRoot);
        var nativeSource = fixture.CreateNativeWebView2Core("win-x64");
        var rows = fixture.CreateValidRows("win-x64")
            .Where(row => !row.EndsWith("Microsoft.Web.WebView2.Core.dll", StringComparison.OrdinalIgnoreCase))
            .Append($"{nativeSource}|Microsoft.Web.WebView2.Core.dll");

        var result = fixture.Run(rows, "win-x64");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("cannot use a native_uap asset", result.Error, StringComparison.Ordinal);
        Assert.Contains("no valid managed assembly metadata", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void GuardRejectsDifferentManagedWebView2AssemblyIdentity()
    {
        using var fixture = new GuardFixture(_fixtureRoot);
        var otherAssembly = typeof(RestApiPackageMapGuardTests).Assembly.Location;
        var rows = fixture.CreateValidRows("win-x64")
            .Where(row => !row.EndsWith("Microsoft.Web.WebView2.Core.dll", StringComparison.OrdinalIgnoreCase))
            .Append($"{otherAssembly}|Microsoft.Web.WebView2.Core.dll");

        var result = fixture.Run(rows, "win-x64");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("assembly identity does not match", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void GuardRejectsAnEntirelyMissingCatalog()
    {
        using var fixture = new GuardFixture(_fixtureRoot);
        var result = fixture.Run(fixture.ValidRows.Where(row => !row.Contains("RestApi\\win-arm64\\", StringComparison.OrdinalIgnoreCase)));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Missing required 'win-arm64' REST API mapping", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void GuardRejectsOneMissingRequiredCatalogFile()
    {
        using var fixture = new GuardFixture(_fixtureRoot);
        var result = fixture.Run(fixture.ValidRows.Where(row => !row.EndsWith("RestApi\\win-x64\\PS7ScriptDesk.RestApiProofHost.deps.json", StringComparison.OrdinalIgnoreCase)));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Missing required 'win-x64' REST API mapping", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void GuardRejectsDuplicateDestinationsUsingWindowsComparison()
    {
        using var fixture = new GuardFixture(_fixtureRoot);
        var hostRow = fixture.ValidRows.Single(row => row.EndsWith("RestApi\\win-x64\\PS7ScriptDesk.RestApiProofHost.exe", StringComparison.OrdinalIgnoreCase));
        var duplicateRow = hostRow.Replace("RestApi\\win-x64\\", "restapi/WIN-X64/", StringComparison.OrdinalIgnoreCase);
        var result = fixture.Run(fixture.ValidRows.Append(duplicateRow));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Duplicate package destination", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void GuardRejectsCatalogFileMappedFromAnIncorrectSource()
    {
        using var fixture = new GuardFixture(_fixtureRoot);
        var incorrectSource = Path.Combine(fixture.Root, "wrong-source.exe");
        File.WriteAllText(incorrectSource, "incorrect source bytes", Encoding.UTF8);
        var hostRow = fixture.ValidRows.Single(row => row.EndsWith("RestApi\\win-x64\\PS7ScriptDesk.RestApiProofHost.exe", StringComparison.OrdinalIgnoreCase));
        var destination = hostRow[(hostRow.IndexOf('|') + 1)..];
        var correctedRows = fixture.ValidRows
            .Where(row => !row.EndsWith("RestApi\\win-x64\\PS7ScriptDesk.RestApiProofHost.exe", StringComparison.OrdinalIgnoreCase))
            .Append($"{incorrectSource}|{destination}");
        var result = fixture.Run(correctedRows);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Mapped source hash does not match", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void GuardRejectsUnexpectedDesktopDependencyUnderRestApi()
    {
        using var fixture = new GuardFixture(_fixtureRoot);
        var dependency = Path.Combine(fixture.Root, "Microsoft.WindowsAppRuntime.dll");
        File.WriteAllText(dependency, "unexpected desktop dependency", Encoding.UTF8);
        var result = fixture.Run(fixture.ValidRows.Append($"{dependency}|RestApi\\win-x64\\Microsoft.WindowsAppRuntime.dll"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Unexpected file under 'win-x64' REST API destination", result.Error, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(_fixtureRoot))
        {
            Directory.Delete(_fixtureRoot, recursive: true);
        }
    }

    private sealed class GuardFixture : IDisposable
    {
        private readonly string _powerShellPath;
        private readonly string _validatorPath;
        private readonly Dictionary<string, string> _resolvedAssetsFiles = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _managedCorePaths = new(StringComparer.OrdinalIgnoreCase);

        public GuardFixture(string testRoot)
        {
            Root = Path.Combine(testRoot, $"Fixture-{Guid.NewGuid():N}");
            CatalogRoot = Path.Combine(Root, "catalog");
            PayloadMapPath = Path.Combine(Root, "effective-package-map.txt");
            OutputCsvPath = Path.Combine(Root, "package-map.csv");
            Directory.CreateDirectory(Root);
            _validatorPath = Path.Combine(FindRepositoryRoot(), "PS7ScriptDesk.Package", "ValidateRestApiPackageMap.ps1");
            _powerShellPath = Environment.GetEnvironmentVariable("PS7SCRIPT_DESK_TEST_PWSH")
                ?? @"C:\Program Files\PowerShell\7\pwsh.exe";

            var packageRoot = Path.Combine(Root, "packages");
            var sourceAssembly = Path.Combine(AppContext.BaseDirectory, "Microsoft.Web.WebView2.Core.dll");
            Assert.True(File.Exists(sourceAssembly), $"The resolved managed WebView2 Core assembly is missing from test output: {sourceAssembly}.");
            var packageVersion = "1.0.0-test";
            var packageRelativePath = Path.Combine("microsoft.web.webview2", packageVersion);
            var managedRelativePath = Path.Combine("lib_manual", "netcoreapp3.0", "Microsoft.Web.WebView2.Core.dll");
            var packageLocation = Path.Combine(packageRoot, packageRelativePath);
            Directory.CreateDirectory(Path.Combine(packageLocation, "lib_manual", "netcoreapp3.0"));
            var managedDependency = Path.Combine(packageLocation, managedRelativePath);
            File.Copy(sourceAssembly, managedDependency);

            foreach (var runtimeIdentifier in new[] { "win-x64", "win-arm64" })
            {
                var assetsPath = Path.Combine(Root, $"{runtimeIdentifier}.project.assets.json");
                var targetName = $"net10.0-windows10.0.26100.0/{runtimeIdentifier}";
                var packageName = $"Microsoft.Web.WebView2/{packageVersion}";
                var assets = new
                {
                    targets = new Dictionary<string, object>
                    {
                        [targetName] = new Dictionary<string, object>
                        {
                            [packageName] = new { type = "package" }
                        }
                    },
                    libraries = new Dictionary<string, object>
                    {
                        [packageName] = new { type = "package", path = packageRelativePath.Replace('\\', '/') }
                    },
                    packageFolders = new Dictionary<string, object>
                    {
                        [packageRoot + Path.DirectorySeparatorChar] = new { }
                    }
                };
                File.WriteAllText(assetsPath, JsonSerializer.Serialize(assets));
                _resolvedAssetsFiles.Add(runtimeIdentifier, assetsPath);
                _managedCorePaths.Add(runtimeIdentifier, managedDependency);
            }

            foreach (var runtimeIdentifier in new[] { "win-x64", "win-arm64" })
            {
                var publishDirectory = Path.Combine(CatalogRoot, runtimeIdentifier, "publish");
                Directory.CreateDirectory(publishDirectory);
                File.WriteAllText(Path.Combine(publishDirectory, "PS7ScriptDesk.RestApiProofHost.exe"), $"host-{runtimeIdentifier}", Encoding.UTF8);
                File.WriteAllText(Path.Combine(publishDirectory, "PS7ScriptDesk.RestApiProofHost.deps.json"), "{\"runtimeTarget\":{}}", Encoding.UTF8);
                File.WriteAllText(Path.Combine(publishDirectory, "PS7ScriptDesk.RestApiProofHost.runtimeconfig.json"), "{\"runtimeOptions\":{\"tfm\":\"net10.0\"}}", Encoding.UTF8);
                File.WriteAllText(Path.Combine(publishDirectory, "PS7ScriptDesk.RestApiProofHost.dll"), $"assembly-{runtimeIdentifier}", Encoding.UTF8);
            }

            ManifestPath = Path.Combine(Root, "Package.appxmanifest");
            File.WriteAllText(ManifestPath, "package manifest", Encoding.UTF8);
            ValidRows = CreateValidRows("win-x64");
        }

        public string Root { get; }

        public string CatalogRoot { get; }

        public string PayloadMapPath { get; }

        public string OutputCsvPath { get; }

        private string ManifestPath { get; }

        public IReadOnlyList<string> ValidRows { get; }

        public IReadOnlyList<string> CreateValidRows(string runtimeIdentifier)
        {
            return CreateCatalogRows().Append($"{_managedCorePaths[runtimeIdentifier]}|Microsoft.Web.WebView2.Core.dll").ToArray();
        }

        public string CreateNativeWebView2Core(string runtimeIdentifier)
        {
            var nativeDirectory = Path.Combine(Root, runtimeIdentifier, "native_uap");
            Directory.CreateDirectory(nativeDirectory);
            var nativePath = Path.Combine(nativeDirectory, "Microsoft.Web.WebView2.Core.dll");
            File.WriteAllBytes(nativePath, Encoding.UTF8.GetBytes("native_uap fixture bytes"));
            return nativePath;
        }

        public GuardResult Run(IEnumerable<string> rows, string runtimeIdentifier = "win-x64")
        {
            File.WriteAllLines(PayloadMapPath, rows, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var startInfo = new ProcessStartInfo
            {
                FileName = _powerShellPath,
                WorkingDirectory = FindRepositoryRoot(),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(_validatorPath);
            startInfo.ArgumentList.Add("-PayloadMapPath");
            startInfo.ArgumentList.Add(PayloadMapPath);
            startInfo.ArgumentList.Add("-CatalogRoot");
            startInfo.ArgumentList.Add(CatalogRoot);
            startInfo.ArgumentList.Add("-ActiveRuntimeIdentifier");
            startInfo.ArgumentList.Add(runtimeIdentifier);
            startInfo.ArgumentList.Add("-OutputCsvPath");
            startInfo.ArgumentList.Add(OutputCsvPath);
            startInfo.ArgumentList.Add("-SourceBaseDirectory");
            startInfo.ArgumentList.Add(Root);
            startInfo.ArgumentList.Add("-WebView2ResolvedAssetsFile");
            startInfo.ArgumentList.Add(_resolvedAssetsFiles[runtimeIdentifier]);

            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start PowerShell 7 for the package-map guard test.");
            var standardOutput = process.StandardOutput.ReadToEndAsync();
            var standardError = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(milliseconds: 30_000))
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException("The package-map guard fixture exceeded 30 seconds.");
            }

            Task.WaitAll(standardOutput, standardError);
            return new GuardResult(process.ExitCode, standardOutput.Result, standardError.Result);
        }

        private IReadOnlyList<string> CreateCatalogRows()
        {
            var rows = new List<string>
            {
                $"{ManifestPath}|Package.appxmanifest"
            };
            foreach (var runtimeIdentifier in new[] { "win-x64", "win-arm64" })
            {
                var publishDirectory = Path.Combine(CatalogRoot, runtimeIdentifier, "publish");
                foreach (var path in Directory.EnumerateFiles(publishDirectory, "*", SearchOption.AllDirectories))
                {
                    var relativePath = Path.GetRelativePath(publishDirectory, path).Replace('/', '\\');
                    rows.Add($"{path}|RestApi\\{runtimeIdentifier}\\{relativePath}");
                }
            }

            return rows;
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }

    private sealed record GuardResult(int ExitCode, string Output, string Error);

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "PS7ScriptDesk.slnx"))
                && File.Exists(Path.Combine(directory.FullName, "PS7ScriptDesk.Package", "PS7ScriptDesk.Package.wapproj")))
            {
                return directory.FullName;
            }
        }

        throw new Xunit.Sdk.XunitException("Could not locate the ScriptDesk repository root from the test output directory.");
    }
}
