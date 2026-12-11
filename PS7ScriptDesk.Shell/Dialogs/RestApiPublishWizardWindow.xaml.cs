using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Application.Utilities;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.Shell.Help;
using PS7ScriptDesk.Shell.Services;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace PS7ScriptDesk.Shell.Dialogs;

public partial class RestApiPublishWizardWindow : Window, INotifyPropertyChanged
{
    private readonly ApiPublishWizardRequest _request;
    private readonly ApiMetadataResult _metadata;
    private readonly IApiPublishConfigurationStore _configurationStore;
    private readonly IApiLocalTestHostService _localTestHostService;
    private readonly ApiLocalTestConsoleService _localTestConsoleService;
    private readonly IApiBuildPublishService _buildPublishService;
    private ApiPublishConfiguration _configuration;
    private ApiPublishConfigurationReconciliation? _reconciliation;
    private RestApiEndpointRow? _selectedEndpointRow;
    private CancellationTokenSource? _buildPublishCancellation;
    private string _lastBuildPublishOutputPath = string.Empty;
    private bool _isInitializing;
    private RestApiEndpointRow? _authenticationEditRow;
    private bool _legacyAuthenticationWarning;
    private bool _isLocalTestBusy;
    private bool _isBuildPublishBusy;
    private readonly DispatcherTimer _operationElapsedTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Stopwatch? _operationElapsedStopwatch;
    private string _localTestHostStatusText = "Local API test host is not running.";
    private string _localTestConsoleStatusText = "Test idle.";
    private Guid _activeConsoleSessionId;
    private ApiLocalTestEventRow? _selectedEventRow;

    public RestApiPublishWizardWindow(
        ApiPublishWizardRequest request,
        ApiMetadataResult metadata,
        ApiPublishConfiguration configuration,
        IApiPublishConfigurationStore configurationStore,
        IApiLocalTestHostService localTestHostService,
        IApiBuildPublishService buildPublishService,
        ApiLocalTestConsoleService? localTestConsoleService = null)
    {
        _request = request ?? throw new ArgumentNullException(nameof(request));
        _metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _configurationStore = configurationStore ?? throw new ArgumentNullException(nameof(configurationStore));
        _localTestHostService = localTestHostService ?? throw new ArgumentNullException(nameof(localTestHostService));
        _localTestConsoleService = localTestConsoleService ?? new ApiLocalTestConsoleService();
        _buildPublishService = buildPublishService ?? throw new ArgumentNullException(nameof(buildPublishService));
        _localTestHostService.StatusChanged += LocalTestHostService_StatusChanged;
        _localTestConsoleService.StateChanged += LocalTestConsoleService_StateChanged;
        _localTestConsoleService.EventReceived += LocalTestConsoleService_EventReceived;
        _isInitializing = true;
        try
        {
            InitializeComponent();
            _operationElapsedTimer.Tick += OperationElapsedTimer_Tick;
            EnsureInitialPageSelection(Pages, SectionList);
            SourceText.Text = $"Source script: {_request.SourceScriptPath}";
            LoadConfiguration();
            RefreshMetadataSummary();
            EndpointGrid.SelectedIndex = Endpoints.Count > 0 ? 0 : -1;
            LocalTestEndpointBox.ItemsSource = Endpoints;
            LocalTestEndpointBox.SelectedIndex = Endpoints.Count > 0 ? 0 : -1;
            TargetArchitectureBox.ItemsSource = CreatePublishTargetOptions();
            TargetArchitectureBox.SelectedValue = ApiPublishTargetArchitecture.WinX64;
            RefreshBuildPublishStatus("Ready to generate the REST API project.");
            ApplyLocalTestStatus(_localTestHostService.CurrentStatus);
            ApplyLocalTestConsoleState(_localTestConsoleService.State, _localTestConsoleService.SessionId, null);
            ContextualWizardHelp.Apply(this, ExportWizardHelpDefinitions.Api, ExportWizardHelpDefinitions.ApiGridColumns);
        }
        finally
        {
            _isInitializing = false;
        }

        SelectEndpoint(Endpoints.FirstOrDefault());
        UpdateNavigation();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void SetReconciliation(ApiPublishConfigurationReconciliation reconciliation)
    {
        _reconciliation = reconciliation ?? throw new ArgumentNullException(nameof(reconciliation));
        var findings = reconciliation.Findings;
        ReconciliationFindingsText.Text = findings.Count == 0
            ? string.Empty
            : string.Join(Environment.NewLine, findings.Select(finding => $"• {finding.Message}"));
        ReconciliationFindingsPanel.Visibility = findings.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ReconciliationResolutionBox.Visibility = reconciliation.RequiresExplicitResolution ? Visibility.Visible : Visibility.Collapsed;
        ReconciliationResolutionBox.IsChecked = false;
    }

    public ObservableCollection<RestApiEndpointRow> Endpoints { get; } = new();

    public ObservableCollection<RestApiParameterBindingRow> EndpointParameterBindings { get; } = new();

    public ObservableCollection<ApiLocalTestEventRow> EventRows { get; } = new();

    public ApiPublishConfiguration? Configuration { get; private set; }

    public string EndpointSummaryText { get; private set; } = string.Empty;

    public string SelectedEndpointParameterText { get; private set; } = "Select an endpoint to review its parameter bindings.";

    public static IReadOnlyList<string> TransportOptions { get; } = Enum.GetNames<ApiTransport>();

    internal static IReadOnlyList<ApiSecurityMode> SupportedRestV1SecurityModes { get; } =
    [
        ApiSecurityMode.LocalTestNoAuthentication,
        ApiSecurityMode.ApiKey
    ];

    internal static int ResolveInitialPageIndex(int selectedIndex, int itemCount)
        => selectedIndex >= 0 || itemCount <= 0 ? selectedIndex : 0;

    internal static bool IsRestV1SecurityModeSupported(ApiSecurityMode mode)
        => mode is ApiSecurityMode.LocalTestNoAuthentication or ApiSecurityMode.ApiKey;

    internal static IReadOnlyList<RestApiSecurityModeOption> CreateRestV1SecurityModeOptions(ApiSecurityMode currentMode)
    {
        var options = new List<RestApiSecurityModeOption>
        {
            new(ApiSecurityMode.LocalTestNoAuthentication, "Local test only, no authentication", IsSelectable: true,
                ExportWizardHelpDefinitions.ApiSecurityOptions[ApiSecurityMode.LocalTestNoAuthentication.ToString()]),
            new(ApiSecurityMode.ApiKey, "API key", IsSelectable: true,
                ExportWizardHelpDefinitions.ApiSecurityOptions[ApiSecurityMode.ApiKey.ToString()])
        };

        if (!IsRestV1SecurityModeSupported(currentMode))
        {
            options.Add(new RestApiSecurityModeOption(
                currentMode,
                $"{GetSecurityModeDisplayName(currentMode)} (Not available in REST V1)",
                IsSelectable: false,
                ExportWizardHelpDefinitions.ApiSecurityOptions["Unsupported"]));
        }

        return options;
    }

    internal static IReadOnlyList<ApiPublishTargetArchitectureOption> CreatePublishTargetOptions()
        =>
        [
            new(ApiPublishTargetArchitecture.WinX64, "Windows x64", ExportWizardHelpDefinitions.ApiTargetArchitectureOptions[ApiPublishTargetArchitecture.WinX64.ToString()]),
            new(ApiPublishTargetArchitecture.WinArm64, "Windows ARM64", ExportWizardHelpDefinitions.ApiTargetArchitectureOptions[ApiPublishTargetArchitecture.WinArm64.ToString()]),
            new(ApiPublishTargetArchitecture.Both, "Both", ExportWizardHelpDefinitions.ApiTargetArchitectureOptions[ApiPublishTargetArchitecture.Both.ToString()])
        ];

    internal static RestApiSecurityModeUiState CreateSecurityModeUiState(ApiSecurityMode mode)
        => mode switch
        {
            ApiSecurityMode.LocalTestNoAuthentication => new RestApiSecurityModeUiState(
                ShowApiKeyControls: false,
                ShowLocalNoAuthControls: true,
                ShowUnsupportedModeMessage: false,
                GuidanceText: "Local no-auth mode is for loopback local testing only. Use API key mode before publishing an API beyond this machine.",
                UnsupportedModeText: string.Empty),
            ApiSecurityMode.ApiKey => new RestApiSecurityModeUiState(
                ShowApiKeyControls: true,
                ShowLocalNoAuthControls: false,
                ShowUnsupportedModeMessage: false,
                GuidanceText: "Published APIs read keys from the named environment variable. Use HTTPS and an explicit hosting URL before exposing an API beyond this machine.",
                UnsupportedModeText: string.Empty),
            _ => new RestApiSecurityModeUiState(
                ShowApiKeyControls: false,
                ShowLocalNoAuthControls: false,
                ShowUnsupportedModeMessage: true,
                GuidanceText: "Choose a supported REST V1 security mode before saving or publishing this API.",
                UnsupportedModeText: CreateUnsupportedSecurityModeMessage(mode))
        };

    private void LoadConfiguration()
    {
        ApiTitleBox.Text = _configuration.Api.Title;
        ApiVersionBox.Text = _configuration.Api.Version;
        RoutePrefixBox.Text = _configuration.Api.DefaultRoutePrefix;
        DescriptionBox.Text = _configuration.Api.Description;
        ApiKeyEnvironmentVariableBox.Text = string.IsNullOrWhiteSpace(_configuration.Security.ApiKeyEnvironmentVariableName)
            ? "PS7API_API_KEY"
            : _configuration.Security.ApiKeyEnvironmentVariableName;
        AllowNoAuthBox.IsChecked = _configuration.Security.AllowNoAuthenticationForLocalTest;
        SwaggerBox.IsChecked = _configuration.OpenApi.EnableSwaggerUiForLocalTest;
        PublishedOpenApiAuthBox.IsChecked = _configuration.OpenApi.RequireAuthenticationForPublishedSwagger;
        LoadSecurityModeOptions(_configuration.Security.Mode);
        UpdateSecurityModeUi();
        if (!IsRestV1SecurityModeSupported(_configuration.Security.Mode))
        {
            ValidationText.Text = $"API042: {CreateUnsupportedSecurityModeMessage(_configuration.Security.Mode)}";
        }

        RunspaceMinBox.Text = _configuration.Runtime.RunspacePoolMinimum.ToString(CultureInfo.InvariantCulture);
        RunspaceMaxBox.Text = _configuration.Runtime.RunspacePoolMaximum.ToString(CultureInfo.InvariantCulture);
        ConcurrencyBox.Text = _configuration.Runtime.MaximumConcurrentExecutions.ToString(CultureInfo.InvariantCulture);
        QueueLimitBox.Text = _configuration.Runtime.QueueLimit.ToString(CultureInfo.InvariantCulture);
        TimeoutBox.Text = _configuration.Runtime.DefaultInvocationTimeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture);
        ResponseByteLimitBox.Text = _configuration.Runtime.ResponseByteLimit.ToString(CultureInfo.InvariantCulture);
        OutputDirectoryBox.Text = _configuration.Output.OutputDirectory;
        PreserveGeneratedProjectBox.IsChecked = _configuration.Output.PreserveGeneratedProject;

        Endpoints.Clear();
        foreach (var endpoint in _configuration.Endpoints)
        {
            Endpoints.Add(RestApiEndpointRow.FromConfiguration(endpoint, _configuration.Transport));
        }
    }

