using System.Diagnostics;
using System.IO;

namespace PS7ScriptDesk.Shell.Features.CommandBuilder;

internal sealed class DistinctCommandBuilderProcess : IDisposable
{
    private readonly Func<ProcessStartInfo, Process?>? _startProcess;
    private Process? _process;
    private bool _disposed;

    internal DistinctCommandBuilderProcess(Func<ProcessStartInfo, Process?>? startProcess = null)
    {
        _startProcess = startProcess;
    }

    internal event EventHandler? AvailabilityChanged;

    internal bool IsRunning => _process is not null;
    internal int? LastExitCode { get; private set; }

    internal bool CanLaunch(string? executablePath) =>
        !_disposed && !IsRunning && !string.IsNullOrWhiteSpace(executablePath) && File.Exists(executablePath);

    internal bool TryStart(string? executablePath, out string? failure)
    {
        failure = null;
        if (_disposed)
        {
            failure = "The Command Builder launcher is shutting down.";
            return false;
        }

        if (IsRunning)
        {
            failure = "The Distinct Command Builder is already open.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            failure = "The configured PowerShell executable is unavailable.";
            return false;
        }

        LastExitCode = null;
        var startInfo = CreateStartInfo(executablePath!);
        Process? process = null;
        try
        {
            if (_startProcess is null)
            {
                process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
                process.Exited += Process_Exited;
                _process = process;
                if (!process.Start()) throw new InvalidOperationException("Windows did not start the PowerShell process.");
            }
            else
            {
                process = _startProcess(startInfo) ?? throw new InvalidOperationException("The PowerShell process launcher returned no process.");
                process.EnableRaisingEvents = true;
                process.Exited += Process_Exited;
                _process = process;
            }

            AvailabilityChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            if (process is not null)
            {
                process.Exited -= Process_Exited;
                process.Dispose();
            }
            _process = null;
            failure = ex.Message;
            AvailabilityChanged?.Invoke(this, EventArgs.Empty);
            return false;
        }
    }

    internal static ProcessStartInfo CreateStartInfo(string executablePath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-STA");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add("Show-Command -PassThru");

        // Give the independent utility only the Windows/runtime environment it needs.
        // In particular, do not inherit ScriptDesk- or session-specific variables.
        var inherited = startInfo.Environment.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        startInfo.Environment.Clear();
        Copy(inherited, startInfo.Environment, "SystemRoot", "WINDIR", "TEMP", "TMP", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "LOCALAPPDATA", "APPDATA", "ProgramData");
        var systemRoot = startInfo.Environment.TryGetValue("SystemRoot", out var root) ? root : Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        systemRoot ??= string.Empty;
        var runtimeDirectory = Path.GetDirectoryName(executablePath) ?? string.Empty;
        var systemPath = Path.Combine(systemRoot, "System32");
        startInfo.Environment["PATH"] = string.Join(Path.PathSeparator, new[]
            { runtimeDirectory, systemPath, systemRoot, Path.Combine(systemPath, "Wbem"), Path.Combine(systemPath, "WindowsPowerShell", "v1.0") }.Where(Directory.Exists));

        var modulePaths = new[]
        {
            Path.Combine(runtimeDirectory, "Modules"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "Modules"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PowerShell", "Modules"),
            Path.Combine(systemPath, "WindowsPowerShell", "v1.0", "Modules")
        }.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);
        startInfo.Environment["PSModulePath"] = string.Join(Path.PathSeparator, modulePaths);
        return startInfo;
    }

    private static void Copy(IReadOnlyDictionary<string, string?> source, IDictionary<string, string?> destination, params string[] names)
    {
        foreach (var name in names)
            if (source.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)) destination[name] = value;
    }

    private void Process_Exited(object? sender, EventArgs e)
    {
        if (sender is not Process process || !ReferenceEquals(_process, process)) return;
        _process = null;
        try { LastExitCode = process.ExitCode; }
        catch (InvalidOperationException) { LastExitCode = null; }
        process.Exited -= Process_Exited;
        process.Dispose();
        AvailabilityChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var process = _process;
        _process = null;
        if (process is not null)
        {
            process.Exited -= Process_Exited;
            process.Dispose();
        }
        AvailabilityChanged = null;
    }
}
