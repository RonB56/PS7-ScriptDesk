using PS7ScriptDesk.Shell.Editor;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PS7ScriptDesk.Shell;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class SnippetSelectorBehaviorTests
{
    [Fact]
    public void SelectorWindowRealizesAndAppliesTheListBoxItemTemplateWithInactiveSelectionResources()
    {
        WpfTestDispatcher.Run(() =>
        {
            EnsureShellApplication();
            var owner = new Window();
            owner.Show();
            owner.Hide();
            var window = new SnippetSelectorWindow(owner, new PowerShellSnippetProvider().GetDefinitions());
            try
            {
                window.Opacity = 0;
                window.Show();
                window.ApplyTemplate();
                window.Measure(new Size(920, 560));
                window.Arrange(new Rect(0, 0, 920, 560));
                window.UpdateLayout();

                var list = Assert.IsType<ListBox>(window.FindName("ResultsList"));
                Assert.True(list.Items.Count > 0);
                list.SelectedIndex = 0;
                list.UpdateLayout();

                var item = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(0));
                Assert.True(item.IsSelected);
                Assert.False(list.IsKeyboardFocusWithin);
                item.ApplyTemplate();
                item.Measure(new Size(400, 64));
                item.Arrange(new Rect(0, 0, 400, 64));
                item.UpdateLayout();

                var row = Assert.IsType<Border>(item.Template.FindName("Row", item));
                Assert.Equal(ResolveBrush(window, "Theme.Button.SelectedBackground"), row.Background);
                Assert.Equal(ResolveBrush(window, "Theme.Text.Primary"), item.Foreground);
            }
            finally
            {
                window.Close();
                owner.Close();
            }
        });
    }

    [Fact]
    public void SearchAndFiltersUseDefinitionMetadataAndRankRelevanceBeforeSource()
    {
        var definitions = new PowerShellSnippetProvider().GetDefinitions();

        var all = SnippetSelectorWindow.FilterAndRank(definitions, "", "All Categories", "All Sources");
        Assert.Equal(72, all.Count);
        Assert.Equal("Microsoft PowerShell", all[0].Source);
        Assert.Equal("ScriptDesk", all[^1].Source);

        Assert.Contains(SnippetSelectorWindow.FilterAndRank(definitions, "Hashtable", "All Categories", "All Sources"),
            item => item.Name == "Hashtable");
        Assert.Contains(SnippetSelectorWindow.FilterAndRank(definitions, "foreach-parallel", "All Categories", "All Sources"),
            item => item.Prefix == "foreach-parallel");
        Assert.Contains(SnippetSelectorWindow.FilterAndRank(definitions, "terminating exception", "All Categories", "All Sources"),
            item => item.Description.Contains("terminating exception", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(SnippetSelectorWindow.FilterAndRank(definitions, "Loops", "All Categories", "All Sources"),
            item => item.Category == "Loops");
        Assert.Contains(SnippetSelectorWindow.FilterAndRank(definitions, "Parallel Processing", "Parallel Processing", "All Sources"),
            item => item.Category == "Parallel Processing");

        var microsoftOnly = SnippetSelectorWindow.FilterAndRank(definitions, "", "All Categories", "Microsoft PowerShell");
        Assert.Equal(51, microsoftOnly.Count);
        Assert.All(microsoftOnly, item => Assert.Equal("Microsoft PowerShell", item.Source));
        var scriptDeskOnly = SnippetSelectorWindow.FilterAndRank(definitions, "", "All Categories", "ScriptDesk");
        Assert.Equal(21, scriptDeskOnly.Count);
        Assert.All(scriptDeskOnly, item => Assert.Equal("ScriptDesk", item.Source));
        Assert.Empty(SnippetSelectorWindow.FilterAndRank(definitions, "zz-no-match", "All Categories", "All Sources"));
    }

    private static App EnsureShellApplication()
    {
        if (System.Windows.Application.Current is App existingApp)
            return existingApp;

        var app = new App();
        app.InitializeComponent();
        return app;
    }

    private static Brush ResolveBrush(FrameworkElement element, string key)
        => Assert.IsAssignableFrom<Brush>(element.TryFindResource(key));
}
