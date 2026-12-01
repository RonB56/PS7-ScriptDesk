using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml.Linq;
using PS7ScriptDesk.Shell.Editor;
using PS7ScriptDesk.Shell.Help;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class TooltipWrappingRegressionTests
{
    [Fact]
    public void OrdinaryStringTooltipsWrapAndPreserveContentAndLineBreaks()
    {
        WpfTestDispatcher.Run(() =>
        {
            const string shortText = "Short tooltip";
            var shortTip = CreateSharedTooltip(shortText);
            var shortBlock = Assert.IsType<TextBlock>(FindVisualChild<TextBlock>(shortTip));
            Assert.Equal(shortText, shortBlock.Text);
            Assert.True(shortBlock.ActualHeight <= shortBlock.FontSize * 2);
            Assert.True(shortBlock.ActualWidth < 520);

            var commandBuilderText = ReadCommandBuilderTooltip("InteractiveCommandBuilderMenuItem");
            var longTip = CreateSharedTooltip(commandBuilderText);
            var longBlock = Assert.IsType<TextBlock>(FindVisualChild<TextBlock>(longTip));
            Assert.Equal(commandBuilderText, longBlock.Text);
            Assert.Equal(TextWrapping.Wrap, longBlock.TextWrapping);
            Assert.Equal(TextTrimming.None, longBlock.TextTrimming);
            Assert.True(longBlock.ActualWidth <= 520);
            Assert.True(longBlock.ActualHeight > longBlock.FontSize * 2);

            var longPath = "C:\\" + string.Concat(Enumerable.Repeat("very-long-unbroken-folder-name\\", 30)) + "script.ps1";
            var pathTip = CreateSharedTooltip(longPath);
            var pathBlock = Assert.IsType<TextBlock>(FindVisualChild<TextBlock>(pathTip));
            Assert.Equal(longPath, pathBlock.Text);
            Assert.True(pathBlock.ActualWidth <= 520);
            Assert.True(pathBlock.ActualHeight > pathBlock.FontSize * 2);

            const string explicitLines = "First line\nSecond line\nThird line";
            var multilineTip = CreateSharedTooltip(explicitLines);
            var multilineBlock = Assert.IsType<TextBlock>(FindVisualChild<TextBlock>(multilineTip));
            Assert.Equal(explicitLines, multilineBlock.Text);
            Assert.True(multilineBlock.ActualHeight >= multilineBlock.FontSize * 3);

            var visual = new StackPanel();
            var visualText = new TextBlock { Text = "Structured tooltip content" };
            visual.Children.Add(visualText);
            var structuredTip = CreateSharedTooltip(visual);
            Assert.Same(visual, structuredTip.Content);
            Assert.Same(visualText, FindVisualChild<TextBlock>(structuredTip));
        });
    }

    [Fact]
    public void IntelliSenseAndContextualWizardTooltipsKeepTheirDedicatedTemplates()
    {
        WpfTestDispatcher.Run(() =>
        {
            var description = string.Concat(Enumerable.Repeat("Completion description wraps and remains bounded. ", 80));
            var completionTip = CreateSharedTooltip(new PowerShellCompletionDescription(description));
            var scrollViewer = Assert.IsType<ScrollViewer>(FindVisualChild<ScrollViewer>(completionTip));
            var completionText = Assert.IsType<TextBlock>(FindVisualChild<TextBlock>(completionTip));
            Assert.Equal(description, completionText.Text);
            Assert.Equal(TextWrapping.Wrap, completionText.TextWrapping);
            Assert.Equal(TextTrimming.None, completionText.TextTrimming);
            Assert.Equal(360, scrollViewer.MaxHeight);
            Assert.Equal(ScrollBarVisibility.Auto, scrollViewer.VerticalScrollBarVisibility);
            Assert.Equal(ScrollBarVisibility.Disabled, scrollViewer.HorizontalScrollBarVisibility);
            Assert.True(scrollViewer.ExtentHeight > scrollViewer.ViewportHeight);

            var wizardTip = ContextualWizardHelp.CreateTooltip("Contextual help\nStructured wizard guidance.");
            Assert.IsType<Border>(wizardTip.Content);
            Assert.IsType<StackPanel>(Assert.IsType<Border>(wizardTip.Content).Child);

            var contextHelpStyle = (Style)System.Windows.Application.Current!.Resources["ContextHelpToolTipStyle"];
            var contextHelpTip = new ToolTip { Style = contextHelpStyle, Content = new StackPanel { Children = { new TextBlock { Text = "Contextual help content" } } } };
            Measure(contextHelpTip);
            Assert.IsType<StackPanel>(contextHelpTip.Content);
            Assert.IsType<TextBlock>(FindVisualChild<TextBlock>(contextHelpTip));
        });
    }

    [Fact]
    public void TooltipWrappingStaysScopedAndMenuAccessKeysKeepTheirApplicationPresentation()
    {
        WpfTestDispatcher.Run(() =>
        {
            var application = System.Windows.Application.Current ?? throw new InvalidOperationException("The WPF application fixture is not running.");
            Assert.False(application.Resources.Contains(new DataTemplateKey(typeof(string))));

            var menuItemStyle = Assert.IsType<Style>(application.Resources[typeof(MenuItem)]);
            var menu = new Menu();
            var file = CreateMenuItem("_File", menuItemStyle);
            file.Items.Add(CreateMenuItem("_Open", menuItemStyle));
            var edit = CreateMenuItem("_Edit", menuItemStyle);
            var tools = CreateMenuItem("_Tools", menuItemStyle);
            tools.Items.Add(CreateMenuItem("_Options", menuItemStyle));
            menu.Items.Add(file);
            menu.Items.Add(edit);
            menu.Items.Add(tools);
            Measure(menu);

            // GUI-T09 and GUI-T10: actual application MenuItem templates present top-level and nested headers through AccessText.
            AssertMenuHeaderUsesAccessText(file);
            AssertMenuHeaderUsesAccessText(edit);
            AssertMenuHeaderUsesAccessText(tools);
            AssertMenuHeaderUsesAccessText(Assert.IsType<MenuItem>(file.Items[0]));
            AssertMenuHeaderUsesAccessText(Assert.IsType<MenuItem>(tools.Items[0]));

            // GUI-T11: a normal string ContentPresenter does not select the tooltip-only wrapping template.
            var ordinaryPresenter = new ContentPresenter { Content = string.Concat(Enumerable.Repeat("ordinary content ", 40)) };
            Measure(ordinaryPresenter);
            Assert.Null(ordinaryPresenter.ContentTemplate);
            Assert.Null(ordinaryPresenter.ContentTemplateSelector);
            Assert.DoesNotContain(FindVisualChildren<TextBlock>(ordinaryPresenter), block => block.MaxWidth == 520);

            // GUI-T12: prove tooltip wrapping and access-key presentation together under the same real app resources.
            var longTip = CreateSharedTooltip(string.Concat(Enumerable.Repeat("Long tooltip text wraps completely. ", 30)));
            var wrappedText = Assert.IsType<TextBlock>(FindVisualChild<TextBlock>(longTip));
            Assert.Equal(TextWrapping.Wrap, wrappedText.TextWrapping);
            Assert.Equal(TextTrimming.None, wrappedText.TextTrimming);
            Assert.Equal(longTip.Content, wrappedText.Text);
            Assert.True(wrappedText.ActualHeight > wrappedText.FontSize * 2);
            AssertMenuHeaderUsesAccessText(file);
        });
    }

    private static MenuItem CreateMenuItem(string header, Style style)
        => new() { Header = header, Style = style };

    private static void AssertMenuHeaderUsesAccessText(MenuItem menuItem)
    {
        menuItem.ApplyTemplate();
        menuItem.Measure(new Size(520, double.PositiveInfinity));
        menuItem.Arrange(new Rect(new Point(), menuItem.DesiredSize));
        menuItem.UpdateLayout();

        Assert.NotNull(FindVisualChild<AccessText>(menuItem));
        Assert.Contains(FindVisualChildren<ContentPresenter>(menuItem), presenter => presenter.RecognizesAccessKey);
    }

    private static ToolTip CreateSharedTooltip(object content)
    {
        var application = System.Windows.Application.Current ?? throw new InvalidOperationException("The WPF application fixture is not running.");
        var tooltip = new ToolTip
        {
            Style = (Style)application.Resources[typeof(ToolTip)],
            Content = content
        };
        Measure(tooltip);
        return tooltip;
    }

    private static void Measure(FrameworkElement element)
    {
        element.ApplyTemplate();
        element.Measure(new Size(520, double.PositiveInfinity));
        element.Arrange(new Rect(new Point(), element.DesiredSize));
        element.UpdateLayout();
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T typed) return typed;
            var descendant = FindVisualChild<T>(child);
            if (descendant is not null) return descendant;
        }

        return null;
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T typed)
                yield return typed;
            foreach (var descendant in FindVisualChildren<T>(child))
                yield return descendant;
        }
    }

    private static string ReadCommandBuilderTooltip(string name)
    {
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var document = XDocument.Load(GetRepositoryPath("PS7ScriptDesk.Shell", "MainWindow.xaml"));
        var menuItem = document.Descendants().Single(element => (string?)element.Attribute(xaml + "Name") == name);
        return (string?)menuItem.Attribute("ToolTip") ?? throw new InvalidOperationException($"Tooltip for {name} was not found.");
    }

    private static string GetRepositoryPath(params string[] pathParts)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "PS7ScriptDesk.slnx")))
                return Path.Combine(current.FullName, Path.Combine(pathParts));
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate the PowerShellStudio repository root.");
    }
}
