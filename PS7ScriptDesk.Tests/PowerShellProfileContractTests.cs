using System.Text.Json;
using System.Reflection;
using System.Xml.Linq;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.Infrastructure.Services;

namespace PS7ScriptDesk.Tests;

public sealed class PowerShellProfileContractTests
{
    [Fact]
    public void ProfileAutoloadDefaultsOffAndPersistsWhenEnabled()
    {
        Assert.False(new ApplicationSettings().LoadProfilesAtStartup);
        Assert.False(JsonSerializer.Deserialize<ApplicationSettings>("{}")!.LoadProfilesAtStartup);

        var roundTrip = JsonSerializer.Deserialize<ApplicationSettings>(
            JsonSerializer.Serialize(new ApplicationSettings { LoadProfilesAtStartup = true }));

        Assert.True(roundTrip!.LoadProfilesAtStartup);
    }

    [Fact]
    public void ProfileAutoloadSettingPersistsThroughTheApplicationSettingsStore()
    {
        var configuredRoot = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_AZ_FIXTURE_DIRECTORY");
        Assert.False(string.IsNullOrWhiteSpace(configuredRoot), "Settings persistence requires a task-local fixture directory.");
        var taskRoot = Path.GetFullPath(TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work"));
        var fixtureRoot = Path.GetFullPath(configuredRoot!);
        Assert.StartsWith(taskRoot + Path.DirectorySeparatorChar, fixtureRoot, StringComparison.OrdinalIgnoreCase);

        var settingsDirectory = Path.Combine(fixtureRoot, $"profile-settings-{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(settingsDirectory, "appsettings.json");
        var settingsPathField = typeof(ApplicationSettingsService).GetField("_settingsFilePath", BindingFlags.NonPublic | BindingFlags.Instance)!;
        try
        {
            var writer = new ApplicationSettingsService();
            settingsPathField.SetValue(writer, settingsPath);
            writer.SaveSettings(new ApplicationSettings { LoadProfilesAtStartup = true });

            var reader = new ApplicationSettingsService();
            settingsPathField.SetValue(reader, settingsPath);
            Assert.True(reader.LoadSettings().LoadProfilesAtStartup);

            reader.SaveSettings(new ApplicationSettings { LoadProfilesAtStartup = false });
            Assert.False(writer.LoadSettings().LoadProfilesAtStartup);
        }
        finally
        {
            if (Directory.Exists(settingsDirectory))
                Directory.Delete(settingsDirectory, recursive: true);
        }
    }

    [Fact]
    public void RunMenuContainsOnlyTheThreeApprovedProfileCommands()
    {
        var document = XDocument.Parse(TestRepositoryPaths.ReadFile("PS7ScriptDesk.Shell", "MainWindow.xaml"));
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var runMenu = document.Descendants(presentation + "MenuItem")
            .Single(element => (string?)element.Attribute("Header") == "_Run");
        var profileMenu = runMenu.Elements(presentation + "MenuItem")
            .Single(element => (string?)element.Attribute("Header") == "PowerShell Profiles");
        var commands = profileMenu.Elements(presentation + "MenuItem")
            .Select(element => (string?)element.Attribute("Header") ?? string.Empty)
            .ToArray();

        Assert.Equal(
            ["Load Profiles at Startup", "Edit Profile", "Restart Console Without Profiles"],
            commands);
    }
}
