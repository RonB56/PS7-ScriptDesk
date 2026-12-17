using System.Reflection;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.Infrastructure.Services;

namespace PS7ScriptDesk.Tests;

[Collection("DiagnosticReliability")]
public sealed class RemoteConnectionPersistenceTests
{
    [Fact]
    public void SettingsRoundTripAndConcurrentChangesPreserveRecords()
    {
        var root = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_REMOTE_TASK_DIRECTORY")
            ?? throw new InvalidOperationException("Task evidence directory is required.");
        var directory = Path.Combine(root, "settings-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "appsettings.json");
        ApplicationSettingsService Service()
        {
            var service = new ApplicationSettingsService();
            typeof(ApplicationSettingsService).GetField("_settingsFilePath", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(service, path);
            return service;
        }
        var first = Service();
        var second = Service();
        var a = first.LoadSettings();
        var b = second.LoadSettings();
        Assert.Empty(a.RemoteComputers);
        var one = new RemoteComputer { Nickname = "One", Address = "one", NormalizedAddress = "one", Username = "user" };
        var two = new RemoteComputer { Nickname = "Two", Address = "two", NormalizedAddress = "two", Username = "user" };
        a.RemoteComputers.Add(one);
        b.RemoteComputers.Add(two);
        first.SaveSettings(a);
        second.SaveSettings(b);
        b.Theme = "Light";
        second.SaveSettings(b);
        var restored = Service().LoadSettings();
        Assert.Equal(2, restored.RemoteComputers.Count);
        Assert.Equal("Light", restored.Theme);
        var third = Service();
        var c = third.LoadSettings();
        c.RemoteComputers.RemoveAll(x => x.Id == one.Id);
        third.SaveSettings(c);
        a.RemoteComputers[0] = one with { Nickname = "Stale edit" };
        first.SaveSettings(a);
        restored = Service().LoadSettings();
        Assert.DoesNotContain(restored.RemoteComputers, x => x.Id == one.Id);
        Assert.Single(restored.RemoteComputers);
        Assert.Equal(two.Id, restored.RemoteComputers[0].Id);
    }
}
