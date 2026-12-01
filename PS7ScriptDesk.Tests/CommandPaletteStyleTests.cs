namespace PS7ScriptDesk.Tests;

public sealed class CommandPaletteStyleTests
{
    [Fact]
    public void PaletteDefinesExplicitReadableTextForSelectedAndUnselectedRows()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "PS7ScriptDesk.Shell", "Editor", "CommandPaletteWindow.xaml"));
        Assert.Contains("ItemContainerStyle", source, StringComparison.Ordinal);
        Assert.Contains("<Path", source, StringComparison.Ordinal);
        Assert.Contains("Theme.Menu.SelectedBackground", source, StringComparison.Ordinal);
        Assert.Contains("Theme.Menu.SelectedForeground", source, StringComparison.Ordinal);
        Assert.Contains("Theme.Menu.HoverBackground", source, StringComparison.Ordinal);
        Assert.Contains("Theme.Menu.HoverForeground", source, StringComparison.Ordinal);
        Assert.Contains("DisplayName", source, StringComparison.Ordinal);
        Assert.Contains("Category", source, StringComparison.Ordinal);
        Assert.Contains("ShortcutText", source, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PS7ScriptDesk.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
    }
}
