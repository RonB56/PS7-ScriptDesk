using System.Reflection;
using System.Threading.Tasks;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.Infrastructure.Services;
using Xunit;

namespace PS7ScriptDesk.Tests;

[Collection("DiagnosticReliability")]
public sealed class ApplicationSettingsServiceReliabilityTests
{
    [Fact]
    public void StaleInstanceSaveMergesOnlyItsChangedSettings()
    {
        var directory = CreateTaskLocalDirectory("settings-merge");
        Directory.CreateDirectory(directory);
        var settingsPath = Path.Combine(directory, "appsettings.json");
        var first = CreateService(settingsPath);
        var second = CreateService(settingsPath);
        var firstSettings = first.LoadSettings();
        var secondSettings = second.LoadSettings();

        firstSettings.WindowWidth = 1440;
        first.SaveSettings(firstSettings);
        secondSettings.Theme = "Light";
        second.SaveSettings(secondSettings);

        var final = CreateService(settingsPath).LoadSettings();
        Assert.Equal(1440, final.WindowWidth);
        Assert.Equal("Light", final.Theme);
        Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp", SearchOption.TopDirectoryOnly));
        try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task ConcurrentInstanceSavesPublishCompleteMergedSettings()
    {
        var directory = CreateTaskLocalDirectory("settings-concurrent");
        Directory.CreateDirectory(directory);
        var settingsPath = Path.Combine(directory, "appsettings.json");
        var first = CreateService(settingsPath);
        var second = CreateService(settingsPath);
        var firstSettings = first.LoadSettings();
        var secondSettings = second.LoadSettings();
        firstSettings.WindowWidth = 1200;
        secondSettings.ConsoleHeight = 500;

        await Task.WhenAll(
            Task.Run(() => first.SaveSettings(firstSettings)),
            Task.Run(() => second.SaveSettings(secondSettings)));

        var final = CreateService(settingsPath).LoadSettings();
        Assert.Equal(1200, final.WindowWidth);
        Assert.Equal(500, final.ConsoleHeight);
        Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp", SearchOption.TopDirectoryOnly));
        try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void DeterministicReadFailure_ReturnsSafeDefaults()
    {
        var service = new ApplicationSettingsService();
        var serviceType = typeof(ApplicationSettingsService);
        var pathField = serviceType.GetField("_settingsFilePath", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var readField = serviceType.GetField("_readAllText", BindingFlags.NonPublic | BindingFlags.Static)!;
        var originalPath = pathField.GetValue(service);
        var originalRead = readField.GetValue(null);
        var temporaryPath = Path.GetTempFileName();

        try
        {
            pathField.SetValue(service, temporaryPath);
            readField.SetValue(null, (Func<string, string>)(_ => throw new IOException("Injected settings read failure.")));

            var settings = service.LoadSettings();

            Assert.NotNull(settings);
            Assert.False(settings.IsDeveloperDiagnosticsEnabled);
        }
        finally
        {
            pathField.SetValue(service, originalPath);
            readField.SetValue(null, originalRead);
            File.Delete(temporaryPath);
        }
    }

    private static ApplicationSettingsService CreateService(string settingsPath)
    {
        var service = new ApplicationSettingsService();
        typeof(ApplicationSettingsService)
            .GetField("_settingsFilePath", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(service, settingsPath);
        return service;
    }

    private static string CreateTaskLocalDirectory(string name)
    {
        var taskDirectory = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_LAUNCH_TASK_DIRECTORY");
        if (string.IsNullOrWhiteSpace(taskDirectory) || !Path.IsPathFullyQualified(taskDirectory) || !Directory.Exists(taskDirectory))
            throw new InvalidOperationException("PS7SCRIPTDESK_LAUNCH_TASK_DIRECTORY must point to the existing IFAA-LAUNCH-01 task evidence directory.");

        var directory = Path.Combine(taskDirectory, name + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
