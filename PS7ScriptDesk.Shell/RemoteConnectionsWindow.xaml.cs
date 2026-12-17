using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.UI.ViewModels;

namespace PS7ScriptDesk.Shell;

public partial class RemoteConnectionsWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    public RemoteComputer? SelectedConnection { get; private set; }

    public RemoteConnectionsWindow(MainWindowViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        _viewModel.PropertyChanged += ViewModelChanged;
        Closed += (_, _) => _viewModel.PropertyChanged -= ViewModelChanged;
        Refresh();
    }

    private void ViewModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.CanConnectRemote)) UpdateButtons();
        if (e.PropertyName == nameof(MainWindowViewModel.RemoteComputers)) Refresh();
    }

    private RemoteComputer? Selected => ComputerList.SelectedItem as RemoteComputer;

    private void Refresh()
    {
        if (ComputerList is null || SearchBox is null || SortBox is null) return;
        var id = Selected?.Id;
        var items = RemoteComputerPolicy.Search(_viewModel.RemoteComputers, SearchBox.Text);
        var ordered = SortBox.SelectedIndex switch
        {
            1 => items.OrderBy(c => c.Address, StringComparer.OrdinalIgnoreCase),
            2 => items.OrderByDescending(c => c.LastConnectedUtc).ThenBy(c => c.Nickname, StringComparer.OrdinalIgnoreCase),
            _ => items.OrderBy(c => c.Nickname, StringComparer.OrdinalIgnoreCase)
        };
        ComputerList.ItemsSource = ordered.ToArray();
        ComputerList.SelectedItem = ComputerList.Items.Cast<RemoteComputer>().FirstOrDefault(c => c.Id == id);
        UpdateButtons();
    }

    private void FilterChanged(object sender, RoutedEventArgs e) => Refresh();
    private void SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private void UpdateButtons()
    {
        if (EditButton is null) return;
        EditButton.IsEnabled = DeleteButton.IsEnabled = Selected is not null;
        ConnectButton.IsEnabled = Selected is not null && _viewModel.CanConnectRemote;
    }

    public void BeginAdd() => EditComputer(null);

    private void Add_Click(object sender, RoutedEventArgs e) => EditComputer(null);
    private void Edit_Click(object sender, RoutedEventArgs e) => EditComputer(Selected);

    private void EditComputer(RemoteComputer? initial)
    {
        var current = initial;
        while (true)
        {
            var dialog = new RemoteComputerWindow(current, _viewModel.CanConnectRemote) { Owner = this };
            if (dialog.ShowDialog() != true || dialog.Result is not { } result) return;
            var duplicate = _viewModel.RemoteComputers.FirstOrDefault(c =>
                c.Id != result.Id && c.NormalizedAddress == result.NormalizedAddress);
            if (duplicate is not null)
            {
                var choice = MessageBox.Show(this, "This address is already saved. Yes to edit the existing record, No to use it, or Cancel to return.",
                    "Duplicate address", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (choice == MessageBoxResult.Yes) { current = duplicate; continue; }
                if (choice == MessageBoxResult.No && dialog.ConnectRequested)
                { SelectedConnection = duplicate; DialogResult = true; return; }
                return;
            }
            try { _viewModel.SaveRemoteComputer(result); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Save connection", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            Refresh();
            if (dialog.ConnectRequested) { SelectedConnection = result; DialogResult = true; }
            return;
        }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } item && MessageBox.Show(this, "Delete the selected saved connection?", "Delete connection",
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        { _viewModel.DeleteRemoteComputer(item.Id); Refresh(); }
    }

    private void Connect_Click(object sender, RoutedEventArgs e) => Choose();
    private void List_DoubleClick(object sender, MouseButtonEventArgs e) => Choose();
    private void Choose()
    {
        if (Selected is not { } selected || !_viewModel.CanConnectRemote) return;
        SelectedConnection = selected;
        DialogResult = true;
    }
}
