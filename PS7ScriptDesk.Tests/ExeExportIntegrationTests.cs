using System.Diagnostics;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.PowerShell.Services;

namespace PS7ScriptDesk.Tests;

public sealed class ExeExportIntegrationTests : IDisposable
{
    private const string FileContent = "PS7ScriptDesk EXE output verification";
    private const string PowerShellHomeMarker = "PS7SCRIPTDESK_PS_HOME=";
    private readonly string _root = Path.Combine(
        Environment.GetEnvironmentVariable("PS7SCRIPTDESK_EXE_FIXTURE_DIRECTORY") ?? Path.GetTempPath(),
        $"EXE-{Guid.NewGuid():N}");

    public ExeExportIntegrationTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task GeneratedExecutablesHonorCallerAndExplicitWorkingDirectories()
    {
        var executableDirectory = Path.Combine(_root, "Exe");
        var callerDirectory = Path.Combine(_root, "Caller");
        var overrideDirectory = Path.Combine(_root, "Override");
        Directory.CreateDirectory(executableDirectory);
        Directory.CreateDirectory(callerDirectory);
        Directory.CreateDirectory(overrideDirectory);

        var runtimePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
        Assert.True(File.Exists(runtimePath), $"A complete PowerShell 7 distribution is required: {runtimePath}");
        var runtimeVersionText = FileVersionInfo.GetVersionInfo(runtimePath).ProductVersion?.Split(' ')[0]
            ?? throw new InvalidOperationException("The installed PowerShell runtime version could not be read.");
        var runtime = new PowerShellRuntimeInfo("PowerShell test", "Core", runtimeVersionText, Version.Parse(runtimeVersionText), "x64", runtimePath, "test", true, false, true);
        var sourcePath = Path.Combine(_root, "Output verification script.ps1");
        var script = "param([string]$OutputPath)\n" +
            "$parent = Split-Path -Parent $OutputPath\n" +
            "if (-not (Test-Path -LiteralPath $parent -PathType Container)) { exit 17 }\n" +
            $"Set-Content -LiteralPath $OutputPath -Value '{FileContent}'\n" +
            $"Write-Output ('{PowerShellHomeMarker}' + $PSHOME)\n" +
            "exit 0\n";
        await File.WriteAllTextAsync(sourcePath, script);

        var defaultExecutable = Path.Combine(executableDirectory, "default.exe");
        await ExportAsync(runtime, sourcePath, script, defaultExecutable, configuredWorkingDirectory: null);

        // EXE-T01: relative output is resolved against the actual caller working directory.
        var relativeReport = Path.Combine(callerDirectory, "report.txt");
        var result = await RunAsync(defaultExecutable, callerDirectory, ".\\report.txt");
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(FileContent, (await File.ReadAllTextAsync(relativeReport)).TrimEnd('\r', '\n'));
        Assert.False(File.Exists(Path.Combine(executableDirectory, "report.txt")));

        // EXE-T02: a relative output filename containing spaces remains intact.
        var spacedReport = Path.Combine(callerDirectory, "monthly report.txt");
        result = await RunAsync(defaultExecutable, callerDirectory, ".\\monthly report.txt");
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(FileContent, (await File.ReadAllTextAsync(spacedReport)).TrimEnd('\r', '\n'));
        Assert.False(File.Exists(Path.Combine(executableDirectory, "monthly report.txt")));

        // EXE-T03: an absolute destination is unaffected by the inherited working directory.
        var absoluteDirectory = Path.Combine(_root, "Absolute output directory");
        Directory.CreateDirectory(absoluteDirectory);
        var absoluteReport = Path.Combine(absoluteDirectory, "absolute report.txt");
        result = await RunAsync(defaultExecutable, callerDirectory, absoluteReport);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(FileContent, (await File.ReadAllTextAsync(absoluteReport)).TrimEnd('\r', '\n'));

        // EXE-T04: a missing parent yields the script's exit code and creates no stray report.
        var missingRelativePath = ".\\missing-output-folder\\report.txt";
        result = await RunAsync(defaultExecutable, callerDirectory, missingRelativePath);
        Assert.Equal(17, result.ExitCode);
        Assert.False(File.Exists(Path.Combine(callerDirectory, "missing-output-folder", "report.txt")));
        Assert.False(File.Exists(Path.Combine(executableDirectory, "report.txt")));

        // EXE-T05: a supported explicit override takes precedence over the caller directory.
        var overrideExecutable = Path.Combine(executableDirectory, "override.exe");
        await ExportAsync(runtime, sourcePath, script, overrideExecutable, overrideDirectory);
        result = await RunAsync(overrideExecutable, callerDirectory, ".\\override report.txt");
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(FileContent, (await File.ReadAllTextAsync(Path.Combine(overrideDirectory, "override report.txt"))).TrimEnd('\r', '\n'));
        Assert.False(File.Exists(Path.Combine(callerDirectory, "override report.txt")));

        // EXE-T06: reuse the same portable executable and prove the extracted bundled runtime is used.
        result = await RunAsync(defaultExecutable, callerDirectory, ".\\portable report.txt");
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(FileContent, (await File.ReadAllTextAsync(Path.Combine(callerDirectory, "portable report.txt"))).TrimEnd('\r', '\n'));
        var localApplicationData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var bundledRuntimeRoot = Path.Combine(localApplicationData, "PS7ScriptDesk", "ExportedRuntime");
        var reportedPowerShellHome = result.StandardOutput
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Single(line => line.StartsWith(PowerShellHomeMarker, StringComparison.Ordinal))[PowerShellHomeMarker.Length..];
        Assert.StartsWith(bundledRuntimeRoot + Path.DirectorySeparatorChar, reportedPowerShellHome, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(executableDirectory, "portable report.txt")));
    }

    private async Task ExportAsync(
        PowerShellRuntimeInfo runtime,
        string sourcePath,
        string script,
        string outputPath,
        string? configuredWorkingDirectory)
    {
        var configuration = ExeExportConfiguration.CreatePreset(ExeExportPreset.PortableWindowsExe, Path.GetFileNameWithoutExtension(outputPath));
        configuration.OutputExecutablePath = outputPath;
        configuration.WorkingDirectory = configuredWorkingDirectory;
        configuration.WriteApplicationLog = false;
        configuration.ShowFatalErrorDialog = false;

        var result = await new ExeExportService().ExportScriptAsExeAsync(
            new ExeExportRequest(sourcePath, script, outputPath, runtime, configuration));
        Assert.True(result.Succeeded, result.DetailedLog);
        Assert.True(File.Exists(outputPath));
    }

    private static async Task<ProcessResult> RunAsync(string executablePath, string callerDirectory, string outputPath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            WorkingDirectory = callerDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-OutputPath");
        startInfo.ArgumentList.Add(outputPath);
        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        var outputTask = process!.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await process.WaitForExitAsync(timeout.Token);
        return new ProcessResult(process.ExitCode, await outputTask, await errorTask);
    }

    public void Dispose()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("PS7SCRIPTDESK_EXE_PRESERVE_FIXTURES"), "1", StringComparison.Ordinal)
            && Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
}
