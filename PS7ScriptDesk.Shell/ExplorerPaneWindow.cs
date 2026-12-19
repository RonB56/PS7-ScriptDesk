using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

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
        _pane = pane; _host.Children.Add(pane);
    }

    public void RequestDockBack() => RequestDockBackFromControl();

    public Border ReleasePane()
    {
        var pane = _pane ?? throw new InvalidOperationException("Explorer is already docked.");
        _host.Children.Remove(pane); _pane = null;
        return pane;
    }
}
