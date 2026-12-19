using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.Shell;

public partial class RemoteComputerWindow : Window
{
    private readonly RemoteComputer _original;
    private bool _ready;
    private bool _lastSsl;
    public RemoteComputer? Result { get; private set; }
    public bool ConnectRequested { get; private set; }

    public RemoteComputerWindow(RemoteComputer? computer, bool canConnect)
    {
        InitializeComponent();
        _original = computer ?? new RemoteComputer();
        Nickname.Text = _original.Nickname;
        Address.Text = _original.Address;
        Username.Text = _original.Username;
        Port.Text = _original.Port.ToString(CultureInfo.InvariantCulture);
        KeyPath.Text = _original.KeyFilePath ?? "";
        SshSubsystem.Text = _original.SshSubsystem ?? "powershell";
        Method.SelectedIndex = _original.Method == RemoteConnectionMethod.WinRm ? 1 : 0;
        Transport.SelectedIndex = _original.UseSsl ? 1 : 0;
        _lastSsl = _original.UseSsl;
        Endpoint.SelectedIndex = _original.ConfigurationName switch
        {
            "Microsoft.PowerShell" => 0,
            "PowerShell.7" => 1,
            _ => 2
        };
        CustomEndpoint.Text = _original.ConfigurationName;
        Auth.SelectedIndex = _original.UseExplicitCredential ? 1 : 0;
        Mechanism.ItemsSource = RemoteComputerPolicy.WinRmAuthenticationMethods;
        Mechanism.SelectedItem = _original.WinRmAuthentication;
        _ready = true;
        UpdateFields();
        ConnectButton.IsEnabled = canConnect;
    }

    private void Method_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || !ReferenceEquals(sender, e.Source)) return;
        Port.Text = Method.SelectedIndex == 0 ? "22" : Transport.SelectedIndex == 1 ? "5986" : "5985";
        UpdateFields();
    }

    private void Transport_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || !ReferenceEquals(sender, e.Source)) return;
        var ssl = Transport.SelectedIndex == 1;
        if (Method.SelectedIndex == 1 && Port.Text == (_lastSsl ? "5986" : "5985"))
            Port.Text = ssl ? "5986" : "5985";
        _lastSsl = ssl;
    }

    private void Endpoint_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_ready && ReferenceEquals(sender, e.Source)) UpdateFields();
    }

    private void UpdateFields()
    {
        var ssh = Method.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        var winrm = Method.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var element in new FrameworkElement[] { UsernameLabel, Username, KeyLabel, KeyPanel, SubsystemLabel, SshSubsystem })
            element.Visibility = ssh;
        foreach (var element in new FrameworkElement[] { TransportLabel, Transport, EndpointLabel, Endpoint, AuthLabel, Auth, MechanismLabel, Mechanism, WinRmNote })
            element.Visibility = winrm;
        CustomLabel.Visibility = CustomEndpoint.Visibility = winrm == Visibility.Visible && Endpoint.SelectedIndex == 2
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = "Select existing SSH private key", CheckFileExists = true };
        if (picker.ShowDialog(this) == true) KeyPath.Text = picker.FileName;
    }

    private void Save_Click(object sender, RoutedEventArgs e) => Finish(false);
    private void Connect_Click(object sender, RoutedEventArgs e) => Finish(true);

    private void Finish(bool connect)
    {
        try
        {
            if (!int.TryParse(Port.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var port))
                throw new ArgumentException("Enter a valid port.");
            var ssh = Method.SelectedIndex == 0;
            if (!ssh && connect && Mechanism.SelectedItem is null)
                throw new ArgumentException("Select the WinRM authentication method before connecting.");
            if (ssh && !string.IsNullOrWhiteSpace(KeyPath.Text) && !File.Exists(KeyPath.Text.Trim()))
                throw new ArgumentException("Select an existing private key file.");
            Result = RemoteComputerPolicy.Validate(_original with
            {
                Nickname = Nickname.Text, Address = Address.Text, Username = Username.Text,
                Port = port, KeyFilePath = ssh ? KeyPath.Text : null,
                SshSubsystem = ssh ? SshSubsystem.Text : null,
                Method = ssh ? RemoteConnectionMethod.Ssh : RemoteConnectionMethod.WinRm,
                UseSsl = !ssh && Transport.SelectedIndex == 1,
                ConfigurationName = Endpoint.SelectedIndex switch
                {
                    0 => "Microsoft.PowerShell", 1 => "PowerShell.7", _ => CustomEndpoint.Text
                },
                UseExplicitCredential = !ssh && Auth.SelectedIndex == 1,
                WinRmAuthentication = ssh ? _original.WinRmAuthentication : Mechanism.SelectedItem as string
            });
            ConnectRequested = connect;
            DialogResult = true;
        }
        catch (ArgumentException ex) { ErrorText.Text = ex.Message; }
    }
}
