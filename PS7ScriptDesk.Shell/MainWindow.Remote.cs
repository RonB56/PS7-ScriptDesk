using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.Shell;

public partial class MainWindow
{
    private void SaveRemoteComputers()
    {
        try { SaveApplicationSettings(); }
        catch (Exception ex)
        {
            MessageBox.Show(this, "The remote connections could not be saved. " + ex.Message,
                "Remote connections", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void RemoteConnect_Click(object sender, RoutedEventArgs e) => await OpenRemoteManagerAsync(false);
    private async void RemoteConnection_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm) return;
        if (vm.IsVerifiedRemoteConnection)
            await DisconnectRemoteFromToolbarAsync();
        else if (vm.CanConnectRemote)
            await OpenRemoteManagerAsync(false);
    }

    private async Task DisconnectRemoteFromToolbarAsync()
    {
        try { if (ViewModel is { CanDisconnectRemote: true } vm) await vm.DisconnectRemoteAsync(); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Disconnect remote session", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    private async void RemoteManage_Click(object sender, RoutedEventArgs e) => await OpenRemoteManagerAsync(false);

    private async Task OpenRemoteManagerAsync(bool add)
    {
        if (ViewModel is null) return;
        var dialog = new RemoteConnectionsWindow(ViewModel) { Owner = this };
        if (add) dialog.ContentRendered += (_, _) => dialog.BeginAdd();
        if (dialog.ShowDialog() == true && dialog.SelectedConnection is { } connection)
            await ConnectRemoteAsync(connection);
    }

    private async Task ConnectRemoteAsync(RemoteComputer connection)
    {
        try { if (ViewModel is { } vm) await vm.ConnectRemoteAsync(connection); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Connect to remote computer", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async void RemoteDisconnect_Click(object sender, RoutedEventArgs e) => await DisconnectRemoteFromToolbarAsync();

    private void PopulateRemoteRecent(ItemCollection items)
    {
        items.Clear();
        if (ViewModel is not { } vm) return;
        foreach (var computer in vm.RecentRemoteComputers)
        {
            var item = new MenuItem
            {
                Header = computer.Nickname.Replace("_", "__") + " — " +
                    PS7ScriptDesk.UI.ViewModels.MainWindowViewModel.FormatRemoteEndpoint(computer.Address, computer.Port).Replace("_", "__"),
                Tag = computer, IsEnabled = vm.CanConnectRemote
            };
            item.Click += async (_, _) => await ConnectRemoteAsync(computer);
            items.Add(item);
        }
        if (items.Count == 0) items.Add(new MenuItem { Header = "No successful connections yet", IsEnabled = false });
    }

    private void RemoteRecent_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menu && ReferenceEquals(e.OriginalSource, menu)) PopulateRemoteRecent(menu.Items);
    }

    private void RemoteRecent_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.ContextMenu is not { } menu) return;
        PopulateRemoteRecent(menu.Items);
        menu.Items.Add(new Separator());
        var add = new MenuItem { Header = "New connection...", IsEnabled = ViewModel?.CanConnectRemote == true };
        add.Click += async (_, _) => await OpenRemoteManagerAsync(true);
        menu.Items.Add(add);
        var manage = new MenuItem { Header = "Manage all connections..." };
        manage.Click += async (_, _) => await OpenRemoteManagerAsync(false);
        menu.Items.Add(manage);
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }
}
