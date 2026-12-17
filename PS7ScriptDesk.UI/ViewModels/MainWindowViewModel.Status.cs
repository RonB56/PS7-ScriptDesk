namespace PS7ScriptDesk.UI.ViewModels;

public partial class MainWindowViewModel
{
    private DateTime _statusHoldUntil;
    private bool _publishingImportantStatus;
    private string _statusSeverity = "Information";
    public string StatusSeverity => _statusSeverity;

    private void SetStatusSeverity(string severity)
    {
        if (_statusSeverity == severity) return;
        _statusSeverity = severity;
        OnPropertyChanged(nameof(StatusSeverity));
    }

    public void SetImportantStatus(string message, string severity)
    {
        _publishingImportantStatus = true;
        try
        {
            StatusText = message;
            SetStatusSeverity(severity);
            _statusHoldUntil = DateTime.UtcNow.AddSeconds(8);
        }
        finally { _publishingImportantStatus = false; }
    }
}
