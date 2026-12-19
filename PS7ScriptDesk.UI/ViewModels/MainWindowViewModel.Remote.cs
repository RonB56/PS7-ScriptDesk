using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.UI.ViewModels;

public partial class MainWindowViewModel
{
    private List<RemoteComputer> _remoteComputers = new();
    private Guid? _remoteRequest;
    private string? _remoteOperation;
    private string? _requestedEndpoint;
    private PsesExecutionTargetInfo? _recordedRemoteTarget;
    private bool _remoteRecoveryRequired;

    public event Action? RemoteComputersChanged;
    public IReadOnlyList<RemoteComputer> RemoteComputers => _remoteComputers.ToArray();
    public IReadOnlyList<RemoteComputer> RecentRemoteComputers => RemoteComputerPolicy.Recent(_remoteComputers);
    private bool RemoteIdle => _remoteRequest is null && !_remoteRecoveryRequired && _psesExecutionTarget.IsVerified &&
        _liveConsoleService.IsSessionRunning && _liveConsoleService.IsInputWritable &&
        !_liveConsoleService.IsCommandInProgress && !IsExecutionRunning && !IsStopInProgress &&
        !IsDebugSessionActive && !IsRuntimeDiscoveryInProgress &&
        _interactiveTerminalCoordinator.State == InteractiveTerminalState.InteractiveIdleAtPrompt;

    public bool CanConnectRemote => RemoteIdle && !_psesExecutionTarget.IsRemote &&
        string.IsNullOrWhiteSpace(_psesExecutionTarget.SshHost);
    public bool CanDisconnectRemote => RemoteIdle && IsVerifiedRemoteConnection;
    private string? RemoteHost => _psesExecutionTarget.ConnectionHost ?? _psesExecutionTarget.SshHost;
    private RemoteConnectionMethod? RemoteMethod => _psesExecutionTarget.ConnectionMethod ??
        (string.IsNullOrWhiteSpace(_psesExecutionTarget.SshHost) ? null : RemoteConnectionMethod.Ssh);
    public bool IsVerifiedRemoteConnection => _psesExecutionTarget is { IsVerified: true, IsRemote: true } &&
        RemoteMethod.HasValue && !string.IsNullOrWhiteSpace(RemoteHost);
    public bool CanUseRemoteConnectionButton => CanConnectRemote || CanDisconnectRemote;
    public string RemotePowerShellVersionText => _psesExecutionTarget.RemotePowerShellVersion is { Length: > 0 } version
        ? version : "Remote version unavailable";
    public string RemoteEndpointText => RemoteMethod == RemoteConnectionMethod.WinRm
        ? FormatWinRmEndpoint(RemoteHost ?? "", _psesExecutionTarget.ConnectionPort ?? (_psesExecutionTarget.UseSsl == true ? 5986 : 5985),
            _psesExecutionTarget.UseSsl == true)
        : FormatRemoteEndpoint(RemoteHost ?? "", _psesExecutionTarget.ConnectionPort ?? _psesExecutionTarget.SshPort ?? 22);

    public string RemoteConnectionStateText
    {
        get
        {
            if (_remoteRecoveryRequired || !_psesExecutionTarget.IsVerified || _interactiveTerminalCoordinator.State == InteractiveTerminalState.RecoveryRequired)
                return "RECOVERY REQUIRED";
            if (_remoteOperation == "connect") return "CONNECTING: " + _requestedEndpoint;
            if (_remoteOperation == "disconnect") return "DISCONNECTING";
            if (IsVerifiedRemoteConnection)
            {
                var saved = _remoteComputers.FirstOrDefault(c => c.NormalizedAddress == NormalizeObservedHost(RemoteHost));
                return "REMOTE: " + (saved is null ? "" : saved.Nickname + " — ") + RemoteEndpointText;
            }
            if (_psesExecutionTarget.IsRemote) return "REMOTE SESSION: " + _psesExecutionTarget.ComputerName;
            return _liveConsoleService.IsSessionRunning ? "LOCAL SESSION" : "RECOVERING SESSION";
        }
    }

    public static string FormatRemoteEndpoint(string host, int port) =>
        port == 22 ? host : (host.Contains(':') ? "[" + host + "]" : host) + ":" + port;

    private static string FormatWinRmEndpoint(string host, int port, bool ssl)
    {
        var authority = host.Contains(':') ? "[" + host + "]" : host;
        return (ssl ? "https://" : "http://") + authority + (port == (ssl ? 5986 : 5985) ? "" : ":" + port);
    }

    private static string? NormalizeObservedHost(string? host)
    {
        try { return RemoteComputerPolicy.NormalizeAddress(host ?? ""); }
        catch (ArgumentException) { return null; }
    }

    private void RestoreRemoteComputers(IEnumerable<RemoteComputer>? computers)
    {
        _remoteComputers = new();
        foreach (var item in computers ?? Array.Empty<RemoteComputer>())
        {
            try
            {
                var valid = RemoteComputerPolicy.Validate(item);
                if (_remoteComputers.All(c => c.Id != valid.Id && c.NormalizedAddress != valid.NormalizedAddress))
                    _remoteComputers.Add(valid);
            }
            catch (ArgumentException) { }
        }
        NotifyRemoteAvailability();
    }