    private bool TryReadConfiguration()
    {
        PersistSelectedParameterRows();
        ValidationText.Text = string.Empty;
        _configuration.Api.Title = ApiTitleBox.Text.Trim();
        _configuration.OpenApi.Title = _configuration.Api.Title;
        _configuration.Api.Version = ApiVersionBox.Text.Trim();
        _configuration.OpenApi.Version = _configuration.Api.Version;
        _configuration.Api.DefaultRoutePrefix = NormalizeRoutePrefix(RoutePrefixBox.Text);
        _configuration.Api.Description = DescriptionBox.Text.Trim();
        _configuration.OpenApi.Description = _configuration.Api.Description;
        if (!TryReadSelectedSecurityMode(out var securityMode))
        {
            ValidationText.Text = "Select a supported REST V1 security mode.";
            return false;
        }

        _configuration.Security.Mode = securityMode;
        _configuration.Security.ApiKeyEnvironmentVariableName = string.IsNullOrWhiteSpace(ApiKeyEnvironmentVariableBox.Text)
            ? "PS7API_API_KEY"
            : ApiKeyEnvironmentVariableBox.Text.Trim();
        _configuration.Security.AllowNoAuthenticationForLocalTest = securityMode == ApiSecurityMode.LocalTestNoAuthentication && AllowNoAuthBox.IsChecked == true;
        _configuration.OpenApi.EnableSwaggerUiForLocalTest = SwaggerBox.IsChecked == true;
        _configuration.OpenApi.RequireAuthenticationForPublishedSwagger = securityMode == ApiSecurityMode.ApiKey && PublishedOpenApiAuthBox.IsChecked == true;
        _configuration.Output.OutputDirectory = OutputDirectoryBox.Text.Trim();
        _configuration.Output.PreserveGeneratedProject = PreserveGeneratedProjectBox.IsChecked == true;

        if (!TryReadPositiveInt(RunspaceMinBox, "Runspace minimum", out var runspaceMinimum) ||
            !TryReadPositiveInt(RunspaceMaxBox, "Runspace maximum", out var runspaceMaximum) ||
            !TryReadPositiveInt(ConcurrencyBox, "Maximum concurrent requests", out var concurrency) ||
            !TryReadPositiveInt(QueueLimitBox, "Queue limit", out var queueLimit) ||
            !TryReadPositiveInt(TimeoutBox, "Request timeout seconds", out var timeoutSeconds) ||
            !TryReadPositiveInt(ResponseByteLimitBox, "Response byte limit", out var responseByteLimit))
        {
            return false;
        }

        _configuration.Runtime.RunspacePoolMinimum = runspaceMinimum;
        _configuration.Runtime.RunspacePoolMaximum = runspaceMaximum;
        _configuration.Runtime.MaximumConcurrentExecutions = concurrency;
        _configuration.Runtime.QueueLimit = queueLimit;
        _configuration.Runtime.DefaultInvocationTimeout = TimeSpan.FromSeconds(timeoutSeconds);
        _configuration.Runtime.ResponseByteLimit = responseByteLimit;
        _configuration.Endpoints = Endpoints.Select(row => row.ToConfiguration()).ToList();
        var authenticationResult = ApiAuthenticationIntentPolicy.Apply(_configuration);
        _legacyAuthenticationWarning |= authenticationResult.LegacyEndpointsProtected.Count > 0;
        UpdateSecurityModeGuidance(securityMode);
        foreach (var row in Endpoints)
        {
            var effectiveEndpoint = _configuration.Endpoints.First(endpoint =>
                string.Equals(endpoint.EndpointId, row.EndpointId, StringComparison.OrdinalIgnoreCase));
            row.SetProgrammaticAuthentication(effectiveEndpoint.RequiresAuthentication);
        }
        _configuration.SourceScript = Path.GetFileName(_request.SourceScriptPath);

        if (_reconciliation is { IsBlocked: true })
        {
            ValidationText.Text = "The saved API configuration or current PowerShell metadata could not be used safely. Resolve the listed issue before saving, testing, building, or publishing.";
            return false;
        }

        if (_reconciliation is { RequiresExplicitResolution: true } && ReconciliationResolutionBox.IsChecked != true)
        {
            ValidationText.Text = "Review the reconciliation findings and confirm their listed mapping updates and removals before saving, testing, building, or publishing.";
            return false;
        }

        if (_reconciliation is { MetadataIsValid: false })
        {
            ValidationText.Text = "Current PowerShell metadata is invalid. Fix script parsing before saving, testing, building, or publishing.";
            return false;
        }

        var validation = new ApiPublishConfigurationValidator().Validate(_configuration, _metadata);
        if (!validation.IsValid)
        {
            ValidationText.Text = string.Join(Environment.NewLine, validation.Errors.Select(error => $"{error.Code}: {error.Message}"));
            return false;
        }

        if (validation.Warnings.Count > 0)
        {
            ValidationText.Text = string.Join(Environment.NewLine, validation.Warnings.Select(warning => $"{warning.Code}: {warning.Message}"));
        }

        RefreshMetadataSummary();
        RefreshLocalTestPreview();
        return true;
    }

    private bool SaveConfiguration()
    {
        if (!TryReadConfiguration())
        {
            return false;
        }

        try
        {
            _configurationStore.Save(_request.SourceScriptPath, _configuration);
            Configuration = _configuration;
            DeveloperDiagnostics.LogInfo(
                "RestApiPublish",
                "REST API companion configuration saved.",
                new Dictionary<string, object?>
                {
                    ["sourceFileName"] = Path.GetFileName(_request.SourceScriptPath),
                    ["endpointCount"] = _configuration.Endpoints.Count
                });
            LocalTestStatusText.Text = $"Configuration saved: {_configurationStore.GetCompanionPath(_request.SourceScriptPath)}";
            return true;
        }
        catch (Exception ex)
        {
            DeveloperDiagnostics.LogException(
                "RestApiPublish",
                ex,
                "REST API companion configuration save failed.",
                new Dictionary<string, object?> { ["sourceFileName"] = Path.GetFileName(_request.SourceScriptPath) });
            ValidationText.Text = ex.Message;
            return false;
        }
    }

    private async Task StartLocalTestAsync(bool restart)
    {
        if (_isLocalTestBusy || !SaveConfiguration())
        {
            return;
        }

        SetLocalTestBusy(true);
        StartOperationProgress(restart ? "Restarting the local API test host…" : "Starting the local API test host…");
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Render);
            var request = new ApiLocalTestHostRequest(
                _request.SourceScriptPath,
                _configuration,
                string.IsNullOrWhiteSpace(_configuration.Output.OutputDirectory) ? null : _configuration.Output.OutputDirectory,
                CreateProjectName(_configuration.Api.Title),
                overwriteExistingGeneratedProject: true);
            var result = restart
                ? await _localTestHostService.RestartAsync(request).ConfigureAwait(true)
                : await _localTestHostService.StartAsync(request).ConfigureAwait(true);

