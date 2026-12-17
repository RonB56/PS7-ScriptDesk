using System.Windows;
using System.Windows.Controls;

namespace PS7ScriptDesk.Shell;

public sealed class ExplorerPaneWindow : DockableToolWindow
{
    private readonly DockPanel _host = new();
    private Border? _pane;

    public ExplorerPaneWindow(Border pane)
    {
        Title = "Explorer"; MinWidth = 300; MinHeight = 260;
        Width = 430; Height = 650; WindowStartupLocation = WindowStartupLocation.Manual;
        ShowInTaskbar = false;
        SetResourceReference(StyleProperty, "IdeToolWindowStyle");
        SetResourceReference(BackgroundProperty, "Theme.App.Background");
        SetResourceReference(ForegroundProperty, "Theme.Text.Primary");
        System.Windows.Automation.AutomationProperties.SetName(this, "Floating Explorer");
        Content = _host;
        var header = new Border();
        header.SetResourceReference(StyleProperty, "IdeToolWindowHeaderStyle");
        var bar = new DockPanel();
        header.Child = bar;
        var title = new TextBlock { Text = "Explorer", VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(StyleProperty, "IdeToolWindowHeaderTextStyle");
        var dock = new Button { Content = "Dock Back" };
        dock.SetResourceReference(StyleProperty, "IdeDialogSecondaryButtonStyle");
        System.Windows.Automation.AutomationProperties.SetName(dock, "Dock Explorer back");
        dock.Click += (_, _) => RequestDockBackFromControl();
        DockPanel.SetDock(dock, Dock.Right);
        bar.Children.Add(dock); bar.Children.Add(title);
        DockPanel.SetDock(header, Dock.Top); _host.Children.Add(header);
        _pane = pane; _host.Children.Add(pane);
    }

    public Border ReleasePane()
    {
        var pane = _pane ?? throw new InvalidOperationException("Explorer is already docked.");
        _host.Children.Remove(pane); _pane = null;
        return pane;
    }
}
