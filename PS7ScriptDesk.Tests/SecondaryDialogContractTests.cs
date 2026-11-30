using System;
using System.IO;
using Xunit;

namespace PS7ScriptDesk.Tests;

public sealed class SecondaryDialogContractTests
{
    private static string ReadShellFile(string fileName) =>
        File.ReadAllText(Path.Combine(FindRepositoryRoot(), "PS7ScriptDesk.Shell", fileName));

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PS7ScriptDesk.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
    }

    [Fact]
    public void AppResourcesDefineTheSharedSecondaryDialogContract()
    {
        var app = ReadShellFile("App.xaml");

        foreach (var key in new[]
        {
            "IdeSecondaryWindowStyle",
            "IdeDialogTitleStyle",
            "IdeDialogDescriptionStyle",
            "IdeDialogSectionStyle",
            "IdeDialogFieldLabelStyle",
            "IdeDialogFieldHelpStyle",
            "IdeDialogFooterStyle",
            "IdeDialogResultPanelStyle"
        })
        {
            Assert.Contains($"x:Key=\"{key}\"", app, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AllThemeDictionariesRetainTheSemanticKeysUsedByTheContract()
    {
        foreach (var theme in new[] { "DarkTheme.xaml", "LightTheme.xaml", "IseBlueTheme.xaml" })
        {
            var text = ReadShellFile(Path.Combine("Themes", theme));
            foreach (var key in new[]
            {
                "Theme.App.Background",
                "Theme.Text.Primary",
                "Theme.Text.Secondary",
                "Theme.Border.Subtle",
                "Theme.Surface.Secondary",
                "Theme.Status.Error.Foreground"
            })
            {
                Assert.Contains($"x:Key=\"{key}\"", text, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void FindReplaceRetainsInteractionContractAndNamesItsControls()
    {
        var xaml = ReadShellFile("FindReplaceWindow.xaml");
        var code = ReadShellFile("FindReplaceWindow.xaml.cs");

        Assert.Contains("Style=\"{StaticResource IdeSecondaryWindowStyle}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource IdeDialogResultPanelStyle}\"", xaml, StringComparison.Ordinal);
        foreach (var name in new[] { "Find text", "Replace text", "Match case", "Whole word", "Use regular expression", "Find results", "Find result count", "Find next", "Find previous", "Replace one", "Replace all", "Close Find and Replace" })
        {
            Assert.Contains($"AutomationProperties.Name=\"{name}\"", xaml, StringComparison.Ordinal);
        }

        foreach (var marker in new[] { "IsDefault=\"True\"", "PreviewKeyDown=\"Window_PreviewKeyDown\"", "Key.F3", "Key.F", "Key.H", "Key.Escape", "Key.F1", "Owner = ownerWindow", "e.Cancel = true", "Hide();" })
        {
            Assert.True(xaml.Contains(marker, StringComparison.Ordinal) || code.Contains(marker, StringComparison.Ordinal), $"Missing interaction marker: {marker}");
        }

        Assert.Contains("FindReplaceWindow(Window ownerWindow, EditorFindReplaceController controller", code, StringComparison.Ordinal);
        foreach (var header in new[] { "Script Name", "Line", "Matching Text", "Original", "Replacement" })
        {
            Assert.Contains($"Header=\"{header}\"", xaml, StringComparison.Ordinal);
        }
        Assert.Contains("CanUserResizeColumns=\"True\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Width=\"190\" MinWidth=\"120\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"{Binding DocumentToolTip}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource IdeToolWindowDataGridStyle}\"", xaml, StringComparison.Ordinal);
        var root = FindRepositoryRoot();
        var mainWindowCode = File.ReadAllText(Path.Combine(root, "PS7ScriptDesk.Shell", "MainWindow.xaml.cs"));
        Assert.Contains("_editorFindReplaceController.RefreshForActiveDocument();", mainWindowCode, StringComparison.Ordinal);
        foreach (var theme in new[] { "DarkTheme.xaml", "LightTheme.xaml", "IseBlueTheme.xaml" })
        {
            var resources = File.ReadAllText(Path.Combine(root, "PS7ScriptDesk.Shell", "Themes", theme));
            Assert.Contains("x:Key=\"Theme.FindReplace.Highlight.Match\"", resources, StringComparison.Ordinal);
            Assert.Contains("x:Key=\"Theme.FindReplace.Highlight.Active\"", resources, StringComparison.Ordinal);
        }
        Assert.Contains("_controller.ExecuteFindNext", code, StringComparison.Ordinal);
        Assert.Contains("_controller.ExecuteFindPrev", code, StringComparison.Ordinal);
        Assert.Contains("_controller.ExecuteReplace(", code, StringComparison.Ordinal);
        Assert.Contains("_controller.GetReplacementPreviewAsync(", code, StringComparison.Ordinal);
        Assert.Contains("_controller.ApplySelectedPreview(", code, StringComparison.Ordinal);
        Assert.Contains("_controller.ApplyAllPreview(", code, StringComparison.Ordinal);
        Assert.Contains("Apply all replacements?", code, StringComparison.Ordinal);
        Assert.Contains("_controller.GetFindResults", code, StringComparison.Ordinal);
        Assert.Contains("_controller.NavigateToFindResult", code, StringComparison.Ordinal);
    }
}