    public void SaveRemoteComputer(RemoteComputer computer)
    {
        var valid = RemoteComputerPolicy.Validate(computer);
        if (_remoteComputers.Any(c => c.Id != valid.Id && c.NormalizedAddress == valid.NormalizedAddress))
            throw new ArgumentException("This address already exists. Edit or use the existing connection.");
        var index = _remoteComputers.FindIndex(c => c.Id == valid.Id);
        if (index < 0) _remoteComputers.Add(valid);
        else
        {
            var previous = _remoteComputers[index];
            _remoteComputers[index] = valid with
            {
                LastConnectedUtc = RemoteComputerPolicy.SameEndpoint(previous, valid) ? previous.LastConnectedUtc : null
            };
        }
        RemoteChanged();
    }

    public void DeleteRemoteComputer(Guid id)
    {
        if (_remoteComputers.RemoveAll(c => c.Id == id) != 0) RemoteChanged();
    }

    private void RemoteChanged()
    {
        NotifyRemoteAvailability();
        OnPropertyChanged(nameof(RemoteComputers));
        OnPropertyChanged(nameof(RecentRemoteComputers));
        RemoteComputersChanged?.Invoke();
    }

    private void NotifyRemoteAvailability()
    {
        if (_remoteRecoveryRequired && _remoteRequest is null && _psesExecutionTarget.IsVerified &&
            _psesExecutionTargetSource?.CurrentExecutionTarget == _psesExecutionTarget &&
            _liveConsoleService.IsSessionRunning && _liveConsoleService.IsInputWritable &&
            !_liveConsoleService.IsCommandInProgress &&
            _interactiveTerminalCoordinator.State == InteractiveTerminalState.InteractiveIdleAtPrompt)
            _remoteRecoveryRequired = false;
        foreach (var tab in OpenTabs.Where(t => t.IsRemoteOwned))
            tab.IsRemoteEndpointAvailable = IsVerifiedRemoteConnection && _verifiedFilesystemTarget == _psesExecutionTarget &&
                tab.RemoteDocument!.Endpoint.Matches(_verifiedFilesystemEndpoint);
        OnPropertyChanged(nameof(IsRemoteWorkspaceReady));
        OnPropertyChanged(nameof(IsExplorerListingCurrent));
        OnPropertyChanged(nameof(ExplorerEndpointIdentityText));
        OnPropertyChanged(nameof(CanPasteWorkspaceItem));
        OnPropertyChanged(nameof(CanExplorerPaste));
        NotifyExplorerCommandStates();
        OnPropertyChanged(nameof(CanConnectRemote));
        OnPropertyChanged(nameof(CanDisconnectRemote));
        OnPropertyChanged(nameof(IsVerifiedRemoteConnection));
        OnPropertyChanged(nameof(RemotePowerShellVersionText));
        OnPropertyChanged(nameof(RemoteEndpointText));
        OnPropertyChanged(nameof(CanUseRemoteConnectionButton));
        OnPropertyChanged(nameof(RemoteConnectionStateText));
    }

    private void OnWorkspaceFilesystemAvailabilityChanged() => PostToUi(() =>
    {
        RefreshCommandStates();
        OnPropertyChanged(nameof(IsExplorerListingCurrent));
    });

    private void ObserveRemoteTarget(PsesExecutionTargetInfo target)
    {
        var method = target.ConnectionMethod ?? (string.IsNullOrWhiteSpace(target.SshHost) ? null : RemoteConnectionMethod.Ssh);
        var address = target.ConnectionHost ?? target.SshHost;
        if (!target.IsVerified || !target.IsRemote || method is null || string.IsNullOrWhiteSpace(address) ||
            (method == RemoteConnectionMethod.Ssh && string.IsNullOrWhiteSpace(target.SshUserName))) return;
        if (_recordedRemoteTarget == target) return;
        var sameConnection = _recordedRemoteTarget is { } recorded &&
            recorded.RunspaceInstanceId == target.RunspaceInstanceId && recorded.Generation == target.Generation;
        var host = NormalizeObservedHost(address);
        if (host is null) return;
        var existing = _remoteComputers.FindIndex(c => c.NormalizedAddress == host);
        try
        {
            var previous = existing >= 0 ? _remoteComputers[existing] : new RemoteComputer { Nickname = address, Address = address };
            var configuration = target.ConfigurationName;
            if (configuration?.Contains('/') == true) configuration = configuration.Split('/').Last();
            var item = RemoteComputerPolicy.Validate(previous with
            {
                Method = method.Value, Username = method == RemoteConnectionMethod.Ssh ? target.SshUserName! : "",
                Port = target.ConnectionPort ?? target.SshPort ?? (method == RemoteConnectionMethod.Ssh ? 22 : target.UseSsl == true ? 5986 : 5985),
                KeyFilePath = target.SshKeyFilePath, UseSsl = target.UseSsl == true,
                ConfigurationName = method == RemoteConnectionMethod.WinRm ? configuration ?? "Microsoft.PowerShell" : "Microsoft.PowerShell",
                WinRmAuthentication = method == RemoteConnectionMethod.WinRm
                    ? target.HasExplicitCredential.HasValue && target.WinRmAuthentication is { } auth &&
                        RemoteComputerPolicy.WinRmAuthenticationMethods.Contains(auth) ? auth : null
                    : previous.WinRmAuthentication,
                UseExplicitCredential = method == RemoteConnectionMethod.WinRm
                    ? target.HasExplicitCredential ?? previous.UseExplicitCredential : previous.UseExplicitCredential
            });
            item = item with { LastConnectedUtc = sameConnection ? previous.LastConnectedUtc ?? DateTimeOffset.UtcNow : DateTimeOffset.UtcNow };
            if (existing >= 0) _remoteComputers[existing] = item;
            else _remoteComputers.Add(item);
            _recordedRemoteTarget = target;
            RemoteChanged();
        }
        catch (ArgumentException) { }
    }