            if (!result.Succeeded)
            {
                ValidationText.Text = string.IsNullOrWhiteSpace(result.DetailedLog)
                    ? result.SummaryMessage
                    : $"{result.SummaryMessage}{Environment.NewLine}{result.DetailedLog}";
            }
        }
        catch (OperationCanceledException)
        {
            ValidationText.Text = "Local API test startup was canceled.";
        }
        catch (Exception ex)
        {
            DeveloperDiagnostics.LogException(
                "RestApiPublish",
                ex,
                "REST API local test failed from wizard.",
                new Dictionary<string, object?> { ["sourceFileName"] = Path.GetFileName(_request.SourceScriptPath) });
            ValidationText.Text = ex.Message;
        }
        finally
        {
            StopOperationProgress();
            SetLocalTestBusy(false);
        }
    }

    private async Task StopLocalTestAsync()
    {
        if (_isLocalTestBusy)
        {
            return;
        }

        SetLocalTestBusy(true);
        StartOperationProgress("Stopping the local API test host…");
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Render);
            await _localTestHostService.StopAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            DeveloperDiagnostics.LogException(
                "RestApiPublish",
                ex,
                "REST API local test stop failed from wizard.",
                new Dictionary<string, object?> { ["sourceFileName"] = Path.GetFileName(_request.SourceScriptPath) });
            ValidationText.Text = ex.Message;
        }
        finally
        {
            StopOperationProgress();
            SetLocalTestBusy(false);
        }
    }

    private void ApplyLocalTestStatus(ApiLocalTestHostStatus status)
    {
        _localTestHostStatusText = status.StatusMessage;
        BaseUrlBox.Text = status.BaseUrl?.ToString() ?? string.Empty;
        DiscoveryUrlBox.Text = status.BaseUrl is null ? string.Empty : new Uri(status.BaseUrl, "/api/endpoints").ToString();
        OpenApiUrlBox.Text = status.OpenApiUrl?.ToString() ?? string.Empty;
        SwaggerUrlBox.Text = status.SwaggerUrl?.ToString() ?? string.Empty;
        if (status.Logs.Count > 0 && string.IsNullOrWhiteSpace(LocalTestResponseBox.Text))
        {
            LocalTestResponseBox.Text = string.Join(Environment.NewLine, status.Logs);
        }

        StopTestButton.IsEnabled = !_isLocalTestBusy && status.State is ApiLocalTestHostState.Running or ApiLocalTestHostState.Starting;
        RestartTestButton.IsEnabled = !_isLocalTestBusy && status.State == ApiLocalTestHostState.Running;
        StartTestButton.IsEnabled = !_isLocalTestBusy && status.State != ApiLocalTestHostState.Running;
        OpenOpenApiButton.IsEnabled = !_isLocalTestBusy && status.State == ApiLocalTestHostState.Running && status.OpenApiUrl is not null;
        OpenViewerButton.IsEnabled = !_isLocalTestBusy && status.State == ApiLocalTestHostState.Running && status.SwaggerUrl is not null;
        RefreshLocalTestStatusText();
        UpdateLocalTestInvocationControls();
        RefreshLocalTestPreview();
    }

    private void ApplyLocalTestConsoleState(
        ApiLocalTestSessionState state,
        Guid sessionId,
        ApiLocalTestConsoleResponse? response)
    {
        if (state == ApiLocalTestSessionState.Connecting)
        {
            _activeConsoleSessionId = sessionId;
            EventRows.Clear();
            _selectedEventRow = null;
            LocalTestEventDetailsBox.Text = string.Empty;
        }
        else if (sessionId != Guid.Empty && sessionId != _activeConsoleSessionId)
        {
            return;
        }

        _localTestConsoleStatusText = state switch
        {
            ApiLocalTestSessionState.Connecting => "Test connecting...",
            ApiLocalTestSessionState.Running => "Test running; live events appear as they arrive.",
            ApiLocalTestSessionState.Canceling => "Test canceling...",
            ApiLocalTestSessionState.Completed => "Test completed.",
            ApiLocalTestSessionState.Failed => "Test failed.",
            ApiLocalTestSessionState.Canceled => "Test canceled; the console is ready to reuse.",
            _ => "Test idle."
        };

        if (response is not null)
        {
            ApplyLocalTestConsoleResponse(response, state);
        }

        RefreshLocalTestStatusText();
        UpdateLocalTestInvocationControls();
    }

    private void ApplyLocalTestConsoleResponse(ApiLocalTestConsoleResponse response, ApiLocalTestSessionState state)
    {
        var status = response.StatusCode is int code
            ? $"{code} {response.ReasonPhrase}".Trim()
            : "No HTTP status";
        var headers = response.Headers.Count == 0
            ? string.Empty
            : string.Join(Environment.NewLine, response.Headers.Select(header => $"{header.Key}: {header.Value}"));
        LocalTestResponseBox.Text = string.Join(
            Environment.NewLine,
            new[]
            {
                status,
                $"Endpoint: {response.EndpointUri}",
                $"Elapsed: {response.ElapsedMilliseconds} ms",
                string.IsNullOrWhiteSpace(headers) ? string.Empty : $"Headers:{Environment.NewLine}{headers}",
                string.IsNullOrWhiteSpace(response.Body) ? response.UserMessage : response.Body
            }.Where(line => !string.IsNullOrWhiteSpace(line)));
        LocalTestResponseSummaryText.Text = $"{state}: {response.UserMessage} | {response.ElapsedMilliseconds} ms";
        CopyResponseButton.IsEnabled = !string.IsNullOrWhiteSpace(LocalTestResponseBox.Text);
        ClearResultsButton.IsEnabled = EventRows.Count > 0 || !string.IsNullOrWhiteSpace(LocalTestResponseBox.Text);
    }

    private void RefreshLocalTestStatusText()
        => LocalTestStatusText.Text = $"Host: {_localTestHostStatusText} Test: {_localTestConsoleStatusText}";

    private void UpdateLocalTestInvocationControls()
    {
        var hostRunning = _localTestHostService.CurrentStatus.State == ApiLocalTestHostState.Running;
        var active = _localTestConsoleService.IsActive;
        ExecuteRequestButton.IsEnabled = !_isLocalTestBusy && hostRunning && !active && _selectedEndpointRow is not null;
        StopInvocationButton.IsEnabled = !_isLocalTestBusy && active && _localTestConsoleService.State != ApiLocalTestSessionState.Canceling;
        ClearResultsButton.IsEnabled = EventRows.Count > 0 || !string.IsNullOrWhiteSpace(LocalTestResponseBox.Text);
    }

    private void RefreshMetadataSummary()
    {
        var publishableCount = _metadata.Functions.Count(function => function.IsPublishable);
        var transportSummary = Endpoints
            .Where(endpoint => endpoint.IsEnabled)
            .GroupBy(endpoint => endpoint.Transport)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => $"{group.Count()} {group.Key}")
            .ToList();
        var transportText = transportSummary.Count == 0 ? "none" : string.Join(", ", transportSummary);
        EndpointSummaryText = $"{Endpoints.Count(endpoint => endpoint.IsEnabled)} enabled endpoint(s), {publishableCount} publishable function(s) detected. Transports: {transportText}.";
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EndpointSummaryText)));
    }

    private void SetLocalTestBusy(bool isBusy)
    {
        _isLocalTestBusy = isBusy;
        SaveButton.IsEnabled = !isBusy && !_isBuildPublishBusy;
        BackButton.IsEnabled = !isBusy && !_isBuildPublishBusy && Pages.SelectedIndex > 0;
        NextButton.IsEnabled = !isBusy && !_isBuildPublishBusy;
        GenerateProjectButton.IsEnabled = !isBusy && !_isBuildPublishBusy;
        BuildApiButton.IsEnabled = !isBusy && !_isBuildPublishBusy;
        PublishApiButton.IsEnabled = !isBusy && !_isBuildPublishBusy;
        TargetArchitectureBox.IsEnabled = !isBusy && !_isBuildPublishBusy;
        ApplyLocalTestStatus(_localTestHostService.CurrentStatus);
    }

    private void StartOperationProgress(string message)
    {
        _operationElapsedStopwatch = Stopwatch.StartNew();
        OperationProgressText.Text = message;
        OperationElapsedText.Text = "00:00";
        OperationProgressPanel.Visibility = Visibility.Visible;
        _operationElapsedTimer.Start();
    }

    private void OperationElapsedTimer_Tick(object? sender, EventArgs e)
    {
        if (_operationElapsedStopwatch is not { } stopwatch)
        {
            return;
        }

        var elapsed = stopwatch.Elapsed;
        OperationElapsedText.Text = $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
    }

    private void StopOperationProgress()
    {
        _operationElapsedTimer.Stop();
        _operationElapsedStopwatch?.Stop();
        _operationElapsedStopwatch = null;
        if (OperationProgressPanel is not null)
        {
            OperationProgressPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void LocalTestHostService_StatusChanged(object? sender, ApiLocalTestHostStatus status)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ApplyLocalTestStatus(status));
            return;
        }

        ApplyLocalTestStatus(status);
    }

    private void LocalTestConsoleService_StateChanged(object? sender, ApiLocalTestSessionChangedEventArgs args)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ApplyLocalTestConsoleState(args.State, args.SessionId, args.Response));
            return;
        }

        ApplyLocalTestConsoleState(args.State, args.SessionId, args.Response);
    }

    private void LocalTestConsoleService_EventReceived(object? sender, ApiLocalTestEventReceivedEventArgs args)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => AppendLocalTestEvent(args));
            return;
        }

        AppendLocalTestEvent(args);
    }

    private void AppendLocalTestEvent(ApiLocalTestEventReceivedEventArgs args)
    {
        if (args.SessionId != _activeConsoleSessionId)
        {
            return;
        }

        if (EventRows.Count >= _localTestConsoleService.EventBuffer.Capacity)
        {
            EventRows.RemoveAt(0);
        }

        EventRows.Add(args.Item);
        if (args.WasTrimmed)
        {
            _localTestConsoleStatusText = $"Test running; older events trimmed ({_localTestConsoleService.EventBuffer.TrimmedCount} total).";
            RefreshLocalTestStatusText();
        }

        UpdateLocalTestInvocationControls();
    }

    private void SectionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || SectionList.SelectedIndex < 0)
        {
            return;
        }

        Pages.SelectedIndex = SectionList.SelectedIndex;
        UpdateNavigation();
    }

    private void EndpointGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        PersistSelectedParameterRows();
        SelectEndpoint(EndpointGrid.SelectedItem as RestApiEndpointRow);
        if (!ReferenceEquals(LocalTestEndpointBox.SelectedItem, _selectedEndpointRow))
        {
            LocalTestEndpointBox.SelectedItem = _selectedEndpointRow;
        }
    }

    private void EndpointGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction != DataGridEditAction.Commit || e.Row.Item is not RestApiEndpointRow row)
        {
            if (e.Row.Item is RestApiEndpointRow canceledRow && IsAuthenticationColumn(e.Column))
            {
                canceledRow.EndAuthenticationEdit(commit: false);
                if (ReferenceEquals(_authenticationEditRow, canceledRow))
                {
                    _authenticationEditRow = null;
                }
            }
            return;
        }

        if (IsAuthenticationColumn(e.Column))
        {
            row.EndAuthenticationEdit(commit: true);
            if (ReferenceEquals(_authenticationEditRow, row))
            {
                _authenticationEditRow = null;
            }
        }
        else if (string.Equals(e.Column.Header?.ToString(), "Transport", StringComparison.Ordinal))
        {
            row.MarkTransportOverrideExplicit();
        }
    }

    private void EndpointGrid_BeginningEdit(object sender, DataGridBeginningEditEventArgs e)
    {
        if (e.Row.Item is not RestApiEndpointRow row || !IsAuthenticationColumn(e.Column))
        {
            return;
        }

        row.BeginAuthenticationEdit();
        _authenticationEditRow = row;
    }

    private static bool IsAuthenticationColumn(DataGridColumn column)
        => string.Equals(column.SortMemberPath, nameof(RestApiEndpointRow.RequiresAuthentication), StringComparison.Ordinal);

    private void LocalTestEndpointBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        PersistSelectedParameterRows();
        SelectEndpoint(LocalTestEndpointBox.SelectedItem as RestApiEndpointRow);
        if (!ReferenceEquals(EndpointGrid.SelectedItem, _selectedEndpointRow))
        {
            EndpointGrid.SelectedItem = _selectedEndpointRow;
        }
    }

    private void LocalTestEventGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedEventRow = LocalTestEventGrid.SelectedItem as ApiLocalTestEventRow;
        LocalTestEventDetailsBox.Text = _selectedEventRow is null
            ? string.Empty
            : string.Join(
                Environment.NewLine,
                new[]
                {
                    $"Sequence: {_selectedEventRow.Sequence}",
                    $"Event: {_selectedEventRow.EventKind}",
                    $"Stream: {_selectedEventRow.Stream}",
                    $"Timestamp: {_selectedEventRow.Timestamp:O}",
                    string.IsNullOrWhiteSpace(_selectedEventRow.TerminalStatus) ? string.Empty : $"Terminal: {_selectedEventRow.TerminalStatus}",
                    $"Value: {_selectedEventRow.Value}",
                    $"Normalized event JSON:{Environment.NewLine}{_selectedEventRow.SerializedJson}"
                }.Where(line => !string.IsNullOrWhiteSpace(line)));
        CopySelectedEventButton.IsEnabled = _selectedEventRow is not null;
    }

    private void NextButton_Click(object sender, RoutedEventArgs e)
    {
        if (Pages.SelectedIndex >= Pages.Items.Count - 1)
        {
            if (SaveConfiguration())
            {
                DialogResult = true;
            }

            return;
        }

        Pages.SelectedIndex++;
        SectionList.SelectedIndex = Pages.SelectedIndex;
        UpdateNavigation();
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        if (Pages.SelectedIndex <= 0)
        {
            return;
        }

        Pages.SelectedIndex--;
        SectionList.SelectedIndex = Pages.SelectedIndex;
        UpdateNavigation();
    }

    private void UpdateNavigation()
    {
        BackButton.IsEnabled = !_isLocalTestBusy && !_isBuildPublishBusy && Pages.SelectedIndex > 0;
        NextButton.IsEnabled = !_isLocalTestBusy && !_isBuildPublishBusy;
        NextButton.Content = Pages.SelectedIndex == Pages.Items.Count - 1 ? "Save and Close" : "Next";
    }

    private void SelectEndpoint(RestApiEndpointRow? row)
    {
        _selectedEndpointRow = row;
        EndpointParameterBindings.Clear();
        if (row is null)
        {
            SelectedEndpointParameterText = "Select an endpoint to review its parameter bindings.";
        }
        else
        {
            var function = _metadata.Functions.FirstOrDefault(function =>
                string.Equals(function.Name, row.FunctionName, StringComparison.OrdinalIgnoreCase));
            foreach (var binding in row.ParameterBindings)
            {
                var parameter = function?.Parameters.FirstOrDefault(parameter =>
                    string.Equals(parameter.Name, binding.PowerShellParameterName, StringComparison.OrdinalIgnoreCase));
                EndpointParameterBindings.Add(RestApiParameterBindingRow.FromConfiguration(binding, parameter));
            }

            SelectedEndpointParameterText = EndpointParameterBindings.Count == 0
                ? $"{row.FunctionName} has no configured parameter bindings."
                : $"{row.FunctionName} parameter bindings.";
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedEndpointParameterText)));
        RefreshLocalTestPreview();
    }

    private void PersistSelectedParameterRows()
    {
        if (_selectedEndpointRow is null)
        {
            return;
        }

        _selectedEndpointRow.ParameterBindings = EndpointParameterBindings.Select(row => row.ToConfiguration()).ToList();
    }

    private void RefreshLocalTestPreview()
    {
        if (TestRequestUrlBox is null || TestRequestBodyBox is null)
        {
            return;
        }

        if (!TryCreateLocalTestPreview(out var preview))
        {
            TestRequestUrlBox.Text = string.Empty;
            TestRequestBodyBox.Text = string.Empty;
            return;
        }

        TestRequestUrlBox.Text = preview.EndpointUri.ToString();
        TestRequestBodyBox.Text = preview.Payload ?? string.Empty;
    }

    private void ConfigurationEdited(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || !IsLoaded)
        {
            return;
        }

        if (ReferenceEquals(sender, SecurityModeBox))
        {
            SynchronizeEndpointAuthenticationForSelectedMode();
        }
        UpdateSecurityModeUi();
        RefreshMetadataSummary();
    }

    private void SynchronizeEndpointAuthenticationForSelectedMode()
    {
        if (_isInitializing || !IsLoaded || SecurityModeBox is null ||
            !TryReadSelectedSecurityMode(out var securityMode))
        {
            return;
        }

        // Materialize only endpoint/security state. Unrelated wizard validation must not
        // block immediate checkbox synchronization, and nothing is persisted here.
        _configuration.Security.Mode = securityMode;
        _configuration.Endpoints = Endpoints.Select(row => row.ToConfiguration()).ToList();
        var result = ApiAuthenticationIntentPolicy.Apply(_configuration);
        _legacyAuthenticationWarning |= result.LegacyEndpointsProtected.Count > 0;

        foreach (var row in Endpoints)
        {
            var effectiveEndpoint = _configuration.Endpoints.FirstOrDefault(endpoint =>
                string.Equals(endpoint.EndpointId, row.EndpointId, StringComparison.OrdinalIgnoreCase));
            if (effectiveEndpoint is not null)
            {
                row.SetProgrammaticAuthentication(effectiveEndpoint.RequiresAuthentication);
            }
        }
    }

    private void BrowseOutputDirectory_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose the generated REST API project folder",
            Multiselect = false
        };

        if (dialog.ShowDialog(this) == true)
        {
            OutputDirectoryBox.Text = dialog.FolderName;
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e) => SaveConfiguration();

    private async void GenerateProjectButton_Click(object sender, RoutedEventArgs e)
        => await RunBuildPublishOperationAsync("Generate Project", _buildPublishService.GenerateProjectAsync);

    private async void BuildApiButton_Click(object sender, RoutedEventArgs e)
        => await RunBuildPublishOperationAsync("Build API", _buildPublishService.BuildAsync);

    private async void PublishApiButton_Click(object sender, RoutedEventArgs e)
        => await RunBuildPublishOperationAsync("Publish API", _buildPublishService.PublishAsync);

    private async void StartTestButton_Click(object sender, RoutedEventArgs e)
        => await StartLocalTestAsync(restart: false);

    private async void RestartTestButton_Click(object sender, RoutedEventArgs e)
        => await StartLocalTestAsync(restart: true);

    private async void StopTestButton_Click(object sender, RoutedEventArgs e)
        => await StopLocalTestAsync();

    private void StopInvocationButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_localTestConsoleService.IsActive)
        {
            return;
        }

        DeveloperDiagnostics.LogUserAction(
            "RestApiPublish",
            "StopApiLocalTest",
            "Canceling the active API local test invocation.",
            new Dictionary<string, object?> { ["transport"] = _selectedEndpointRow?.Transport });
        _localTestConsoleService.Cancel();
    }

    private void CopySelectedEventButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedEventRow is null)
        {
            return;
        }

        CopyToClipboard(string.Join(Environment.NewLine, [$"{_selectedEventRow.EventKind} ({_selectedEventRow.Stream})", _selectedEventRow.Value, _selectedEventRow.SerializedJson]));
    }

    private void CopyAllEventsButton_Click(object sender, RoutedEventArgs e)
        => CopyToClipboard(string.Join(Environment.NewLine, EventRows.Select(row => $"{row.Sequence}\t{row.EventKind}\t{row.Stream}\t{row.Value}\t{row.Timestamp:O}\t{row.TerminalStatus}")));

    private void CopyResponseButton_Click(object sender, RoutedEventArgs e)
        => CopyToClipboard(LocalTestResponseBox.Text);

    private void ClearResultsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_localTestConsoleService.IsActive)
        {
            return;
        }

        _localTestConsoleService.ClearResults();
        EventRows.Clear();
        _selectedEventRow = null;
        LocalTestEventDetailsBox.Text = string.Empty;
        LocalTestResponseBox.Clear();
        LocalTestResponseSummaryText.Text = string.Empty;
        CopySelectedEventButton.IsEnabled = false;
        UpdateLocalTestInvocationControls();
    }

    private static void CopyToClipboard(string text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            System.Windows.Clipboard.SetText(text);
        }
    }

    private void OpenOpenApiButton_Click(object sender, RoutedEventArgs e)
        => OpenExternalUri(_localTestHostService.CurrentStatus.OpenApiUrl, "OpenAPI JSON");

    private void OpenViewerButton_Click(object sender, RoutedEventArgs e)
        => OpenExternalUri(_localTestHostService.CurrentStatus.SwaggerUrl, "OpenAPI Viewer");

    private void OpenPublishFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastBuildPublishOutputPath) || !Directory.Exists(_lastBuildPublishOutputPath))
        {
            RefreshBuildPublishStatus("The REST API output folder is not available yet.");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(_lastBuildPublishOutputPath) { UseShellExecute = true });
            DeveloperDiagnostics.LogUserAction(
                "RestApiPublish",
                "OpenRestApiPublishFolder",
                "Opening REST API build/publish output folder.",
                new Dictionary<string, object?> { ["outputDirectory"] = _lastBuildPublishOutputPath });
        }
        catch (Exception ex)
        {
            DeveloperDiagnostics.LogException(
                "RestApiPublish",
                ex,
                "REST API output folder could not be opened.",
                new Dictionary<string, object?> { ["outputDirectory"] = _lastBuildPublishOutputPath });
            RefreshBuildPublishStatus($"Output folder could not be opened: {ex.Message}");
        }
    }

    private async void ExecuteRequestButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isLocalTestBusy || _localTestConsoleService.IsActive || !TryCreateLocalTestPreview(out var preview))
        {
            return;
        }

        var headers = CreateLocalTestHeaders();
        var request = new ApiLocalTestRequest(
            preview.Transport,
            preview.EndpointUri,
            preview.Method,
            preview.Payload,
            headers,
            TimeSpan.FromSeconds(30));
        DeveloperDiagnostics.LogInfo(
            "RestApiPublish",
            "API local test request started from wizard.",
            new Dictionary<string, object?>
            {
                ["sourceFileName"] = Path.GetFileName(_request.SourceScriptPath),
                ["transport"] = preview.Transport.ToString(),
                ["endpointId"] = _selectedEndpointRow?.EndpointId,
                ["method"] = preview.Method.Method
            });

        await _localTestConsoleService.RunAsync(request).ConfigureAwait(true);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        CancelBuildPublishOperation();
        DialogResult = false;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e) => ContextHelp.ValidateWindowTopics(this);

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        _operationElapsedTimer.Stop();
        _operationElapsedTimer.Tick -= OperationElapsedTimer_Tick;
        _operationElapsedStopwatch?.Stop();
        _operationElapsedStopwatch = null;
        CancelBuildPublishOperation();
        _localTestConsoleService.Cancel();
        _localTestHostService.StatusChanged -= LocalTestHostService_StatusChanged;
        _localTestConsoleService.StateChanged -= LocalTestConsoleService_StateChanged;
        _localTestConsoleService.EventReceived -= LocalTestConsoleService_EventReceived;
        try
        {
            await _localTestConsoleService.DisposeAsync().ConfigureAwait(true);
            await _localTestHostService.DisposeAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            DeveloperDiagnostics.LogException("RestApiPublish", ex, "REST API local test host disposal failed while closing wizard.");
        }
    }

    private void Window_PreviewKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (e.Key == Key.F1)
        {
            e.Handled = true;
            ContextHelp.OpenForFocusedElement(this);
        }
    }

    private void OpenExternalUri(Uri? uri, string label)
    {
        if (uri is null)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
            DeveloperDiagnostics.LogInfo(
                "RestApiPublish",
                $"REST API {label} opened in the default browser.",
                new Dictionary<string, object?> { ["uri"] = uri.ToString() });
        }
        catch (Exception ex)
        {
            DeveloperDiagnostics.LogException(
                "RestApiPublish",
                ex,
                $"REST API {label} could not be opened.",
                new Dictionary<string, object?> { ["uri"] = uri.ToString() });
            ValidationText.Text = $"{label} could not be opened: {ex.Message}";
        }
    }

    private async Task RunBuildPublishOperationAsync(
        string actionName,
        Func<ApiBuildPublishRequest, CancellationToken, IProgress<ApiBuildPublishProgressUpdate>?, Task<ApiBuildPublishResult>> operation)
    {
        if (_isBuildPublishBusy || _isLocalTestBusy)
        {
            return;
        }

        if (!SaveConfiguration())
        {
            return;
        }

        var request = CreateBuildPublishRequest();
        var existingTargets = GetExistingReplacementTargets(actionName, request);
        if (existingTargets.Count > 0)
        {
            var details = string.Join(Environment.NewLine, existingTargets.Select(path => $"• {path}"));
            var message = $"This operation will replace the generated API project and/or its previously generated artifacts at:{Environment.NewLine}{details}{Environment.NewLine}{Environment.NewLine}" +
                          "Replacement proceeds only when ScriptDesk can verify that the generated contents are unchanged. Modified files, added files, and unowned destinations are preserved and cause the operation to stop. Continue?";
            if (System.Windows.MessageBox.Show(this, message, $"Confirm {actionName} Replacement", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning) != System.Windows.MessageBoxResult.Yes)
            {
                RefreshBuildPublishStatus($"{actionName} canceled. Existing output was not changed.");
                return;
            }
        }
        using var cancellation = new CancellationTokenSource();
        _buildPublishCancellation = cancellation;
        SetBuildPublishBusy(true);
        StartOperationProgress($"{actionName} is running…");
        RefreshBuildPublishStatus($"{actionName} started.");
        var progress = new Progress<ApiBuildPublishProgressUpdate>(update => RefreshBuildPublishStatus(update.StatusMessage));

        try
        {
            await Dispatcher.Yield(DispatcherPriority.Render);
            var result = await Task.Run(
                () => operation(request, cancellation.Token, progress),
                cancellation.Token).ConfigureAwait(true);
            ApplyBuildPublishResult(result, actionName);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            RefreshBuildPublishStatus($"{actionName} was cancelled.");
        }
        catch (Exception ex)
        {
            DeveloperDiagnostics.LogException(
                "RestApiPublish",
                ex,
                "REST API build/publish action failed from wizard.",
                new Dictionary<string, object?>
                {
                    ["actionName"] = actionName,
                    ["sourceFileName"] = Path.GetFileName(_request.SourceScriptPath)
                });
            RefreshBuildPublishStatus($"{actionName} failed: {DeveloperDiagnostics.SanitizePreview(ex.Message, 4096)}");
        }
        finally
        {
            if (ReferenceEquals(_buildPublishCancellation, cancellation))
            {
                _buildPublishCancellation = null;
            }

            StopOperationProgress();
            SetBuildPublishBusy(false);
        }
    }

    private ApiBuildPublishRequest CreateBuildPublishRequest()
    {
        var projectDirectory = EnsureBuildPublishProjectDirectory();
        return new ApiBuildPublishRequest(
            _request.SourceScriptPath,
            _configuration,
            projectDirectory,
            CreateProjectName(_configuration.Api.Title),
            ResolveSelectedTargetArchitecture(),
            overwriteExistingGeneratedProject: true);
    }

    private static IReadOnlyList<string> GetExistingReplacementTargets(string actionName, ApiBuildPublishRequest request)
    {
        var targets = new List<string>();
        if (Directory.Exists(request.ProjectDirectory))
            targets.Add(request.ProjectDirectory);
        if (string.Equals(actionName, "Generate Project", StringComparison.Ordinal))
            return targets;

        var architectures = request.TargetArchitecture == ApiPublishTargetArchitecture.Both
            ? new[] { ApiPublishTargetArchitecture.WinX64, ApiPublishTargetArchitecture.WinArm64 }
            : new[] { request.TargetArchitecture };
        foreach (var architecture in architectures)
        {
            var runtimeIdentifier = architecture == ApiPublishTargetArchitecture.WinArm64 ? "win-arm64" : "win-x64";
            var output = string.Equals(actionName, "Build API", StringComparison.Ordinal)
                ? Path.Combine(request.ProjectDirectory, "bin", "ScriptDeskBuild", runtimeIdentifier)
                : Path.Combine(string.IsNullOrWhiteSpace(request.PublishDirectory) ? Path.Combine(request.ProjectDirectory, "publish") : Path.GetFullPath(request.PublishDirectory), runtimeIdentifier);
            if (Directory.Exists(output) || File.Exists(output))
                targets.Add(output);
        }
        return targets;
    }

    private string EnsureBuildPublishProjectDirectory()
    {
        var configured = OutputDirectoryBox.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var projectName = CreateProjectName(string.IsNullOrWhiteSpace(ApiTitleBox.Text) ? _configuration.Api.Title : ApiTitleBox.Text);
        var defaultDirectory = Path.Combine(ApplicationBranding.LocalApplicationDataRoot, "RestApiProjects", projectName);
        OutputDirectoryBox.Text = defaultDirectory;
        return defaultDirectory;
    }

    private ApiPublishTargetArchitecture ResolveSelectedTargetArchitecture()
        => TargetArchitectureBox.SelectedValue is ApiPublishTargetArchitecture architecture
            ? architecture
            : ApiPublishTargetArchitecture.WinX64;

    private void ApplyBuildPublishResult(ApiBuildPublishResult result, string actionName)
    {
        GeneratedProjectPathBox.Text = result.ProjectDirectory ?? string.Empty;
        _lastBuildPublishOutputPath = result.OutputDirectory;
        BuildPublishOutputPathBox.Text = result.OutputDirectory;
        OpenPublishFolderButton.IsEnabled = !string.IsNullOrWhiteSpace(result.OutputDirectory) &&
                                            Directory.Exists(result.OutputDirectory);
        var summary = ApiBuildPublishPresentation.Format(result, actionName);
        RefreshBuildPublishStatus(summary);
        if (!result.Succeeded)
        {
            ValidationText.Text = summary;
        }
    }

    private void SetBuildPublishBusy(bool isBusy)
    {
        _isBuildPublishBusy = isBusy;
        SaveButton.IsEnabled = !_isLocalTestBusy && !isBusy;
        BackButton.IsEnabled = !_isLocalTestBusy && !isBusy && Pages.SelectedIndex > 0;
        NextButton.IsEnabled = !_isLocalTestBusy && !isBusy;
        GenerateProjectButton.IsEnabled = !_isLocalTestBusy && !isBusy;
        BuildApiButton.IsEnabled = !_isLocalTestBusy && !isBusy;
        PublishApiButton.IsEnabled = !_isLocalTestBusy && !isBusy;
        TargetArchitectureBox.IsEnabled = !_isLocalTestBusy && !isBusy;
        UpdateNavigation();
    }

    private void RefreshBuildPublishStatus(string status)
    {
        if (BuildPublishStatusText is not null)
        {
            BuildPublishStatusText.Text = status;
        }
    }

    private void CancelBuildPublishOperation()
    {
        try
        {
            _buildPublishCancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private bool TryCreateLocalTestPreview(out LocalApiTestPreview preview)
    {
        preview = new LocalApiTestPreview(ApiTransport.Rest, new Uri("http://127.0.0.1/"), HttpMethod.Get, null);
        var status = _localTestHostService.CurrentStatus;
        if (status.BaseUrl is null || _selectedEndpointRow is null)
        {
            return false;
        }

        var row = _selectedEndpointRow;
        var transport = Enum.TryParse<ApiTransport>(row.Transport, ignoreCase: true, out var parsedTransport)
            ? parsedTransport
            : ApiTransport.Rest;

        preview = transport switch
        {
            ApiTransport.WebSocket => CreateWebSocketLocalTestPreview(status.BaseUrl, row),
            ApiTransport.ServerSentEvents => CreateSseLocalTestPreview(status.BaseUrl, row),
            _ => CreateRestLocalTestPreview(status.BaseUrl, row)
        };
        return true;
    }

    private LocalApiTestPreview CreateRestLocalTestPreview(Uri baseUrl, RestApiEndpointRow row)
    {
        var method = string.Equals(row.Method, ApiHttpMethod.Post.ToString(), StringComparison.OrdinalIgnoreCase)
            ? HttpMethod.Post
            : HttpMethod.Get;
        var route = string.IsNullOrWhiteSpace(row.RouteTemplate) ? "/" : row.RouteTemplate;
        var query = LocalApiTestRequestBuilder.CreateQueryPairs(EndpointParameterBindings);
        var bodyValues = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        foreach (var parameter in EndpointParameterBindings)
        {
            if (parameter.Source == ApiParameterSource.ServerDefined)
            {
                continue;
            }

            var apiName = ResolveApiParameterName(parameter);
            var value = parameter.TestValue ?? string.Empty;
            if (parameter.Source == ApiParameterSource.Route)
            {
                route = route.Replace("{" + apiName + "}", Uri.EscapeDataString(value), StringComparison.OrdinalIgnoreCase);
            }
            else if (parameter.Source == ApiParameterSource.Body)
            {
                bodyValues[apiName] = ConvertTestValue(value, parameter.TypeName);
            }
        }

        var relative = route.StartsWith("/", StringComparison.Ordinal) ? route[1..] : route;
        if (query.Count > 0)
        {
            relative += "?" + string.Join("&", query);
        }

        var body = bodyValues.Count > 0
            ? JsonSerializer.Serialize(bodyValues, new JsonSerializerOptions { WriteIndented = true })
            : null;
        return new LocalApiTestPreview(ApiTransport.Rest, new Uri(baseUrl, relative), method, body);
    }

    private LocalApiTestPreview CreateSseLocalTestPreview(Uri baseUrl, RestApiEndpointRow row)
    {
        var relative = $"sse/{Uri.EscapeDataString(row.EndpointId)}";
        var query = LocalApiTestRequestBuilder.CreateQueryPairs(EndpointParameterBindings);
        if (query.Count > 0)
        {
            relative += "?" + string.Join("&", query);
        }

        return new LocalApiTestPreview(ApiTransport.ServerSentEvents, new Uri(baseUrl, relative), HttpMethod.Get, null);
    }

    private LocalApiTestPreview CreateWebSocketLocalTestPreview(Uri baseUrl, RestApiEndpointRow row)
    {
        var endpointUri = new UriBuilder(new Uri(baseUrl, $"ws/{Uri.EscapeDataString(row.EndpointId)}"))
        {
            Scheme = string.Equals(baseUrl.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ? "wss" : "ws"
        }.Uri;
        var parameters = EndpointParameterBindings
            .Where(parameter =>
                parameter.Source == ApiParameterSource.Body ||
                parameter.Source == ApiParameterSource.Query && LocalApiTestRequestBuilder.ShouldIncludeParameterValue(parameter))
            .ToDictionary(
                ResolveApiParameterName,
                parameter => ConvertTestValue(parameter.TestValue, parameter.TypeName),
                StringComparer.OrdinalIgnoreCase);
        var payload = JsonSerializer.Serialize(
            new
            {
                protocol = "ps7scriptdesk.websocket",
                protocolVersion = 1,
                type = "invoke",
                requestId = $"wizard-{Guid.NewGuid():N}",
                payload = new
                {
                    endpointId = row.EndpointId,
                    parameters,
                    clientMetadata = new Dictionary<string, object?>()
                }
            },
            new JsonSerializerOptions { WriteIndented = true });
        return new LocalApiTestPreview(ApiTransport.WebSocket, endpointUri, HttpMethod.Get, payload);
    }

    private Task ExecuteHttpLocalTestAsync(LocalApiTestPreview preview)
        => _localTestConsoleService.RunAsync(new ApiLocalTestRequest(
            preview.Transport,
            preview.EndpointUri,
            preview.Method,
            preview.Payload,
            CreateLocalTestHeaders(),
            TimeSpan.FromSeconds(30)));

    private Task ExecuteSseLocalTestAsync(LocalApiTestPreview preview)
        => ExecuteHttpLocalTestAsync(preview);

    private Task ExecuteWebSocketLocalTestAsync(LocalApiTestPreview preview)
        => ExecuteHttpLocalTestAsync(preview);

    private Dictionary<string, string> CreateLocalTestHeaders()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_configuration.Security.Mode == ApiSecurityMode.ApiKey &&
            _selectedEndpointRow?.RequiresAuthentication == true &&
            !string.IsNullOrWhiteSpace(LocalTestApiKeyBox.Password))
        {
            headers["X-API-Key"] = LocalTestApiKeyBox.Password;
        }

        foreach (var header in EndpointParameterBindings.Where(row =>
                     row.Source == ApiParameterSource.Header &&
                     !string.IsNullOrWhiteSpace(row.Name) &&
                     !string.IsNullOrWhiteSpace(row.TestValue)))
        {
            headers[header.Name] = header.TestValue;
        }

        return headers;
    }

    private static string ResolveApiParameterName(RestApiParameterBindingRow parameter)
        => LocalApiTestRequestBuilder.ResolveApiParameterName(parameter);

    private sealed record LocalApiTestPreview(
        ApiTransport Transport,
        Uri EndpointUri,
        HttpMethod Method,
        string? Payload);

    private static object? ConvertTestValue(string? value, string? typeName)
    {
        var text = value ?? string.Empty;
        var normalizedType = string.IsNullOrWhiteSpace(typeName) ? "string" : typeName.Trim();
        if ((string.Equals(normalizedType, "int", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(normalizedType, "int32", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(normalizedType, "System.Int32", StringComparison.OrdinalIgnoreCase)) &&
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
        {
            return integer;
        }

        if ((string.Equals(normalizedType, "bool", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(normalizedType, "boolean", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(normalizedType, "System.Boolean", StringComparison.OrdinalIgnoreCase)) &&
            bool.TryParse(text, out var boolean))
        {
            return boolean;
        }

        return text;
    }

    private static void EnsureInitialPageSelection(System.Windows.Controls.TabControl pages, System.Windows.Controls.ListBox sectionList)
    {
        var pageIndex = ResolveInitialPageIndex(pages.SelectedIndex, pages.Items.Count);
        if (pageIndex >= 0)
        {
            pages.SelectedIndex = pageIndex;
            sectionList.SelectedIndex = pageIndex;
        }
    }

    private static bool TryReadPositiveInt(WpfTextBox textBox, string label, out int value)
    {
        if (int.TryParse(textBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value > 0)
        {
            return true;
        }

        value = 0;
        textBox.Focus();
        var window = Window.GetWindow(textBox) as RestApiPublishWizardWindow;
        if (window is not null)
        {
            window.ValidationText.Text = $"{label} must be a positive whole number.";
        }

        return false;
    }

    private static string NormalizeRoutePrefix(string value)
    {
        var trimmed = string.IsNullOrWhiteSpace(value) ? "/api" : value.Trim();
        return "/" + trimmed.Trim('/');
    }

    private static string CreateProjectName(string title)
    {
        var cleaned = new string((string.IsNullOrWhiteSpace(title) ? "PowerShellApi" : title)
            .Where(character => char.IsLetterOrDigit(character))
            .ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "PowerShellApi" : cleaned;
    }

    private void LoadSecurityModeOptions(ApiSecurityMode currentMode)
    {
        SecurityModeBox.ItemsSource = CreateRestV1SecurityModeOptions(currentMode);
        SecurityModeBox.SelectedValue = currentMode;
        if (SecurityModeBox.SelectedItem is null)
        {
            SecurityModeBox.SelectedValue = ApiSecurityMode.LocalTestNoAuthentication;
        }
    }

    private void UpdateSecurityModeUi()
    {
        if (SecurityModeBox is null)
        {
            return;
        }

        var mode = TryReadSelectedSecurityMode(out var selectedMode)
            ? selectedMode
            : ApiSecurityMode.LocalTestNoAuthentication;
        var state = CreateSecurityModeUiState(mode);
        var apiKeyVisibility = state.ShowApiKeyControls ? Visibility.Visible : Visibility.Collapsed;
        ApiKeyEnvironmentVariableLabel.Visibility = apiKeyVisibility;
        ApiKeyEnvironmentVariableBox.Visibility = apiKeyVisibility;
        ApiKeyEnvironmentVariableBox.IsEnabled = state.ShowApiKeyControls;
        PublishedOpenApiAuthBox.Visibility = apiKeyVisibility;
        PublishedOpenApiAuthBox.IsEnabled = state.ShowApiKeyControls;
        LocalTestApiKeyLabel.Visibility = apiKeyVisibility;
        LocalTestApiKeyBox.Visibility = apiKeyVisibility;
        LocalTestApiKeyBox.IsEnabled = state.ShowApiKeyControls;

        AllowNoAuthBox.Visibility = state.ShowLocalNoAuthControls ? Visibility.Visible : Visibility.Collapsed;
        AllowNoAuthBox.IsEnabled = state.ShowLocalNoAuthControls;
        UnsupportedSecurityModeText.Visibility = state.ShowUnsupportedModeMessage ? Visibility.Visible : Visibility.Collapsed;
        UnsupportedSecurityModeText.Text = state.UnsupportedModeText;
        UpdateSecurityModeGuidance(mode);
        if (state.ShowUnsupportedModeMessage)
        {
            ValidationText.Text = $"API042: {state.UnsupportedModeText}";
        }
        else if (ValidationText.Text.StartsWith("API042:", StringComparison.Ordinal))
        {
            ValidationText.Text = string.Empty;
        }
    }

    private void UpdateSecurityModeGuidance(ApiSecurityMode mode)
    {
        SecurityGuidanceText.Text = CreateSecurityModeUiState(mode).GuidanceText;
        if (_legacyAuthenticationWarning)
        {
            SecurityGuidanceText.Text += " Legacy endpoints with unknown authentication intent were protected. Review these endpoints before saving.";
        }
    }

    private bool TryReadSelectedSecurityMode(out ApiSecurityMode mode)
    {
        if (SecurityModeBox.SelectedItem is RestApiSecurityModeOption option)
        {
            mode = option.Mode;
            return true;
        }

        if (SecurityModeBox.SelectedValue is ApiSecurityMode selectedMode)
        {
            mode = selectedMode;
            return true;
        }

        mode = default;
        return false;
    }

    private static string CreateUnsupportedSecurityModeMessage(ApiSecurityMode mode)
        => $"{GetSecurityModeDisplayName(mode)} authentication is not available in REST V1. Choose Local test only or API key before saving or publishing.";

    private static string GetSecurityModeDisplayName(ApiSecurityMode mode)
        => mode switch
        {
            ApiSecurityMode.LocalTestNoAuthentication => "Local test only, no authentication",
            ApiSecurityMode.ApiKey => "API key",
            ApiSecurityMode.JwtBearer => "JWT bearer",
            ApiSecurityMode.WindowsAuthentication => "Windows authentication",
            _ => mode.ToString()
        };
}

public sealed record RestApiSecurityModeOption(ApiSecurityMode Mode, string DisplayName, bool IsSelectable, string HelpText = "")
{
    public override string ToString() => DisplayName;
}

public sealed record ApiPublishTargetArchitectureOption(ApiPublishTargetArchitecture Architecture, string DisplayName, string HelpText = "")
{
    public override string ToString() => DisplayName;
}

public sealed record RestApiSecurityModeUiState(
    bool ShowApiKeyControls,
    bool ShowLocalNoAuthControls,
    bool ShowUnsupportedModeMessage,
    string GuidanceText,
    string UnsupportedModeText);

public sealed class RestApiParameterBindingRow
{
    private ApiParameterBindingConfiguration? _sourceBinding;
    public string PowerShellParameterName { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public ApiParameterSource Source { get; set; } = ApiParameterSource.Query;
    public ApiRequiredBehavior Required { get; set; } = ApiRequiredBehavior.InheritFromPowerShell;
    public string TypeName { get; set; } = string.Empty;
    public string ValidationSummary { get; set; } = string.Empty;
    public string TestValue { get; set; } = string.Empty;
    public ApiServerDefinedValue? ServerValue { get; set; }
    public bool IsSecretSensitive { get; set; }
    public ApiArrayBindingBehavior ArrayBinding { get; set; } = ApiArrayBindingBehavior.RepeatedValues;

    public static RestApiParameterBindingRow FromConfiguration(
        ApiParameterBindingConfiguration binding,
        ApiParameterMetadata? metadata)
        => new()
        {
            _sourceBinding = ApiPublishConfigurationCopy.Clone(binding),
            PowerShellParameterName = binding.PowerShellParameterName,
            Name = binding.Name,
            Source = binding.Source,
            Required = binding.Required,
            TypeName = string.IsNullOrWhiteSpace(binding.TypeName)
                ? metadata?.DeclaredTypeName ?? (metadata?.IsSwitch == true ? "bool" : "string")
                : binding.TypeName,
            ValidationSummary = BuildValidationSummary(metadata),
            ServerValue = binding.ServerValue is null ? null : new ApiServerDefinedValue { Kind = binding.ServerValue.Kind, Value = binding.ServerValue.Value },
            IsSecretSensitive = binding.IsSecretSensitive,
            ArrayBinding = binding.ArrayBinding
        };

    public ApiParameterBindingConfiguration ToConfiguration()
    {
        var binding = _sourceBinding is null
            ? new ApiParameterBindingConfiguration()
            : ApiPublishConfigurationCopy.Clone(_sourceBinding);
        binding.PowerShellParameterName = PowerShellParameterName;
        binding.Source = Source;
        binding.Name = Name;
        binding.Required = Required;
        binding.ServerValue = ServerValue is null ? null : new ApiServerDefinedValue { Kind = ServerValue.Kind, Value = ServerValue.Value };
        binding.IsSecretSensitive = IsSecretSensitive;
        binding.ArrayBinding = ArrayBinding;
        binding.TypeName = TypeName;
        return binding;
    }

    private static string BuildValidationSummary(ApiParameterMetadata? metadata)
    {
        if (metadata is null)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        if (metadata.MandatoryState == ApiParameterMandatoryState.Mandatory)
        {
            parts.Add("Mandatory");
        }

        if (metadata.ValidationAttributes.Count > 0)
        {
            parts.AddRange(metadata.ValidationAttributes.Select(attribute => attribute.Name));
        }

        return string.Join(", ", parts);
    }
}

public sealed class RestApiEndpointRow : INotifyPropertyChanged
{
    private bool _requiresAuthentication;
    private bool _authenticationEditActive;
    private bool _authenticationValueBeforeEdit;
    private bool? _authenticationIntentBeforeEdit;
    private ApiEndpointConfiguration? _sourceEndpoint;
    private bool _transportOverrideExplicitlyEdited;

    public bool IsEnabled { get; set; }
    public string EndpointId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string FunctionName { get; set; } = string.Empty;
    public string Transport { get; set; } = ApiTransport.Rest.ToString();
    public ApiTransport? TransportOverride { get; set; }
    public string Method { get; set; } = ApiHttpMethod.Get.ToString();
    public string RouteTemplate { get; set; } = string.Empty;
    public string OperationId { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool RequiresAuthentication
    {
        get => _requiresAuthentication;
        set
        {
            if (_requiresAuthentication == value)
            {
                return;
            }

            _requiresAuthentication = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RequiresAuthentication)));
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    public bool? AuthenticationRequirementIsDefaulted { get; set; }
    public string ConsumesContentType { get; set; } = "application/json";
    public string ProducesContentType { get; set; } = "application/json";
    public int SuccessStatusCode { get; set; } = 200;
    public List<string> Tags { get; set; } = new();
    public bool IncludeInOpenApi { get; set; } = true;
    public TimeSpan? TimeoutOverride { get; set; }
    public string AuthorizationPolicy { get; set; } = string.Empty;
    public ApiResponseBehavior Response { get; set; } = new();
    public List<ApiParameterBindingConfiguration> ParameterBindings { get; set; } = new();

    public void MarkAuthenticationPreferenceExplicit() => AuthenticationRequirementIsDefaulted = false;
    public void SetProgrammaticAuthentication(bool value) => RequiresAuthentication = value;
    public void BeginAuthenticationEdit()
    {
        _authenticationValueBeforeEdit = RequiresAuthentication;
        _authenticationIntentBeforeEdit = AuthenticationRequirementIsDefaulted;
        _authenticationEditActive = true;
    }

    public void EndAuthenticationEdit(bool commit)
    {
        if (!_authenticationEditActive)
        {
            return;
        }

        if (!commit)
        {
            RequiresAuthentication = _authenticationValueBeforeEdit;
            AuthenticationRequirementIsDefaulted = _authenticationIntentBeforeEdit;
        }
        else if (RequiresAuthentication != _authenticationValueBeforeEdit)
        {
            MarkAuthenticationPreferenceExplicit();
        }

        _authenticationEditActive = false;
    }
    public void MarkTransportOverrideExplicit() => _transportOverrideExplicitlyEdited = true;

    public static RestApiEndpointRow FromConfiguration(ApiEndpointConfiguration endpoint, ApiTransport defaultTransport)
        => new()
        {
            _sourceEndpoint = ApiPublishConfigurationCopy.Clone(endpoint),
            IsEnabled = endpoint.IsEnabled,
            EndpointId = endpoint.EndpointId,
            DisplayName = endpoint.DisplayName,
            FunctionName = endpoint.PowerShellFunctionName,
            Transport = (endpoint.Transport ?? defaultTransport).ToString(),
            TransportOverride = endpoint.Transport,
            Method = endpoint.Rest.Method.ToString(),
            RouteTemplate = endpoint.Rest.RouteTemplate,
            OperationId = endpoint.Rest.OperationId,
            Description = endpoint.Description,
            RequiresAuthentication = endpoint.RequiresAuthentication,
            AuthenticationRequirementIsDefaulted = endpoint.AuthenticationRequirementIsDefaulted,
            ConsumesContentType = endpoint.Rest.ConsumesContentType,
            ProducesContentType = endpoint.Rest.ProducesContentType,
            SuccessStatusCode = endpoint.Rest.SuccessStatusCode,
            Tags = endpoint.Rest.Tags.ToList(),
            IncludeInOpenApi = endpoint.Rest.IncludeInOpenApi,
            TimeoutOverride = endpoint.TimeoutOverride,
            AuthorizationPolicy = endpoint.AuthorizationPolicy,
            Response = new ApiResponseBehavior
            {
                ReturnBareJsonResult = endpoint.Response.ReturnBareJsonResult,
                NoOutputBehavior = endpoint.Response.NoOutputBehavior,
                IncludeWarningStreamInLocalTest = endpoint.Response.IncludeWarningStreamInLocalTest,
                TreatNonTerminatingErrorsAsFailure = endpoint.Response.TreatNonTerminatingErrorsAsFailure
            },
            ParameterBindings = endpoint.ParameterBindings.Select(ApiPublishConfigurationCopy.Clone).ToList()
        };

    public ApiEndpointConfiguration ToConfiguration()
    {
        var method = Enum.TryParse<ApiHttpMethod>(Method, ignoreCase: true, out var parsedMethod)
            ? parsedMethod
            : ApiHttpMethod.Get;
        var transport = Enum.TryParse<ApiTransport>(Transport, ignoreCase: true, out var parsedTransport)
            ? parsedTransport
            : ApiTransport.Rest;
        var endpoint = _sourceEndpoint is null
            ? new ApiEndpointConfiguration()
            : ApiPublishConfigurationCopy.Clone(_sourceEndpoint);
        endpoint.EndpointId = string.IsNullOrWhiteSpace(EndpointId) ? ApiEndpointConfiguration.CreateStableEndpointId(FunctionName) : EndpointId;
        endpoint.IsEnabled = IsEnabled;
        endpoint.Transport = _transportOverrideExplicitlyEdited ? transport : TransportOverride;
        endpoint.PowerShellFunctionName = FunctionName;
        endpoint.DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? FunctionName : DisplayName;
        endpoint.Description = Description;
        endpoint.RequiresAuthentication = RequiresAuthentication;
        endpoint.AuthenticationRequirementIsDefaulted = AuthenticationRequirementIsDefaulted;
        endpoint.TimeoutOverride = TimeoutOverride;
        endpoint.AuthorizationPolicy = AuthorizationPolicy;
        endpoint.Response = new ApiResponseBehavior
        {
            ReturnBareJsonResult = Response.ReturnBareJsonResult,
            NoOutputBehavior = Response.NoOutputBehavior,
            IncludeWarningStreamInLocalTest = Response.IncludeWarningStreamInLocalTest,
            TreatNonTerminatingErrorsAsFailure = Response.TreatNonTerminatingErrorsAsFailure
        };
        endpoint.Rest.Method = method;
        endpoint.Rest.RouteTemplate = RouteTemplate;
        endpoint.Rest.OperationId = string.IsNullOrWhiteSpace(OperationId) ? FunctionName : OperationId;
        endpoint.Rest.ConsumesContentType = ConsumesContentType;
        endpoint.Rest.ProducesContentType = ProducesContentType;
        endpoint.Rest.SuccessStatusCode = SuccessStatusCode;
        endpoint.Rest.Tags = Tags.ToList();
        endpoint.Rest.IncludeInOpenApi = IncludeInOpenApi;
        endpoint.ParameterBindings = ParameterBindings.Select(binding =>
        {
            var copy = ApiPublishConfigurationCopy.Clone(binding);
            if (binding.ServerValue is not null)
            {
                copy.ServerValue = new ApiServerDefinedValue { Kind = binding.ServerValue.Kind, Value = binding.ServerValue.Value };
            }
            return copy;
        }).ToList();
        return endpoint;
    }
}
