using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;

namespace PS7ScriptDesk.Shell.Dialogs;

public enum IdeMessageIntent
{
    Information,
    Success,
    Warning,
    Error,
    Confirmation
}

public partial class IdeMessageDialog : Window
{
    public IdeMessageDialog(
        Window? owner,
        string title,
        string message,
        string primaryText = "OK",
        string? secondaryText = null,
        bool destructive = false,
        IdeMessageIntent intent = IdeMessageIntent.Information,
        string? technicalDetails = null,
        string? cancelText = null,
        bool secondaryDestructive = false)
    {
        InitializeComponent();
        Owner = owner;
        DialogTitle = title;
        Message = message;
        PrimaryText = primaryText;
        SecondaryText = secondaryText;
        CancelText = cancelText;

        if (destructive)
        {
            PrimaryButton.Style = (Style)FindResource("IdeDialogDestructiveButtonStyle");
        }

        if (secondaryDestructive)
        {
            SecondaryButton.Style = (Style)FindResource("IdeDialogDestructiveButtonStyle");
        }

        SecondaryButton.Visibility = secondaryText is null ? Visibility.Collapsed : Visibility.Visible;
        CancelButton.Visibility = cancelText is null ? Visibility.Collapsed : Visibility.Visible;
        if (technicalDetails is not null)
        {
            DetailsTextBox.Text = technicalDetails;
            DetailsExpander.Visibility = Visibility.Visible;
        }

        SetIntent(intent);
        DataContext = this;
    }

    public string DialogTitle { get; }
    public string Message { get; }
    public string PrimaryText { get; }
    public string? SecondaryText { get; }
    public string? CancelText { get; }
    public bool PrimaryAccepted { get; private set; }
    public bool SecondaryAccepted { get; private set; }

    private void SetIntent(IdeMessageIntent intent)
    {
        var (symbol, resource, name) = intent switch
        {
            IdeMessageIntent.Success => ("✓", "Theme.State.Success", "Success"),
            IdeMessageIntent.Warning => ("!", "Theme.State.Warning", "Warning"),
            IdeMessageIntent.Error => ("×", "Theme.State.Error", "Error"),
            IdeMessageIntent.Confirmation => ("?", "Theme.Accent.Primary", "Confirmation"),
            _ => ("i", "Theme.Accent.Primary", "Information")
        };

        SemanticIcon.Text = symbol;
        SemanticIcon.Foreground = FindResource(resource) as Brush ?? SemanticIcon.Foreground;
        AutomationProperties.SetName(SemanticIconBorder, name);
    }

    private void PrimaryButton_Click(object sender, RoutedEventArgs e)
    {
        PrimaryAccepted = true;
        DialogResult = true;
    }

    private void SecondaryButton_Click(object sender, RoutedEventArgs e)
    {
        SecondaryAccepted = true;
        DialogResult = false;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void CopyDetails_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(DetailsTextBox.Text))
        {
            Clipboard.SetText(DetailsTextBox.Text);
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && (CancelText is not null || SecondaryText is not null))
        {
            e.Handled = true;
            DialogResult = false;
        }
    }
}