    public Task ConnectRemoteAsync(RemoteComputer computer) =>
        SubmitRemoteOperationAsync("connect", RemoteComputerPolicy.ConnectCommand(computer),
            FormatRemoteEndpoint(computer.Address, computer.Port));

    public Task DisconnectRemoteAsync() => SubmitRemoteOperationAsync("disconnect", "Exit-PSSession", null);

    private async Task SubmitRemoteOperationAsync(string operation, string command, string? endpoint)
    {
        if (operation == "connect" ? !CanConnectRemote : !CanDisconnectRemote)
            throw new InvalidOperationException("The native console is not ready for this operation.");
        var request = Guid.NewGuid();
        if (!TryBeginInternalTerminalCommand(request, out _, out var reason))
            throw new InvalidOperationException(reason);
        _remoteRequest = request;
        _remoteOperation = operation;
        _requestedEndpoint = endpoint;
        NotifyRemoteAvailability();
        try
        {
            var result = await _liveConsoleService.ExecuteConsoleCommandAsync(command, AppendExecutionOutput, request);
            if (result.Outcome is not (LiveConsoleCommandOutcome.Submitted or LiveConsoleCommandOutcome.Completed))
                throw new InvalidOperationException("The native console did not confirm command submission.");
        }
        catch
        {
            if (_remoteRequest != request) throw;
            _remoteRequest = null;
            _remoteOperation = null;
            _requestedEndpoint = null;
            if (_liveConsoleService.IsInputWritable)
                EndInternalTerminalCommand(request, InteractiveTerminalState.InteractiveIdleAtPrompt, "Remote submission failed.", true);
            else _remoteRecoveryRequired = true;
            NotifyRemoteAvailability();
            throw;
        }
    }

    private async void ObserveRemoteCommandCompletion(LiveConsoleCommandCompletion completion)
    {
        if (_remoteRequest != completion.RequestId) return;
        try
        {
            if (completion.SessionGeneration != _liveConsoleService.CurrentSessionGeneration ||
                completion.ProcessId != _liveConsoleService.ProcessId || completion.PromptObservationSequence <= 0 ||
                _psesExecutionTargetSource is not IAuthoritativePsesExecutionTargetRefresh refresh)
                throw new InvalidOperationException("The native target could not be verified.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var target = await refresh.RefreshExecutionTargetAsync(timeout.Token);
            if (_remoteRequest != completion.RequestId) return;
            if (_psesExecutionTargetSource.CurrentExecutionTarget != target)
                throw new InvalidOperationException("The native target changed during verification.");
            if (!target.IsVerified) throw new InvalidOperationException("The native target is unverified.");
            _psesExecutionTarget = target;
            if (!target.IsRemote) RestoreLocalWorkspaceAfterRemote();
            else if (target.IsVerified) _ = RestoreRemoteContextAsync();
            ObserveRemoteTarget(target);
            _remoteRecoveryRequired = false;
            StatusText = IsVerifiedRemoteConnection
                ? "Remote session verified" : _remoteOperation == "connect" ? "Remote connection was not established" : "Local session restored";
        }
        catch (Exception)
        {
            if (_remoteRequest != completion.RequestId) return;
            _remoteRecoveryRequired = true;
            SetImportantStatus("Console recovery required. Use Reset Console.", "Warning");
        }
        finally
        {
            if (_remoteRequest == completion.RequestId)
            {
                _remoteRequest = null;
                _remoteOperation = null;
                _requestedEndpoint = null;
                NotifyRemoteAvailability();
            }
        }
    }
    private void ResetRemoteSessionState()
    {
        _remoteRequest = null;
        _remoteOperation = null;
        _requestedEndpoint = null;
        _remoteRecoveryRequired = false;
        _recordedRemoteTarget = null;
        NotifyRemoteAvailability();
    }
}
