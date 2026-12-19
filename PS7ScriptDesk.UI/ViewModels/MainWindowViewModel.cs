using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
// System.Windows.Threading removed — DispatcherTimer not available in UI project (no WPF ref).
using PS7ScriptDesk.Application.Utilities;
using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.UI.Commands;

namespace PS7ScriptDesk.UI.ViewModels
{
    public partial class MainWindowViewModel : INotifyPropertyChanged, IDisposable
    {
        private const int MaximumRecentFiles = 10;
        private const string GitDiagnosticsDocumentTitle = "Git Diagnostics.txt";
        private readonly IFileDocumentService _fileDocumentService;
        private readonly IRuntimeService _runtimeService;
        private readonly ILiveConsoleService _liveConsoleService;
        private readonly IAuthoritativePsesExecutionTargetSource? _psesExecutionTargetSource;
        private PsesExecutionTargetInfo _psesExecutionTarget = PsesExecutionTargetInfo.Local;
        private readonly IPowerShellRuntimeSessionCoordinator? _runtimeSessionCoordinator;
        private readonly IWorkspaceFolderService _workspaceFolderService;
        private readonly IGitService? _gitService;
        private readonly IGitSetupPromptService? _gitSetupPromptService;
        private readonly IGitWorkspaceCoordinator? _gitWorkspaceCoordinator;
        private readonly IUserPromptService _userPromptService;
        private readonly IExeExportService _exeExportService;
        private readonly IDocumentRecoveryService _documentRecoveryService;
        private readonly IExeExportWizardService? _exeExportWizardService;
        private readonly IRestApiPublishWizardService? _restApiPublishWizardService;
        private readonly IEditorExecutionAdapter? _editorExecutionAdapter;
        private readonly IEditorExecutionCoordinator? _executionCoordinator;
        private readonly IInteractiveTerminalCoordinator _interactiveTerminalCoordinator;
        private readonly TerminalOutputMultiplexer _terminalOutputMultiplexer;
        private SynchronizationContext? _uiSynchronizationContext;
        private int _uiThreadId;
        private readonly SemaphoreSlim _consoleSessionGate = new(1, 1);
        private readonly SemaphoreSlim _consoleRecoveryGate = new(1, 1);
        private readonly TerminalFocusRestorePolicy _terminalFocusRestorePolicy = new();
        private readonly TerminalRecoveryCircuitBreaker _terminalRecoveryCircuitBreaker = new();
        private CancellationTokenSource? _runtimeLaunchVerificationCancellationTokenSource;
        private int _runtimeLaunchVerificationGeneration;
        private long _terminalInputOperationSequence;
        private bool _runtimeLaunchVerificationWarningShown;
        private bool _runtimeReplacementPromptShown;
        private CancellationTokenSource? _structuredExecutionCancellation;
        private Guid? _activeStructuredExecutionRequestId;
        private Guid? _structuredInterruptRequestId;
        private Guid? _activeCoordinatorExecutionRequestId;
        private Guid? _activeInternalTerminalCommandRequestId;
        private int _remoteClearInProgress;
        private int _activeInternalTerminalCommandGeneration;
        private int? _activeInternalTerminalCommandProcessId;
        private readonly IStructuredPromptReadinessSource? _structuredPromptReadinessSource;
        private readonly object _deferredStructuredPromptSync = new();
        private DeferredStructuredPromptObservation? _deferredStructuredPromptObservation;
        private DeferredStructuredPromptObservation? _completedStructuredPromptAwaitingObservation;
        private int _structuredPromptReconciliationInvalidated;
        private Guid? _nativeSelectionPromptRequestId;

        private readonly RelayCommand _runCommand;
        private readonly RelayCommand _stopCommand;
        private readonly RelayCommand _refreshRuntimesCommand;
        private readonly RelayCommand _sendConsoleCommand;
        private readonly RelayCommand _restartConsoleCommand;
        private readonly RelayCommand _exportAsExeCommand;
        private readonly RelayCommand _publishRestApiCommand;
        private readonly RelayCommand _closeAllTabsCommand;
        private readonly RelayCommand _zoomInCommand;
        private readonly RelayCommand _zoomOutCommand;
        private readonly RelayCommand _resetZoomCommand;
        private readonly RelayCommand _increaseUiScaleCommand;
        private readonly RelayCommand _decreaseUiScaleCommand;
        private readonly RelayCommand _resetUiScaleCommand;
        private readonly RelayCommand _setUiScaleCommand;
        private readonly RelayCommand _refreshGitStatusCommand;
        private readonly RelayCommand _openRepositoryFolderCommand;
        private readonly RelayCommand _gitDiagnosticsCommand;
        private readonly RelayCommand _stageFileCommand;
        private readonly RelayCommand _stageAllCommand;
        private readonly RelayCommand _unstageFileCommand;
        private readonly RelayCommand _unstageAllCommand;
        private readonly RelayCommand _discardFileCommand;
        private readonly RelayCommand _commitCommand;
        private readonly RelayCommand _syncCommand;
        private readonly RelayCommand _fetchCommand;
        private readonly RelayCommand _pullCommand;
        private readonly RelayCommand _pushCommand;
        private readonly RelayCommand _showHistoryCommand;
        private readonly RelayCommand _cloneRepositoryCommand;
        private readonly AsyncRelayCommand _initializeRepositoryCommand;
        private readonly IUiScaleService _uiScaleService;
        private readonly SemaphoreSlim _gitMutationGate = new(1, 1);
        private readonly Dictionary<DiffTabViewModel, CancellationTokenSource> _diffRefreshCancellations = new();
        private readonly Dictionary<DiffTabViewModel, int> _diffRefreshGenerations = new();
        private readonly Dictionary<GitHistoryTabViewModel, CancellationTokenSource> _historyRefreshCancellations = new();
        private readonly Dictionary<GitHistoryTabViewModel, int> _historyRefreshGenerations = new();

        private readonly string _applicationVersionText;

        private string _runtimeText;
        private string _statusText;
        private string _sessionRestoreNoticeText = string.Empty;
        private string _sessionRestoreNoticeToolTip = string.Empty;
        private bool _hasSessionRestoreNotice;
        private string _terminalDisplayText;
        private string _applicationActivityText = string.Empty;
        private string _debuggerOutputText = string.Empty;
        private Func<Guid, Func<CancellationToken, Task<bool>>, Task>? _clearNativeRemoteSink;
        private Action?         _clearTerminalSink;
        private Action?         _focusTerminalSink;
        private Action<string>?  _terminalWarmStartRequestSink;
        private Action?         _normalizeTerminalInteractiveStateSink;
        private Action?         _reconcileAuthoritativeClearSink;
        private Func<int, CancellationToken, Task<TerminalFocusRestoreResult>>? _restoreTerminalFocusSink;
        private Func<bool>?     _isTerminalFocusedSink;
        private Func<TerminalFocusRestoreReadiness>? _terminalFocusRestoreReadinessSink;
        private Action<int>?    _beginTerminalOutputGenerationSink;
        private Action<int>?    _invalidateTerminalOutputGenerationSink;
        private TerminalFocusRestoreIntent _preparedTerminalFocusIntent;
        private int _currentTerminalGeneration;
        private int _terminalInputRejectionEpisode;
        private int _resetConsoleInProgress;
        private readonly object _deferredResetPromptSync = new();
        private DeferredResetPromptObservation? _deferredResetPromptObservation;
        private bool _isDebugSessionActive;
        private string _workspaceText;
        private string _workspaceFilterText = string.Empty;
        private string _consoleCommandText = string.Empty;
        private string _consoleSessionText = "ConPTY terminal: not started";
        private string _consolePromptText = "PS >";
        private string? _currentWorkspaceFolderPath;
        private EditorTabViewModel? _selectedTab;
        private RuntimeItemViewModel? _selectedRuntimeItem;
        private RuntimeItemViewModel? _preferredRuntimeItem;
        private readonly PowerShellRuntimeInfo? _startupRuntimeInfo;
        private bool _startupRuntimeSeeded;
        private WorkspaceTreeItemViewModel? _selectedWorkspaceItem;
        private bool _isExplorerVisible = true;
        private bool _isRuntimeDiscoveryInProgress;
        private bool _isWorkspaceLoading;
        private bool _isExecutionRunning;
        private string? _lastRunAvailabilityDiagnosticSignature;
        private bool _isStopInProgress;

        private sealed record DeferredResetPromptObservation(
            int Generation,
            string Path,
            Guid RuntimeSessionId,
            long? RuntimeGeneration,
            int ProcessId);
        private sealed record DeferredStructuredPromptObservation(
            Guid RequestId,
            int TerminalGeneration,
            string Path,
            Guid RuntimeSessionId,
            long? RuntimeGeneration,
            int ProcessId);
        private sealed record DeferredDebuggerPromptObservation(
            Guid DebugSessionId,
            int TerminalGeneration,
            string Path,
            Guid RuntimeSessionId,
            long? RuntimeGeneration,
            int? ProcessId);
        private readonly object _deferredDebuggerPromptSync = new();
        private Guid _activeDebuggerPromptSessionId;
        private DeferredDebuggerPromptObservation? _deferredDebuggerPromptObservation;
        private bool _isExeExportInProgress;
        private bool _isRestApiWizardOpen;
        private readonly List<string> _recentFilePaths = new();
        private readonly Dictionary<string, PendingRecoveryWrite> _pendingRecoveryWrites = new(StringComparer.Ordinal);
        private readonly IReadOnlyList<DocumentRecoveryCandidate> _startupRecoveryCandidates;
        private bool _startupRecoveryProcessed;
        private readonly object _pendingRecoveryWritesSync = new();
        private int _disposeStarted;
        private string? _selectedRuntimeExecutablePathToRestore;
        private string? _selectedTabFilePathToRestore;
        private int _untitledCounter = 1;

        // Command history for the console input box (4A).
        private readonly List<string> _commandHistory = new();
        private int _commandHistoryIndex = -1;

        // Execution progress timer (4C).
        private System.Timers.Timer? _progressTimer;
        private System.Diagnostics.Stopwatch? _executionStopwatch;
        private string _executionProgressText = string.Empty;

        // Editor zoom level (2B) — font size in points.
        private double _editorZoomLevel = 13.0;

        // Active theme name (5B).
        private string _currentThemeName = "Dark";

        // Editor highlight/selection color preferences.
        private string? _editorSelectionBackgroundHex;
        private string? _editorCurrentLineBackgroundHex;
        private bool _forceHighContrastSelectedText = true;
        private int _workspaceFileCount;
        private int _workspaceFolderCount;
        private int _workspaceReloadGeneration;
        private int _workspaceFilterGeneration;
        private CancellationTokenSource? _workspaceFilterDelayCancellationTokenSource;
        private CancellationTokenSource? _workspaceReloadCancellationTokenSource;
        private CancellationTokenSource? _gitRefreshCancellationTokenSource;
        private int _gitRefreshGeneration;
        private IReadOnlyList<WorkspaceItem> _workspaceAllItems = Array.Empty<WorkspaceItem>();
        private ObservableCollection<WorkspaceTreeItemViewModel> _workspaceItems = new();
        private IReadOnlyList<string> _workspaceWarnings = Array.Empty<string>();
        private GitRepositoryState? _gitRepositoryState;
        private GitBranchState? _gitBranchState;
        private bool _isGitRefreshInProgress;
        private bool _isGitMutationInProgress;
        private string _gitStatusText = "Git: checking availability...";
        private string _commitMessage = string.Empty;
        private bool _isRemoteOperationInProgress;
        private bool _syncStatusOwner;
        private bool _syncChildFailed;
        private GitOperationKind _currentGitOperation;
        public SourceControlViewModel SourceControl { get; }
        public GitBranchState? GitBranchState => _gitBranchState;
        public IGitWorkspaceCoordinator? GitWorkspaceCoordinator => _gitWorkspaceCoordinator;

        public MainWindowViewModel(
            IWorkspaceService workspaceService,
            IRuntimeService runtimeService,
            IFileDocumentService fileDocumentService,
            IWorkspaceFolderService workspaceFolderService,
            IUserPromptService userPromptService,
            ILiveConsoleService liveConsoleService,
            IExeExportService exeExportService,
            ApplicationSettings? initialSettings = null,
            PowerShellRuntimeInfo? startupRuntimeInfo = null,
            IExeExportWizardService? exeExportWizardService = null,
            IRestApiPublishWizardService? restApiPublishWizardService = null,
            IUiScaleService? uiScaleService = null,
            IDocumentRecoveryService? documentRecoveryService = null,
            IEditorExecutionAdapter? editorExecutionAdapter = null,
            EditorExecutionFeatureGate? editorExecutionFeatureGate = null,
            IInteractiveTerminalCoordinator? interactiveTerminalCoordinator = null,
            TerminalOutputMultiplexer? terminalOutputMultiplexer = null,
            IGitService? gitService = null,
            IGitSetupPromptService? gitSetupPromptService = null,
            IGitWorkspaceCoordinator? gitWorkspaceCoordinator = null,
            IEditorExecutionCoordinator? executionCoordinator = null,
            IPowerShellRuntimeSessionCoordinator? runtimeSessionCoordinator = null)

        {
            TerminalStartupTrace.Write("MAINWINDOW_VIEWMODEL_CONSTRUCTOR_ENTER", $"viewModelId={GetHashCode():X8}; liveConsoleServiceId={liveConsoleService.GetHashCode():X8}");
            StartupLifecycleTrace.Write("MainWindowViewModel.Constructor", "ENTER", $"terminalServiceId={liveConsoleService.GetHashCode():X8}; gitServiceId={gitService?.GetHashCode().ToString("X8") ?? "(none)"}");
            _fileDocumentService = fileDocumentService;
            _runtimeService = runtimeService;
            _workspaceFolderService = workspaceFolderService;
            _gitService = gitService;
            _gitSetupPromptService = gitSetupPromptService;
            _gitWorkspaceCoordinator = gitWorkspaceCoordinator ?? (gitService is null ? null : new GitWorkspaceCoordinator(gitService));
            if (_gitWorkspaceCoordinator is not null)
                _gitWorkspaceCoordinator.RefreshRequested += GitWorkspaceCoordinator_RefreshRequested;
            _userPromptService = userPromptService;
            _liveConsoleService = liveConsoleService;
            _psesExecutionTargetSource = liveConsoleService as IAuthoritativePsesExecutionTargetSource;
            if (_psesExecutionTargetSource is not null)
            {
                _psesExecutionTarget = _psesExecutionTargetSource.CurrentExecutionTarget;
                _psesExecutionTargetSource.ExecutionTargetChanged += OnPsesExecutionTargetChanged;
            }
            _structuredPromptReadinessSource = liveConsoleService as IStructuredPromptReadinessSource;
            _runtimeSessionCoordinator = runtimeSessionCoordinator;
            _exeExportService = exeExportService;
            _documentRecoveryService = documentRecoveryService ?? new NoOpDocumentRecoveryService();
            _exeExportWizardService = exeExportWizardService;
            _restApiPublishWizardService = restApiPublishWizardService;
            _editorExecutionAdapter = editorExecutionAdapter;
            _executionCoordinator = executionCoordinator;
            var terminalStateSynchronization = new InteractiveTerminalStateSynchronization();
            _interactiveTerminalCoordinator = interactiveTerminalCoordinator ?? new InteractiveTerminalCoordinator(terminalStateSynchronization);
            _interactiveTerminalCoordinator.StateChanged += OnInteractiveTerminalStateChanged;
            var createdTerminalOutputMultiplexer = terminalOutputMultiplexer is null;
            _terminalOutputMultiplexer = terminalOutputMultiplexer ?? new TerminalOutputMultiplexer(terminalStateSynchronization);
            if (_interactiveTerminalCoordinator is InteractiveTerminalCoordinator concreteCoordinator)
                InteractiveTerminalStateSynchronization.Bind(concreteCoordinator, _terminalOutputMultiplexer, terminalStateSynchronization);
            if (createdTerminalOutputMultiplexer)
            {
                var terminalSnapshot = _interactiveTerminalCoordinator.Snapshot;
                _terminalOutputMultiplexer.TryReplaceInteractiveGeneration(
                    terminalSnapshot.Generation,
                    terminalSnapshot.State,
                    "Initialized from the interactive coordinator snapshot.");
            }
            if (_executionCoordinator is not null)
            {
                _executionCoordinator.EventPublished += OnCoordinatorExecutionEvent;
                _executionCoordinator.ActiveExecutionChanged += OnCoordinatorActiveExecutionChanged;
            }
            _uiScaleService = uiScaleService ?? new UiScaleService(initialSettings?.UiScalePercent);
            if (initialSettings is not null)
            {
                _uiScaleService.SetPercentage(
                    _uiScaleService.NormalizePersistedPercentage(initialSettings.UiScalePercent),
                    "SettingsRestore");
            }
            _uiScaleService.ScaleChanged += UiScaleService_ScaleChanged;
            _uiSynchronizationContext = SynchronizationContext.Current;
            _uiThreadId = Environment.CurrentManagedThreadId;
            _startupRuntimeInfo = startupRuntimeInfo;
            _applicationVersionText = GetApplicationVersionText();

            Title = $"{ApplicationBranding.PublicName} {_applicationVersionText}";
            WelcomeMessage = $"{ApplicationBranding.PublicName} shell is running.";
            _runtimeText = "Runtime: Detecting installed PowerShell runtimes...";
            _workspaceText = workspaceService.GetWorkspaceDisplayText();
            _statusText = "Ready";
            _terminalDisplayText =
                $"{ApplicationBranding.PublicName} {_applicationVersionText} terminal pane initialized.{Environment.NewLine}" +
                $"This phase now hosts a ConPTY-backed PowerShell terminal process inside the application.{Environment.NewLine}";

            OpenTabs = new ObservableCollection<EditorTabViewModel>();
            OpenTabs.CollectionChanged += OpenTabs_CollectionChanged;
            DetectedRuntimes = new ObservableCollection<RuntimeItemViewModel>();
            SourceControl = new SourceControlViewModel();

            NewScriptCommand = new RelayCommand(OnNewScript);
            CloseTabCommand = new RelayCommand(async parameter => await OnCloseTabAsync(parameter));
            _closeAllTabsCommand = new RelayCommand(async () => await OnCloseAllTabsAsync(), CanCloseAllTabs);
            CloseAllTabsCommand = _closeAllTabsCommand;
            _runCommand = new RelayCommand(async () => await OnRunAsync(), CanRunScript);
            RunCommand = _runCommand;
            _stopCommand = new RelayCommand(async () => await OnStopAsync(), CanStopScript);
            StopCommand = _stopCommand;
            ClearConsoleCommand = new RelayCommand(async () => await OnClearConsoleAsync(),
                () => !_liveConsoleService.IsCommandInProgress && !IsStopInProgress);
            _refreshRuntimesCommand = new RelayCommand(async () => await OnRefreshRuntimesAsync(), CanRefreshRuntimes);
            RefreshRuntimesCommand = _refreshRuntimesCommand;
            RefreshWorkspaceCommand = new RelayCommand(async () => await OnRefreshWorkspaceAsync());
            OpenWorkspaceFolderCommand = new RelayCommand(async () => await OnBrowseWorkspaceFolderAsync());
            ShowWorkspaceFolderInExplorerCommand = new RelayCommand(OnShowWorkspaceFolderInExplorer);
            _refreshGitStatusCommand = new RelayCommand(async () => await RefreshGitRepositoryAsync(logOperation: true), CanRefreshGitStatus);
            RefreshGitStatusCommand = _refreshGitStatusCommand;
            _openRepositoryFolderCommand = new RelayCommand(() => _ = OnOpenRepositoryFolderAsync(), CanOpenRepositoryFolder);
            OpenRepositoryFolderCommand = _openRepositoryFolderCommand;
            _gitDiagnosticsCommand = new RelayCommand(OnGitDiagnostics);
            GitDiagnosticsCommand = _gitDiagnosticsCommand;
            _stageFileCommand = new RelayCommand(parameter => _ = StageFileAsync(parameter as GitFileStatus), CanStageFile);
            StageFileCommand = _stageFileCommand;
            _stageAllCommand = new RelayCommand(() => _ = StageAllAsync(), CanGitMutation);
            StageAllCommand = _stageAllCommand;
            _unstageFileCommand = new RelayCommand(parameter => _ = UnstageFileAsync(parameter as GitFileStatus), CanUnstageFile);
            UnstageFileCommand = _unstageFileCommand;
            _unstageAllCommand = new RelayCommand(() => _ = UnstageAllAsync(), CanGitMutation);
            UnstageAllCommand = _unstageAllCommand;
            _discardFileCommand = new RelayCommand(parameter => _ = DiscardFileAsync(parameter as GitFileStatus), CanDiscardFile);
            DiscardFileCommand = _discardFileCommand;
            _commitCommand = new RelayCommand(() => _ = CommitAsync(), CanCommit);
            CommitCommand = _commitCommand;
            _syncCommand = new RelayCommand(() => _ = ExecuteGitCommandSafelyAsync(SyncAsync, "Sync"), CanSync);
            SyncCommand = _syncCommand;
            _fetchCommand = new RelayCommand(() => _ = ExecuteGitCommandSafelyAsync(FetchAsync, "Fetch"), CanGitMutation);
            FetchCommand = _fetchCommand;
            _pullCommand = new RelayCommand(() => _ = ExecuteGitCommandSafelyAsync(PullAsync, "Pull"), CanGitMutation);
            PullCommand = _pullCommand;
            _pushCommand = new RelayCommand(() => _ = ExecuteGitCommandSafelyAsync(PushAsync, "Push"), CanGitMutation);
            PushCommand = _pushCommand;
            _showHistoryCommand = new RelayCommand(() => _ = OpenHistoryAsync(), () => _gitService is not null && !string.IsNullOrWhiteSpace(GitRepositoryRoot));
            HistoryCommand = _showHistoryCommand;
            _cloneRepositoryCommand = new RelayCommand(() => _ = CloneRepositoryAsync(), CanCloneRepository);
            CloneRepositoryCommand = _cloneRepositoryCommand;
            _initializeRepositoryCommand = new AsyncRelayCommand(() => InitializeRepositoryAsync(), () => _gitService is not null && _gitSetupPromptService is not null && !IsGitMutationInProgress);
            InitializeRepositoryCommand = _initializeRepositoryCommand;
            _sendConsoleCommand = new RelayCommand(async () => await OnExecuteConsoleCommandAsync(), CanExecuteConsoleCommand);
            SendConsoleCommand = _sendConsoleCommand;
            _restartConsoleCommand = new RelayCommand(async () => await OnRestartConsoleAsync(), CanRestartConsole);
            RestartConsoleCommand = _restartConsoleCommand;
            _exportAsExeCommand = new RelayCommand(async () => await OnExportAsExeAsync(), CanExportAsExe);
            ExportAsExeCommand = _exportAsExeCommand;
            _publishRestApiCommand = new RelayCommand(async () => await OnPublishRestApiAsync(), CanPublishRestApi);
            PublishRestApiCommand = _publishRestApiCommand;

            _zoomInCommand    = new RelayCommand(() => EditorZoomLevel = Math.Min(EditorZoomLevel + 2, 72));
            ZoomInCommand     = _zoomInCommand;
            _zoomOutCommand   = new RelayCommand(() => EditorZoomLevel = Math.Max(EditorZoomLevel - 2, 6));
            ZoomOutCommand    = _zoomOutCommand;
            _resetZoomCommand = new RelayCommand(() => EditorZoomLevel = 13.0);
            ResetZoomCommand  = _resetZoomCommand;
            _increaseUiScaleCommand = new RelayCommand(() => _uiScaleService.Increase("KeyboardOrMenu"));
            IncreaseUiScaleCommand = _increaseUiScaleCommand;
            _decreaseUiScaleCommand = new RelayCommand(() => _uiScaleService.Decrease("KeyboardOrMenu"));
            DecreaseUiScaleCommand = _decreaseUiScaleCommand;
            _resetUiScaleCommand = new RelayCommand(() => _uiScaleService.Reset("KeyboardOrMenu"));
            ResetUiScaleCommand = _resetUiScaleCommand;
            _setUiScaleCommand = new RelayCommand(SetUiScaleFromCommandParameter);
            SetUiScaleCommand = _setUiScaleCommand;

            // Subscribe to live-console completion events so the Run button re-enables
            // when a script finishes executing (1A) and when the session terminates (e.g.
            // the user called 'exit' before the sentinel was echoed).
            _liveConsoleService.CommandExecutionCompleted += OnTerminalCommandCompleted;
            _liveConsoleService.InteractiveCommandCompleted += OnInteractiveCommandCompleted;
            if (_liveConsoleService is IWorkspaceFilesystem workspaceFilesystem)
                workspaceFilesystem.AvailabilityChanged += OnWorkspaceFilesystemAvailabilityChanged;
            _liveConsoleService.SessionTerminated       += OnSessionTerminated;
            _liveConsoleService.TerminalSessionStarted   += OnTerminalSessionStarted;
            _liveConsoleService.TerminalSessionStopping  += OnTerminalSessionStopping;
            _liveConsoleService.PromptReadyObserved      += OnTerminalPromptReadyObserved;
            if (_structuredPromptReadinessSource is not null)
                _structuredPromptReadinessSource.StructuredPromptReadyObserved += OnStructuredPromptReadyObserved;

            _startupRecoveryCandidates = _documentRecoveryService.GetRecoverableDocuments();
            RestorePersistedState(initialSettings);
            if (_startupRuntimeInfo is not null)
            {
                SeedValidatedStartupRuntime(_startupRuntimeInfo);
            }
            else
            {
                TrySeedPersistedRuntimeSelection();
            }

            if (OpenTabs.Count == 0 && _startupRecoveryCandidates.Count == 0)
            {
                CreateInitialTab();
            }
            StartupLifecycleTrace.Write("MainWindowViewModel.Constructor", "EXIT", $"startupRuntimeSeeded={_startupRuntimeSeeded}; gitService={( _gitService is null ? "none" : "present")}");
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public event Action<int>? PromptReadyForTerminalDiagnostics;

        public string Title { get; }

        public string WelcomeMessage { get; }

        public string VersionText => $"Version: {_applicationVersionText}";

        public string RuntimeText
        {
            get => _runtimeText;
            set
            {
                if (_runtimeText != value)
                {
                    _runtimeText = value;
                    OnPropertyChanged();
                }
            }
        }

        public string WorkspaceText
        {
            get => _workspaceText;
            set
            {
                if (_workspaceText != value)
                {
                    _workspaceText = value;
                    OnPropertyChanged();
                }
            }
        }

        public string StatusText
        {
            get => _statusText;
            set
            {
                if (!_publishingImportantStatus && DateTime.UtcNow < _statusHoldUntil) return;
                if (!_publishingImportantStatus) SetStatusSeverity("Information");
                if (_statusText != value || _lastStatusWasGitNotification != _settingGitNotification)
                {
                    var previousApplicationStatus = ApplicationStatusText;
                    _statusText = value;
                    _lastStatusWasGitNotification = _settingGitNotification;
                    OnPropertyChanged();
                    if (previousApplicationStatus != ApplicationStatusText)
                        OnPropertyChanged(nameof(ApplicationStatusText));
                }
            }
        }

        // Git workspace messages remain available to its own views. The application
        // status bar presents only application activity and actionable diagnostics.
        private bool _settingGitNotification;
        private bool _lastStatusWasGitNotification;
        private string GitNotificationStatusText
        {
            set
            {
                _settingGitNotification = true;
                try { StatusText = value; }
                finally { _settingGitNotification = false; }
            }
        }

        public void SetGitNotificationStatus(string message) => GitNotificationStatusText = message;

        public string ApplicationStatusText => _lastStatusWasGitNotification || IsRoutineStatus(_statusText) ? "Ready" : _statusText;

        public string RemoteSessionIndicatorText => IsVerifiedRemoteConnection
            ? $"{_psesExecutionTarget.ComputerName} — {RemoteEndpointText}"
            : string.Empty;

        public bool IsRemoteSessionActive => _psesExecutionTarget.IsRemote;

        private static bool IsRoutineStatus(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return true;
            if (text.StartsWith("Diagnostics: OK", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("Diagnostics: Ready", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("PSScriptAnalyzer: Ready", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("PSScriptAnalyzer: No findings", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("PSScriptAnalyzer: waiting", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("PSScriptAnalyzer: Canceled", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public string GitStatusText => _gitStatusText;

        public string? GitRepositoryRoot => _gitRepositoryState?.Repository.RepositoryRoot;

        public async Task<DiffTabViewModel?> OpenDiffAsync(GitFileStatus file, GitDiffScope scope, CancellationToken cancellationToken = default)
        {
            if (_gitService is null || string.IsNullOrWhiteSpace(GitRepositoryRoot))
            {
                GitNotificationStatusText = "Git diff is unavailable because no repository is open.";
                return null;
            }

            var diff = await _gitService.GetDiffAsync(
                GitRepositoryRoot,
                file.RelativePath,
                scope,
                file.IsUntracked,
                false,
                cancellationToken).ConfigureAwait(false);
            var existing = OpenTabs.OfType<DiffTabViewModel>().FirstOrDefault(tab =>
                string.Equals(tab.Diff.DisplayName, diff.DisplayName, StringComparison.OrdinalIgnoreCase) &&
                tab.Diff.Scope == scope &&
                string.Equals(tab.Diff.OldPath, diff.OldPath, StringComparison.OrdinalIgnoreCase) &&
                (scope != GitDiffScope.Commit || (tab.Diff.CommitHash == diff.CommitHash && tab.Diff.ParentHash == diff.ParentHash)));
            if (existing is not null)
            {
                SelectedTab = existing;
                return existing;
            }

            var tab = new DiffTabViewModel(diff, GitRepositoryRoot, file.RelativePath);
            OpenTabs.Add(tab);
            SelectedTab = tab;
            DeveloperDiagnostics.LogUserAction("Git", "DiffOpened", "A read-only Git diff document was opened.", new Dictionary<string, object?>
            {
                ["relativePath"] = file.RelativePath,
                ["scope"] = scope.ToString(),
                ["isUntracked"] = file.IsUntracked,
                ["lineCount"] = diff.Lines.Count
            });
            return tab;
        }

        public async Task<GitHistoryTabViewModel?> OpenHistoryAsync(CancellationToken cancellationToken = default)
        {
            if (_gitService is null || string.IsNullOrWhiteSpace(GitRepositoryRoot)) { GitNotificationStatusText = "Git history is unavailable because no repository is open."; return null; }
            var tab = OpenTabs.OfType<GitHistoryTabViewModel>().FirstOrDefault(item => string.Equals(item.RepositoryRoot, GitRepositoryRoot, StringComparison.OrdinalIgnoreCase));
            if (tab is null) { tab = new GitHistoryTabViewModel(GitRepositoryRoot); OpenTabs.Add(tab); }
            SelectedTab = tab;
            DeveloperDiagnostics.LogUserAction("Git", "HistoryOpened", "Read-only repository history requested.", new Dictionary<string, object?> { ["repositoryRoot"] = GitRepositoryRoot, ["scope"] = tab.Scope.ToString() });
            await RefreshHistoryAsync(tab, true, cancellationToken).ConfigureAwait(false);
            return tab;
        }

        public async Task CloneRepositoryAsync(CancellationToken cancellationToken = default)
        {
            var request = _gitSetupPromptService?.ShowCloneDialog();
            if (request is null || _gitService is null) return;
            if (GitCloneValidation.ValidateSource(request.Source) is { Length: > 0 } sourceError)
            {
                _userPromptService.ShowWarningMessage("Clone Repository", sourceError);
                return;
            }
            if (!Directory.Exists(request.DestinationParent)) { _userPromptService.ShowWarningMessage("Clone Repository", "The destination parent folder does not exist."); return; }
            if (GitCloneValidation.ValidateFolderName(request.FolderName) is { Length: > 0 } folderError) { _userPromptService.ShowWarningMessage("Clone Repository", folderError); return; }
            var destination = Path.GetFullPath(Path.Combine(request.DestinationParent, request.FolderName));
            if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any()) { _userPromptService.ShowWarningMessage("Clone Repository", "The destination folder exists and is not empty. No files were changed."); return; }
            if (File.Exists(destination)) { _userPromptService.ShowWarningMessage("Clone Repository", "The destination path is a file. No files were changed."); return; }
            var started = Stopwatch.StartNew();
            try
            {
                IsGitMutationInProgress = true;
                CurrentGitOperation = GitOperationKind.Clone;
                GitNotificationStatusText = "Cloning repository...";
                var result = await _gitService.CloneAsync(request.Source, destination, cancellationToken).ConfigureAwait(false);
                if (!result.Success)
                {
                    GitNotificationStatusText = SummarizeGitFailure("Clone", result);
                    DeveloperDiagnostics.LogOperationStop("Git", "Clone", "Repository clone returned a failure result.", (long)result.Duration.TotalMilliseconds, new Dictionary<string, object?>
                    {
                        ["source"] = SanitizeGitSource(request.Source),
                        ["destination"] = destination,
                        ["exitCode"] = result.ExitCode,
                        ["failureKind"] = result.FailureKind,
                        ["stderrPreview"] = DeveloperDiagnostics.SanitizePreview(result.StandardError)
                    });
                    return;
                }
                DeveloperDiagnostics.LogInfo("Git", "Repository clone completed.", new Dictionary<string, object?> { ["source"] = SanitizeGitSource(request.Source), ["destination"] = destination, ["durationMs"] = started.ElapsedMilliseconds });
                await LoadWorkspaceFolderAsync(destination).ConfigureAwait(false);
            }
            finally
            {
                IsGitMutationInProgress = false;
                CurrentGitOperation = GitOperationKind.None;
            }
        }

        public async Task InitializeRepositoryAsync(CancellationToken cancellationToken = default)
        {
            if (_gitSetupPromptService is null || _gitService is null)
            {
                DeveloperDiagnostics.LogInfo("Git", "Initialize request rejected because Git setup dependencies are unavailable.");
                return;
            }

            DeveloperDiagnostics.LogOperationStart("Git", "Initialize", "Repository initialization requested.", additionalProperties: new Dictionary<string, object?>
            {
                ["workspacePath"] = _currentWorkspaceFolderPath
            });

            var selected = _gitSetupPromptService.ShowInitializeDialog(_currentWorkspaceFolderPath ?? string.Empty);
            if (string.IsNullOrWhiteSpace(selected))
            {
                DeveloperDiagnostics.LogInfo("Git", "Repository initialization canceled before confirmation.");
                return;
            }

            if (!Directory.Exists(selected))
            {
                await PostToUiAsync(() => GitNotificationStatusText = "Initialize failed — selected folder is unavailable.").ConfigureAwait(false);
                DeveloperDiagnostics.LogInfo("Git", "Repository initialization rejected because the selected folder is unavailable.", new Dictionary<string, object?> { ["folder"] = selected });
                return;
            }

            var detected = await _gitService.DetectRepositoryAsync(selected, cancellationToken).ConfigureAwait(false);
            if (detected.IsRepository)
            {
                await PostToUiAsync(() => _userPromptService.ShowWarningMessage("Initialize Git Repository", $"This folder is already inside the repository at {detected.RepositoryRoot}.")).ConfigureAwait(false);
                DeveloperDiagnostics.LogInfo("Git", "Repository initialization rejected because the selected folder is already inside a repository.", new Dictionary<string, object?> { ["folder"] = selected, ["repositoryRoot"] = detected.RepositoryRoot });
                return;
            }

            var started = Stopwatch.StartNew();
            await PostToUiAsync(() =>
            {
                CurrentGitOperation = GitOperationKind.Initialize;
                IsGitMutationInProgress = true;
                GitNotificationStatusText = "Initializing repository...";
            }).ConfigureAwait(false);
            LogInitializeStage("busy-state-set", selected);
            DeveloperDiagnostics.LogInfo("Git", "Repository initialization entered the shared mutation lifecycle.", new Dictionary<string, object?> { ["folder"] = selected });
            try
            {
                LogInitializeStage("service-call-started", selected);
                DeveloperDiagnostics.LogInfo("Git", "Repository initialization service call started.", new Dictionary<string, object?> { ["folder"] = selected });
                var result = await _gitService.InitializeAsync(selected, cancellationToken).ConfigureAwait(false);
                if (!result.Success)
                {
                    await PostToUiAsync(() => GitNotificationStatusText = SummarizeGitFailure("Initialize", result)).ConfigureAwait(false);
                    DeveloperDiagnostics.LogOperationStop("Git", "Initialize", "Repository initialization returned a failure result.", (long)result.Duration.TotalMilliseconds, new Dictionary<string, object?>
                    {
                        ["folder"] = selected,
                        ["exitCode"] = result.ExitCode,
                        ["failureKind"] = result.FailureKind,
                        ["stderrPreview"] = DeveloperDiagnostics.SanitizePreview(result.StandardError)
                    });
                    return;
                }

                LogInitializeStage("service-call-completed", selected);
                DeveloperDiagnostics.LogInfo("Git", "Repository initialization service call completed successfully.", new Dictionary<string, object?> { ["folder"] = selected, ["durationMs"] = started.ElapsedMilliseconds });
                LogInitializeStage("repository-refresh-started", selected);
                DeveloperDiagnostics.LogInfo("Git", "Authoritative repository refresh started after initialization.", new Dictionary<string, object?> { ["folder"] = selected });
                await LoadWorkspaceFolderAsync(selected).ConfigureAwait(false);
                LogInitializeStage("repository-refresh-completed", selected);
                DeveloperDiagnostics.LogOperationStop("Git", "Initialize", "Repository initialization and authoritative refresh completed.", started.ElapsedMilliseconds, new Dictionary<string, object?> { ["folder"] = selected });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await PostToUiAsync(() => GitNotificationStatusText = "Initialize canceled.").ConfigureAwait(false);
                DeveloperDiagnostics.LogInfo("Git", "Repository initialization canceled after entering the mutation lifecycle.", new Dictionary<string, object?> { ["folder"] = selected, ["durationMs"] = started.ElapsedMilliseconds });
            }
            catch (Exception ex)
            {
                await PostToUiAsync(() => GitNotificationStatusText = "Initialize failed — unable to create repository.").ConfigureAwait(false);
                DeveloperDiagnostics.LogException("Git", ex, "Repository initialization failed unexpectedly.", new Dictionary<string, object?> { ["folder"] = selected, ["durationMs"] = started.ElapsedMilliseconds });
            }
            finally
            {
                LogInitializeStage("cleanup-entered", selected);
                await PostToUiAsync(() =>
                {
                    IsGitMutationInProgress = false;
                    CurrentGitOperation = GitOperationKind.None;
                    RefreshGitCommands();
                }).ConfigureAwait(false);
                LogInitializeStage("command-requery-raised", selected);
                DeveloperDiagnostics.LogInfo("Git", "Repository initialization mutation lifecycle cleaned up.", new Dictionary<string, object?> { ["folder"] = selected, ["durationMs"] = started.ElapsedMilliseconds });
            }
        }

        private void LogInitializeStage(string stage, string folder)
        {
            DeveloperDiagnostics.LogInfo("Git", "Initialize lifecycle stage.", new Dictionary<string, object?>
            {
                ["stage"] = stage,
                ["folder"] = folder,
                ["managedThreadId"] = Environment.CurrentManagedThreadId,
                ["uiSynchronizationContextAccess"] = _uiSynchronizationContext is not null && ReferenceEquals(SynchronizationContext.Current, _uiSynchronizationContext),
                ["operation"] = CurrentGitOperation.ToString(),
                ["isGitMutationInProgress"] = IsGitMutationInProgress
            });
        }

        private static string SanitizeGitSource(string source)
            => Uri.TryCreate(source, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.UserInfo)
                ? new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty }.Uri.ToString() : source;

        public async Task RefreshHistoryAsync(GitHistoryTabViewModel tab, bool reset = true, CancellationToken cancellationToken = default)
        {
            using var performanceScope = PerformanceTrace.Begin("Git", "HistoryRefresh", properties: new Dictionary<string, object?> { ["reset"] = reset, ["searchLength"] = tab.SearchText?.Length ?? 0 });
            if (_gitService is null) return;
            if (_historyRefreshCancellations.Remove(tab, out var previous)) { previous.Cancel(); previous.Dispose(); }
            var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _historyRefreshCancellations[tab] = source;
            var generation = _historyRefreshGenerations.TryGetValue(tab, out var prior) ? prior + 1 : 1;
            _historyRefreshGenerations[tab] = generation;
            tab.IsLoading = true;
            if (reset) { tab.Commits.Clear(); tab.SelectedCommit = null; tab.SelectedDetails = null; }
            try
            {
                var page = await _gitService.GetHistoryPageAsync(tab.RepositoryRoot, tab.Scope, reset ? 0 : tab.Commits.Count, 100, tab.SearchText, source.Token).ConfigureAwait(false);
                if (!_historyRefreshGenerations.TryGetValue(tab, out var current) || current != generation || source.IsCancellationRequested) return;
                await PostToUiAsync(() => { foreach (var commit in page.Commits) tab.Commits.Add(commit); tab.HasMore = page.HasMore; tab.StatusText = page.Error ?? $"{tab.Commits.Count} commits loaded."; }).ConfigureAwait(false);
                DeveloperDiagnostics.LogInfo("Git", "History page loaded.", new Dictionary<string, object?> { ["scope"] = tab.Scope.ToString(), ["skip"] = reset ? 0 : tab.Commits.Count - page.Commits.Count, ["count"] = page.Commits.Count, ["hasMore"] = page.HasMore });
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { }
            finally
            {
                if (_historyRefreshCancellations.Remove(tab, out var currentSource)) currentSource.Dispose();
                if (_historyRefreshGenerations.TryGetValue(tab, out var currentGeneration) && currentGeneration == generation) tab.IsLoading = false;
            }
        }

        public Task LoadMoreHistoryAsync(GitHistoryTabViewModel tab, CancellationToken cancellationToken = default)
            => tab.HasMore && !tab.IsLoading ? RefreshHistoryAsync(tab, false, cancellationToken) : Task.CompletedTask;

        public async Task SelectHistoryCommitAsync(GitHistoryTabViewModel tab, GitCommit? commit, CancellationToken cancellationToken = default)
        {
            tab.SelectedCommit = commit; tab.SelectedDetails = null;
            if (commit is null || _gitService is null) return;
            tab.IsLoading = true;
            try
            {
                var details = await _gitService.GetCommitDetailsAsync(tab.RepositoryRoot, commit.Hash, cancellationToken).ConfigureAwait(false);
                await PostToUiAsync(() => tab.SelectedDetails = details).ConfigureAwait(false);
            }
            finally { await PostToUiAsync(() => tab.IsLoading = false).ConfigureAwait(false); }
        }

        public async Task<DiffTabViewModel?> OpenHistoricalDiffAsync(GitHistoryTabViewModel tab, GitCommitFileChange file, CancellationToken cancellationToken = default)
        {
            var commit = tab.SelectedDetails?.Commit ?? tab.SelectedCommit;
            if (_gitService is null || commit is null) return null;
            var path = file.Status.StartsWith("D", StringComparison.OrdinalIgnoreCase) ? file.OldPath : file.NewPath;
            var diff = await _gitService.GetCommitDiffAsync(tab.RepositoryRoot, commit.Hash, path, commit.ParentHashes.FirstOrDefault(), cancellationToken).ConfigureAwait(false);
            var existing = OpenTabs.OfType<DiffTabViewModel>().FirstOrDefault(item => item.Diff.Scope == GitDiffScope.Commit && item.Diff.CommitHash == diff.CommitHash && item.Diff.ParentHash == diff.ParentHash && string.Equals(item.RelativePath, path, StringComparison.OrdinalIgnoreCase));
            if (existing is not null) { SelectedTab = existing; return existing; }
            var diffTab = new DiffTabViewModel(diff, tab.RepositoryRoot, path); OpenTabs.Add(diffTab); SelectedTab = diffTab; return diffTab;
        }

        public async Task RefreshDiffAsync(DiffTabViewModel tab, bool allowLarge = false, CancellationToken cancellationToken = default)
        {
            if (_gitService is null || string.IsNullOrWhiteSpace(tab.RepositoryRoot)) return;
            if (_diffRefreshCancellations.Remove(tab, out var previous)) { previous.Cancel(); previous.Dispose(); }
            var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _diffRefreshCancellations[tab] = source;
            var generation = _diffRefreshGenerations.TryGetValue(tab, out var prior) ? prior + 1 : 1;
            _diffRefreshGenerations[tab] = generation;
            var started = Stopwatch.StartNew();
            DeveloperDiagnostics.LogInfo("Git", "Diff refresh requested.", new Dictionary<string, object?> { ["path"] = tab.RelativePath, ["scope"] = tab.Diff.Scope.ToString(), ["generation"] = generation });
            try
            {
                var diff = await _gitService.GetDiffAsync(tab.RepositoryRoot, tab.RelativePath, tab.Diff.Scope, tab.Diff.IsUntracked, allowLarge, source.Token).ConfigureAwait(false);
                if (!_diffRefreshGenerations.TryGetValue(tab, out var current) || current != generation || source.IsCancellationRequested) return;
                PostToUi(() => tab.ReplaceDiff(diff));
                DeveloperDiagnostics.LogInfo("Git", "Diff refresh completed.", new Dictionary<string, object?> { ["path"] = tab.RelativePath, ["scope"] = tab.Diff.Scope.ToString(), ["durationMs"] = started.ElapsedMilliseconds, ["lineCount"] = diff.Lines.Count, ["hunkCount"] = diff.Hunks.Count, ["isLarge"] = diff.IsLarge });
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { DeveloperDiagnostics.LogInfo("Git", "Diff refresh canceled.", new Dictionary<string, object?> { ["path"] = tab.RelativePath, ["generation"] = generation }); }
            finally
            {
                if (_diffRefreshCancellations.Remove(tab, out var currentSource)) { currentSource.Dispose(); }
            }
        }

        public void MarkDiffsStale(string? relativePath = null)
        {
            foreach (var tab in OpenTabs.OfType<DiffTabViewModel>())
            {
                if (relativePath is null || string.Equals(tab.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase) || string.Equals(tab.Diff.OldPath, relativePath, StringComparison.OrdinalIgnoreCase)) tab.MarkStale();
            }
            DeveloperDiagnostics.LogInfo("Git", "Relevant diff tabs marked stale.", new Dictionary<string, object?> { ["path"] = relativePath ?? "*" });
        }

        public string GitRepositoryRootText =>
            GitRepositoryRoot is null ? "Git repository root: none" : $"Git repository root: {GitRepositoryRoot}";

        public bool IsGitAvailable => _gitRepositoryState?.Environment.IsAvailable == true;

        public string BranchPickerStatusText => _gitBranchState?.Error ??
            (_gitBranchState?.IsDetachedHead == true ? $"Detached HEAD — {_gitBranchState.HeadCommit ?? "unknown"}" : "");

        public async Task RefreshBranchesAsync(CancellationToken cancellationToken = default)
        {
            if (_gitService is null || string.IsNullOrWhiteSpace(GitRepositoryRoot)) return;
            var state = await _gitService.GetBranchesAsync(GitRepositoryRoot, cancellationToken).ConfigureAwait(false);
            await PostToUiAsync(() =>
            {
                _gitBranchState = state;
                OnPropertyChanged(nameof(GitBranchState));
                OnPropertyChanged(nameof(BranchPickerStatusText));
                GitWorkspaceCoordinator?.PublishBranchState(state);
            }).ConfigureAwait(false);
            foreach (var branch in state.Branches.Take(50))
            {
                DeveloperDiagnostics.LogInfo("Git", "Branch snapshot item received by the Workspace.", new Dictionary<string, object?>
                {
                    ["name"] = branch.Name,
                    ["fullName"] = branch.FullName,
                    ["isLocal"] = !branch.IsRemote,
                    ["isCurrent"] = branch.IsCurrent,
                    ["runtimeType"] = branch.GetType().FullName,
                    ["branchCount"] = state.Branches.Count
                });
            }
        }

        public bool CanSwitchBranches => !OpenTabs.Any(tab => !tab.IsRemoteOwned && tab is not DiffTabViewModel && tab.IsDirty && !string.IsNullOrWhiteSpace(tab.FilePath));

        public string BranchSwitchDisabledReason => CanSwitchBranches ? string.Empty : "One or more open documents have unsaved changes. Save or close them before switching branches.";

        public bool IsRemoteOperationInProgress => _isRemoteOperationInProgress;
        public string SyncDisabledReason => !IsGitAvailable || string.IsNullOrWhiteSpace(GitRepositoryRoot) ? "No active Git repository." :
            IsGitMutationInProgress ? "A Git operation is already in progress." :
            GitWorkspaceCoordinator?.CurrentRemoteState?.Remotes.Count == 0 ? "No remote is configured. Add a remote before syncing." :
            _gitBranchState?.Branches.FirstOrDefault(branch => branch.IsCurrent && !branch.IsRemote)?.UpstreamName is null ? "This branch has no upstream. Use Publish Branch." : string.Empty;
        private bool CanSync() => string.IsNullOrEmpty(SyncDisabledReason);

        public async Task ExecuteGitCommandSafelyAsync(Func<Task> operation, string operationName)
        {
            try
            {
                await operation().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                DeveloperDiagnostics.LogException("Git", ex, $"{operationName} command failed unexpectedly.");
                await PostToUiAsync(() => GitNotificationStatusText = $"{operationName} failed: The operation could not be completed.").ConfigureAwait(false);
            }
        }

        public async Task FetchAsync()
        {
            if (!await EnsureRemoteAvailableAsync("Fetch", requireUpstream: false).ConfigureAwait(false)) return;
            await RunRemoteMutationAsync("Fetch", token => _gitService!.FetchAsync(GitRepositoryRoot!, cancellationToken: token), markDiffsStale: false).ConfigureAwait(false);
        }
        public async Task PullAsync()
        {
            if (!CanSwitchBranches)
            {
                const string message = "One or more open documents have unsaved changes. Save or close them before pulling.";
                GitNotificationStatusText = "Pull blocked";
                _userPromptService.ShowWarningMessage("Cannot pull", message);
                DeveloperDiagnostics.LogUserAction("Git", "PullRejectedDirtyDocument", "Pull was blocked to protect unsaved editor content.");
                return;
            }
            if (!await EnsureRemoteAvailableAsync("Pull", requireUpstream: true).ConfigureAwait(false)) return;
            await RunRemoteMutationAsync("Pull", token => _gitService!.PullAsync(GitRepositoryRoot!, token), markDiffsStale: true).ConfigureAwait(false);
        }
        public async Task PushAsync()
        {
            if (!await EnsureRemoteAvailableAsync("Push", requireUpstream: false).ConfigureAwait(false)) return;
            await RunRemoteMutationAsync("Push", token => _gitService!.PushAsync(GitRepositoryRoot!, token), markDiffsStale: false).ConfigureAwait(false);
        }

        public async Task PublishBranchAsync(string remote)
        {
            var branch = _gitBranchState?.Branches.FirstOrDefault(item => item.IsCurrent && !item.IsRemote);
            if (branch is null || string.IsNullOrWhiteSpace(GitRepositoryRoot)) { GitNotificationStatusText = "No local branch is active."; return; }
            await RunRemoteMutationAsync("PublishBranch", token => _gitService!.PublishBranchAsync(GitRepositoryRoot!, remote, branch.Name, token), markDiffsStale: false).ConfigureAwait(false);
        }

        public Task<GitRemoteState> GetRemotesAsync(CancellationToken cancellationToken = default)
            => _gitService is null || string.IsNullOrWhiteSpace(GitRepositoryRoot)
                ? Task.FromResult(new GitRemoteState(Array.Empty<GitRemote>(), "No active Git repository."))
                : _gitService.GetRemotesAsync(GitRepositoryRoot, cancellationToken);

        public async Task SyncAsync()
        {
            if (!CanSwitchBranches)
            {
                const string message = "One or more open documents have unsaved changes. Save or close them before syncing.";
                GitNotificationStatusText = "Sync blocked";
                _userPromptService.ShowWarningMessage("Cannot sync", message);
                DeveloperDiagnostics.LogUserAction("Git", "SyncRejectedDirtyDocument", "Sync was blocked to protect unsaved editor content.");
                return;
            }
            if (!await EnsureRemoteAvailableAsync("Sync", requireUpstream: true).ConfigureAwait(false)) return;
            _syncStatusOwner = true;
            _syncChildFailed = false;
            CurrentGitOperation = GitOperationKind.Sync;
            try
            {
                await FetchAsync().ConfigureAwait(false);
                var branch = _gitBranchState?.Branches.FirstOrDefault(item => item.IsCurrent && !item.IsRemote);
                if (branch is null || branch.UpstreamName is null) return;
                if (branch.BehindCount > 0)
                {
                    await PullAsync().ConfigureAwait(false);
                    if (_gitRepositoryState?.Changes.Any(change => change.IsConflicted) == true) { GitNotificationStatusText = "Resolve conflicts before continuing Sync."; return; }
                }
                await RefreshBranchesAsync().ConfigureAwait(false);
                branch = _gitBranchState?.Branches.FirstOrDefault(item => item.IsCurrent && !item.IsRemote);
                if (branch?.AheadCount > 0) await PushAsync().ConfigureAwait(false);
                await PostToUiAsync(() => GitNotificationStatusText = _syncChildFailed
                    ? "Sync failed. Review the Git operation details."
                    : branch?.AheadCount > 0 || branch?.BehindCount > 0
                        ? "Sync completed."
                        : "Sync completed — repository is up to date.").ConfigureAwait(false);
            }
            finally
            {
                _syncStatusOwner = false;
                CurrentGitOperation = GitOperationKind.None;
            }
        }

        private async Task<bool> EnsureRemoteAvailableAsync(string operation, bool requireUpstream)
        {
            if (!CanGitMutation()) { GitNotificationStatusText = "Git operation unavailable in the current repository state"; return false; }
            var remoteState = GitWorkspaceCoordinator?.CurrentRemoteState;
            if (remoteState is null)
            {
                remoteState = await GetRemotesAsync().ConfigureAwait(false);
                GitWorkspaceCoordinator?.PublishRemoteState(remoteState);
            }
            if (remoteState.Remotes.Count == 0)
            {
                DeveloperDiagnostics.LogInfo("Git", $"{operation} rejected because no remote is configured; persistent remote summary remains the user-facing explanation.");
                return false;
            }
            if (requireUpstream)
            {
                var branch = _gitBranchState?.Branches.FirstOrDefault(item => item.IsCurrent && !item.IsRemote);
                if (branch is null || string.IsNullOrWhiteSpace(branch.UpstreamName))
                {
                    var currentBranch = _gitBranchState?.CurrentBranch ?? "current";
                    var message = $"{operation} unavailable: branch '{currentBranch}' has no upstream. Configure an upstream branch before using {operation}.";
                    await PostToUiAsync(() =>
                    {
                        GitNotificationStatusText = $"{operation} failed";
                        _userPromptService.ShowWarningMessage($"{operation} failed", message);
                    }).ConfigureAwait(false);
                    DeveloperDiagnostics.LogUserAction("Git", $"{operation}RejectedNoUpstream", "A remote operation was blocked because the current branch has no upstream.", new Dictionary<string, object?>
                    {
                        ["operation"] = operation,
                        ["branch"] = currentBranch,
                        ["userNotificationDestination"] = "StatusTextAndWarningDialog"
                    });
                    return false;
                }
            }
            return true;
        }

        private async Task RunRemoteMutationAsync(string operation, Func<CancellationToken, Task<GitCommandResult>> action, bool markDiffsStale)
        {
            if (_gitService is null || string.IsNullOrWhiteSpace(GitRepositoryRoot)) { GitNotificationStatusText = "Remote operation unavailable."; return; }
            _isRemoteOperationInProgress = true; OnPropertyChanged(nameof(IsRemoteOperationInProgress)); RefreshGitCommands();
            try { await RunGitMutationAsync(operation, ".", action, $"{operation} completed", markDiffsStale).ConfigureAwait(false); }
            finally { PostToUi(() => { _isRemoteOperationInProgress = false; OnPropertyChanged(nameof(IsRemoteOperationInProgress)); RefreshGitCommands(); }); }
        }

        public bool ConfirmBranchDeletion(string branchName)
            => _userPromptService.ShowConfirmation("Delete Local Branch", $"Delete the local branch '{branchName}'? Git will refuse if it is not fully merged.", "Delete", "Cancel");

        public async Task<GitCommandResult?> SwitchBranchAsync(string branchName)
        {
            var attemptId = Guid.NewGuid().ToString("N");
            var safetySnapshot = OpenTabs
                .Where(tab => !tab.IsRemoteOwned && tab is not DiffTabViewModel && !string.IsNullOrWhiteSpace(tab.FilePath))
                .Select(tab => new
                {
                    Tab = tab,
                    InRepository = IsPathInsideRepository(tab.FilePath, GitRepositoryRoot),
                    Affected = IsPathInsideRepository(tab.FilePath, GitRepositoryRoot)
                })
                .ToArray();
            var blockingTabs = safetySnapshot.Where(item => item.Tab.IsDirty).ToArray();

            DeveloperDiagnostics.LogInfo("Git", "Branch switch safety snapshot captured.", new Dictionary<string, object?>
            {
                ["attemptId"] = attemptId,
                ["sourceBranch"] = _gitBranchState?.CurrentBranch,
                ["targetBranch"] = branchName,
                ["repositoryRoot"] = GitRepositoryRoot,
                ["openEditorTabCount"] = safetySnapshot.Length,
                ["blockingTabCount"] = blockingTabs.Length,
                ["policy"] = "AnyDirtyOrdinaryOpenDocument"
            });
            foreach (var item in safetySnapshot)
            {
                DeveloperDiagnostics.LogInfo("Git", "Branch switch safety tab evaluated.", new Dictionary<string, object?>
                {
                    ["attemptId"] = attemptId,
                    ["title"] = item.Tab.Title,
                    ["filePath"] = item.Tab.FilePath,
                    ["isDirty"] = item.Tab.IsDirty,
                    ["language"] = item.Tab.Language.ToString(),
                    ["inRepository"] = item.InRepository,
                    ["affectedBySwitch"] = item.Affected,
                    ["guardIncluded"] = item.Tab.IsDirty,
                    ["contentOmitted"] = true
                });
            }

            if (blockingTabs.Length > 0)
            {
                var message = "One or more open documents have unsaved changes. Save or close them before switching branches.";
                GitNotificationStatusText = "Branch switch blocked";
                _userPromptService.ShowWarningMessage("Cannot switch branch", message);
                DeveloperDiagnostics.LogUserAction("Git", "BranchSwitchRejectedDirtyDocument", "Branch switching was blocked to protect unsaved editor content.", new Dictionary<string, object?>
                {
                    ["attemptId"] = attemptId,
                    ["userNotificationDestination"] = "StatusTextAndWarningDialog",
                    ["branchNameLength"] = branchName?.Length ?? 0,
                    ["blockingTabCount"] = blockingTabs.Length,
                    ["gitSwitchInvoked"] = false
                });
                return null;
            }

            if (_gitService is null || string.IsNullOrWhiteSpace(GitRepositoryRoot))
            {
                GitNotificationStatusText = "Branch switch unavailable";
                return null;
            }
            var result = await RunGitMutationAsync("SwitchBranch", branchName,
                token => _gitService.SwitchBranchAsync(GitRepositoryRoot!, branchName, token), "Branch switched");
            if (result)
            {
                MarkDiffsStale();
                ReloadCleanOpenDocuments();
                await RefreshBranchesAsync().ConfigureAwait(false);
            }
            return result ? new GitCommandResult(true, 0, string.Empty, string.Empty, TimeSpan.Zero, false, false, null) : null;
        }

        public Task<GitCommandResult?> CreateBranchAsync(string branchName, bool switchTo)
            => RunBranchMutationAsync("CreateBranch", branchName, token => _gitService!.CreateBranchAsync(GitRepositoryRoot!, branchName, switchTo, token));

        public Task<GitCommandResult?> RenameBranchAsync(string oldName, string newName)
            => RunBranchMutationAsync("RenameBranch", $"{oldName} -> {newName}", token => _gitService!.RenameBranchAsync(GitRepositoryRoot!, oldName, newName, token));

        public Task<GitCommandResult?> DeleteBranchAsync(string branchName)
            => RunBranchMutationAsync("DeleteBranch", branchName, token => _gitService!.DeleteBranchAsync(GitRepositoryRoot!, branchName, token));

        private async Task<GitCommandResult?> RunBranchMutationAsync(string operation, string description, Func<CancellationToken, Task<GitCommandResult>> action)
        {
            if (!CanGitMutation() || _gitService is null || string.IsNullOrWhiteSpace(GitRepositoryRoot))
            {
                GitNotificationStatusText = "Branch operation is unavailable in the current repository state.";
                return null;
            }
            var success = await RunGitMutationAsync(operation, description, action, $"{operation} completed").ConfigureAwait(false);
            if (success) await RefreshBranchesAsync().ConfigureAwait(false);
            return success ? new GitCommandResult(true, 0, string.Empty, string.Empty, TimeSpan.Zero, false, false, null) : null;
        }

        private void ReloadCleanOpenDocuments()
        {
            foreach (var tab in OpenTabs.Where(tab => !tab.IsRemoteOwned && tab is not DiffTabViewModel && !tab.IsDirty && !string.IsNullOrWhiteSpace(tab.FilePath)).ToArray())
            {
                if (File.Exists(tab.FilePath)) ReloadTabAfterGitDiscard(tab, tab.FilePath!);
            }
        }

        public string CommitMessage
        {
            get => _commitMessage;
            set
            {
                var next = value ?? string.Empty;
                if (_commitMessage == next) return;
                _commitMessage = next;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CommitDisabledReason));
                RefreshGitCommands();
            }
        }

        public string CommitDisabledReason => !IsGitAvailable || string.IsNullOrWhiteSpace(GitRepositoryRoot)
            ? "No active Git repository."
            : IsGitMutationInProgress ? "A Git operation is already in progress."
            : (_gitRepositoryState?.HasUnresolvedConflicts ?? false) ? "Cannot commit because this repository contains unresolved merge conflicts."
            : !(_gitRepositoryState?.Changes?.Any(change => change.IsStaged) ?? false) ? "No staged changes to commit."
            : string.IsNullOrWhiteSpace(CommitMessage) ? "Enter a commit message."
            : string.Empty;

        public bool IsGitRefreshInProgress
        {
            get => _isGitRefreshInProgress;
            private set
            {
                if (_isGitRefreshInProgress != value)
                {
                    _isGitRefreshInProgress = value;
                    OnPropertyChanged();
                    RefreshGitCommands();
                }
            }
        }

        public bool IsGitMutationInProgress
        {
            get => _isGitMutationInProgress;
            private set
            {
                if (_isGitMutationInProgress != value)
                {
                    _isGitMutationInProgress = value;
                    OnPropertyChanged();
                    RefreshGitCommands();
                }
            }
        }

        public GitOperationKind CurrentGitOperation
        {
            get => _currentGitOperation;
            private set
            {
                if (_currentGitOperation == value) return;
                _currentGitOperation = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(GitOperationText));
            }
        }

        public string GitOperationText => GitOperationPresentation.GetBusyText(CurrentGitOperation);

        public string GitRefreshDisabledReason =>
            _gitService is null
                ? "Git integration is unavailable in this application composition."
                : !IsGitAvailable
                    ? "Refresh Git Status is unavailable because Git could not be launched."
                    : !HasWorkspaceLoaded
                        ? "Refresh Git Status is unavailable because no workspace folder is open."
                        : IsGitRefreshInProgress
                            ? "Git status refresh is already in progress."
                            : string.Empty;

        public string SessionRestoreNoticeText
        {
            get => _sessionRestoreNoticeText;
            private set
            {
                if (_sessionRestoreNoticeText != value)
                {
                    _sessionRestoreNoticeText = value;
                    OnPropertyChanged();
                }
            }
        }

        public string SessionRestoreNoticeToolTip
        {
            get => _sessionRestoreNoticeToolTip;
            private set
            {
                if (_sessionRestoreNoticeToolTip != value)
                {
                    _sessionRestoreNoticeToolTip = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool HasSessionRestoreNotice
        {
            get => _hasSessionRestoreNotice;
            private set
            {
                if (_hasSessionRestoreNotice != value)
                {
                    _hasSessionRestoreNotice = value;
                    OnPropertyChanged();
                }
            }
        }

        private bool IsInputOwnershipRuntimeCurrent(PowerShellRuntimeSessionSnapshot? captured)
        {
            if (IsExecutionRunning || IsStopInProgress || IsDebugSessionActive || _liveConsoleService.IsCommandInProgress)
                return false;
            if (_runtimeSessionCoordinator is null)
                return captured is null;
            if (captured is null)
                return false;
            var current = _runtimeSessionCoordinator.Snapshot;
            return current.SessionId == captured.SessionId &&
                   current.Generation == captured.Generation &&
                   current.State == captured.State &&
                   current.LifecyclePhase == captured.LifecyclePhase &&
                   current.InputWritable &&
                   current.LifecyclePhase == PowerShellRuntimeLifecyclePhase.Stable &&
                   current.State == PowerShellRuntimeSessionState.Ready;
        }

        /// <summary>
        /// True while a debug session is active (running or paused at a breakpoint).
        /// Set by the Shell layer via <c>RefreshDebugCommandAvailability</c>.
        /// Used by <see cref="CanRunScript"/> to disable the Run button during debugging.
        /// </summary>
        public bool IsDebugSessionActive
        {
            get => _isDebugSessionActive;
            set
            {
                if (_isDebugSessionActive != value)
                {
                    _isDebugSessionActive = value;
                    if (value)
                        ClearDeferredStructuredPromptObservation("DebuggerOwnershipStarted");
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsRuntimeListEnabled));
                    OnPropertyChanged(nameof(RuntimeSelectionStatusText));
                    RefreshCommandStates();
                }
            }
        }

        public string TerminalDisplayText
        {
            get => _terminalDisplayText;
            private set
            {
                if (_terminalDisplayText != value)
                {
                    _terminalDisplayText = value;
                    OnPropertyChanged();
                }
            }
        }

        public string ApplicationActivityText
        {
            get => _applicationActivityText;
            private set
            {
                if (_applicationActivityText != value)
                {
                    _applicationActivityText = value;
                    OnPropertyChanged();
                }
            }
        }

        public string DebuggerOutputText
        {
            get => _debuggerOutputText;
            private set
            {
                if (_debuggerOutputText != value)
                {
                    _debuggerOutputText = value;
                    OnPropertyChanged();
                }
            }
        }

        public string ConsolePromptText => _consolePromptText;

        public string ConsoleCommandText
        {
            get => _consoleCommandText;
            set
            {
                if (_consoleCommandText != value)
                {
                    _consoleCommandText = value;
                    OnPropertyChanged();
                    RefreshCommandStates();
                }
            }
        }

        public string ConsoleSessionText
        {
            get => _consoleSessionText;
            private set
            {
                if (_consoleSessionText != value)
                {
                    StartupLifecycleTrace.Write("MainWindowViewModel.ConsoleSessionText", "SOURCE_CHANGED", $"viewModelId={GetHashCode():X8}; before={_consoleSessionText}; after={value}");
                    _consoleSessionText = value;
                    OnPropertyChanged();
                }
            }
        }

        public string ConsoleHelpText => "Type commands below and press Enter or Execute. This pane is backed by a real pwsh.exe process through Windows ConPTY.";

        public bool IsExplorerVisible
        {
            get => _isExplorerVisible;
            set
            {
                if (_isExplorerVisible != value)
                {
                    _isExplorerVisible = value;
                    OnPropertyChanged();
                    StatusText = value ? "Explorer shown" : "Explorer hidden";
                }
            }
        }

        public bool IsRuntimeDiscoveryInProgress
        {
            get => _isRuntimeDiscoveryInProgress;
            private set
            {
                if (_isRuntimeDiscoveryInProgress != value)
                {
                    _isRuntimeDiscoveryInProgress = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(RefreshRuntimesButtonText));
                    OnPropertyChanged(nameof(RuntimeSelectionStatusText));
                    OnPropertyChanged(nameof(IsRuntimeListEnabled));
                    RefreshCommandStates();
                }
            }
        }

        public bool IsWorkspaceLoading
        {
            get => _isWorkspaceLoading;
            private set
            {
                if (_isWorkspaceLoading != value)
                {
                    _isWorkspaceLoading = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(RefreshWorkspaceButtonText));
                    OnPropertyChanged(nameof(WorkspaceGroupHeaderText));
                    OnPropertyChanged(nameof(WorkspaceLoadingText));
                    OnPropertyChanged(nameof(IsWorkspaceCommandsEnabled));
                }
            }
        }

        public bool IsExecutionRunning
        {
            get => _isExecutionRunning;
            private set
            {
                if (!value && _executionCoordinator?.ActiveExecution is { } activeExecution)
                {
                    DeveloperDiagnostics.LogDecision(
                        "Execution",
                        "EditorExecutionUiReleaseDeferred",
                        "A terminal or recovery event cannot clear the ViewModel projection while the coordinator owns an editor request.",
                        "CoordinatorActive",
                        new Dictionary<string, object?>
                        {
                            ["requestId"] = activeExecution.RequestId,
                            ["sessionGeneration"] = activeExecution.SessionGeneration
                        });
                    return;
                }
                if (_isExecutionRunning != value)
                {
                    _isExecutionRunning = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsRuntimeListEnabled));
                    OnPropertyChanged(nameof(RuntimeSelectionStatusText));
                    RefreshCommandStates();

                    if (value)
                    {
                        StartProgressTimer();
                    }
                    else
                    {
                        StopProgressTimer();
                    }
                }
            }
        }

        private bool IsStopInProgress
        {
            get => _isStopInProgress;
            set
            {
                if (_isStopInProgress != value)
                {
                    _isStopInProgress = value;
                    OnPropertyChanged(nameof(IsRuntimeListEnabled));
                    OnPropertyChanged(nameof(RuntimeSelectionStatusText));
                    RefreshCommandStates();
                }
            }
        }

        /// <summary>
        /// Elapsed-time text shown in the status bar while a script is executing.
        /// Empty when no execution is in progress.
        /// </summary>
        public string ExecutionProgressText
        {
            get => _executionProgressText;
            private set
            {
                if (_executionProgressText != value)
                {
                    _executionProgressText = value;
                    OnPropertyChanged();
                }
            }
        }

        // -------------------------------------------------------------------------
        // Editor zoom (2B)
        // -------------------------------------------------------------------------

        /// <summary>Editor font size in points (6–72). Default = 13.</summary>
        public double EditorZoomLevel
        {
            get => _editorZoomLevel;
            set
            {
                var clamped = Math.Clamp(value, 6.0, 72.0);
                if (Math.Abs(_editorZoomLevel - clamped) > 0.01)
                {
                    _editorZoomLevel = clamped;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(ZoomLevelText));
                }
            }
        }

        /// <summary>Status bar display text for the editor font-size zoom level.</summary>
        public string ZoomLevelText => $"Editor: {(int)Math.Round(_editorZoomLevel)} pt";

        // -------------------------------------------------------------------------
        // Application UI Scale
        // -------------------------------------------------------------------------

        public int UiScalePercentage => _uiScaleService.CurrentPercentage;

        public string UiScaleText => $"UI: {UiScalePercentage}%";

        public IReadOnlyList<int> SupportedUiScalePercentages => _uiScaleService.SupportedPercentages;

        // -------------------------------------------------------------------------
        // Theme (5B)
        // -------------------------------------------------------------------------

        /// <summary>Active theme name — "Dark", "Light", or "IseBlue".</summary>
        public string CurrentThemeName
        {
            get => _currentThemeName;
            set
            {
                if (!string.Equals(_currentThemeName, value, StringComparison.Ordinal))
                {
                    _currentThemeName = value;
                    OnPropertyChanged();
                }
            }
        }

        // -------------------------------------------------------------------------
        // Editor highlight/selection colors
        // -------------------------------------------------------------------------

        /// <summary>Optional editor selection background color as #RRGGBB. Null = active theme default.</summary>
        public string? EditorSelectionBackgroundHex
        {
            get => _editorSelectionBackgroundHex;
            set
            {
                var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                if (!string.Equals(_editorSelectionBackgroundHex, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    _editorSelectionBackgroundHex = normalized;
                    OnPropertyChanged();
                }
            }
        }

        /// <summary>Optional editor current-line highlight background color as #RRGGBB. Null = active theme default.</summary>
        public string? EditorCurrentLineBackgroundHex
        {
            get => _editorCurrentLineBackgroundHex;
            set
            {
                var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                if (!string.Equals(_editorCurrentLineBackgroundHex, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    _editorCurrentLineBackgroundHex = normalized;
                    OnPropertyChanged();
                }
            }
        }

        /// <summary>When true, selected editor text uses an automatic black/white foreground for readability.</summary>
        public bool ForceHighContrastSelectedText
        {
            get => _forceHighContrastSelectedText;
            set
            {
                if (_forceHighContrastSelectedText != value)
                {
                    _forceHighContrastSelectedText = value;
                    OnPropertyChanged();
                }
            }
        }

        // -------------------------------------------------------------------------
        // Command history (4A) — public so MainWindow can read for Up/Down navigation
        // -------------------------------------------------------------------------

        public IReadOnlyList<string> CommandHistory => _commandHistory;

        public int CommandHistoryIndex
        {
            get => _commandHistoryIndex;
            set => _commandHistoryIndex = value;
        }

        public string RefreshRuntimesButtonText => IsRuntimeDiscoveryInProgress ? "Refreshing..." : "Refresh Runtimes";

        public string RefreshWorkspaceButtonText => IsWorkspaceLoading ? "Refreshing..." : "Refresh";

        public string WorkspaceGroupHeaderText => IsWorkspaceLoading ? "Workspace (Loading...)" : "Workspace";

        public string WorkspaceLoadingText => IsWorkspaceLoading
            ? (string.IsNullOrWhiteSpace(_workspaceFilterText)
                ? "Loading workspace... large folders or drives can take a few seconds to appear."
                : $"Applying workspace filter '{_workspaceFilterText}'... please wait.")
            : "Tip: very large folders can take a few seconds to appear after Open Folder or Refresh.";

        public string RuntimeSelectionStatusText
        {
            get
            {
                if (IsRuntimeDiscoveryInProgress)
                {
                    return "Detecting runtimes... please wait for refresh to complete before changing the selection.";
                }

                if (IsExecutionRunning || _liveConsoleService.IsCommandInProgress || IsStopInProgress || IsDebugSessionActive)
                {
                    return "Runtime selection is locked while execution, debugging, or console recovery is active.";
                }

                return "Select the runtime you want to use for Run and Terminal.";
            }
        }

        public bool IsRuntimeListEnabled =>
            !IsRuntimeDiscoveryInProgress &&
            !IsExecutionRunning &&
            !_liveConsoleService.IsCommandInProgress &&
            !IsStopInProgress &&
            !IsDebugSessionActive &&
            DetectedRuntimes.Count > 0;

        public bool IsWorkspaceCommandsEnabled => !IsWorkspaceLoading;
        public bool IsWorkspaceMutationEnabled => !IsWorkspaceLoading && IsWorkspaceListingCurrent;

        public string WorkspaceFilterText
        {
            get => _workspaceFilterText;
            set
            {
                if (_workspaceFilterText != value)
                {
                    _workspaceFilterText = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(WorkspaceLoadingText));

                    if (HasWorkspaceLoaded)
                    {
                        ScheduleWorkspaceFilterRefresh();
                    }
                }
            }
        }

        public ObservableCollection<EditorTabViewModel> OpenTabs { get; }

        public ObservableCollection<RuntimeItemViewModel> DetectedRuntimes { get; }

        public ObservableCollection<WorkspaceTreeItemViewModel> WorkspaceItems
        {
            get => _workspaceItems;
            private set { _workspaceItems = value; OnPropertyChanged(); }
        }

        public EditorTabViewModel? SelectedTab
        {
            get => _selectedTab;
            set
            {
                if (_selectedTab != value)
                {
                    _selectedTab = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsDocumentEditingAvailable));
                    OnPropertyChanged(nameof(ActiveDocumentText));
                    _selectedTabFilePathToRestore = _selectedTab?.IsRemoteOwned == true ? null : _selectedTab?.FilePath;
                    SourceControl.SetCurrentFile(_selectedTab?.IsRemoteOwned == true ? null : _selectedTab?.FilePath);
                    RefreshCommandStates();
                }
            }
        }

        public RuntimeItemViewModel? SelectedRuntimeItem
        {
            get => _selectedRuntimeItem;
            set
            {
                if (_selectedRuntimeItem != value)
                {
                    var previousRuntime = _selectedRuntimeItem?.RuntimeInfo;
                    _selectedRuntimeItem = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(RuntimeDetailsText));
                    OnPropertyChanged(nameof(RuntimePathText));
                    OnPropertyChanged(nameof(SelectedRuntimeCompactText));
                    OnPropertyChanged(nameof(SelectedRuntimePathOnlyText));
                    OnPropertyChanged(nameof(RunningRuntimeCompactText));
                    OnPropertyChanged(nameof(HasRunningRuntimeCompactText));
                    OnPropertyChanged(nameof(EffectiveRuntimeItem));
                    OnPropertyChanged(nameof(EffectiveRuntimeInfo));
                    OnPropertyChanged(nameof(EffectiveRuntimeExecutablePath));
                    _selectedRuntimeExecutablePathToRestore = _selectedRuntimeItem?.RuntimeInfo.LaunchExecutablePath;
                    RefreshRuntimeStatePresentation();
                    LogRuntimeSelectionChanged(previousRuntime, _selectedRuntimeItem?.RuntimeInfo);
                    RefreshCommandStates();
                }
            }
        }

        public WorkspaceTreeItemViewModel? SelectedWorkspaceItem
        {
            get => _selectedWorkspaceItem;
            set
            {
                if (_selectedWorkspaceItem != value)
                {
                    _selectedWorkspaceItem = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(SelectedWorkspacePathText));
                }
            }
        }

        public bool HasWorkspaceLoaded => !string.IsNullOrWhiteSpace(_currentWorkspaceFolderPath);

        public string OpenTabCountText => $"Open Tabs: {OpenTabs.Count}";

        public bool IsDocumentEditingAvailable => SelectedTab is not DiffTabViewModel && SelectedTab is not GitHistoryTabViewModel;

        public string ActiveDocumentText =>
            SelectedTab is null
                ? "Active Document: None"
                : $"Active Document: {SelectedTab.Title}";

        public string RuntimeCountText => $"Detected Runtimes: {DetectedRuntimes.Count}";

        public string SelectedRuntimeCompactText
        {
            get
            {
                var selectedRuntime = SelectedRuntimeItem?.RuntimeInfo;
                var runningRuntime = GetRunningRuntime();

                if (selectedRuntime is null && runningRuntime is null)
                {
                    return "No PowerShell runtime selected";
                }

                if (selectedRuntime is null)
                {
                    return $"{runningRuntime!.DisplayName} - Running";
                }

                if (runningRuntime is not null && RuntimePathsMatch(selectedRuntime, runningRuntime))
                {
                    return $"{runningRuntime.DisplayName} - Running";
                }

                return $"{selectedRuntime.DisplayName} - Selected";
            }
        }

        public string RunningRuntimeCompactText
        {
            get
            {
                var selectedRuntime = SelectedRuntimeItem?.RuntimeInfo;
                var runningRuntime = GetRunningRuntime();

                if (selectedRuntime is null || runningRuntime is null)
                {
                    return selectedRuntime is null ? string.Empty : "Terminal not started";
                }

                return RuntimePathsMatch(selectedRuntime, runningRuntime)
                    ? string.Empty
                    : $"{runningRuntime.DisplayName} - Running";
            }
        }

        public bool HasRunningRuntimeCompactText => !string.IsNullOrWhiteSpace(RunningRuntimeCompactText);

        public string SelectedRuntimePathOnlyText =>
            SelectedRuntimeItem is null
                ? "No executable selected"
                : SelectedRuntimeItem.ExecutablePath;

        public string RuntimeListHeaderText => $"Available runtimes ({DetectedRuntimes.Count})";

        public string RuntimeDetailsText =>
            SelectedRuntimeItem is null
                ? "Runtime details: none"
                : $"Runtime details: {SelectedRuntimeItem.DetailSummary}";

        public string RuntimePathText =>
            SelectedRuntimeItem is null
                ? "Executable path: none"
                : $"Executable path: {SelectedRuntimeItem.ExecutablePath}";

        public RuntimeItemViewModel? EffectiveRuntimeItem => SelectedRuntimeItem ?? _preferredRuntimeItem;

        public PowerShellRuntimeInfo? EffectiveRuntimeInfo => EffectiveRuntimeItem?.RuntimeInfo;

        public string? EffectiveRuntimeExecutablePath => EffectiveRuntimeItem?.RuntimeInfo.LaunchExecutablePath;

        public bool IsRunAvailable => CanRunScript();

        public string? RunDisabledReason => GetRunDisabledReason();

        public string? RunSelectionDisabledReason => GetRunDisabledReason(runSelection: true);

        public bool IsConsoleInputActive =>
            _interactiveTerminalCoordinator.State == InteractiveTerminalState.InteractiveInputEditing;

        public string ConsoleInputStatusText =>
            IsConsoleInputActive
                ? "Console input active — Run commands paused. Press Ctrl+C to cancel."
                : string.Empty;

        public string InteractiveTerminalCoordinatorInstanceId => _interactiveTerminalCoordinator.InstanceId;

        public InteractiveTerminalState InteractiveTerminalCoordinatorState => _interactiveTerminalCoordinator.State;

        public int InteractiveTerminalCoordinatorGeneration => _interactiveTerminalCoordinator.Snapshot.Generation;

        public string WorkspaceFileCountText => $"Loaded files: {_workspaceFileCount}";

        public string WorkspaceFolderCountText => $"Loaded folders: {_workspaceFolderCount}";

        public string CurrentWorkspaceText =>
            string.IsNullOrWhiteSpace(_currentWorkspaceFolderPath)
                ? "Current Workspace: None"
                : $"Current Workspace: {_currentWorkspaceFolderPath}";

        public string SelectedWorkspacePathText =>
            SelectedWorkspaceItem is null
                ? "Selected Item: None"
                : $"Selected Item: {SelectedWorkspaceItem.RelativePath}";

        public ICommand NewScriptCommand { get; }

        public ICommand CloseTabCommand { get; }

        public ICommand CloseAllTabsCommand { get; }

        public ICommand RunCommand { get; }

        public ICommand StopCommand { get; }

        public ICommand ClearConsoleCommand { get; }

        public ICommand RefreshRuntimesCommand { get; }

        public ICommand RefreshWorkspaceCommand { get; }

        public ICommand OpenWorkspaceFolderCommand { get; }

        public ICommand ShowWorkspaceFolderInExplorerCommand { get; }

        public ICommand RefreshGitStatusCommand { get; }

        public ICommand OpenRepositoryFolderCommand { get; }

        public ICommand GitDiagnosticsCommand { get; }

        public ICommand StageFileCommand { get; }
        public ICommand StageAllCommand { get; }
        public ICommand UnstageFileCommand { get; }
        public ICommand UnstageAllCommand { get; }
        public ICommand DiscardFileCommand { get; }
        public ICommand CommitCommand { get; }
        public ICommand SyncCommand { get; }
        public ICommand FetchCommand { get; }
        public ICommand PullCommand { get; }
        public ICommand PushCommand { get; }
        public ICommand HistoryCommand { get; }
        public ICommand CloneRepositoryCommand { get; }
        public ICommand InitializeRepositoryCommand { get; }

        public ICommand SendConsoleCommand { get; }

        public ICommand RestartConsoleCommand { get; }

        public ICommand ExportAsExeCommand { get; }
        public ICommand PublishRestApiCommand { get; }

        public event EventHandler<ExeExportProgressUpdate>? ExeExportProgressChanged;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
                return;

            _interactiveTerminalCoordinator.StateChanged -= OnInteractiveTerminalStateChanged;
            _liveConsoleService.InteractiveCommandCompleted -= OnInteractiveCommandCompleted;
            if (_liveConsoleService is IWorkspaceFilesystem workspaceFilesystem)
                workspaceFilesystem.AvailabilityChanged -= OnWorkspaceFilesystemAvailabilityChanged;
            if (_psesExecutionTargetSource is not null)
                _psesExecutionTargetSource.ExecutionTargetChanged -= OnPsesExecutionTargetChanged;
            if (_gitWorkspaceCoordinator is not null)
                _gitWorkspaceCoordinator.RefreshRequested -= GitWorkspaceCoordinator_RefreshRequested;
            if (_executionCoordinator is not null)
            {
                _executionCoordinator.EventPublished -= OnCoordinatorExecutionEvent;
                _executionCoordinator.ActiveExecutionChanged -= OnCoordinatorActiveExecutionChanged;
            }
            if (_structuredPromptReadinessSource is not null)
                _structuredPromptReadinessSource.StructuredPromptReadyObserved -= OnStructuredPromptReadyObserved;

            CancelForShutdown(_runtimeLaunchVerificationCancellationTokenSource);
            CancelForShutdown(_structuredExecutionCancellation);
            CancelForShutdown(_workspaceFilterDelayCancellationTokenSource);
            CancelForShutdown(_workspaceReloadCancellationTokenSource);
            CancelForShutdown(_gitRefreshCancellationTokenSource);
            foreach (var cancellation in _diffRefreshCancellations.Values.ToArray()) CancelForShutdown(cancellation);
            foreach (var cancellation in _historyRefreshCancellations.Values.ToArray()) CancelForShutdown(cancellation);

            _progressTimer?.Stop();
            _progressTimer?.Dispose();
            _progressTimer = null;
            _executionStopwatch?.Stop();

            PendingRecoveryWrite[] pendingRecoveryWrites;
            lock (_pendingRecoveryWritesSync)
            {
                pendingRecoveryWrites = _pendingRecoveryWrites.Values.ToArray();
                _pendingRecoveryWrites.Clear();
            }
            foreach (var pendingWrite in pendingRecoveryWrites)
            {
                StopRecoveryWriteTimer(pendingWrite);
                lock (pendingWrite.PersistenceGate) { }
            }

            _executionCoordinator?.Dispose();
        }

        private static void CancelForShutdown(CancellationTokenSource? cancellation)
        {
            try { cancellation?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private void GitWorkspaceCoordinator_RefreshRequested(object? sender, EventArgs e)
            => _ = RefreshGitRepositoryAsync(logOperation: true);

        /// <summary>
        /// Runs the quiet refresh used by the Git Workspace filesystem monitor. The
        /// refresh is queued through the established UI synchronization path so the
        /// generation/cancellation state is entered consistently with user actions.
        /// </summary>
        public async Task RefreshGitRepositoryForExternalChangeAsync()
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await PostToUiAsync(() => _ = RunExternalGitRefreshAsync(completion)).ConfigureAwait(false);
            await completion.Task.ConfigureAwait(false);
        }

        private async Task RunExternalGitRefreshAsync(TaskCompletionSource completion)
        {
            try
            {
                await RefreshGitRepositoryAsync(logOperation: false).ConfigureAwait(true);
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        }

        public ICommand ZoomInCommand    { get; }
        public ICommand ZoomOutCommand   { get; }
        public ICommand ResetZoomCommand { get; }

        public ICommand IncreaseUiScaleCommand { get; }
        public ICommand DecreaseUiScaleCommand { get; }
        public ICommand ResetUiScaleCommand { get; }
        public ICommand SetUiScaleCommand { get; }

        public void BindToCurrentSynchronizationContext()
        {
            _uiSynchronizationContext ??= SynchronizationContext.Current;
        }

        public async Task InitializeAsync()
        {
            TerminalStartupTrace.Write("RUNTIME_DISCOVERY_START", $"viewModelId={GetHashCode():X8}");
            StartupLifecycleTrace.Write("MainWindowViewModel.InitializeAsync", "ENTER", $"workspace={_currentWorkspaceFolderPath ?? "(none)"}");
            BindToCurrentSynchronizationContext();
            var startupStopwatch = Stopwatch.StartNew();

            try
            {
                StartupTimingLogger.Log("MainWindowViewModel", "Deferred initialization started.");
                Task? runtimeDiscoveryTask = null;
                if (_startupRuntimeSeeded)
                {
                    StartupTimingLogger.Log(
                        "MainWindowViewModel",
                        "Deferred initialization skipped startup runtime discovery because App.OnStartup already validated and seeded the runtime. Use Refresh Runtimes to scan all installed runtimes.");
                }
                else
                {
                    runtimeDiscoveryTask = RefreshRuntimeDiscoveryAsync(logOperation: true, updateStatusText: false);
                }

                if (!string.IsNullOrWhiteSpace(_currentWorkspaceFolderPath) && Directory.Exists(_currentWorkspaceFolderPath))
                {
                    await ReloadWorkspaceItemsAsync(logOperation: false);
                    StartupTimingLogger.Log("MainWindowViewModel", $"Persisted workspace loaded in {startupStopwatch.ElapsedMilliseconds} ms.");
                }

                await RefreshGitRepositoryAsync(logOperation: false).ConfigureAwait(false);

                if (runtimeDiscoveryTask is not null)
                {
                    await runtimeDiscoveryTask.ConfigureAwait(false);
                }

                ScheduleDeferredRuntimeLaunchVerification("deferred startup verification");

                StartupTimingLogger.Log("MainWindowViewModel", $"Deferred initialization completed in {startupStopwatch.ElapsedMilliseconds} ms.");
                StartupLifecycleTrace.Write("MainWindowViewModel.InitializeAsync", "EXIT", $"elapsedMs={startupStopwatch.ElapsedMilliseconds}");
            }
            catch (Exception ex)
            {
                StartupLifecycleTrace.Write("MainWindowViewModel.InitializeAsync", "FAULT", $"exception={ex.GetType().Name}: {ex.Message}");
                AppLogger.Error("Startup", "Deferred ViewModel initialization failed; UI recovery is being applied.", ex);
                DeveloperDiagnostics.LogException("Startup", ex, "Deferred MainWindowViewModel initialization failed.");
                PostToUi(() =>
                {
                    StatusText = "Startup initialization failed";
                    AppendOutputLine($"Startup initialization failed: {ex.Message}");
                    UpdateConsoleSessionPresentation();
                });
                StartupTimingLogger.Log("MainWindowViewModel", $"Deferred initialization failed after {startupStopwatch.ElapsedMilliseconds} ms: {ex}");
            }
        }

        public async Task SubmitConsoleCommandAsync()
        {
            await OnExecuteConsoleCommandAsync().ConfigureAwait(false);
        }

        /// <summary>Sends Ctrl+C (ETX) to the ConPTY terminal to interrupt a running script (4B).</summary>
        public async Task SendInterruptAsync()
        {
            await OnStopAsync().ConfigureAwait(false);
        }

        public async Task RunSelectionAsync(string selectedScriptText, EditorExecutionSourceInfo? sourceInfo = null)
        {
            if (SelectedTab is null)
            {
                StatusText = "No script tab selected";
                return;
            }

            if (!CanRunScript())
            {
                StatusText = "Run Selection is not available right now";
                return;
            }

            if (string.IsNullOrWhiteSpace(selectedScriptText))
            {
                StatusText = "Select script text to run";
                AppLogger.Info("Console", "Run Selection requested with no selected text.");
                return;
            }

            if (_executionCoordinator is null)
            {
                StatusText = "Run Selection is unavailable because the editor execution coordinator is not composed.";
                return;
            }

            if (sourceInfo is not null && (sourceInfo.DocumentId != SelectedTab.DiagnosticDocument.DocumentId ||
                sourceInfo.DocumentRevision != SelectedTab.DocumentRevision))
            {
                StatusText = "The editor selection belongs to an older document revision.";
                return;
            }
            var operation = CaptureEditorOperation(SelectedTab, requireClean: false);
            if (operation is null) return;
            await ExecuteEditorThroughCoordinatorAsync(
                $"{SelectedTab.Title} (selection)",
                selectedScriptText,
                EditorExecutionMode.RunSelection,
                executeInCurrentScope: true,
                sourceFilePath: null,
                sourceInfo: sourceInfo, operation: operation).ConfigureAwait(false);
        }

        public Task InitializeTerminalHostAsync(IntPtr hostHandle, int width, int height)
        {
            TerminalStartupTrace.Write("TERMINAL_HOST_ATTACH_REQUEST", $"viewModelId={GetHashCode():X8}; serviceId={_liveConsoleService.GetHashCode():X8}; width={width}; height={height}");
            var stopwatch = Stopwatch.StartNew();
            _liveConsoleService.AttachHost(hostHandle, width, height);
            PostToUi(UpdateConsoleSessionPresentation);
            RefreshCommandStates();
            StartupTimingLogger.Log("MainWindowViewModel", $"Terminal host attached without starting a session in {stopwatch.ElapsedMilliseconds} ms.");
            return Task.CompletedTask;
        }

        public void ResizeTerminalHost(int width, int height)
        {
            _liveConsoleService.ResizeHost(width, height);
        }

        public async Task LoadWorkspaceFolderAsync(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                StatusText = "No workspace folder selected";
                return;
            }
            if (HasRemoteWorkspace)
            {
                _remoteWorkspaceEndpoint = null;
                _remoteWorkspaceUser = null;
                _remoteWorkspaceOwnerTarget = null;
                _filesystemClipboardOwnerGeneration++;
                _workspaceClipboard = null;
                OnPropertyChanged(nameof(CanPasteWorkspaceItem));
                OnPropertyChanged(nameof(CanExplorerPaste));
                OnPropertyChanged(nameof(HasRemoteWorkspace));
                OnPropertyChanged(nameof(ExplorerWindowTitle));
                OnPropertyChanged(nameof(ExplorerEndpointIdentityText));
            }
            _workspaceOwnershipGeneration++;
            _currentWorkspaceFolderPath = folderPath;
            ResetExplorerNavigation();
            _workspaceFilterText = string.Empty;
            OnPropertyChanged(nameof(WorkspaceFilterText));
            IsExplorerVisible = true;
            await ReloadWorkspaceItemsAsync(logOperation: true);
            await RefreshGitRepositoryAsync(logOperation: true);
            await NavigateExplorerDirectoryAsync(folderPath, CancellationToken.None, persistLocation: false);
        }

        public void OpenSelectedWorkspaceItem()
        {
            if (SelectedWorkspaceItem is null || SelectedWorkspaceItem.IsPlaceholder)
            {
                StatusText = "No workspace item selected";
                return;
            }

            if (SelectedWorkspaceItem.IsDirectory)
            {
                StatusText = $"Folder selected: {SelectedWorkspaceItem.DisplayName}";
                return;
            }

            if (HasRemoteWorkspace) { _ = OpenSelectedRemoteWorkspaceItemAsync(SelectedWorkspaceItem.FullPath); return; }
            OpenFileFromPath(SelectedWorkspaceItem.FullPath);
        }

        public void OpenFileFromPath(string filePath)
        {
            _ = TryOpenFileFromPathCore(filePath, addToRecentFiles: true, logOperation: true, out _);
        }

        public bool TryOpenFileFromPath(string filePath, out string? failureReason)
        {
            return TryOpenFileFromPathCore(filePath, addToRecentFiles: true, logOperation: true, out failureReason);
        }

        public IReadOnlyList<string> GetRecentFilePathsSnapshot()
        {
            return _recentFilePaths.ToList();
        }

        public bool RemoveRecentFilePath(string filePath)
        {
            var normalizedPath = NormalizeStoredPath(filePath);
            if (normalizedPath is null)
            {
                return false;
            }

            return _recentFilePaths.RemoveAll(existingPath => string.Equals(existingPath, normalizedPath, StringComparison.OrdinalIgnoreCase)) > 0;
        }

        public bool SaveSelectedTab()
        {
            if (SelectedTab is null)
            {
                StatusText = "No script tab selected";
                return false;
            }

            if (string.IsNullOrWhiteSpace(SelectedTab.FilePath))
            {
                StatusText = "Use Save As to choose a file name";
                return false;
            }

            return SaveTabCore(SelectedTab);
        }

        public bool SaveSelectedTabAs(string filePath)
        {
            if (SelectedTab is null)
            {
                StatusText = "No script tab selected";
                return false;
            }

            return SaveTabAsCore(SelectedTab, filePath);
        }

        public string GetSuggestedSaveFileName()
        {
            return GetSuggestedSaveFileName(SelectedTab);
        }

        public async Task ExportSelectedTabAsExeAsync()
        {
            await OnExportAsExeAsync();
        }

        /// <summary>
        /// Called after a debug session ends to ensure the ConPTY terminal is running.
        /// Starts the session if it is not already running; does nothing if it is healthy.
        /// </summary>
        public async Task EnsureConsoleRestoredAsync()
        {
            TerminalStartupTrace.Write("ENSURE_CONSOLE_RESTORED_ENTER", $"viewModelId={GetHashCode():X8}; runtime={(EffectiveRuntimeInfo is null ? "null" : "non-null")}");
            StartupLifecycleTrace.Write("MainWindowViewModel.EnsureConsoleRestoredAsync", "ENTER", $"runtime={EffectiveRuntimeInfo?.LaunchExecutablePath ?? "(none)"}");
            var runtime = EffectiveRuntimeInfo;
            if (runtime is null)
            {
                TerminalStartupTrace.Write("ENSURE_CONSOLE_RESTORED_EARLY_EXIT", "reason=runtime-null");
                PostToUi(UpdateConsoleSessionPresentation);
                return;
            }

            await EnsureConsoleSessionAsync(runtime, forceRestart: false, logOperation: false).ConfigureAwait(false);
            TerminalStartupTrace.Write("ENSURE_CONSOLE_RESTORED_EXIT", $"sessionRunning={_liveConsoleService.IsSessionRunning}");
            StartupLifecycleTrace.Write("MainWindowViewModel.EnsureConsoleRestoredAsync", "EXIT", $"sessionRunning={_liveConsoleService.IsSessionRunning}");
        }

        /// <summary>
        /// Registers terminal session controls. Authoritative visible output is
        /// wired by the shell through bounded PSES ingress.
        /// </summary>
        public void SetTerminalSessionControls(
            Action clearTerminal,
            Action? focusTerminal = null,
            Action<int>? beginTerminalOutputGeneration = null,
            Action<int>? invalidateTerminalOutputGeneration = null,
            Func<bool>? isTerminalFocused = null,
            Func<TerminalFocusRestoreReadiness>? terminalFocusRestoreReadiness = null,
            Func<int, CancellationToken, Task<TerminalFocusRestoreResult>>? restoreTerminalFocus = null,
            Action? normalizeTerminalInteractiveState = null,
            Action? reconcileAuthoritativeClear = null,
            Action<string>? requestTerminalWarmStart = null,
            Func<Guid, Func<CancellationToken, Task<bool>>, Task>? clearNativeRemote = null)
        {
            _clearNativeRemoteSink = clearNativeRemote;
            _clearTerminalSink  = clearTerminal;
            _focusTerminalSink  = focusTerminal;
            _normalizeTerminalInteractiveStateSink = normalizeTerminalInteractiveState;
            _reconcileAuthoritativeClearSink = reconcileAuthoritativeClear;
            _beginTerminalOutputGenerationSink = beginTerminalOutputGeneration;
            _invalidateTerminalOutputGenerationSink = invalidateTerminalOutputGeneration;
            _isTerminalFocusedSink = isTerminalFocused;
            _terminalFocusRestoreReadinessSink = terminalFocusRestoreReadiness;
            _restoreTerminalFocusSink = restoreTerminalFocus;
            _terminalWarmStartRequestSink = requestTerminalWarmStart;
        }

        /// <summary>
        /// Captures terminal focus before a Reset Console button click moves focus to the
        /// button. The request is consumed only by the replacement terminal generation.
        /// </summary>
        public void PrepareTerminalFocusRestoreForReset()
        {
            var terminalHadFocus = _isTerminalFocusedSink?.Invoke() == true;
            _preparedTerminalFocusIntent = _terminalFocusRestorePolicy.Capture(
                terminalHadFocus,
                Volatile.Read(ref _currentTerminalGeneration));
            AppLogger.Info(
                "Terminal",
                $"Reset Console focus intent captured. Requested={_preparedTerminalFocusIntent.IsRequested}, PreviousGeneration={_preparedTerminalFocusIntent.PreviousGeneration}.");
            DeveloperDiagnostics.LogDecision(
                "Terminal",
                "ResetConsoleFocusIntent",
                "Captured pre-reset terminal focus ownership.",
                terminalHadFocus ? "Created" : "NotTerminalFocused",
                new Dictionary<string, object?>
                {
                    ["previousGeneration"] = _preparedTerminalFocusIntent.PreviousGeneration,
                    ["terminalHadFocus"] = terminalHadFocus
                });
        }

        /// <summary>Called by the shell when focus moves outside the terminal during reset.</summary>
        public void NotifyTerminalFocusOwnershipChanged(bool terminalHasFocus)
        {
            if (terminalHasFocus || !_terminalFocusRestorePolicy.Cancel())
            {
                return;
            }

            _preparedTerminalFocusIntent = TerminalFocusRestoreIntent.None;
            AppLogger.Info("Terminal", "Reset Console focus intent canceled because focus moved outside the terminal.");
            DeveloperDiagnostics.LogDecision(
                "Terminal",
                "ResetConsoleFocusIntent",
                "Canceled pending terminal focus restoration because the user selected another control.",
                "UserFocusMoved");
        }

        /// <summary>Called after xterm/WebView2 renderer readiness is reported by the shell.</summary>
        public void NotifyTerminalRendererReady()
        {
            // Renderer readiness is a presentation boundary. The backend may have
            // reached Running before xterm/WebView2 was ready, so refresh the visible
            // session projection here without restarting or otherwise touching the
            // already-running PowerShell process.
            TerminalStartupTrace.Write("PRESENTATION_RENDERER_READY", $"viewModelId={GetHashCode():X8}; backendRunning={_liveConsoleService.IsSessionRunning}; activeRuntime={_liveConsoleService.ActiveRuntime?.LaunchExecutablePath ?? "(none)"}; uiThread={_uiSynchronizationContext is null || SynchronizationContext.Current == _uiSynchronizationContext}");
            UpdateConsoleSessionPresentation();
            // Renderer readiness is presentation-only. Backend session-start and
            // prompt observations own interactive admission state.
            RequestTerminalFocusAfterReset(Volatile.Read(ref _currentTerminalGeneration), "RendererReady");
        }

        /// <summary>
        /// Writes raw data directly to the ConPTY input pipe (keystroke forwarding
        /// from xterm.js). No sentinel is appended.
        /// </summary>
        public async Task WriteRawInputAsync(string data)
        {
            if (string.IsNullOrEmpty(data))
            {
                return;
            }

            try
            {
                var inputOperationOrder = Interlocked.Increment(ref _terminalInputOperationSequence);
                var capturedSnapshotsValid = _interactiveTerminalCoordinator.TryCaptureInputOwnershipSnapshots(
                    _terminalOutputMultiplexer,
                    out var interactiveBeforeInput,
                    out var multiplexerBeforeInput);
                var inputClass = TerminalInputClassifier.Classify(data);
                var interactiveStateBeforeInput = interactiveBeforeInput.State;
                TerminalInputOwnershipPolicy.TryGetOwnershipState(inputClass, data, interactiveStateBeforeInput, out var requestedInputState);
                var runtimeBeforeInput = _runtimeSessionCoordinator?.Snapshot;
                var profileStartupInputAvailable = _liveConsoleService is IPowerShellProfileSessionControl profileControl &&
                    profileControl.IsProfileStartupInputAvailable;
                var runtimeOwnerActive = TerminalInputOwnershipPolicy.HasActiveExecutionOwner(
                    IsExecutionRunning,
                    IsStopInProgress,
                    IsDebugSessionActive,
                    _liveConsoleService.IsCommandInProgress,
                    runtimeBeforeInput);
                DeveloperDiagnostics.LogInfo("Terminal", "Console input ownership decision started.", new Dictionary<string, object?>
                {
                    ["inputClass"] = inputClass,
                    ["inputLength"] = data.Length,
                    ["previousInteractiveState"] = interactiveStateBeforeInput.ToString(),
                    ["requestedInteractiveState"] = requestedInputState.ToString(),
                    ["runtimeGeneration"] = runtimeBeforeInput?.Generation,
                    ["terminalGeneration"] = interactiveBeforeInput.Generation,
                    ["interactionRevision"] = interactiveBeforeInput.Revision,
                    ["multiplexerRevision"] = multiplexerBeforeInput.Revision,
                    ["inputOperationOrder"] = inputOperationOrder,
                    ["runtimeState"] = runtimeBeforeInput?.State.ToString(),
                    ["runtimeInputWritable"] = runtimeBeforeInput?.InputWritable,
                    ["profileStartupInputAvailable"] = profileStartupInputAvailable,
                    ["runtimeOwnerActive"] = runtimeOwnerActive,
                    ["executionRunning"] = IsExecutionRunning,
                    ["cancellationRequested"] = _structuredExecutionCancellation?.IsCancellationRequested,
                    ["contentOmitted"] = true
                });
                AppLogger.Debug("Console", $"ViewModel forwarding raw terminal input to LiveConsoleService. Length={data.Length}.");
                if (_runtimeSessionCoordinator is not null)
                {
                    var session = runtimeBeforeInput;
                    if (session is null)
                        throw new InvalidOperationException("The runtime session snapshot was unavailable at input admission.");
                    if (profileStartupInputAvailable)
                    {
                        // A native profile may be waiting on Read-Host before the PSES
                        // editor bridge and runtime-ready snapshot can be published. Keep
                        // those keystrokes on the same owned ConPTY generation; the
                        // service admits them only while that profile startup is active.
                        await _liveConsoleService.WriteRawInputAsync(data).ConfigureAwait(false);
                    }
                    else
                    {
                        await _runtimeSessionCoordinator.WriteRawInputAsync(
                            session.SessionId,
                            session.Generation,
                            data).ConfigureAwait(false);
                    }
                }
                else
                {
                    await _liveConsoleService.WriteRawInputAsync(data).ConfigureAwait(false);
                }
                // Update interactive ownership only after the active transport
                // admits the bytes. Rejected input must not strand Run disabled.
                if (capturedSnapshotsValid)
                    TerminalInputOwnershipPolicy.TryPublishAcceptedInput(
                        _interactiveTerminalCoordinator,
                        _terminalOutputMultiplexer,
                        interactiveBeforeInput,
                        multiplexerBeforeInput,
                        inputOperationOrder,
                        inputClass,
                        data,
                        runtimeOwnerActive,
                        () => IsInputOwnershipRuntimeCurrent(runtimeBeforeInput));
                Interlocked.Exchange(ref _terminalInputRejectionEpisode, 0);
                DeveloperDiagnostics.LogInfo("Terminal", "Console input write accepted.", new Dictionary<string, object?>
                {
                    ["inputClass"] = inputClass,
                    ["inputLength"] = data.Length,
                    ["sessionGeneration"] = _runtimeSessionCoordinator?.Snapshot.Generation,
                    ["interactiveState"] = _interactiveTerminalCoordinator.State.ToString(),
                    ["contentOmitted"] = true
                });
                if (ExecutionCorrelationTelemetry.Shared.IsEnabled && inputClass == "Enter")
                {
                    var runtimeAfterInput = _runtimeSessionCoordinator?.Snapshot;
                    ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("TerminalEnterAccepted",
                        RequestCorrelation: "terminal-session", RuntimeSessionId: runtimeAfterInput?.SessionId,
                        RuntimeGeneration: runtimeAfterInput?.Generation,
                        TerminalGeneration: _liveConsoleService.CurrentSessionGeneration,
                        ProcessId: _liveConsoleService.ProcessId,
                        InteractiveState: _interactiveTerminalCoordinator.State.ToString(),
                        RuntimeState: runtimeAfterInput?.State.ToString(), Reason: "transport-write-accepted"));
                }
                if (ExecutionCorrelationTelemetry.Shared.IsEnabled &&
                    inputClass is ("FunctionKeyF8" or "CtrlC"))
                {
                    var runtimeAfterControl = _runtimeSessionCoordinator?.Snapshot;
                    ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("TerminalControlAccepted",
                        RequestCorrelation: "terminal-session", RuntimeSessionId: runtimeAfterControl?.SessionId,
                        RuntimeGeneration: runtimeAfterControl?.Generation,
                        TerminalGeneration: _liveConsoleService.CurrentSessionGeneration,
                        ProcessId: _liveConsoleService.ProcessId,
                        InteractiveState: _interactiveTerminalCoordinator.State.ToString(),
                        RuntimeState: runtimeAfterControl?.State.ToString(), Reason: inputClass));
                }
            }
            catch (Exception ex)
            {
                if (ExecutionCorrelationTelemetry.Shared.IsEnabled && TerminalInputClassifier.Classify(data) == "Enter")
                {
                    var runtimeAfterRejection = _runtimeSessionCoordinator?.Snapshot;
                    ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("TerminalEnterRejected",
                        RequestCorrelation: "terminal-session", RuntimeSessionId: runtimeAfterRejection?.SessionId,
                        RuntimeGeneration: runtimeAfterRejection?.Generation,
                        TerminalGeneration: _liveConsoleService.CurrentSessionGeneration,
                        ProcessId: _liveConsoleService.ProcessId, Reason: ex.GetType().Name,
                        InteractiveState: _interactiveTerminalCoordinator.State.ToString(),
                        RuntimeState: runtimeAfterRejection?.State.ToString()));
                }
                var rejectedInputClass = TerminalInputClassifier.Classify(data);
                if (ExecutionCorrelationTelemetry.Shared.IsEnabled &&
                    rejectedInputClass is ("FunctionKeyF8" or "CtrlC"))
                {
                    var runtimeAfterRejection = _runtimeSessionCoordinator?.Snapshot;
                    ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("TerminalControlRejected",
                        RequestCorrelation: "terminal-session", RuntimeSessionId: runtimeAfterRejection?.SessionId,
                        RuntimeGeneration: runtimeAfterRejection?.Generation,
                        TerminalGeneration: _liveConsoleService.CurrentSessionGeneration,
                        ProcessId: _liveConsoleService.ProcessId, Reason: rejectedInputClass + ":" + ex.GetType().Name,
                        InteractiveState: _interactiveTerminalCoordinator.State.ToString(),
                        RuntimeState: runtimeAfterRejection?.State.ToString()));
                }
                AppLogger.Warning(
                    "Console",
                    $"Raw terminal input could not be forwarded. Length={data.Length}, ExceptionType={ex.GetType().Name}, ContentOmitted=True.");
                DeveloperDiagnostics.LogException(
                    "Terminal",
                    ex,
                    "Raw terminal input forwarding failed.",
                    new Dictionary<string, object?>
                    {
                        ["inputLength"] = data.Length,
                        ["interactiveStateAfterFailure"] = _interactiveTerminalCoordinator.State.ToString(),
                        ["sessionGenerationAfterFailure"] = _runtimeSessionCoordinator?.Snapshot.Generation,
                        ["runtimeStateAfterFailure"] = _runtimeSessionCoordinator?.Snapshot.State.ToString(),
                        ["runtimeInputWritableAfterFailure"] = _runtimeSessionCoordinator?.Snapshot.InputWritable,
                        ["executionRunning"] = IsExecutionRunning,
                        ["cancellationRequested"] = _structuredExecutionCancellation?.IsCancellationRequested,
                        ["contentOmitted"] = true
                    });
                if (Interlocked.Exchange(ref _terminalInputRejectionEpisode, 1) == 0)
                {
                    PostToUi(() =>
                    {
                        StatusText = "Console input delivery could not be verified. Check the session state or use Reset Console.";
                        UpdateConsoleSessionPresentation();
                    });
                }
                throw;
            }
        }

        /// <summary>
        /// Resizes the ConPTY pseudo-console using exact character-grid dimensions
        /// reported by xterm.js (cols/rows), bypassing the pixel estimate.
        /// </summary>
        public void ResizeConsole(int cols, int rows)
        {
            _liveConsoleService.ResizeConsole(cols, rows);
        }

        public bool TryPrepareForApplicationClose()
        {
            foreach (var tab in new List<EditorTabViewModel>(OpenTabs))
            {
                FlushRecoverySnapshot(tab, "ApplicationClosePrompt");
                if (!TryHandleUnsavedChanges(tab))
                {
                    FlushRecoverySnapshot(tab, "ApplicationCloseCanceled");
                    StatusText = "Application close canceled";
                    return false;
                }
            }

            try
            {
                _runtimeLaunchVerificationCancellationTokenSource?.Cancel();
            }
            catch
            {
                // Best effort shutdown only.
            }

            return true;
        }

        public bool ProcessStartupDocumentRecovery(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_startupRecoveryProcessed)
            {
                return false;
            }

            _startupRecoveryProcessed = true;
            if (_startupRecoveryCandidates.Count == 0)
            {
                return false;
            }

            var handledCount = 0;
            foreach (var candidate in _startupRecoveryCandidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var decision = _userPromptService.ShowDocumentRecoveryPrompt(candidate);
                DeveloperDiagnostics.LogDecision(
                    "CrashRecovery",
                    "StartupRecoveryDecision",
                    "The user selected a startup recovery action.",
                    decision.ToString(),
                    new Dictionary<string, object?>
                    {
                        ["recoveryId"] = candidate.RecoveryId,
                        ["originalPath"] = candidate.OriginalFilePath,
                        ["isUntitled"] = candidate.IsUntitled,
                        ["contentLength"] = candidate.Content?.Length ?? 0,
                        ["originalFileStatus"] = candidate.OriginalFileStatus.ToString()
                    });

                switch (decision)
                {
                    case DocumentRecoveryAction.Restore:
                        if (RestoreRecoveredDocument(candidate, selectTab: true) is not null)
                        {
                            handledCount++;
                        }

                        break;

                    case DocumentRecoveryAction.SaveAs:
                        var restoredTab = RestoreRecoveredDocument(candidate, selectTab: true);
                        if (restoredTab is not null)
                        {
                            handledCount++;
                            if (restoredTab.IsRemoteOwned)
                            {
                                StatusText = "Remote recovery restored. Reconnect to save remotely or use Save Local Copy.";
                                break;
                            }
                            var saveAsPath = _userPromptService.ShowSaveFileDialog(GetSuggestedSaveFileName(restoredTab));
                            if (!string.IsNullOrWhiteSpace(saveAsPath))
                            {
                                SaveTabAsCore(restoredTab, saveAsPath);
                            }
                        }

                        break;

                    case DocumentRecoveryAction.Discard:
                        _documentRecoveryService.DiscardRecovery(candidate.RecoveryId);
                        handledCount++;
                        break;

                    default:
                        break;
                }
            }

            if (handledCount > 0)
            {
                StatusText = $"Crash recovery processed {handledCount} item(s)";
                OnPropertyChanged(nameof(OpenTabCountText));
                OnPropertyChanged(nameof(ActiveDocumentText));
                RefreshCommandStates();
            }

            if (OpenTabs.Count == 0)
            {
                CreateInitialTab();
            }

            return handledCount > 0;
        }

        public void FlushPendingRecoveryWrites()
        {
            foreach (var tab in OpenTabs.ToArray())
            {
                FlushRecoverySnapshot(tab, "ExplicitFlush");
            }
        }

        private EditorTabViewModel? RestoreRecoveredDocument(DocumentRecoveryCandidate candidate, bool selectTab)
        {
            if (candidate is null || string.IsNullOrWhiteSpace(candidate.RecoveryId))
            {
                return null;
            }

            var tab = FindTabForRecovery(candidate);
            if (tab is null)
            {
                tab = new EditorTabViewModel(
                    string.IsNullOrWhiteSpace(candidate.DisplayName) ? "Recovered Untitled.ps1" : candidate.DisplayName,
                    candidate.Content ?? string.Empty,
                    candidate.OriginalFilePath,
                    candidate.RecoveryId,
                    candidate.RemoteDocument);
                OpenTabs.Add(tab);
            }
            else
            {
                tab.SetRecoveryId(candidate.RecoveryId);
                tab.Content = candidate.Content ?? string.Empty;
            }
            if (candidate.RemoteDocument is not null)
            {
                tab.RemoteContentHash = candidate.RemoteContentHash;
                tab.RemoteEncoding = RestoreRemoteEncoding(candidate.RemoteEncodingCodePage, candidate.RemoteEncodingPreamble);
            }

            if (!string.IsNullOrWhiteSpace(candidate.OriginalFilePath))
            {
                tab.SetLastKnownFileState(
                    candidate.OriginalLastWriteTimeUtc,
                    candidate.OriginalLength,
                    candidate.OriginalContentSha256);
            }
            else
            {
                tab.ClearLastKnownFileMetadata();
            }

            tab.MarkRecovered(BuildRecoveryNotice(candidate));
            ScheduleRecoverySnapshot(tab, "RecoveredDocumentRestored");

            if (selectTab)
            {
                SelectedTab = tab;
            }

            OnPropertyChanged(nameof(OpenTabCountText));
            OnPropertyChanged(nameof(ActiveDocumentText));
            return tab;
        }

        private EditorTabViewModel? FindTabForRecovery(DocumentRecoveryCandidate candidate)
        {
            if (candidate.RemoteDocument?.Path is not null)
            {
                return OpenTabs.FirstOrDefault(tab => candidate.RemoteDocument.Matches(tab.RemoteDocument));
            }

            if (candidate.RemoteDocument is null && !string.IsNullOrWhiteSpace(candidate.OriginalFilePath))
            {
                var normalizedPath = NormalizeStoredPath(candidate.OriginalFilePath);
                if (normalizedPath is not null)
                {
                    foreach (var tab in OpenTabs)
                    {
                        if (!tab.IsRemoteOwned && !string.IsNullOrWhiteSpace(tab.FilePath) &&
                            string.Equals(NormalizeStoredPath(tab.FilePath), normalizedPath, StringComparison.OrdinalIgnoreCase))
                        {
                            return tab;
                        }
                    }
                }
            }

            foreach (var tab in OpenTabs)
            {
                if (string.Equals(tab.RecoveryId, candidate.RecoveryId, StringComparison.Ordinal))
                {
                    return tab;
                }
            }

            return null;
        }

        private static string BuildRecoveryNotice(DocumentRecoveryCandidate candidate)
        {
            var original = string.IsNullOrWhiteSpace(candidate.OriginalFilePath)
                ? "This was an untitled document."
                : $"Original file: {candidate.OriginalFilePath}";
            return $"{original} {candidate.StatusDescription} Recovered content is temporary until you save it.";
        }

        private void OpenTabs_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.OldItems is not null)
            {
                foreach (EditorTabViewModel tab in e.OldItems)
                {
                    tab.PropertyChanged -= EditorTab_PropertyChanged;
                    DiscardRecoverySafely(tab.RecoveryId);
                }
            }

            if (e.NewItems is not null)
            {
                foreach (EditorTabViewModel tab in e.NewItems)
                {
                    tab.PropertyChanged += EditorTab_PropertyChanged;
                    ScheduleRecoverySnapshot(tab, "TabAdded");
                }
            }
        }

        private void EditorTab_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (sender is not EditorTabViewModel tab)
            {
                return;
            }

            if (string.Equals(e.PropertyName, nameof(EditorTabViewModel.DocumentRevision), StringComparison.Ordinal) ||
                (string.Equals(e.PropertyName, nameof(EditorTabViewModel.IsDirty), StringComparison.Ordinal) && !tab.IsDirty) ||
                string.Equals(e.PropertyName, nameof(EditorTabViewModel.FilePath), StringComparison.Ordinal))
            {
                ScheduleRecoverySnapshot(tab, $"PropertyChanged:{e.PropertyName}");
            }

            if (string.Equals(e.PropertyName, nameof(EditorTabViewModel.IsDirty), StringComparison.Ordinal))
            {
                OnPropertyChanged(nameof(CanSwitchBranches));
                OnPropertyChanged(nameof(BranchSwitchDisabledReason));
                RefreshGitCommands();
            }
        }

        private void ScheduleRecoverySnapshot(EditorTabViewModel tab, string reason)
        {
            if (tab is null)
            {
                return;
            }

            if (!tab.IsDirty)
            {
                DiscardRecoverySafely(tab.RecoveryId);
                return;
            }

            var snapshot = CreateRecoverySnapshot(tab);
            if (snapshot is null)
            {
                return;
            }

            PendingRecoveryWrite? previousWrite;
            PendingRecoveryWrite pendingWrite;
            lock (_pendingRecoveryWritesSync)
            {
                _pendingRecoveryWrites.TryGetValue(tab.RecoveryId, out previousWrite);
                pendingWrite = new PendingRecoveryWrite(snapshot, previousWrite?.PersistenceGate);
                _pendingRecoveryWrites[tab.RecoveryId] = pendingWrite;
            }
            StopRecoveryWriteTimer(previousWrite);
            var interval = Math.Max(250, _documentRecoveryService.RecoveryWriteDelay.TotalMilliseconds);
            var timer = new System.Timers.Timer(interval)
            {
                AutoReset = false,
                Enabled = false
            };
            timer.Elapsed += (_, _) => PersistPendingRecoveryWrite(pendingWrite);
            pendingWrite.Timer = timer;
            timer.Start();

            DeveloperDiagnostics.LogInfo(
                "CrashRecovery",
                "Recovery snapshot write scheduled.",
                new Dictionary<string, object?>
                {
                    ["recoveryId"] = tab.RecoveryId,
                    ["reason"] = reason,
                    ["delayMilliseconds"] = interval,
                    ["contentLength"] = snapshot.TextSnapshot.TextLength,
                    ["originalPath"] = snapshot.OriginalFilePath,
                    ["isUntitled"] = snapshot.IsUntitled
                });
        }

        private bool FlushRecoverySnapshot(EditorTabViewModel tab, string reason)
        {
            if (tab is null || !tab.IsDirty)
            {
                return false;
            }

            var snapshot = CreateRecoverySnapshot(tab);
            if (snapshot is null)
            {
                return false;
            }

            PendingRecoveryWrite? pendingWrite;
            PendingRecoveryWrite? previousWrite = null;
            Task<bool>? waitForWrite = null;
            lock (_pendingRecoveryWritesSync)
            {
                _pendingRecoveryWrites.TryGetValue(tab.RecoveryId, out pendingWrite);
                if (pendingWrite is not null && pendingWrite.Snapshot.TextSnapshot.Revision == snapshot.TextSnapshot.Revision)
                {
                    if (!pendingWrite.TryClaimSave())
                    {
                        DeveloperDiagnostics.LogDecision(
                            "CrashRecovery",
                            "RecoverySnapshotFlush",
                            "Recovery snapshot flush is waiting for the scheduled write of the same document revision.",
                            "AwaitSameRevision",
                            new Dictionary<string, object?>
                            {
                                ["recoveryId"] = tab.RecoveryId,
                                ["reason"] = reason,
                                ["revision"] = snapshot.TextSnapshot.Revision
                            });
                        waitForWrite = pendingWrite.Completion.Task;
                    }
                }
                else
                {
                    previousWrite = pendingWrite;
                    pendingWrite = new PendingRecoveryWrite(snapshot, previousWrite?.PersistenceGate);
                    _pendingRecoveryWrites[tab.RecoveryId] = pendingWrite;
                    pendingWrite.TryClaimSave();
                }
            }

            if (waitForWrite is not null)
                return waitForWrite.GetAwaiter().GetResult();

            StopRecoveryWriteTimer(previousWrite);
            var saved = PersistClaimedRecoveryWrite(pendingWrite);
            DeveloperDiagnostics.LogDecision(
                "CrashRecovery",
                "RecoverySnapshotFlush",
                "Recovery snapshot flush requested.",
                saved ? "Saved" : "Failed",
                new Dictionary<string, object?>
                {
                    ["recoveryId"] = tab.RecoveryId,
                    ["reason"] = reason,
                    ["contentLength"] = snapshot.TextSnapshot.TextLength,
                    ["originalPath"] = snapshot.OriginalFilePath,
                    ["isUntitled"] = snapshot.IsUntitled
                });
            return saved;
        }

        private PendingRecoverySnapshot? CreateRecoverySnapshot(EditorTabViewModel tab)
        {
            if (tab is null || string.IsNullOrWhiteSpace(tab.RecoveryId))
            {
                return null;
            }

            return new PendingRecoverySnapshot(
                tab.RecoveryId,
                tab.RemoteDocument is null ? NormalizeStoredPath(tab.FilePath) : tab.RemoteDocument.Path,
                tab.Title,
                tab.CaptureContentSnapshot(),
                DateTime.UtcNow,
                tab.LastKnownFileWriteTimeUtc,
                tab.LastKnownFileLength,
                tab.LastKnownFileContentSha256,
                string.IsNullOrWhiteSpace(tab.FilePath),
                tab.RemoteDocument, tab.RemoteContentHash, tab.RemoteEncoding.CodePage,
                tab.RemoteEncoding.GetPreamble().Length > 0);
        }

        private void ClearRecoveryStateForTab(EditorTabViewModel tab, string reason)
        {
            DiscardRecoverySafely(tab.RecoveryId);
            tab.ClearRecoveryNotice();
            DeveloperDiagnostics.LogInfo(
                "CrashRecovery",
                "Tab recovery state cleared.",
                new Dictionary<string, object?>
                {
                    ["recoveryId"] = tab.RecoveryId,
                    ["reason"] = reason,
                    ["filePath"] = tab.FilePath
                });
        }

        private void PersistPendingRecoveryWrite(PendingRecoveryWrite pendingWrite)
        {
            if (!pendingWrite.TryClaimSave())
                return;

            PersistClaimedRecoveryWrite(pendingWrite);
        }

        private bool PersistClaimedRecoveryWrite(PendingRecoveryWrite pendingWrite)
        {
            var saved = false;
            try
            {
                lock (pendingWrite.PersistenceGate)
                {
                    lock (_pendingRecoveryWritesSync)
                    {
                        if (!_pendingRecoveryWrites.TryGetValue(pendingWrite.Snapshot.RecoveryId, out var current) ||
                            !ReferenceEquals(current, pendingWrite))
                        {
                            pendingWrite.Completion.TrySetResult(false);
                            return false;
                        }
                    }

                    saved = _documentRecoveryService.SaveSnapshot(pendingWrite.Snapshot.ToRecoverySnapshot());
                }
            }
            catch (Exception ex)
            {
                DeveloperDiagnostics.LogException("CrashRecovery", ex, "Recovery snapshot persistence failed.", new Dictionary<string, object?>
                {
                    ["recoveryId"] = pendingWrite.Snapshot.RecoveryId,
                    ["revision"] = pendingWrite.Snapshot.TextSnapshot.Revision
                });
            }
            finally
            {
                lock (_pendingRecoveryWritesSync)
                {
                    if (_pendingRecoveryWrites.TryGetValue(pendingWrite.Snapshot.RecoveryId, out var current) &&
                        ReferenceEquals(current, pendingWrite))
                        _pendingRecoveryWrites.Remove(pendingWrite.Snapshot.RecoveryId);
                }
                pendingWrite.Completion.TrySetResult(saved);
                StopRecoveryWriteTimer(pendingWrite);
            }

            return saved;
        }

        private void DiscardRecoverySafely(string recoveryId)
        {
            PendingRecoveryWrite? pendingWrite;
            lock (_pendingRecoveryWritesSync)
            {
                _pendingRecoveryWrites.Remove(recoveryId, out pendingWrite);
            }

            StopRecoveryWriteTimer(pendingWrite);
            var persistenceGate = pendingWrite?.PersistenceGate ?? new object();
            lock (persistenceGate)
            {
                _documentRecoveryService.DiscardRecovery(recoveryId);
            }
        }

        private static void StopRecoveryWriteTimer(PendingRecoveryWrite? pendingWrite)
        {
            if (pendingWrite?.Timer is not { } timer)
                return;

            timer.Stop();
            timer.Dispose();
        }

        public async Task<bool> ShutdownTerminalAsync(CancellationToken cancellationToken = default)
        {
            CancelPendingTerminalFocusRestore("ApplicationShutdown");
            var operationId = $"TerminalShutdown-{Guid.NewGuid():N}";
            using var scope = DeveloperDiagnostics.BeginTimedOperation(
                "Terminal",
                "ApplicationShutdown",
                "Awaiting bounded terminal teardown for application shutdown.",
                operationId: operationId);

            try
            {
                var succeeded = await _liveConsoleService
                    .ShutdownAsync(cancellationToken)
                    .ConfigureAwait(false);
                AppLogger.Info(
                    "Console",
                    $"Application terminal shutdown completed. OperationId={operationId}, Succeeded={succeeded}.");
                return succeeded;
            }
            catch (Exception ex)
            {
                AppLogger.Error(
                    "Console",
                    $"Application terminal shutdown failed. OperationId={operationId}.",
                    ex);
                DeveloperDiagnostics.LogException(
                    "Terminal",
                    ex,
                    "Application terminal shutdown failed.",
                    new Dictionary<string, object?>
                    {
                        ["operationId"] = operationId
                    });
                return false;
            }
        }

        public ApplicationSettings CreateApplicationSettingsSnapshot()
        {
            var reopenFilePaths = new List<string>();
            var reopenDocuments = new List<OpenDocumentState>();

            foreach (var tab in OpenTabs)
            {
                if (!tab.IsRemoteOwned && !string.IsNullOrWhiteSpace(tab.FilePath) && File.Exists(tab.FilePath))
                {
                    reopenFilePaths.Add(tab.FilePath);
                    reopenDocuments.Add(CreateOpenDocumentState(tab));
                }
            }

            var settings = new ApplicationSettings
            {
                IsExplorerVisible = IsExplorerVisible,
                UiScalePercent = UiScalePercentage,
                LastWorkspaceFolderPath = !string.IsNullOrWhiteSpace(HasRemoteWorkspace ? _localWorkspaceBeforeRemote : _currentWorkspaceFolderPath) &&
                    Directory.Exists(HasRemoteWorkspace ? _localWorkspaceBeforeRemote : _currentWorkspaceFolderPath)
                    ? (HasRemoteWorkspace ? _localWorkspaceBeforeRemote : _currentWorkspaceFolderPath)
                    : null,
                LastLocalExplorerPath = _lastLocalExplorerPath,
                RemoteExplorerLocations = _remoteExplorerLocations.ToList(),
                SelectedRuntimeExecutablePath = SelectedRuntimeItem?.RuntimeInfo.LaunchExecutablePath ?? _preferredRuntimeItem?.RuntimeInfo.LaunchExecutablePath,
                SelectedTabFilePath = SelectedTab?.IsRemoteOwned == true ? null : SelectedTab?.FilePath,
                RecentFilePaths = new List<string>(_recentFilePaths),
                RemoteRecentFiles = GetRemoteRecentFiles().ToList(),
                RemoteOpenDocuments = _pendingRemoteOpen.Concat(OpenTabs.Where(t => t.RemoteDocument?.Path is not null)
                    .Select(t => t.RemoteDocument!)).Distinct().ToList(),
                RemoteWorkspace = _remoteWorkspaceEndpoint is { } endpoint && _currentWorkspaceFolderPath is { } remotePath
                    ? new(endpoint, remotePath) : _pendingRemoteWorkspace,
                ReopenFilePaths = reopenFilePaths,
                RemoteComputers = RemoteComputers.ToList(),
                ReopenDocuments = reopenDocuments
            };

            TrySetOptionalProperty(settings, "Theme", _currentThemeName);
            TrySetOptionalProperty(settings, "EditorZoomLevel", _editorZoomLevel);
            TrySetOptionalProperty(settings, "EditorSelectionBackgroundHex", _editorSelectionBackgroundHex);
            TrySetOptionalProperty(settings, "EditorCurrentLineBackgroundHex", _editorCurrentLineBackgroundHex);
            TrySetOptionalProperty(settings, "ForceHighContrastSelectedText", _forceHighContrastSelectedText);

            return settings;
        }

        private void RestorePersistedState(ApplicationSettings? settings)
        {
            if (settings is null)
            {
                return;
            }

            RestoreRemoteComputers(settings.RemoteComputers);
            IsExplorerVisible = settings.IsExplorerVisible;
            _selectedRuntimeExecutablePathToRestore = NormalizeStoredRuntimePath(settings.SelectedRuntimeExecutablePath);

            var persistedTheme = TryGetOptionalStringProperty(settings, "Theme");
            if (!string.IsNullOrWhiteSpace(persistedTheme))
            {
                _currentThemeName = persistedTheme;
            }

            var persistedEditorZoomLevel = TryGetOptionalNullableDoubleProperty(settings, "EditorZoomLevel");
            if (persistedEditorZoomLevel.HasValue)
            {
                EditorZoomLevel = persistedEditorZoomLevel.Value;
            }

            EditorSelectionBackgroundHex = TryGetOptionalStringProperty(settings, "EditorSelectionBackgroundHex");
            EditorCurrentLineBackgroundHex = TryGetOptionalStringProperty(settings, "EditorCurrentLineBackgroundHex");
            ForceHighContrastSelectedText = TryGetOptionalBoolProperty(settings, "ForceHighContrastSelectedText") ?? true;
            _selectedTabFilePathToRestore = NormalizeStoredPath(settings.SelectedTabFilePath);
            _remoteRecent.Clear();
            foreach (var document in (settings.RemoteRecentFiles ?? new()).AsEnumerable().Reverse()) AddRemoteRecent(document);
            _pendingRemoteOpen.Clear();
            _pendingRemoteOpen.AddRange(settings.RemoteOpenDocuments ?? new());
            _pendingRemoteWorkspace = settings.RemoteWorkspace;
            _lastLocalExplorerPath = NormalizeStoredPath(settings.LastLocalExplorerPath);
            _remoteExplorerLocations.Clear();
            _remoteExplorerLocations.AddRange((settings.RemoteExplorerLocations ?? new()).Where(location =>
                location.Path is not null && location.Endpoint is not null));

            _recentFilePaths.Clear();
            for (var index = settings.RecentFilePaths.Count - 1; index >= 0; index--)
            {
                var normalizedPath = NormalizeStoredPath(settings.RecentFilePaths[index]);
                if (normalizedPath is not null)
                {
                    AddRecentFilePath(normalizedPath);
                }
            }

            if (!string.IsNullOrWhiteSpace(settings.LastWorkspaceFolderPath) && Directory.Exists(settings.LastWorkspaceFolderPath))
            {
                _currentWorkspaceFolderPath = settings.LastWorkspaceFolderPath;
                WorkspaceText = $"Workspace: {_currentWorkspaceFolderPath}";
                OnPropertyChanged(nameof(CurrentWorkspaceText));
                OnPropertyChanged(nameof(SelectedWorkspacePathText));
            }

            var restoreSummary = RestoreReopenDocuments(settings);

            if (!string.IsNullOrWhiteSpace(_selectedTabFilePathToRestore))
            {
                foreach (var openTab in OpenTabs)
                {
                    if (!openTab.IsRemoteOwned && !string.IsNullOrWhiteSpace(openTab.FilePath) &&
                        string.Equals(openTab.FilePath, _selectedTabFilePathToRestore, StringComparison.OrdinalIgnoreCase))
                    {
                        SelectedTab = openTab;
                        break;
                    }
                }
            }

            ApplySessionRestoreNotice(restoreSummary);
        }

        private void SetUiScaleFromCommandParameter(object? parameter)
        {
            if (int.TryParse(parameter?.ToString(), out var percentage))
            {
                _uiScaleService.SetPercentage(percentage, "Menu");
            }
        }

        private void UiScaleService_ScaleChanged(object? sender, EventArgs e)
        {
            OnPropertyChanged(nameof(UiScalePercentage));
            OnPropertyChanged(nameof(UiScaleText));
            OnPropertyChanged(nameof(SupportedUiScalePercentages));
        }

        private sealed class FileMetadataSnapshot
        {
            public FileMetadataSnapshot(DateTime lastWriteTimeUtc, long length)
            {
                LastWriteTimeUtc = lastWriteTimeUtc;
                Length = length;
            }

            public DateTime LastWriteTimeUtc { get; }

            public long Length { get; }
        }

        private sealed class SessionRestoreSummary
        {
            public int RestoredCount { get; set; }

            public int ChangedCount { get; set; }

            public int MissingCount { get; set; }

            public int FailedCount { get; set; }

            public int UntrackedCount { get; set; }

            public List<string> Details { get; } = new();

            public int AttemptedCount => RestoredCount + MissingCount + FailedCount;
        }

        private SessionRestoreSummary RestoreReopenDocuments(ApplicationSettings settings)
        {
            var summary = new SessionRestoreSummary();

            foreach (var reopenDocument in BuildReopenDocumentStates(settings))
            {
                RestoreReopenDocument(reopenDocument, summary);
            }

            return summary;
        }

        private void RestoreReopenDocument(OpenDocumentState reopenDocument, SessionRestoreSummary summary)
        {
            var normalizedFilePath = NormalizeStoredPath(reopenDocument.FilePath);
            if (normalizedFilePath is null)
            {
                summary.FailedCount++;
                summary.Details.Add("Skipped a saved editor tab because its file path was empty or invalid.");
                return;
            }

            if (!File.Exists(normalizedFilePath))
            {
                summary.MissingCount++;
                summary.Details.Add($"Could not restore missing file: {normalizedFilePath}");
                AppLogger.Warning("Startup", $"Could not restore missing file: {normalizedFilePath}");
                return;
            }

            var currentMetadata = TryGetFileMetadata(normalizedFilePath);
            var hasComparableMetadata = HasComparableRestoreMetadata(reopenDocument);
            var changedSinceLastSession = hasComparableMetadata &&
                                          currentMetadata is not null &&
                                          DoesRestoreMetadataDiffer(reopenDocument, currentMetadata);

            if (TryOpenFileFromPathCore(normalizedFilePath, addToRecentFiles: false, logOperation: false, out var failureReason, out var restoredTab))
            {
                summary.RestoredCount++;

                if (restoredTab is not null && currentMetadata is not null)
                {
                    restoredTab.SetLastKnownFileMetadata(currentMetadata.LastWriteTimeUtc, currentMetadata.Length);
                }

                if (changedSinceLastSession)
                {
                    summary.ChangedCount++;
                    summary.Details.Add($"Reloaded changed file from disk: {normalizedFilePath}");
                    AppLogger.Info("Startup", $"Restored file changed since the last tracked session and was reloaded from disk: {normalizedFilePath}");
                }
                else if (!hasComparableMetadata)
                {
                    summary.UntrackedCount++;
                    summary.Details.Add($"Restored file from disk; previous metadata was not available yet: {normalizedFilePath}");
                }

                return;
            }

            summary.FailedCount++;
            summary.Details.Add($"Could not restore file: {normalizedFilePath}. {failureReason ?? "The file could not be read."}");
            AppLogger.Warning("Startup", $"Could not restore file: {normalizedFilePath}. {failureReason ?? "The file could not be read."}");
        }

        private static List<OpenDocumentState> BuildReopenDocumentStates(ApplicationSettings settings)
        {
            var result = new List<OpenDocumentState>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (settings.ReopenDocuments is not null)
            {
                foreach (var reopenDocument in settings.ReopenDocuments)
                {
                    if (reopenDocument is null)
                    {
                        continue;
                    }

                    var normalizedPath = NormalizeStoredPath(reopenDocument.FilePath);
                    if (normalizedPath is null || !seenPaths.Add(normalizedPath))
                    {
                        continue;
                    }

                    result.Add(new OpenDocumentState
                    {
                        FilePath = normalizedPath,
                        LastKnownWriteTimeUtc = reopenDocument.LastKnownWriteTimeUtc,
                        LastKnownLength = reopenDocument.LastKnownLength
                    });
                }
            }

            if (settings.ReopenFilePaths is not null)
            {
                foreach (var reopenFilePath in settings.ReopenFilePaths)
                {
                    var normalizedPath = NormalizeStoredPath(reopenFilePath);
                    if (normalizedPath is null || !seenPaths.Add(normalizedPath))
                    {
                        continue;
                    }

                    result.Add(new OpenDocumentState { FilePath = normalizedPath });
                }
            }

            return result;
        }

        private static OpenDocumentState CreateOpenDocumentState(EditorTabViewModel tab)
        {
            var state = new OpenDocumentState
            {
                FilePath = tab.FilePath ?? string.Empty,
                LastKnownWriteTimeUtc = tab.LastKnownFileWriteTimeUtc,
                LastKnownLength = tab.LastKnownFileLength
            };

            if (!state.LastKnownWriteTimeUtc.HasValue && !state.LastKnownLength.HasValue && !string.IsNullOrWhiteSpace(tab.FilePath))
            {
                var currentMetadata = TryGetFileMetadata(tab.FilePath);
                if (currentMetadata is not null)
                {
                    state.LastKnownWriteTimeUtc = currentMetadata.LastWriteTimeUtc;
                    state.LastKnownLength = currentMetadata.Length;
                }
            }

            return state;
        }

        private static bool HasComparableRestoreMetadata(OpenDocumentState documentState)
        {
            return documentState.LastKnownWriteTimeUtc.HasValue || documentState.LastKnownLength.HasValue;
        }

        private static bool DoesRestoreMetadataDiffer(OpenDocumentState previousState, FileMetadataSnapshot currentMetadata)
        {
            if (previousState.LastKnownWriteTimeUtc.HasValue &&
                previousState.LastKnownWriteTimeUtc.Value != currentMetadata.LastWriteTimeUtc)
            {
                return true;
            }

            if (previousState.LastKnownLength.HasValue &&
                previousState.LastKnownLength.Value != currentMetadata.Length)
            {
                return true;
            }

            return false;
        }

        private static FileMetadataSnapshot? TryGetFileMetadata(string? filePath)
        {
            var normalizedFilePath = NormalizeStoredPath(filePath);
            if (normalizedFilePath is null)
            {
                return null;
            }

            try
            {
                var fileInfo = new FileInfo(normalizedFilePath);
                if (!fileInfo.Exists)
                {
                    return null;
                }

                return new FileMetadataSnapshot(fileInfo.LastWriteTimeUtc, fileInfo.Length);
            }
            catch
            {
                return null;
            }
        }

        private static void ApplyCurrentFileMetadataToTab(EditorTabViewModel tab, string filePath, string knownContent)
        {
            var currentMetadata = TryGetFileMetadata(filePath);
            if (currentMetadata is null)
            {
                tab.ClearLastKnownFileMetadata();
                return;
            }

            tab.SetLastKnownFileState(
                currentMetadata.LastWriteTimeUtc,
                currentMetadata.Length,
                ComputeContentSha256(knownContent));
        }

        private void ApplySessionRestoreNotice(SessionRestoreSummary summary)
        {
            if (summary.AttemptedCount == 0)
            {
                ClearSessionRestoreNotice();
                return;
            }

            var parts = new List<string>();

            if (summary.RestoredCount > 0)
            {
                parts.Add($"{FormatCount(summary.RestoredCount, "file", "files")} restored from disk");
            }

            if (summary.ChangedCount > 0)
            {
                parts.Add($"{FormatCount(summary.ChangedCount, "file", "files")} changed since last session and reloaded");
            }

            if (summary.MissingCount > 0)
            {
                parts.Add($"{FormatCount(summary.MissingCount, "file", "files")} missing");
            }

            if (summary.FailedCount > 0)
            {
                parts.Add($"{FormatCount(summary.FailedCount, "file", "files")} could not be restored");
            }

            var notice = parts.Count == 0
                ? "Session restored from disk"
                : "Session restored: " + string.Join("; ", parts) + ".";

            if (summary.UntrackedCount > 0 && summary.ChangedCount == 0)
            {
                notice += " Change tracking starts now.";
            }

            var toolTipLines = new List<string>
            {
                "PS7 ScriptDesk loads restored editor tabs from the current files on disk."
            };

            if (summary.ChangedCount > 0)
            {
                toolTipLines.Add("One or more restored files changed since the last tracked session, so the current disk version was loaded.");
            }

            if (summary.UntrackedCount > 0)
            {
                toolTipLines.Add("Some restored files were saved by an older settings format, so previous file metadata was not available for comparison.");
            }

            if (summary.Details.Count > 0)
            {
                toolTipLines.Add(string.Empty);
                toolTipLines.AddRange(summary.Details);
            }

            var toolTip = string.Join(Environment.NewLine, toolTipLines);
            SetSessionRestoreNotice(notice, toolTip);
            StatusText = notice;
            AppLogger.Info("Startup", notice);
        }

        private void SetSessionRestoreNotice(string noticeText, string toolTip)
        {
            SessionRestoreNoticeText = noticeText;
            SessionRestoreNoticeToolTip = string.IsNullOrWhiteSpace(toolTip) ? noticeText : toolTip;
            HasSessionRestoreNotice = !string.IsNullOrWhiteSpace(noticeText);
        }

        private void ClearSessionRestoreNotice()
        {
            SessionRestoreNoticeText = string.Empty;
            SessionRestoreNoticeToolTip = string.Empty;
            HasSessionRestoreNotice = false;
        }

        private static string FormatCount(int count, string singular, string plural)
        {
            return count == 1 ? $"1 {singular}" : $"{count} {plural}";
        }

        private void SeedValidatedStartupRuntime(PowerShellRuntimeInfo runtime)
        {
            if (runtime is null)
            {
                return;
            }

            var runtimeItem = new RuntimeItemViewModel(runtime);
            DetectedRuntimes.Clear();
            DetectedRuntimes.Add(runtimeItem);
            _preferredRuntimeItem = runtimeItem;
            SelectedRuntimeItem = runtimeItem;
            _selectedRuntimeExecutablePathToRestore = runtime.LaunchExecutablePath;
            _startupRuntimeSeeded = true;

            RuntimeText = $"Runtime: {runtime.DisplayName}";
            StartupTimingLogger.Log(
                "MainWindowViewModel",
                $"Startup runtime seeded without a duplicate identity probe. DisplayPath='{runtime.ExecutablePath}', LaunchPath='{runtime.LaunchExecutablePath}', Version={runtime.VersionText}.");

            OnPropertyChanged(nameof(RuntimeCountText));
            OnPropertyChanged(nameof(RunningRuntimeCompactText));
            OnPropertyChanged(nameof(RuntimeListHeaderText));
            OnPropertyChanged(nameof(RuntimeDetailsText));
            OnPropertyChanged(nameof(RuntimePathText));
            OnPropertyChanged(nameof(SelectedRuntimeCompactText));
            OnPropertyChanged(nameof(SelectedRuntimePathOnlyText));
            OnPropertyChanged(nameof(EffectiveRuntimeItem));
            OnPropertyChanged(nameof(EffectiveRuntimeInfo));
            OnPropertyChanged(nameof(EffectiveRuntimeExecutablePath));
            RefreshCommandStates();
        }

        private void TrySeedPersistedRuntimeSelection()
        {
            if (string.IsNullOrWhiteSpace(_selectedRuntimeExecutablePathToRestore))
            {
                return;
            }

            var stopwatch = Stopwatch.StartNew();
            var runtime = _runtimeService.TryResolveRuntimeIdentity(_selectedRuntimeExecutablePathToRestore);
            stopwatch.Stop();

            if (runtime is null)
            {
                StartupTimingLogger.Log("MainWindowViewModel", $"Persisted runtime identity could not be restored from '{_selectedRuntimeExecutablePathToRestore}'.");
                return;
            }

            var runtimeItem = new RuntimeItemViewModel(runtime);
            DetectedRuntimes.Clear();
            DetectedRuntimes.Add(runtimeItem);
            _preferredRuntimeItem = runtimeItem;
            SelectedRuntimeItem = runtimeItem;
            _selectedRuntimeExecutablePathToRestore = runtime.LaunchExecutablePath;
            RuntimeText = $"Runtime: Checking PowerShell runtime ({runtime.DisplayName})...";
            StatusText = "Checking PowerShell runtime...";
            StartupTimingLogger.Log(
                "MainWindowViewModel",
                $"Seeded persisted runtime selection in {stopwatch.ElapsedMilliseconds} ms: {runtime.DisplayName}. " +
                $"ConfiguredPath='{_selectedRuntimeExecutablePathToRestore}', DisplayPath='{runtime.ExecutablePath}', LaunchPath='{runtime.LaunchExecutablePath}', LaunchPathExists={File.Exists(runtime.LaunchExecutablePath)}");
        }

        private static string? TryGetOptionalStringProperty(object target, string propertyName)
        {
            if (target is null || string.IsNullOrWhiteSpace(propertyName))
            {
                return null;
            }

            try
            {
                var propertyInfo = target.GetType().GetProperty(propertyName);
                if (propertyInfo is null || !propertyInfo.CanRead)
                {
                    return null;
                }

                return propertyInfo.GetValue(target) as string;
            }
            catch
            {
                return null;
            }
        }

        private static double? TryGetOptionalNullableDoubleProperty(object target, string propertyName)
        {
            if (target is null || string.IsNullOrWhiteSpace(propertyName))
            {
                return null;
            }

            try
            {
                var propertyInfo = target.GetType().GetProperty(propertyName);
                if (propertyInfo is null || !propertyInfo.CanRead)
                {
                    return null;
                }

                var value = propertyInfo.GetValue(target);
                if (value is double doubleValue)
                {
                    return doubleValue;
                }

                return null;
            }
            catch
            {
                return null;
            }
        }

        private static bool? TryGetOptionalBoolProperty(object target, string propertyName)
        {
            if (target is null || string.IsNullOrWhiteSpace(propertyName))
            {
                return null;
            }

            try
            {
                var propertyInfo = target.GetType().GetProperty(propertyName);
                if (propertyInfo is null || !propertyInfo.CanRead)
                {
                    return null;
                }

                var value = propertyInfo.GetValue(target);
                return value is bool boolValue ? boolValue : null;
            }
            catch
            {
                return null;
            }
        }

        private static void TrySetOptionalProperty(object target, string propertyName, object? value)
        {
            if (target is null || string.IsNullOrWhiteSpace(propertyName))
            {
                return;
            }

            try
            {
                var propertyInfo = target.GetType().GetProperty(propertyName);
                if (propertyInfo is null || !propertyInfo.CanWrite)
                {
                    return;
                }

                propertyInfo.SetValue(target, value);
            }
            catch
            {
                // Ignore optional persistence-property mismatches so older Domain assemblies do not crash startup.
            }
        }

        private bool TryOpenFileFromPathCore(string filePath, bool addToRecentFiles, bool logOperation, out string? failureReason)
        {
            return TryOpenFileFromPathCore(filePath, addToRecentFiles, logOperation, out failureReason, out _);
        }

        private bool TryOpenFileFromPathCore(string filePath, bool addToRecentFiles, bool logOperation, out string? failureReason, out EditorTabViewModel? openedTab)
        {
            failureReason = null;
            openedTab = null;

            var normalizedFilePath = NormalizeStoredPath(filePath);
            if (normalizedFilePath is null)
            {
                failureReason = "The file path was empty or invalid.";
                StatusText = "Open failed";
                if (logOperation)
                {
                    AppendOutputLine($"Open failed: {failureReason}");
                }

                return false;
            }

            try
            {
                foreach (var existingTab in OpenTabs)
                {
                    if (!existingTab.IsRemoteOwned && !string.IsNullOrWhiteSpace(existingTab.FilePath) &&
                        string.Equals(existingTab.FilePath, normalizedFilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        SelectedTab = existingTab;
                        openedTab = existingTab;

                        if (addToRecentFiles)
                        {
                            AddRecentFilePath(normalizedFilePath);
                        }

                        if (logOperation)
                        {
                            StatusText = $"{existingTab.Title} already open";
                        }

                        return true;
                    }
                }

                if (!File.Exists(normalizedFilePath))
                {
                    failureReason = "The file was not found.";
                    StatusText = "Open failed";

                    if (logOperation)
                    {
                        AppendOutputLine($"Open failed: {normalizedFilePath} was not found.");
                    }

                    return false;
                }

                var content = _fileDocumentService.ReadAllText(normalizedFilePath);
                var title = Path.GetFileName(normalizedFilePath);

                var tab = new EditorTabViewModel(title, content, normalizedFilePath);
                tab.MarkSaved();
                ApplyCurrentFileMetadataToTab(tab, normalizedFilePath, content);

                OpenTabs.Add(tab);
                SelectedTab = tab;
                openedTab = tab;

                if (addToRecentFiles)
                {
                    AddRecentFilePath(normalizedFilePath);
                }

                OnPropertyChanged(nameof(OpenTabCountText));
                OnPropertyChanged(nameof(ActiveDocumentText));

                if (logOperation)
                {
                    StatusText = $"{title} opened";
                    AppLogger.Info("MainWindow", $"{normalizedFilePath} opened");
                }

                return true;
            }
            catch (UnauthorizedAccessException)
            {
                failureReason = "The file is inaccessible or you do not have permission to read it.";
                StatusText = "Open failed";

                if (logOperation)
                {
                    AppendOutputLine($"Open failed: {failureReason}");
                }

                return false;
            }
            catch (IOException)
            {
                failureReason = "The file is locked or otherwise inaccessible.";
                StatusText = "Open failed";

                if (logOperation)
                {
                    AppendOutputLine($"Open failed: {failureReason}");
                }

                return false;
            }
            catch (Exception ex)
            {
                failureReason = ex.Message;
                StatusText = "Open failed";

                if (logOperation)
                {
                    AppendOutputLine($"Open failed: {ex.Message}");
                }

                return false;
            }
        }

        private void AddRecentFilePath(string? filePath)
        {
            var normalizedPath = NormalizeStoredPath(filePath);
            if (normalizedPath is null)
            {
                return;
            }

            _recentFilePaths.RemoveAll(existingPath => string.Equals(existingPath, normalizedPath, StringComparison.OrdinalIgnoreCase));
            _recentFilePaths.Insert(0, normalizedPath);

            if (_recentFilePaths.Count > MaximumRecentFiles)
            {
                _recentFilePaths.RemoveRange(MaximumRecentFiles, _recentFilePaths.Count - MaximumRecentFiles);
            }
        }

        private static string? NormalizeStoredPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            try
            {
                return Path.GetFullPath(path.Trim());
            }
            catch
            {
                return null;
            }
        }

        private static bool IsPathInsideRepository(string? filePath, string? repositoryRoot)
        {
            var normalizedFilePath = NormalizeStoredPath(filePath);
            var normalizedRoot = NormalizeStoredPath(repositoryRoot);
            if (normalizedFilePath is null || normalizedRoot is null)
            {
                return false;
            }

            var rootWithSeparator = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
                ? normalizedRoot
                : normalizedRoot + Path.DirectorySeparatorChar;
            return string.Equals(normalizedFilePath, normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
                   normalizedFilePath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase);
        }

        private static string? NormalizeStoredRuntimePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            var trimmed = path.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                return null;
            }

            if (string.Equals(Path.GetFileName(trimmed), trimmed, StringComparison.OrdinalIgnoreCase) &&
                trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }

            try
            {
                return Path.GetFullPath(trimmed);
            }
            catch
            {
                return trimmed;
            }
        }

        private enum SaveOperationOutcome
        {
            Saved,
            Reloaded,
            Canceled,
            Failed
        }

        private sealed record ExternalChangeCheck(
            bool HasConflict,
            string Reason,
            DocumentFileState? CurrentState);

        private bool SaveTabCore(EditorTabViewModel tab)
        {
            return SaveTabCoreWithOutcome(tab) == SaveOperationOutcome.Saved;
        }

        private SaveOperationOutcome SaveTabCoreWithOutcome(EditorTabViewModel tab)
        {
            if (tab.IsRemoteOwned)
            {
                StatusText = "Remote save is unavailable. The document remains modified.";
                return SaveOperationOutcome.Failed;
            }

            var normalizedFilePath = NormalizeStoredPath(tab.FilePath);
            if (normalizedFilePath is null)
            {
                StatusText = "Save failed";
                AppLogger.Warning("Save", $"Save rejected for {tab.Title} because the current file path was invalid. OriginalPath='{tab.FilePath ?? "<null>"}'.");
                DeveloperDiagnostics.LogDecision(
                    "Save",
                    "DocumentSaveValidation",
                    "Document Save was rejected because the current file path was invalid.",
                    "RejectedInvalidPath",
                    new Dictionary<string, object?>
                    {
                        ["sourcePath"] = tab.FilePath,
                        ["result"] = "Failed",
                        ["userNotificationDestination"] = "StatusText",
                        ["terminalNotificationEnabled"] = false
                    });
                return SaveOperationOutcome.Failed;
            }

            var operationId = $"DocumentSave-{Guid.NewGuid():N}";
            var stopwatch = Stopwatch.StartNew();
            DeveloperDiagnostics.LogOperationStart(
                "Save",
                "DocumentSave",
                "Document Save started.",
                operationId,
                BuildSaveDiagnostics(tab, normalizedFilePath, "Save"));

            for (var attempt = 1; attempt <= 3; attempt++)
            {
                ExternalChangeCheck changeCheck;
                try
                {
                    changeCheck = CheckForExternalChange(tab, normalizedFilePath, operationId);
                }
                catch (Exception ex)
                {
                    return CompleteSaveFailure(tab, normalizedFilePath, "Save", operationId, stopwatch, ex);
                }

                if (changeCheck.HasConflict)
                {
                    return ResolveExternalSaveConflict(tab, normalizedFilePath, changeCheck, operationId, stopwatch, attempt);
                }

                try
                {
                    WriteAndFinalizeSave(tab, normalizedFilePath, changeCheck.CurrentState, operationId, isSaveAs: false);
                    CompleteSaveSuccess(tab, normalizedFilePath, "Save", operationId, stopwatch);
                    return SaveOperationOutcome.Saved;
                }
                catch (DocumentFileChangedException ex) when (attempt < 3)
                {
                    DeveloperDiagnostics.LogDecision(
                        "Save",
                        "DocumentSaveRevalidation",
                        "The destination changed after the pre-save check; conflict resolution will run again.",
                        "RecheckConflict",
                        BuildStateDiagnostics(operationId, normalizedFilePath, ex.ExpectedState, ex.CurrentState));
                }
                catch (Exception ex)
                {
                    return CompleteSaveFailure(tab, normalizedFilePath, "Save", operationId, stopwatch, ex);
                }
            }

            return CompleteSaveFailure(
                tab,
                normalizedFilePath,
                "Save",
                operationId,
                stopwatch,
                new IOException("The file kept changing while the save was being prepared. Try again when external edits have stopped."));
        }

        private bool SaveTabAsCore(EditorTabViewModel tab, string filePath)
        {
            return SaveTabAsCoreWithOutcome(tab, filePath) == SaveOperationOutcome.Saved;
        }

        private SaveOperationOutcome SaveTabAsCoreWithOutcome(EditorTabViewModel tab, string filePath)
        {
            if (tab.IsRemoteOwned)
            {
                StatusText = "Remote Save As is unavailable. The original document was preserved.";
                return SaveOperationOutcome.Failed;
            }

            var normalizedFilePath = NormalizeStoredPath(NormalizeScriptSavePath(filePath));
            if (normalizedFilePath is null)
            {
                StatusText = "Save As failed";
                AppLogger.Warning("Save", $"Save As rejected for {tab.Title} because the selected path was invalid. OriginalPath='{filePath ?? "<null>"}'.");
                DeveloperDiagnostics.LogDecision(
                    "Save",
                    "DocumentSaveAsValidation",
                    "Document Save As was rejected because the selected file path was invalid.",
                    "RejectedInvalidPath",
                    new Dictionary<string, object?>
                    {
                        ["targetPath"] = filePath,
                        ["result"] = "Failed",
                        ["userNotificationDestination"] = "StatusText",
                        ["terminalNotificationEnabled"] = false
                    });
                return SaveOperationOutcome.Failed;
            }

            if (!string.IsNullOrWhiteSpace(tab.FilePath) &&
                string.Equals(NormalizeStoredPath(tab.FilePath), normalizedFilePath, StringComparison.OrdinalIgnoreCase))
            {
                return SaveTabCoreWithOutcome(tab);
            }

            var operationId = $"DocumentSaveAs-{Guid.NewGuid():N}";
            var stopwatch = Stopwatch.StartNew();
            DeveloperDiagnostics.LogOperationStart(
                "Save",
                "DocumentSaveAs",
                "Document Save As started.",
                operationId,
                BuildSaveDiagnostics(tab, normalizedFilePath, "SaveAs"));

            try
            {
                var expectedDestinationState = _fileDocumentService.GetFileState(normalizedFilePath);
                WriteAndFinalizeSave(tab, normalizedFilePath, expectedDestinationState, operationId, isSaveAs: true);
                CompleteSaveSuccess(tab, normalizedFilePath, "Save As", operationId, stopwatch);
                return SaveOperationOutcome.Saved;
            }
            catch (DocumentFileChangedException ex)
            {
                var message = "The Save As destination changed after overwrite confirmation. Nothing was overwritten. Choose Save As again to review the current destination.";
                StatusText = "Save As canceled - destination changed";
                _userPromptService.ShowWarningMessage("Save As destination changed", message);
                DeveloperDiagnostics.LogDecision(
                    "Save",
                    "DocumentSaveAsRevalidation",
                    message,
                    "DestinationChanged",
                    BuildStateDiagnostics(operationId, normalizedFilePath, ex.ExpectedState, ex.CurrentState));
                DeveloperDiagnostics.LogOperationStop(
                    "Save",
                    "DocumentSaveAs",
                    "Document Save As stopped because the destination changed during the operation.",
                    stopwatch.ElapsedMilliseconds,
                    new Dictionary<string, object?>
                    {
                        ["operationId"] = operationId,
                        ["targetPath"] = normalizedFilePath,
                        ["result"] = "CanceledDestinationChanged",
                        ["userNotificationDestination"] = "StatusTextAndWarningDialog",
                        ["terminalNotificationEnabled"] = false
                    });
                return SaveOperationOutcome.Canceled;
            }
            catch (Exception ex)
            {
                return CompleteSaveFailure(tab, normalizedFilePath, "Save As", operationId, stopwatch, ex);
            }
        }

        private ExternalChangeCheck CheckForExternalChange(EditorTabViewModel tab, string filePath, string operationId)
        {
            DocumentFileState currentState;
            try
            {
                currentState = _fileDocumentService.GetFileState(filePath);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException)
            {
                DeveloperDiagnostics.LogDecision(
                    "Save",
                    "ExternalFileChangeCheck",
                    "The current disk state could not be read safely.",
                    "DiskStateUnavailable",
                    new Dictionary<string, object?>
                    {
                        ["operationId"] = operationId,
                        ["targetPath"] = filePath,
                        ["exceptionType"] = ex.GetType().Name
                    });
                return new ExternalChangeCheck(
                    true,
                    "The current disk version could not be read or verified. It may be locked or inaccessible.",
                    null);
            }

            if (!currentState.Exists)
            {
                return new ExternalChangeCheck(
                    true,
                    "The file was deleted or moved after it was opened or last saved.",
                    currentState);
            }

            var metadataChanged =
                !tab.LastKnownFileWriteTimeUtc.HasValue ||
                !tab.LastKnownFileLength.HasValue ||
                string.IsNullOrWhiteSpace(tab.LastKnownFileContentSha256) ||
                tab.LastKnownFileWriteTimeUtc.Value != currentState.LastWriteTimeUtc ||
                tab.LastKnownFileLength.Value != currentState.Length;

            if (!metadataChanged)
            {
                return new ExternalChangeCheck(false, string.Empty, currentState);
            }

            var snapshot = _fileDocumentService.ReadSnapshot(filePath);
            var contentMatchesKnownState =
                !string.IsNullOrWhiteSpace(tab.LastKnownFileContentSha256) &&
                string.Equals(tab.LastKnownFileContentSha256, snapshot.ContentSha256, StringComparison.Ordinal);

            DeveloperDiagnostics.LogDecision(
                "Save",
                "ExternalFileChangeCheck",
                contentMatchesKnownState
                    ? "Disk metadata changed, but disk content still matches the last known editor baseline."
                    : "Disk metadata and content indicate an external change.",
                contentMatchesKnownState ? "MetadataOnlyChange" : "ConfirmedExternalChange",
                new Dictionary<string, object?>
                {
                    ["operationId"] = operationId,
                    ["targetPath"] = filePath,
                    ["knownLastWriteTimeUtc"] = tab.LastKnownFileWriteTimeUtc,
                    ["knownLength"] = tab.LastKnownFileLength,
                    ["currentLastWriteTimeUtc"] = snapshot.State.LastWriteTimeUtc,
                    ["currentLength"] = snapshot.State.Length,
                    ["contentMatchesKnownState"] = contentMatchesKnownState
                });

            if (contentMatchesKnownState)
            {
                return new ExternalChangeCheck(false, string.Empty, snapshot.State);
            }

            return new ExternalChangeCheck(
                true,
                "The file's contents changed after this editor tab loaded or last saved it.",
                snapshot.State);
        }

        private SaveOperationOutcome ResolveExternalSaveConflict(
            EditorTabViewModel tab,
            string filePath,
            ExternalChangeCheck changeCheck,
            string operationId,
            Stopwatch stopwatch,
            int attempt)
        {
            var decision = _userPromptService.ShowExternalFileConflictPrompt(filePath, changeCheck.Reason);
            DeveloperDiagnostics.LogDecision(
                "Save",
                "ExternalFileConflictDecision",
                "The user selected an external-file conflict outcome.",
                decision.ToString(),
                new Dictionary<string, object?>
                {
                    ["operationId"] = operationId,
                    ["targetPath"] = filePath,
                    ["attempt"] = attempt,
                    ["currentExists"] = changeCheck.CurrentState?.Exists,
                    ["currentLastWriteTimeUtc"] = changeCheck.CurrentState?.LastWriteTimeUtc,
                    ["currentLength"] = changeCheck.CurrentState?.Length
                });

            switch (decision)
            {
                case ExternalFileConflictDecision.ReloadFromDisk:
                    return ReloadTabFromDisk(tab, filePath, operationId, stopwatch);

                case ExternalFileConflictDecision.OverwriteDisk:
                    try
                    {
                        var authorizedState = _fileDocumentService.GetFileState(filePath);
                        WriteAndFinalizeSave(tab, filePath, authorizedState, operationId, isSaveAs: false);
                        CompleteSaveSuccess(tab, filePath, "Save", operationId, stopwatch);
                        return SaveOperationOutcome.Saved;
                    }
                    catch (DocumentFileChangedException)
                    {
                        return CompleteSaveFailure(
                            tab,
                            filePath,
                            "Save",
                            operationId,
                            stopwatch,
                            new IOException("The file changed again after overwrite was confirmed. Nothing was overwritten."));
                    }
                    catch (Exception ex)
                    {
                        return CompleteSaveFailure(tab, filePath, "Save", operationId, stopwatch, ex);
                    }

                case ExternalFileConflictDecision.SaveAs:
                    var saveAsPath = _userPromptService.ShowSaveFileDialog(GetSuggestedSaveFileName(tab));
                    if (string.IsNullOrWhiteSpace(saveAsPath))
                    {
                        StatusText = "Save As canceled";
                        CompleteSaveWithoutWrite(filePath, operationId, stopwatch, "CanceledSaveAsDialog");
                        return SaveOperationOutcome.Canceled;
                    }

                    CompleteSaveWithoutWrite(filePath, operationId, stopwatch, "DelegatedToSaveAs");
                    return SaveTabAsCoreWithOutcome(tab, saveAsPath);

                default:
                    StatusText = "Save canceled";
                    CompleteSaveWithoutWrite(filePath, operationId, stopwatch, "CanceledByUser");
                    return SaveOperationOutcome.Canceled;
            }
        }

        private SaveOperationOutcome ReloadTabFromDisk(
            EditorTabViewModel tab,
            string filePath,
            string operationId,
            Stopwatch stopwatch)
        {
            try
            {
                var snapshot = _fileDocumentService.ReadSnapshot(filePath);
                tab.Content = snapshot.Content;
                tab.SetLastKnownFileState(
                    snapshot.State.LastWriteTimeUtc,
                    snapshot.State.Length,
                    snapshot.ContentSha256);
                tab.MarkSaved();
                StatusText = $"{tab.Title} reloaded from disk";
                DeveloperDiagnostics.LogOperationStop(
                    "Save",
                    "DocumentSave",
                    "Document was reloaded from disk; the original save did not continue.",
                    stopwatch.ElapsedMilliseconds,
                    new Dictionary<string, object?>
                    {
                        ["operationId"] = operationId,
                        ["targetPath"] = filePath,
                        ["result"] = "Reloaded",
                        ["diskLength"] = snapshot.State.Length,
                        ["userNotificationDestination"] = "StatusText",
                        ["terminalNotificationEnabled"] = false
                    });
                return SaveOperationOutcome.Reloaded;
            }
            catch (Exception ex)
            {
                return CompleteSaveFailure(tab, filePath, "Reload", operationId, stopwatch, ex);
            }
        }

        private void WriteAndFinalizeSave(
            EditorTabViewModel tab,
            string filePath,
            DocumentFileState? expectedDestinationState,
            string operationId,
            bool isSaveAs)
        {
            var content = tab.Content ?? string.Empty;
            _fileDocumentService.WriteAllText(filePath, content, expectedDestinationState, operationId);
            var savedState = _fileDocumentService.GetFileState(filePath);

            if (isSaveAs || !string.Equals(tab.FilePath, filePath, StringComparison.OrdinalIgnoreCase))
            {
                tab.SetFilePath(filePath);
                OnPropertyChanged(nameof(ActiveDocumentText));
            }

            tab.SetLastKnownFileState(
                savedState.LastWriteTimeUtc,
                savedState.Length,
                ComputeContentSha256(content));
            tab.MarkSaved();
            AddRecentFilePath(filePath);
        }

        private void CompleteSaveSuccess(
            EditorTabViewModel tab,
            string filePath,
            string operationName,
            string operationId,
            Stopwatch stopwatch)
        {
            stopwatch.Stop();
            StatusText = $"{tab.Title} saved";
            DeveloperDiagnostics.LogOperationStop(
                "Save",
                operationName == "Save As" ? "DocumentSaveAs" : "DocumentSave",
                $"Document {operationName} completed successfully.",
                stopwatch.ElapsedMilliseconds,
                new Dictionary<string, object?>
                {
                    ["operationId"] = operationId,
                    ["targetPath"] = filePath,
                    ["result"] = "Saved",
                    ["savedLength"] = tab.LastKnownFileLength,
                    ["userNotificationDestination"] = "StatusText",
                    ["terminalNotificationEnabled"] = false
                });
        }

        private SaveOperationOutcome CompleteSaveFailure(
            EditorTabViewModel tab,
            string filePath,
            string operationName,
            string operationId,
            Stopwatch stopwatch,
            Exception ex)
        {
            stopwatch.Stop();
            var directoryExists = DoesSaveTargetDirectoryExist(filePath);
            var fileExistedBeforeWrite = File.Exists(filePath);
            string message;

            if (ex is DirectoryNotFoundException)
            {
                message = $"The folder for {filePath} does not exist.";
            }
            else if (ex is FileNotFoundException)
            {
                message = BuildSaveFileNotFoundMessage(filePath, directoryExists, fileExistedBeforeWrite);
            }
            else if (ex is UnauthorizedAccessException || ex is SecurityException)
            {
                message = BuildSavePermissionDeniedMessage(filePath);
            }
            else
            {
                message = ex.Message;
            }

            StatusText = $"{operationName} failed";
            _userPromptService.ShowWarningMessage($"{operationName} failed", message);
            AppLogger.Error("Save", $"{operationName} failed for {tab.Title}; Path={filePath}; OperationId={operationId}", ex);
            DeveloperDiagnostics.LogException(
                "Save",
                ex,
                $"Document {operationName} failed.",
                new Dictionary<string, object?>
                {
                    ["operationId"] = operationId,
                    ["targetPath"] = filePath,
                    ["result"] = "Failed",
                    ["elapsedMilliseconds"] = stopwatch.ElapsedMilliseconds,
                    ["tabStillDirty"] = tab.IsDirty,
                    ["userNotificationDestination"] = "StatusTextAndWarningDialog",
                    ["terminalNotificationEnabled"] = false
                });
            DeveloperDiagnostics.LogOperationStop(
                "Save",
                operationName == "Save As" ? "DocumentSaveAs" : "DocumentSave",
                $"Document {operationName} ended without saving.",
                stopwatch.ElapsedMilliseconds,
                new Dictionary<string, object?>
                {
                    ["operationId"] = operationId,
                    ["targetPath"] = filePath,
                    ["result"] = "Failed",
                    ["tabStillDirty"] = tab.IsDirty,
                    ["userNotificationDestination"] = "StatusTextAndWarningDialog",
                    ["terminalNotificationEnabled"] = false
                });
            return SaveOperationOutcome.Failed;
        }

        private static void CompleteSaveWithoutWrite(
            string filePath,
            string operationId,
            Stopwatch stopwatch,
            string result)
        {
            stopwatch.Stop();
            DeveloperDiagnostics.LogOperationStop(
                "Save",
                "DocumentSave",
                "Document Save ended without writing the current file.",
                stopwatch.ElapsedMilliseconds,
                new Dictionary<string, object?>
                {
                    ["operationId"] = operationId,
                    ["targetPath"] = filePath,
                    ["result"] = result,
                    ["userNotificationDestination"] = "StatusText",
                    ["terminalNotificationEnabled"] = false
                });
        }

        private static Dictionary<string, object?> BuildSaveDiagnostics(
            EditorTabViewModel tab,
            string targetPath,
            string operationName)
        {
            return new Dictionary<string, object?>
            {
                ["operationName"] = operationName,
                ["targetPath"] = targetPath,
                ["sourcePath"] = tab.FilePath,
                ["isDirty"] = tab.IsDirty,
                ["contentLength"] = tab.Content?.Length ?? 0,
                ["knownLastWriteTimeUtc"] = tab.LastKnownFileWriteTimeUtc,
                ["knownLength"] = tab.LastKnownFileLength,
                ["hasKnownContentHash"] = !string.IsNullOrWhiteSpace(tab.LastKnownFileContentSha256),
                ["terminalNotificationEnabled"] = false
            };
        }

        private static Dictionary<string, object?> BuildStateDiagnostics(
            string operationId,
            string targetPath,
            DocumentFileState expectedState,
            DocumentFileState currentState)
        {
            return new Dictionary<string, object?>
            {
                ["operationId"] = operationId,
                ["targetPath"] = targetPath,
                ["expectedExists"] = expectedState.Exists,
                ["expectedLastWriteTimeUtc"] = expectedState.LastWriteTimeUtc,
                ["expectedLength"] = expectedState.Length,
                ["currentExists"] = currentState.Exists,
                ["currentLastWriteTimeUtc"] = currentState.LastWriteTimeUtc,
                ["currentLength"] = currentState.Length
            };
        }

        private static string ComputeContentSha256(string content)
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content ?? string.Empty)));
        }

        private static string NormalizeScriptSavePath(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return filePath;
            }

            var extension = Path.GetExtension(filePath);
            return string.IsNullOrWhiteSpace(extension)
                ? Path.ChangeExtension(filePath, ".ps1")
                : filePath;
        }

        private static string BuildSavePermissionDeniedMessage(string path)
        {
            return $"{ApplicationBranding.PublicName} does not have permission to save to {path}. Windows Controlled Folder Access or folder permissions may be blocking the save. Try another folder such as C:\\Temp\\PS7ScriptDeskSaveTest, or allow the app executable in Windows Security.";
        }

        private static string BuildSaveFileNotFoundMessage(string path, bool directoryExists, bool fileExistedBeforeWrite)
        {
            if (!directoryExists)
            {
                return $"The selected folder for {path} does not exist.";
            }

            if (!fileExistedBeforeWrite)
            {
                return BuildSavePermissionDeniedMessage(path);
            }

            return $"The target file {path} could not be found during save. Verify the path is still available and try again.";
        }

        private static bool DoesSaveTargetDirectoryExist(string path)
        {
            var directoryPath = Path.GetDirectoryName(path);
            return !string.IsNullOrWhiteSpace(directoryPath) && Directory.Exists(directoryPath);
        }

        private string GetSuggestedSaveFileName(EditorTabViewModel? tab)
        {
            if (tab is null)
            {
                return "Untitled.ps1";
            }

            return tab.Title.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
                ? tab.Title
                : $"{tab.Title}.ps1";
        }

        private bool TryHandleUnsavedChanges(EditorTabViewModel tab)
        {
            if (!tab.IsDirty)
            {
                return true;
            }

            FlushRecoverySnapshot(tab, "UnsavedChangesPrompt");
            var decision = _userPromptService.ShowUnsavedChangesPrompt(tab.Title);

            switch (decision)
            {
                case UnsavedChangesDecision.Save:
                    if (string.IsNullOrWhiteSpace(tab.FilePath))
                    {
                        var filePath = _userPromptService.ShowSaveFileDialog(GetSuggestedSaveFileName(tab));

                        if (string.IsNullOrWhiteSpace(filePath))
                        {
                            StatusText = "Save canceled";
                            return false;
                        }

                        return SaveTabAsCore(tab, filePath);
                    }

                    return SaveTabCore(tab);

                case UnsavedChangesDecision.Discard:
                    ClearRecoveryStateForTab(tab, "DiscardedByUser");
                    return true;

                default:
                    FlushRecoverySnapshot(tab, "CloseCanceledByUser");
                    StatusText = "Close canceled";
                    return false;
            }
        }

        private async Task OnExportAsExeAsync()
        {
            using var performanceScope = PerformanceTrace.Begin("Export", "ExeExport");
            if (_isExeExportInProgress)
            {
                return;
            }

            if (SelectedTab is null)
            {
                StatusText = "No script tab selected";
                AppendOutputLine("Export as EXE failed: there is no active editor tab.");
                return;
            }

            if (string.IsNullOrWhiteSpace(SelectedTab.Content))
            {
                StatusText = "Export as EXE requires script content";
                AppendOutputLine($"Export as EXE failed for {SelectedTab.Title}: the active tab is empty.");
                return;
            }

            var runtimeToUse = EffectiveRuntimeInfo;
            if (runtimeToUse is null)
            {
                StatusText = "Export as EXE failed - no PowerShell runtime selected";
                AppendOutputLine($"Export as EXE failed for {SelectedTab.Title}: no PowerShell runtime is available.");
                return;
            }

            if (!runtimeToUse.IsPowerShell7OrLater)
            {
                StatusText = "Export as EXE requires PowerShell 7";
                AppendOutputLine($"Export as EXE failed for {SelectedTab.Title}: the selected runtime is not PowerShell 7.x. Runtime: {runtimeToUse.DisplayName}");
                return;
            }

            if (string.IsNullOrWhiteSpace(SelectedTab.FilePath))
            {
                var savePath = _userPromptService.ShowSaveFileDialog(GetSuggestedSaveFileName(SelectedTab));
                if (string.IsNullOrWhiteSpace(savePath))
                {
                    StatusText = "Export as EXE canceled";
                    AppendOutputLine($"Export as EXE canceled for {SelectedTab.Title}: the script must be saved first.");
                    return;
                }

                if (!SaveTabAsCore(SelectedTab, savePath))
                {
                    StatusText = "Export as EXE failed";
                    AppendOutputLine($"Export as EXE stopped for {SelectedTab.Title}: saving the active script failed.");
                    return;
                }
            }
            else if (SelectedTab.IsDirty)
            {
                if (!SaveTabCore(SelectedTab))
                {
                    StatusText = "Export as EXE failed";
                    AppendOutputLine($"Export as EXE stopped for {SelectedTab.Title}: saving the active script failed.");
                    return;
                }
            }

            var selectedFilePath = SelectedTab.FilePath;
            if (string.IsNullOrWhiteSpace(selectedFilePath))
            {
                StatusText = "Export as EXE failed";
                AppendOutputLine($"Export as EXE failed for {SelectedTab.Title}: the saved script path is still unavailable.");
                return;
            }

            var suggestedExecutableName = $"{Path.GetFileNameWithoutExtension(selectedFilePath)}.exe";
            ExeExportConfiguration? exportConfiguration = null;
            string? outputExecutablePath;
            if (_exeExportWizardService is not null)
            {
                exportConfiguration = _exeExportWizardService.ShowWizard(new ExeExportWizardRequest(
                    Path.GetFileNameWithoutExtension(selectedFilePath),
                    selectedFilePath,
                    SelectedTab.Content,
                    Array.Empty<ExeExportDependency>()));

                if (exportConfiguration is null)
                {
                    StatusText = "Export as EXE canceled";
                    AppendOutputLine($"Export as EXE canceled for {SelectedTab.Title}: the wizard was closed without an export request.");
                    DeveloperDiagnostics.LogDecision(
                        "ExeExport",
                        "ExportAsExeWizardClosed",
                        "The Export as EXE wizard was canceled or closed; no legacy destination prompt or export was started.",
                        "Canceled",
                        new Dictionary<string, object?>
                        {
                            ["sourceFileName"] = Path.GetFileName(selectedFilePath)
                        });
                    return;
                }

                outputExecutablePath = exportConfiguration.OutputExecutablePath;
            }
            else
            {
                DeveloperDiagnostics.LogDecision(
                    "ExeExport",
                    "ExportAsExeWizardUnavailable",
                    "No Export as EXE wizard service is available; using the legacy destination prompt for a non-Shell caller.",
                    "LegacyPromptFallback",
                    new Dictionary<string, object?>
                    {
                        ["sourceFileName"] = Path.GetFileName(selectedFilePath)
                    });
                outputExecutablePath = _userPromptService.ShowSaveExecutableDialog(suggestedExecutableName);
            }

            if (string.IsNullOrWhiteSpace(outputExecutablePath))
            {
                StatusText = "Export as EXE canceled";
                AppendOutputLine($"Export as EXE canceled for {SelectedTab.Title}: no output path was chosen.");
                return;
            }

            ExeExportReplacementAuthorization? replacementAuthorization = null;
            var isSingleFileExport = exportConfiguration?.PackageFormat != ExePackageFormat.ApplicationFolder;
            if (isSingleFileExport)
            {
                try
                {
                    replacementAuthorization = ExeExportReplacementAuthorization.Capture(outputExecutablePath);
                }
                catch (Exception exception)
                {
                    StatusText = "Export as EXE failed - destination could not be reviewed";
                    AppendOutputLine($"Export as EXE stopped: the selected destination could not be reviewed safely: {exception.Message}");
                    return;
                }
            }
            var existingExeOutput = replacementAuthorization?.Existed ?? File.Exists(outputExecutablePath);
            var existingApplicationFolder = exportConfiguration?.PackageFormat == ExePackageFormat.ApplicationFolder &&
                                            Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(outputExecutablePath)));
            if ((existingExeOutput || existingApplicationFolder) &&
                !_userPromptService.ShowConfirmation(
                    "Replace Existing Export Output?",
                    isSingleFileExport
                        ? $"The selected existing file will be replaced:{Environment.NewLine}{outputExecutablePath}{Environment.NewLine}{Environment.NewLine}ScriptDesk ownership of this single executable is not established. Replacement will proceed only if this file remains unchanged after review."
                        : $"The export targets:{Environment.NewLine}{outputExecutablePath}{Environment.NewLine}{Environment.NewLine}Matching ScriptDesk-owned companion files may be replaced after ownership and integrity checks. Other files in the application folder will be preserved. If ownership is unclear, the export will stop without replacing them.",
                    "Replace Output",
                    "Cancel",
                    destructive: true))
            {
                StatusText = "Export as EXE canceled";
                AppendOutputLine("Export as EXE canceled: existing output was not changed.");
                return;
            }

            _isExeExportInProgress = true;
            _exportAsExeCommand.RaiseCanExecuteChanged();
            var exportOperationId = $"ExeExport-{Guid.NewGuid():N}";

            try
            {
                StatusText = $"Export as EXE started - {SelectedTab.Title}";
                DeveloperDiagnostics.LogUserAction(
                    "ExeExport",
                    "ExportAsExeRequested",
                    "Export destination accepted; opening export progress workflow.",
                    new Dictionary<string, object?>
                    {
                        ["operationId"] = exportOperationId,
                        ["sourceFileName"] = Path.GetFileName(selectedFilePath),
                        ["destinationFileName"] = Path.GetFileName(outputExecutablePath),
                        ["runtimeDisplayName"] = runtimeToUse.DisplayName
                    });
                PublishExeExportProgress(new ExeExportProgressUpdate(
                    "PreparingScript",
                    "Preparing the selected script for export.",
                    isIndeterminate: true,
                    outputExecutablePath: outputExecutablePath));
                AppendOutputLine(new string('-', 60));
                AppendOutputLine($"Export as EXE started: {SelectedTab.Title}");
                AppendOutputLine($"Source script: {selectedFilePath}");
                AppendOutputLine($"Destination EXE: {outputExecutablePath}");
                AppendOutputLine($"Selected runtime: {runtimeToUse.DisplayName}");
                AppendOutputLine("Approach: local .NET wrapper build that launches PowerShell 7 and runs the embedded script.");

                var request = new ExeExportRequest(
                    selectedFilePath,
                    SelectedTab.Content,
                    outputExecutablePath,
                    runtimeToUse,
                    exportConfiguration,
                    replacementAuthorization);

                var progress = new Progress<ExeExportProgressUpdate>(PublishExeExportProgress);
                var result = await _exeExportService.ExportScriptAsExeAsync(request, progress: progress);

                PostToUi(() =>
                {
                    if (result.Succeeded)
                    {
                        StatusText = "Export as EXE succeeded";
                        AppendOutputLine($"Export as EXE succeeded: {result.OutputExecutablePath}");
                    }
                    else
                    {
                        StatusText = "Export as EXE failed";
                        AppendOutputLine($"Export as EXE failed: {result.SummaryMessage}");
                    }

                    if (!string.IsNullOrWhiteSpace(result.DetailedLog))
                    {
                        AppendOutputLine(CreateExportActivityDetailPreview(result.DetailedLog));
                    }

                    AppendOutputLine(new string('-', 60));
                });

                PublishExeExportProgress(new ExeExportProgressUpdate(
                    result.Succeeded ? "Complete" : "Failed",
                    result.SummaryMessage,
                    isIndeterminate: false,
                    isCompleted: true,
                    succeeded: result.Succeeded,
                    outputExecutablePath: result.OutputExecutablePath,
                    detailedLog: result.DetailedLog));
            }
            catch (Exception ex)
            {
                AppLogger.Error("ExeExport", "Export as EXE failed outside the service-owned failure boundary.", ex);
                DeveloperDiagnostics.LogException(
                    "ExeExport",
                    ex,
                    "Export as EXE failed outside the service-owned failure boundary.",
                    new Dictionary<string, object?>
                    {
                        ["operation"] = "ExportAsExe",
                        ["sourceFileName"] = Path.GetFileName(selectedFilePath),
                        ["destinationFileName"] = Path.GetFileName(outputExecutablePath),
                        ["runtimeDisplayName"] = runtimeToUse.DisplayName,
                        ["exceptionType"] = ex.GetType().FullName
                    });
                StatusText = "Export as EXE failed";
                AppendOutputLine($"Export as EXE failed unexpectedly: {ex.Message}");
                PublishExeExportProgress(new ExeExportProgressUpdate(
                    "Failed",
                    "Export as EXE failed unexpectedly. See the details below or the application log for more information.",
                    isIndeterminate: false,
                    isCompleted: true,
                    succeeded: false,
                    outputExecutablePath: outputExecutablePath,
                    detailedLog: ex.Message));
            }
            finally
            {
                _isExeExportInProgress = false;
                PostToUi(() => _exportAsExeCommand.RaiseCanExecuteChanged());
            }
        }

        private async Task OnPublishRestApiAsync()
        {
            using var performanceScope = PerformanceTrace.Begin("Export", "ApiPublish");
            if (_isRestApiWizardOpen)
            {
                return;
            }

            if (SelectedTab is null)
            {
                StatusText = "No script tab selected";
                AppendOutputLine("Publish as REST API failed: there is no active editor tab.");
                return;
            }

            if (string.IsNullOrWhiteSpace(SelectedTab.Content))
            {
                StatusText = "Publish as REST API requires script content";
                AppendOutputLine($"Publish as REST API failed for {SelectedTab.Title}: the active tab is empty.");
                return;
            }

            if (string.IsNullOrWhiteSpace(SelectedTab.FilePath))
            {
                var savePath = _userPromptService.ShowSaveFileDialog(GetSuggestedSaveFileName(SelectedTab));
                if (string.IsNullOrWhiteSpace(savePath))
                {
                    StatusText = "Publish as REST API canceled";
                    AppendOutputLine($"Publish as REST API canceled for {SelectedTab.Title}: the script must be saved first.");
                    return;
                }

                if (!SaveTabAsCore(SelectedTab, savePath))
                {
                    StatusText = "Publish as REST API failed";
                    AppendOutputLine($"Publish as REST API stopped for {SelectedTab.Title}: saving the active script failed.");
                    return;
                }
            }
            else if (SelectedTab.IsDirty && !SaveTabCore(SelectedTab))
            {
                StatusText = "Publish as REST API failed";
                AppendOutputLine($"Publish as REST API stopped for {SelectedTab.Title}: saving the active script failed.");
                return;
            }

            var selectedFilePath = SelectedTab.FilePath;
            if (string.IsNullOrWhiteSpace(selectedFilePath))
            {
                StatusText = "Publish as REST API failed";
                AppendOutputLine($"Publish as REST API failed for {SelectedTab.Title}: the saved script path is still unavailable.");
                return;
            }

            if (_restApiPublishWizardService is null)
            {
                StatusText = "Publish as REST API unavailable";
                AppendOutputLine("Publish as REST API failed: the REST API wizard service is not available.");
                DeveloperDiagnostics.LogDecision(
                    "RestApiPublish",
                    "RestApiWizardUnavailable",
                    "Publish as REST API was requested but no REST API wizard service is available.",
                    "Unavailable",
                    new Dictionary<string, object?> { ["sourceFileName"] = Path.GetFileName(selectedFilePath) });
                return;
            }

            _isRestApiWizardOpen = true;
            _publishRestApiCommand.RaiseCanExecuteChanged();
            try
            {
                StatusText = $"Publish as REST API - {SelectedTab.Title}";
                AppendOutputLine(new string('-', 60));
                AppendOutputLine($"Publish as REST API opened: {SelectedTab.Title}");
                AppendOutputLine($"Source script: {selectedFilePath}");
                DeveloperDiagnostics.LogUserAction(
                    "RestApiPublish",
                    "PublishRestApiRequested",
                    "Publish as REST API wizard requested for active script.",
                    new Dictionary<string, object?>
                    {
                        ["sourceFileName"] = Path.GetFileName(selectedFilePath),
                        ["scriptLength"] = SelectedTab.Content.Length
                    });

                var configuration = _restApiPublishWizardService.ShowWizard(new ApiPublishWizardRequest(
                    Path.GetFileNameWithoutExtension(selectedFilePath),
                    selectedFilePath,
                    SelectedTab.Content));

                if (configuration is null)
                {
                    StatusText = "Publish as REST API canceled";
                    AppendOutputLine($"Publish as REST API canceled for {SelectedTab.Title}: the wizard was closed without saving.");
                    return;
                }

                StatusText = "Publish as REST API configuration saved";
                AppendOutputLine($"Publish as REST API configuration saved with {configuration.Endpoints.Count} endpoint(s).");
                AppendOutputLine(new string('-', 60));
            }
            catch (Exception ex)
            {
                StatusText = "Publish as REST API failed";
                AppendOutputLine($"Publish as REST API failed unexpectedly: {ex.Message}");
                DeveloperDiagnostics.LogException(
                    "RestApiPublish",
                    ex,
                    "Publish as REST API failed outside the wizard-owned failure boundary.",
                    new Dictionary<string, object?> { ["sourceFileName"] = Path.GetFileName(selectedFilePath) });
            }
            finally
            {
                _isRestApiWizardOpen = false;
                PostToUi(() => _publishRestApiCommand.RaiseCanExecuteChanged());
            }
        }

        private void CreateInitialTab()
        {
            var tab = new EditorTabViewModel(
                "Untitled1.ps1",
                $"# Welcome to {ApplicationBranding.PublicName}\r\n\r\n# {ApplicationBranding.Tagline}.");

            OpenTabs.Add(tab);
            SelectedTab = tab;
            _untitledCounter = 2;

            OnPropertyChanged(nameof(OpenTabCountText));
            OnPropertyChanged(nameof(ActiveDocumentText));
        }

        private void OnNewScript()
        {
            if (_psesExecutionTarget.IsRemote)
            {
                _ = CreateRemoteScriptAsync();
                return;
            }
            CreateLocalScript();
        }

        public void CreateLocalScript()
        {
            var title = $"Untitled{_untitledCounter}.ps1";
            var tab = new EditorTabViewModel(
                title,
                string.Empty
            );

            OpenTabs.Add(tab);
            SelectedTab = tab;
            _untitledCounter++;

            OnPropertyChanged(nameof(OpenTabCountText));
            OnPropertyChanged(nameof(ActiveDocumentText));

            StatusText = $"{title} created";
            AppLogger.Info("MainWindow", $"{title} opened");
        }

        private async Task OnCloseTabAsync(object? parameter)
        {
            var tabToClose = parameter as EditorTabViewModel ?? SelectedTab;

            if (tabToClose is null)
            {
                StatusText = "No script tab selected";
                return;
            }

            if (!(tabToClose.IsRemoteOwned ? await TryHandleRemoteUnsavedChangesAsync(tabToClose) : TryHandleUnsavedChanges(tabToClose)))
            {
                return;
            }

            CloseTabCore(tabToClose);
        }

        private bool CanCloseAllTabs()
        {
            return OpenTabs.Count > 0;
        }

        private async Task OnCloseAllTabsAsync()
        {
            var operationId = $"CloseAllTabs-{Guid.NewGuid():N}";
            using var scope = DeveloperDiagnostics.BeginTimedOperation(
                "Editor",
                "CloseAllTabs",
                "Close All requested.",
                operationId: operationId);

            var tabsToProcess = new List<EditorTabViewModel>(OpenTabs);
            AppLogger.Info("Editor", $"Close All started. OpenDocumentCount={tabsToProcess.Count}.");
            DeveloperDiagnostics.LogUserAction(
                "Editor",
                "CloseAllTabsRequested",
                "Close All requested from the shell.",
                new Dictionary<string, object?> { ["openDocumentCount"] = tabsToProcess.Count });

            foreach (var tab in tabsToProcess)
            {
                var documentMarker = DescribeDocumentForCloseAll(tab);
                AppLogger.Info("Editor", $"Close All inspecting document '{documentMarker}'. IsDirty={tab.IsDirty}.");
                DeveloperDiagnostics.LogInfo(
                    "Editor",
                    "Close All inspecting document.",
                    new Dictionary<string, object?>
                    {
                        ["document"] = documentMarker,
                        ["filePath"] = tab.FilePath,
                        ["isDirty"] = tab.IsDirty
                    });

                if (!(tab.IsRemoteOwned ? await TryHandleRemoteUnsavedChangesAsync(tab) : TryHandleUnsavedChanges(tab)))
                {
                    StatusText = "Close All canceled";
                    AppLogger.Warning("Editor", $"Close All canceled while processing document '{documentMarker}'.");
                    DeveloperDiagnostics.LogDecision(
                        "Editor",
                        "CloseAllTabsRequested",
                        "Close All stopped because the unsaved-changes prompt was canceled or save failed.",
                        "Canceled",
                        new Dictionary<string, object?>
                        {
                            ["document"] = documentMarker,
                            ["filePath"] = tab.FilePath,
                            ["isDirty"] = tab.IsDirty
                        });
                    return;
                }

                CloseTabCore(tab);
                AppLogger.Info("Editor", $"Close All closed document '{documentMarker}'.");
                DeveloperDiagnostics.LogInfo(
                    "Editor",
                    "Close All closed document.",
                    new Dictionary<string, object?> { ["document"] = documentMarker });
            }

            StatusText = "Close All completed";
            AppLogger.Info("Editor", "Close All completed successfully.");
            DeveloperDiagnostics.LogDecision(
                "Editor",
                "CloseAllTabsRequested",
                "Close All completed successfully.",
                "Completed",
                new Dictionary<string, object?> { ["remainingDocumentCount"] = OpenTabs.Count });
        }

        private void CloseTabCore(EditorTabViewModel tabToClose)
        {
            var closingTitle = tabToClose.Title;
            var wasSelected = ReferenceEquals(SelectedTab, tabToClose);
            var index = OpenTabs.IndexOf(tabToClose);

            OpenTabs.Remove(tabToClose);

            if (OpenTabs.Count == 0)
            {
                var newTitle = $"Untitled{_untitledCounter}.ps1";
                var replacementTab = new EditorTabViewModel(
                    newTitle,
                    "# New PowerShell script\r\n"
                );

                OpenTabs.Add(replacementTab);
                SelectedTab = replacementTab;
                _untitledCounter++;

                StatusText = $"{closingTitle} closed. {newTitle} created";
                AppLogger.Info("MainWindow", $"{closingTitle} closed");
                AppLogger.Info("MainWindow", $"{newTitle} opened");
            }
            else
            {
                if (wasSelected)
                {
                    if (index >= OpenTabs.Count)
                    {
                        index = OpenTabs.Count - 1;
                    }

                    SelectedTab = OpenTabs[index];
                }

                StatusText = $"{closingTitle} closed";
                AppLogger.Info("MainWindow", $"{closingTitle} closed");
            }

            OnPropertyChanged(nameof(OpenTabCountText));
            OnPropertyChanged(nameof(ActiveDocumentText));
            RefreshCommandStates();
        }

        private static string DescribeDocumentForCloseAll(EditorTabViewModel tab)
        {
            if (tab is null)
            {
                return "(null)";
            }

            return string.IsNullOrWhiteSpace(tab.FilePath)
                ? $"Untitled:{tab.Title}"
                : tab.FilePath;
        }

        private async Task OnRunAsync()
        {
            if (!CanRunScript())
            {
                StatusText = GetRunDisabledReason() ?? "Run is not available right now";
                LogRunRequestRejected();
                return;
            }

            var selectedTab = SelectedTab;
            if (selectedTab is null)
            {
                StatusText = "No script tab selected";
                return;
            }

            if (!selectedTab.IsPowerShellDocument)
            {
                StatusText = "Run is unavailable for non-PowerShell text documents.";
                return;
            }

            if (selectedTab.IsRemoteOwned)
            {
                if (selectedTab.IsDirty || selectedTab.RemoteDocument?.Path is not { } remotePath)
                {
                    SetImportantStatus("Save the remote document before running it.", "Warning");
                    return;
                }
                try
                {
                    var operation = CaptureEditorOperation(selectedTab, requireClean: true);
                    if (operation is null) return;
                    var identity = selectedTab.RemoteDocument!;
                    var context = await GetRemoteFilesystemAsync(CancellationToken.None);
                    if (!identity.Endpoint.Matches(context.Endpoint)) throw new IOException("The original endpoint is unavailable.");
                    var snapshot = await RemoteFilesystemAsync(identity.Endpoint, context.Capabilities.User,
                        new("read", remotePath), CancellationToken.None, operation.Target);
                    if (snapshot.Hash != selectedTab.RemoteContentHash) throw new IOException("The remote file changed.");
                    await ExecuteEditorThroughCoordinatorAsync(selectedTab.Title, selectedTab.Content,
                        EditorExecutionMode.ScriptCall, false, remotePath, true, operation: operation);
                }
                catch (Exception ex) { StatusText = "Remote Run File failed: " + ex.Message; }
                return;
            }
            if (_psesExecutionTarget.IsRemote)
            {
                StatusText = "Run File requires a verified saved remote document on its originating endpoint.";
                return;
            }

            // A restored tab can look clean even when the file changed on disk after the
            // workspace was saved. Before Run, verify that a clean saved tab still
            // matches the current disk file. Run always uses the visible editor buffer;
            // saved document identity is retained for source-directory context.
            var sourceFilePath = TryPrepareSavedScriptPathForVisibleRun(selectedTab);

            if (_executionCoordinator is null)
            {
                StatusText = "Run File is unavailable because the editor execution coordinator is not composed.";
                return;
            }

            await ExecuteEditorThroughCoordinatorAsync(
                selectedTab.Title,
                selectedTab.Content,
                EditorExecutionMode.ScriptCall,
                executeInCurrentScope: false,
                sourceFilePath: sourceFilePath,
                isSavedClean: sourceFilePath is not null && !selectedTab.IsDirty).ConfigureAwait(false);
        }

        private sealed record EditorOperation(EditorTabViewModel Tab, long Revision, bool Dirty,
            RemoteDocumentIdentity? Identity, EditorExecutionTarget? ExpectedTarget, PsesExecutionTargetInfo Target);

        private EditorOperation? CaptureEditorOperation(EditorTabViewModel tab, bool requireClean)
        {
            var target = _psesExecutionTarget;
            if ((requireClean && tab.IsDirty) || (tab.IsRemoteOwned &&
                (!target.IsVerified || !target.IsRemote || _verifiedFilesystemTarget != target ||
                 !tab.RemoteDocument!.Endpoint.Matches(_verifiedFilesystemEndpoint))) ||
                (target.IsRemote && (!target.IsVerified || target.RunspaceInstanceId == Guid.Empty)) ||
                _psesExecutionTargetSource?.CurrentExecutionTarget != target)
            {
                SetImportantStatus("The document's original execution target is unavailable.", "Warning");
                return null;
            }
            var expected = target.RunspaceInstanceId == Guid.Empty ? null : new EditorExecutionTarget(target.RunspaceInstanceId, target.Generation);
            return new(tab, tab.DocumentRevision, tab.IsDirty, tab.RemoteDocument, expected, target);
        }

        private bool IsEditorOperationCurrent(EditorOperation operation) =>
            OpenTabs.Contains(operation.Tab) && operation.Tab.DocumentRevision == operation.Revision &&
            operation.Tab.IsDirty == operation.Dirty && operation.Tab.RemoteDocument == operation.Identity &&
            _psesExecutionTarget == operation.Target && _psesExecutionTargetSource?.CurrentExecutionTarget == operation.Target;

        private async Task ExecuteEditorThroughCoordinatorAsync(
            string displayName,
            string scriptText,
            EditorExecutionMode mode,
            bool executeInCurrentScope,
            string? sourceFilePath,
            bool isSavedClean = false,
            EditorExecutionSourceInfo? sourceInfo = null, EditorOperation? operation = null)
        {
            if (_executionCoordinator is null)
            {
                return;
            }

            var request = new EditorExecutionRequest(
                Guid.NewGuid(),
                _editorExecutionAdapter?.Snapshot.SessionGeneration ?? 0,
                mode,
                displayName,
                scriptText ?? string.Empty,
                sourceFilePath,
                IsSavedClean: isSavedClean,
                WorkingDirectory: _liveConsoleService.CurrentWorkingDirectory,
                ExecuteInCurrentScope: executeInCurrentScope,
                CapabilityRequirements: executeInCurrentScope
                    ? new ExecutionCapabilityRequirements(
                        RequiresCurrentScope: true,
                        RequiresWorkingDirectoryContinuity: true)
                    : null,
                SourceInfo: sourceInfo) { ExpectedTarget = operation?.ExpectedTarget };
            if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("RequestCreated",
                    RequestId: request.RequestId, RequestCorrelation: "authoritative",
                    RuntimeSessionId: _runtimeSessionCoordinator?.Snapshot.SessionId,
                    RuntimeGeneration: _runtimeSessionCoordinator?.Snapshot.Generation,
                    TerminalGeneration: request.SessionGeneration, ProcessId: _liveConsoleService.ProcessId,
                    EventSource: "Editor", EventType: "RunRequest:" + request.Mode,
                    CorrelationConfidence: "EditorRequestIdentity"));
            if (DeveloperDiagnostics.IsEnabled)
            {
                DeveloperDiagnostics.LogUserAction("Execution", "EditorExecutionRequestAdmitted", "Editor execution passed command admission and is entering coordinator routing.", new Dictionary<string, object?>
                {
                    ["requestId"] = request.RequestId,
                    ["mode"] = request.Mode.ToString(),
                    ["executeInCurrentScope"] = request.ExecuteInCurrentScope,
                    ["sourceInfoPresent"] = request.SourceInfo is not null,
                    ["sourceDocumentId"] = request.SourceInfo?.DocumentId,
                    ["sourceDocumentRevision"] = request.SourceInfo?.DocumentRevision,
                    ["selectionStart"] = request.SourceInfo?.SelectionStart,
                    ["selectionLength"] = request.SourceInfo?.SelectionLength,
                    ["terminalGeneration"] = _liveConsoleService.CurrentSessionGeneration,
                    ["terminalState"] = _interactiveTerminalCoordinator.State.ToString(),
                    ["editorExecutionRunning"] = IsExecutionRunning,
                    ["activeExecutionOwner"] = _activeCoordinatorExecutionRequestId,
                    ["runtimeState"] = _runtimeSessionCoordinator?.Snapshot.State.ToString(),
                    ["processId"] = _liveConsoleService.ProcessId,
                    ["scriptLength"] = scriptText?.Length ?? 0,
                    ["contentOmitted"] = true
                });
            }
            var decision = _executionCoordinator.Route(request);
            var structured = decision.Accepted && decision.SelectedBackend == EditorExecutionCoordinator.StructuredBackendId;
            if (!decision.Accepted)
            {
                if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                    ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("AdmissionDenied",
                        RequestId: request.RequestId, TerminalGeneration: request.SessionGeneration,
                        ProcessId: _liveConsoleService.ProcessId, Reason: "coordinator-route"));
                StatusText = decision.SelectionReason ?? decision.Reason ?? "Editor execution was rejected.";
                DeveloperDiagnostics.LogDecision(
                    "Execution",
                    "EditorExecutionRejected",
                    "The execution coordinator rejected an editor request before backend dispatch.",
                    "Rejected",
                    new Dictionary<string, object?>
                    {
                        ["requestId"] = request.RequestId,
                        ["selectionReason"] = decision.SelectionReason,
                        ["reason"] = decision.Reason,
                        ["contentOmitted"] = true
                    });
                return;
            }

            if (structured && !_terminalOutputMultiplexer.TryBeginEditorExecution(
                    request.RequestId,
                    GetEditorExecutionAdmissionFacts(),
                    out var rejectionReason))
            {
                if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                    ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("AdmissionDenied",
                        RequestId: request.RequestId, TerminalGeneration: request.SessionGeneration,
                        ProcessId: _liveConsoleService.ProcessId, Reason: "terminal-multiplexer"));
                StatusText = rejectionReason;
                DeveloperDiagnostics.LogDecision(
                    "Execution",
                    "StructuredEditorAdmissionRejected",
                    "Structured execution was selected but terminal output admission rejected the request.",
                    "Rejected",
                    new Dictionary<string, object?> { ["requestId"] = request.RequestId, ["reason"] = rejectionReason });
                return;
            }

            _activeCoordinatorExecutionRequestId = request.RequestId;
            if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("AdmissionGranted",
                    RequestId: request.RequestId, TerminalGeneration: request.SessionGeneration,
                    ProcessId: _liveConsoleService.ProcessId));
            ClearDeferredStructuredPromptObservation("DifferentExecutionRequestStarted");
            Interlocked.Exchange(ref _structuredPromptReconciliationInvalidated, 0);
            lock (_deferredStructuredPromptSync)
                _nativeSelectionPromptRequestId = mode == EditorExecutionMode.RunSelection && executeInCurrentScope
                    ? request.RequestId : null;
            IsExecutionRunning = true;
            if (DeveloperDiagnostics.IsEnabled)
            {
                DeveloperDiagnostics.LogInfo("Execution", "EditorScriptDispatchBegan", new Dictionary<string, object?>
                {
                    ["requestId"] = request.RequestId,
                    ["backendId"] = decision.SelectedBackend,
                    ["sessionGeneration"] = request.SessionGeneration,
                    ["terminalGeneration"] = _liveConsoleService.CurrentSessionGeneration,
                    ["structured"] = structured,
                    ["executionReservationHeld"] = true,
                    ["activeCoordinatorRequestId"] = _activeCoordinatorExecutionRequestId,
                    ["activeStructuredRequestId"] = _activeStructuredExecutionRequestId,
                    ["runtimeState"] = _runtimeSessionCoordinator?.Snapshot.State.ToString(),
                    ["processId"] = _liveConsoleService.ProcessId,
                    ["contentOmitted"] = true
                });
            }
            if (structured)
            {
                _activeStructuredExecutionRequestId = request.RequestId;
                _structuredExecutionCancellation?.Dispose();
                _structuredExecutionCancellation = new CancellationTokenSource();
            }
            IPowerShellRuntimeExecutionLease? runtimeExecutionLease = null;
            var structuredRequestCompleted = false;

            StatusText = structured
                ? $"Running {displayName} through the authoritative PSES session..."
                : $"Running {displayName} through the active PowerShell session...";
            AppLogger.Info("Console", $"Coordinator dispatching '{displayName}'. RequestId={request.RequestId:N}; Backend={decision.SelectedBackend}; Reason={decision.SelectionReason}.");
            DeveloperDiagnostics.LogUserAction("Execution", "EditorExecutionRequestAdmitted", "Editor execution request was admitted and ownership is reserved.", new Dictionary<string, object?>
            {
                ["requestId"] = request.RequestId,
                ["mode"] = mode.ToString(),
                ["executeInCurrentScope"] = request.ExecuteInCurrentScope,
                ["sourceInfoPresent"] = request.SourceInfo is not null,
                ["sourceDocumentId"] = request.SourceInfo?.DocumentId,
                ["sourceDocumentRevision"] = request.SourceInfo?.DocumentRevision,
                ["selectionStart"] = request.SourceInfo?.SelectionStart,
                ["selectionLength"] = request.SourceInfo?.SelectionLength,
                ["sessionGeneration"] = request.SessionGeneration,
                ["terminalGeneration"] = _interactiveTerminalCoordinator.Snapshot.Generation,
                ["backendId"] = decision.SelectedBackend,
                ["executionRunning"] = IsExecutionRunning,
                ["runtimeGeneration"] = _runtimeSessionCoordinator?.Snapshot.Generation,
                ["contentOmitted"] = true
            });

            try
            {
                if (_runtimeSessionCoordinator is not null)
                {
                    var runtimeSession = _runtimeSessionCoordinator.Snapshot;
                    runtimeExecutionLease = await _runtimeSessionCoordinator.AcquireExecutionAsync(
                        runtimeSession.SessionId,
                        runtimeSession.Generation,
                        debugger: false,
                        structured ? _structuredExecutionCancellation!.Token : CancellationToken.None).ConfigureAwait(false);
                    if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                        ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("RuntimeLeaseAcquired",
                            RequestId: request.RequestId, RuntimeSessionId: runtimeSession.SessionId,
                            RuntimeGeneration: runtimeSession.Generation, TerminalGeneration: request.SessionGeneration,
                            ProcessId: runtimeSession.ProcessId));
                    DeveloperDiagnostics.LogInfo("Execution", "Editor request acquired the authoritative runtime execution lease before backend dispatch.", new Dictionary<string, object?>
                    {
                        ["requestId"] = request.RequestId,
                        ["runtimeSessionId"] = runtimeSession.SessionId,
                        ["runtimeGeneration"] = runtimeSession.Generation,
                        ["backendSessionGeneration"] = request.SessionGeneration,
                        ["backendId"] = decision.SelectedBackend,
                        ["contentOmitted"] = true
                    });
                }

                if (operation is not null)
                {
                    var current = false;
                    await PostToUiAsync(() => current = IsEditorOperationCurrent(operation));
                    if (!current)
                    {
                        PostToUi(() => StatusText = "The document or execution target changed before admission.");
                        return;
                    }
                }
                var result = await _executionCoordinator.ExecuteAsync(
                    request,
                    structured ? _structuredExecutionCancellation!.Token : CancellationToken.None).ConfigureAwait(false);
                if (request.Mode is (EditorExecutionMode.ScriptCall or EditorExecutionMode.RunSelection) &&
                    result.Status is (EditorExecutionStatus.Completed or EditorExecutionStatus.Cancelled or EditorExecutionStatus.Failed) &&
                    !result.RecoveryRequired)
                    PostToUi(() => ShowCompletedExecutionDuration(result.Duration));
                if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                    ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("ExecutionOutcomeObserved",
                        RequestId: request.RequestId, TerminalGeneration: request.SessionGeneration,
                        ProcessId: _liveConsoleService.ProcessId, Outcome: result.Status.ToString(),
                        Reason: result.RecoveryRequired ? "request-cleanup-recovery-required" : null));
                structuredRequestCompleted = _structuredPromptReadinessSource is not null &&
                    !result.RecoveryRequired &&
                    result.Status is EditorExecutionStatus.Completed or EditorExecutionStatus.Cancelled or EditorExecutionStatus.Failed;
                DeveloperDiagnostics.LogInfo("Execution", "Editor execution completion was detected by the coordinator.", new Dictionary<string, object?>
                {
                    ["requestId"] = request.RequestId,
                    ["sessionGeneration"] = request.SessionGeneration,
                    ["status"] = result.Status.ToString(),
                    ["structured"] = structured,
                    ["terminalGeneration"] = _interactiveTerminalCoordinator.Snapshot.Generation,
                    ["terminalState"] = _interactiveTerminalCoordinator.State.ToString(),
                    ["commandInProgress"] = _liveConsoleService.IsCommandInProgress,
                    ["contentOmitted"] = true
                });
                if (DeveloperDiagnostics.IsEnabled)
                {
                    DeveloperDiagnostics.LogInfo("Execution", "EditorScriptCompletionDetected", new Dictionary<string, object?>
                    {
                        ["requestId"] = request.RequestId,
                        ["status"] = result.Status.ToString(),
                        ["completionObserved"] = result.Status is EditorExecutionStatus.Completed or EditorExecutionStatus.Failed,
                        ["structured"] = structured,
                        ["executionReservationHeld"] = _activeCoordinatorExecutionRequestId == request.RequestId,
                        ["terminalGeneration"] = _liveConsoleService.CurrentSessionGeneration,
                        ["terminalState"] = _interactiveTerminalCoordinator.State.ToString(),
                        ["runtimeState"] = _runtimeSessionCoordinator?.Snapshot.State.ToString(),
                        ["processId"] = _liveConsoleService.ProcessId,
                        ["contentOmitted"] = true
                    });
                }
                if (result.RecoveryRequired)
                {
                    runtimeExecutionLease?.MarkRecoveryRequired(
                        result.ErrorMessage ?? "The editor execution backend reported that session recovery is required.");
                    DeveloperDiagnostics.LogWarning("RuntimeBroker", "Runtime lease will remain in RecoveryRequired because the editor backend reported unsafe session state.", new Dictionary<string, object?>
                    {
                        ["requestId"] = request.RequestId,
                        ["backendId"] = decision.SelectedBackend,
                        ["status"] = result.Status.ToString(),
                        ["runtimeGeneration"] = _runtimeSessionCoordinator?.Snapshot.Generation,
                        ["backendSessionGeneration"] = request.SessionGeneration,
                        ["contentOmitted"] = true
                    });
                }
                else if (result.Status == EditorExecutionStatus.Unknown)
                {
                    runtimeExecutionLease?.MarkReadinessUnverified(result.ErrorMessage ?? "Editor execution outcome or interactive readiness was not verified.");
                    DeveloperDiagnostics.LogWarning("RuntimeBroker", "Runtime lease will not publish Ready because the editor backend returned an unknown execution result.", new Dictionary<string, object?>
                    {
                        ["requestId"] = request.RequestId,
                        ["backendId"] = decision.SelectedBackend,
                        ["runtimeGeneration"] = _runtimeSessionCoordinator?.Snapshot.Generation,
                        ["backendSessionGeneration"] = request.SessionGeneration,
                        ["recoveryRequired"] = result.RecoveryRequired,
                        ["contentOmitted"] = true
                    });
                }
                await PostToUiAsync(() =>
                {
                    if (_activeCoordinatorExecutionRequestId != request.RequestId) return;
                    StatusText = result.Status switch
                    {
                        EditorExecutionStatus.Completed => structured
                        ? $"{displayName} completed through the authoritative PSES session"
                            : $"{displayName} completed through the active PowerShell session",
                        EditorExecutionStatus.Cancelled => $"{displayName} cancelled",
                        EditorExecutionStatus.Rejected => result.ErrorMessage ?? "Editor execution was rejected",
                        EditorExecutionStatus.Unknown => result.ErrorMessage ?? "Editor execution outcome is unknown",
                        _ => result.ErrorMessage ?? "Editor execution failed"
                    };
                    UpdateConsoleSessionPresentation();
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (structured)
            {
                await PostToUiAsync(() =>
                {
                    if (_activeCoordinatorExecutionRequestId == request.RequestId)
                        StatusText = $"{displayName} cancelled";
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                DeveloperDiagnostics.LogException(
                    "Execution",
                    ex,
                    "Coordinator-owned editor execution failed.",
                    new Dictionary<string, object?> { ["requestId"] = request.RequestId, ["selectedBackend"] = decision.SelectedBackend, ["contentOmitted"] = true });
                await PostToUiAsync(() =>
                {
                    if (_activeCoordinatorExecutionRequestId != request.RequestId) return;
                    StatusText = "Editor execution failed";
                    AppendOutputLine($"Editor execution failed: {ex.Message}");
                }).ConfigureAwait(false);
            }
            finally
            {
                if (runtimeExecutionLease is not null)
                {
                    try
                    {
                        await runtimeExecutionLease.DisposeAsync().ConfigureAwait(false);
                        if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                            ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("RuntimeLeaseReleased",
                                RequestId: request.RequestId,
                                RuntimeSessionId: _runtimeSessionCoordinator?.Snapshot.SessionId,
                                RuntimeGeneration: _runtimeSessionCoordinator?.Snapshot.Generation,
                                TerminalGeneration: request.SessionGeneration,
                                ProcessId: _liveConsoleService.ProcessId,
                                Outcome: _runtimeSessionCoordinator?.Snapshot.State.ToString(), LeaseState: "released"));
                    }
                    catch (Exception leaseException)
                    {
                        DeveloperDiagnostics.LogException("RuntimeBroker", leaseException,
                            "Runtime execution lease release failed after editor dispatch.",
                            new Dictionary<string, object?> { ["requestId"] = request.RequestId, ["backendId"] = decision.SelectedBackend });
                    }
                }
                await PostToUiAsync(() =>
                {
                    if (_activeCoordinatorExecutionRequestId != request.RequestId) return;
                    // Keep request identity live until the execution projection is
                    // released. Prompt callbacks may race this worker-to-UI handoff.
                    if (_executionCoordinator?.ActiveExecution is null)
                        IsExecutionRunning = false;
                    if (structured)
                    {
                        _terminalOutputMultiplexer.EndEditorExecution(request.RequestId);
                        _activeStructuredExecutionRequestId = null;
                        _structuredExecutionCancellation?.Dispose();
                        _structuredExecutionCancellation = null;
                    }
                    if (_structuredInterruptRequestId == request.RequestId)
                    {
                        _structuredInterruptRequestId = null;
                        IsStopInProgress = false;
                    }
                    _activeCoordinatorExecutionRequestId = null;
                    if (!structuredRequestCompleted)
                    {
                        lock (_deferredStructuredPromptSync)
                        {
                            if (_nativeSelectionPromptRequestId == request.RequestId)
                                _nativeSelectionPromptRequestId = null;
                        }
                    }
                    DeveloperDiagnostics.LogInfo("Execution", "Editor execution ownership was released.", new Dictionary<string, object?>
                    {
                        ["requestId"] = request.RequestId,
                        ["sessionGeneration"] = request.SessionGeneration,
                        ["structuredRequestCompleted"] = structuredRequestCompleted,
                        ["executionRunning"] = IsExecutionRunning,
                        ["activeCoordinatorRequestId"] = _activeCoordinatorExecutionRequestId,
                        ["activeStructuredRequestId"] = _activeStructuredExecutionRequestId,
                        ["terminalGeneration"] = _interactiveTerminalCoordinator.Snapshot.Generation,
                        ["terminalState"] = _interactiveTerminalCoordinator.State.ToString(),
                        ["contentOmitted"] = true
                    });
                    if (_structuredPromptReadinessSource is not null)
                        ReconcileDeferredStructuredPromptObservation(request.RequestId, structuredRequestCompleted);
                    if (DeveloperDiagnostics.IsEnabled)
                    {
                        DeveloperDiagnostics.LogInfo("Execution", "EditorExecutionOwnershipReleased", new Dictionary<string, object?>
                        {
                            ["requestId"] = request.RequestId,
                            ["structured"] = structured,
                            ["executionRunning"] = IsExecutionRunning,
                            ["activeCoordinatorRequestId"] = _activeCoordinatorExecutionRequestId,
                            ["activeStructuredRequestId"] = _activeStructuredExecutionRequestId,
                            ["coordinatorOwnerActive"] = _executionCoordinator?.ActiveExecution is not null,
                            ["terminalGeneration"] = _liveConsoleService.CurrentSessionGeneration,
                            ["terminalState"] = _interactiveTerminalCoordinator.State.ToString(),
                            ["runtimeState"] = _runtimeSessionCoordinator?.Snapshot.State.ToString(),
                            ["promptValidation"] = "See correlated structured/legacy prompt events",
                            ["contentOmitted"] = true
                        });
                    }
                    RefreshCommandStates();
                    if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                    {
                        var runtimeAfterReconciliation = _runtimeSessionCoordinator?.Snapshot;
                        var runAvailable = CanRunScript();
                        ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("UiExecutionReconciled",
                            RequestId: request.RequestId, RuntimeSessionId: runtimeAfterReconciliation?.SessionId,
                            RuntimeGeneration: runtimeAfterReconciliation?.Generation,
                            TerminalGeneration: request.SessionGeneration, ProcessId: _liveConsoleService.ProcessId,
                            Reason: !structuredRequestCompleted ? "not-normal-completion" : runAvailable ? "run-available" : GetRunEligibilityFailureSummary(),
                            ActualReady: runAvailable, InteractiveState: _interactiveTerminalCoordinator.State.ToString(),
                            RuntimeState: runtimeAfterReconciliation?.State.ToString(), LeaseState: "released"));
                    }
                }).ConfigureAwait(false);
            }
        }

        private string? TryPrepareSavedScriptPathForVisibleRun(EditorTabViewModel tab)
        {
            if (string.IsNullOrWhiteSpace(tab.FilePath))
            {
                return null;
            }

            if (_psesExecutionTarget.IsRemote)
            {
                // Remote script paths belong to the native remote runspace. Never
                // normalize or probe them with this Windows editor process.
                return !tab.IsDirty && IsUnixAbsoluteRemoteScriptPath(tab.FilePath)
                    ? tab.FilePath
                    : null;
            }

            string normalizedPath;
            try
            {
                normalizedPath = Path.GetFullPath(tab.FilePath);
            }
            catch (Exception ex)
            {
                MarkTabStaleForVisibleSnapshotRun(tab, $"its saved path is invalid: {ex.Message}");
                return null;
            }

            if (!string.Equals(Path.GetExtension(normalizedPath), ".ps1", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var sourceDirectory = Path.GetDirectoryName(normalizedPath);
            if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
            {
                MarkTabStaleForVisibleSnapshotRun(tab, $"its source directory no longer exists: {sourceDirectory}");
                return null;
            }

            // A dirty editor buffer still has a saved document identity and source
            // directory. Pass that path through so the PSES bridge can place its
            // immutable snapshot beside the document and preserve $PSScriptRoot.
            if (tab.IsDirty)
            {
                return normalizedPath;
            }

            if (!File.Exists(normalizedPath))
            {
                MarkTabStaleForVisibleSnapshotRun(tab, $"the saved file no longer exists at {normalizedPath}");
                return normalizedPath;
            }

            try
            {
                var diskContent = File.ReadAllText(normalizedPath);
                if (string.Equals(diskContent, tab.Content ?? string.Empty, StringComparison.Ordinal))
                {
                    return normalizedPath;
                }

                MarkTabStaleForVisibleSnapshotRun(tab, $"the visible editor content no longer matches {normalizedPath}");
                return normalizedPath;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException)
            {
                MarkTabStaleForVisibleSnapshotRun(tab, $"the saved file could not be read before Run: {ex.Message}");
                return normalizedPath;
            }
        }

        private static bool IsUnixAbsoluteRemoteScriptPath(string path) =>
            path.Length > 0 && path[0] == '/' && !path.Contains('\\');

        private void OnPsesExecutionTargetChanged(PsesExecutionTargetInfo target)
        {
            PostToUi(() =>
            {
                if (_psesExecutionTargetSource?.CurrentExecutionTarget != target) return;
                if (HasRemoteWorkspace && target.IsVerified && (!target.IsRemote ||
                    target.RunspaceInstanceId != _psesExecutionTarget.RunspaceInstanceId || target.Generation != _psesExecutionTarget.Generation))
                    RestoreLocalWorkspaceAfterRemote();
                if (!target.IsVerified && HasRemoteWorkspace)
                {
                    _workspaceOwnershipGeneration++;
                    _filesystemClipboardOwnerGeneration++;
                    _workspaceClipboard = null;
                    _remoteWorkspaceOwnerTarget = null;
                    OnPropertyChanged(nameof(CanPasteWorkspaceItem));
                    OnPropertyChanged(nameof(CanExplorerPaste));
                }
                _psesExecutionTarget = target;
                OnPropertyChanged(nameof(IsRemoteWorkspaceReady));
                ObserveRemoteTarget(target);
                OnPropertyChanged(nameof(RemoteSessionIndicatorText));
                OnPropertyChanged(nameof(IsRemoteSessionActive));
                NotifyRemoteAvailability();
            });
        }

        private void MarkTabStaleForVisibleSnapshotRun(EditorTabViewModel tab, string reason)
        {
            tab.MarkExternallyStale();
            StatusText = "Saved file changed; running visible editor content";
            AppLogger.Warning("Console", $"Saved script path was not used for Run because {reason}. Tab='{tab.Title}'. Visible editor content will be executed from a temporary snapshot.");
            RefreshCommandStates();
        }

        private async Task OnExecuteConsoleCommandAsync()
        {
            var commandText = ConsoleCommandText;
            if (string.IsNullOrWhiteSpace(commandText))
            {
                StatusText = "Enter a PowerShell command first";
                return;
            }

            var runtimeToUse = EffectiveRuntimeInfo;
            if (runtimeToUse is null)
            {
                StatusText = "No PowerShell runtime is available for the ConPTY terminal";
                return;
            }

            var requestId = Guid.NewGuid();
            var admitted = false;
            var generation = 0;
            var rejectionReason = string.Empty;
            try
            {
                await EnsureConsoleSessionAsync(runtimeToUse, forceRestart: false, logOperation: false).ConfigureAwait(false);
                await PostToUiAsync(() => admitted = TryBeginInternalTerminalCommand(requestId, out generation, out rejectionReason)).ConfigureAwait(false);
                if (!admitted)
                {
                    PostToUi(() => StatusText = rejectionReason);
                    return;
                }
                PostToUi(() =>
                {
                    AddToCommandHistory(commandText);
                    ConsoleCommandText = string.Empty;
                    StatusText = "Submitting command to the live PowerShell console...";
                    IsExecutionRunning = true;
                });

                var result = await _liveConsoleService.ExecuteConsoleCommandAsync(commandText, AppendExecutionOutput, requestId).ConfigureAwait(false);
                if (result.Outcome is not (LiveConsoleCommandOutcome.Submitted or LiveConsoleCommandOutcome.Completed))
                    throw new InvalidOperationException($"The terminal did not confirm command submission (outcome: {result.Outcome}).");

                PostToUi(() =>
                {
                    UpdateConsoleSessionPresentation();
                    if (_activeInternalTerminalCommandRequestId == requestId)
                        StatusText = "Command submitted; waiting for a current-session prompt observation.";
                });
            }
            catch (Exception ex)
            {
                if (admitted && _liveConsoleService.IsInputWritable)
                    await PostToUiAsync(() => EndInternalTerminalCommand(requestId, InteractiveTerminalState.InteractiveIdleAtPrompt, "Direct terminal command submission failed.", clearRunning: true)).ConfigureAwait(false);
                PostToUi(() =>
                {
                    StatusText = _liveConsoleService.IsInputWritable
                        ? "Console command failed"
                        : "Console command delivery is unverified; use Reset Console before running another command.";
                    AppendOutputLine($"Console command failed: {ex.Message}");
                    UpdateConsoleSessionPresentation();
                });
            }
        }

        private bool TryBeginInternalTerminalCommand(Guid requestId, out int generation, out string rejectionReason)
        {
            generation = _liveConsoleService.CurrentSessionGeneration;
            if (!_terminalOutputMultiplexer.TryBeginInternalCommand(
                    requestId,
                    generation,
                    GetEditorExecutionAdmissionFacts(),
                    out rejectionReason))
            {
                DeveloperDiagnostics.LogDecision("Terminal", "InternalCommandAdmissionRejected", "Internal terminal command was rejected by centralized generation-aware admission.", "AdmissionPolicy", new Dictionary<string, object?>
                {
                    ["requestId"] = requestId,
                    ["terminalGeneration"] = generation,
                    ["processId"] = _liveConsoleService.ProcessId,
                    ["reason"] = rejectionReason,
                    ["contentOmitted"] = true
                });
                return false;
            }

            _activeInternalTerminalCommandRequestId = requestId;
            _activeInternalTerminalCommandGeneration = generation;
            _activeInternalTerminalCommandProcessId = _liveConsoleService.ProcessId;
            _interactiveTerminalCoordinator.TryReplaceGeneration(
                generation,
                InteractiveTerminalState.InteractiveCommandRunning,
                "An internal terminal command owns interactive admission.");
            RefreshCommandStates();
            DeveloperDiagnostics.LogInfo("Terminal", "Internal terminal command admission acquired.", new Dictionary<string, object?>
            {
                ["requestId"] = requestId,
                ["terminalGeneration"] = generation,
                ["processId"] = _activeInternalTerminalCommandProcessId,
                ["contentOmitted"] = true
            });
            return true;
        }

        private bool EndInternalTerminalCommand(Guid requestId, InteractiveTerminalState nextState, string reason, bool clearRunning)
        {
            if (_activeInternalTerminalCommandRequestId != requestId)
                return false;

            var generation = _activeInternalTerminalCommandGeneration;
            var ended = _terminalOutputMultiplexer.EndInternalCommand(requestId, generation, nextState, reason);
            _activeInternalTerminalCommandRequestId = null;
            _activeInternalTerminalCommandGeneration = 0;
            _activeInternalTerminalCommandProcessId = null;
            if (clearRunning)
                IsExecutionRunning = false;
            if (generation == _liveConsoleService.CurrentSessionGeneration)
                _interactiveTerminalCoordinator.TryReplaceGeneration(generation, nextState, reason);
            RefreshCommandStates();
            return ended;
        }

        private void OnInteractiveCommandCompleted(LiveConsoleCommandCompletion completion)
        {
            PostToUi(() =>
            {
                ObserveRemoteCommandCompletion(completion);
                bool nativeRequestMatches;
                bool completionAlreadyReleased;
                lock (_deferredStructuredPromptSync)
                {
                    nativeRequestMatches = _nativeSelectionPromptRequestId == completion.RequestId;
                    completionAlreadyReleased = _completedStructuredPromptAwaitingObservation?.RequestId == completion.RequestId;
                    if (nativeRequestMatches)
                        _nativeSelectionPromptRequestId = null;
                }
                if (nativeRequestMatches)
                {
                    var nativeEvidenceValid = completion.PromptObservationSequence > 0 &&
                        completion.Outcome is LiveConsoleCommandOutcome.PromptObserved or LiveConsoleCommandOutcome.ExecutionFailed &&
                        completion.SessionGeneration == _liveConsoleService.CurrentSessionGeneration &&
                        completion.SessionGeneration == Volatile.Read(ref _currentTerminalGeneration) &&
                        completion.ProcessId == _liveConsoleService.ProcessId &&
                        Volatile.Read(ref _structuredPromptReconciliationInvalidated) == 0 &&
                        (_activeCoordinatorExecutionRequestId == completion.RequestId ||
                         _activeStructuredExecutionRequestId == completion.RequestId || completionAlreadyReleased);
                    DeveloperDiagnostics.LogDecision("Terminal", "NativeSelectionPromptCompletion",
                        "Request-scoped native completion and fresh prompt evidence was evaluated for editor readiness reconciliation.",
                        nativeEvidenceValid ? "DeferredForReconciliation" : "IdentityOrCompletionGuardRejected",
                        new Dictionary<string, object?>
                        {
                            ["requestId"] = completion.RequestId,
                            ["terminalGeneration"] = completion.SessionGeneration,
                            ["processId"] = completion.ProcessId,
                            ["promptObservationSequence"] = completion.PromptObservationSequence,
                            ["outcome"] = completion.Outcome.ToString(),
                            ["contentOmitted"] = true
                        });
                    if (nativeEvidenceValid)
                        OnStructuredPromptReadyObserved(new StructuredPromptReadyObservation(
                            completion.RequestId, completion.SessionGeneration, completion.ProcessId, string.Empty));
                    return;
                }

                var currentFacts = GetEditorExecutionAdmissionFacts();
                if (_activeInternalTerminalCommandRequestId != completion.RequestId ||
                    _activeInternalTerminalCommandGeneration != completion.SessionGeneration ||
                    _activeInternalTerminalCommandProcessId != completion.ProcessId ||
                    completion.SessionGeneration != _liveConsoleService.CurrentSessionGeneration ||
                    completion.ProcessId != _liveConsoleService.ProcessId ||
                    _liveConsoleService.IsCommandInProgress ||
                    Volatile.Read(ref _resetConsoleInProgress) != 0 ||
                    !currentFacts.RuntimeIdentityCurrent ||
                    currentFacts.StopInProgress ||
                    currentFacts.DebugSessionActive ||
                    currentFacts.EditorExecutionRunning ||
                    currentFacts.LifecyclePhase is not (null or PowerShellRuntimeLifecyclePhase.Stable))
                {
                    DeveloperDiagnostics.LogDecision("Terminal", "StaleInteractiveCommandCompletionIgnored", "A direct command prompt observation did not match the active request and terminal owner.", "RequestGenerationOrProcessMismatch", new Dictionary<string, object?>
                    {
                        ["requestId"] = completion.RequestId,
                        ["terminalGeneration"] = completion.SessionGeneration,
                        ["processId"] = completion.ProcessId,
                        ["outcome"] = completion.Outcome.ToString(),
                        ["activeRequestId"] = _activeInternalTerminalCommandRequestId,
                        ["contentOmitted"] = true
                    });
                    return;
                }

                EndInternalTerminalCommand(
                    completion.RequestId,
                    InteractiveTerminalState.InteractiveIdleAtPrompt,
                    "Current direct command request observed a prompt candidate.",
                    clearRunning: true);
                StatusText = completion.Outcome == LiveConsoleCommandOutcome.Interrupted
                    ? "Command interrupted; a prompt was observed."
                    : "Command reached a prompt observation; exit status is not independently available.";
                UpdateConsoleSessionPresentation();
                RequestTerminalInteractiveStateNormalization("InteractiveCommandPromptObserved");
                DeveloperDiagnostics.LogInfo("Terminal", "Request-correlated direct command prompt observation was applied.", new Dictionary<string, object?>
                {
                    ["requestId"] = completion.RequestId,
                    ["terminalGeneration"] = completion.SessionGeneration,
                    ["processId"] = completion.ProcessId,
                    ["promptObservationSequence"] = completion.PromptObservationSequence,
                    ["outcome"] = completion.Outcome.ToString(),
                    ["promptIsHeuristic"] = true,
                    ["contentOmitted"] = true
                });
            });
        }

        private async Task OnStopAsync()
        {
            if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
            {
                var runtime = _runtimeSessionCoordinator?.Snapshot;
                var activeRequestId = _activeStructuredExecutionRequestId ?? _activeCoordinatorExecutionRequestId;
                var structuredCancellation = _activeStructuredExecutionRequestId.HasValue && _structuredExecutionCancellation is not null;
                ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent(
                    structuredCancellation ? "CancellationRequested" : "InterruptRequested",
                    RequestId: activeRequestId, RuntimeSessionId: runtime?.SessionId,
                    RuntimeGeneration: runtime?.Generation,
                    TerminalGeneration: _interactiveTerminalCoordinator.Snapshot.Generation,
                    ProcessId: _liveConsoleService.ProcessId, EventSource: "Editor/Terminal",
                    EventType: structuredCancellation ? "EditorCancellationRequested" : "TerminalInterruptRequested",
                    EventOutcome: "Requested", CorrelationConfidence: activeRequestId.HasValue ? "RequestContext" : "GlobalObservation"));
            }
            if (DeveloperDiagnostics.IsEnabled)
            {
                var runtime = _runtimeSessionCoordinator?.Snapshot;
                DeveloperDiagnostics.LogUserAction("Execution", "TerminalInterruptRequested", "User requested terminal interruption.", new Dictionary<string, object?>
                {
                    ["terminalGeneration"] = _interactiveTerminalCoordinator.Snapshot.Generation,
                    ["terminalState"] = _interactiveTerminalCoordinator.State.ToString(),
                    ["executionRunning"] = IsExecutionRunning,
                    ["activeCoordinatorRequestId"] = _activeCoordinatorExecutionRequestId,
                    ["activeStructuredRequestId"] = _activeStructuredExecutionRequestId,
                    ["activeTerminalCommandRequestId"] = _activeInternalTerminalCommandRequestId,
                    ["runtimeGeneration"] = runtime?.Generation,
                    ["runtimeState"] = runtime?.State.ToString(),
                    ["processId"] = _liveConsoleService.ProcessId,
                    ["contentOmitted"] = true
                });
            }
            var resetWaitingForRuntimeLease = Volatile.Read(ref _resetConsoleInProgress) != 0;
            if (IsStopInProgress && !resetWaitingForRuntimeLease)
            {
                return;
            }

            if (_activeStructuredExecutionRequestId.HasValue && _structuredExecutionCancellation is not null)
            {
                var requestId = _activeStructuredExecutionRequestId.Value;
                var runtime = _runtimeSessionCoordinator?.Snapshot;
                var terminalGeneration = _liveConsoleService.CurrentSessionGeneration;
                var processId = _liveConsoleService.ProcessId;
                var interruptService = _liveConsoleService as IAuthoritativeSessionStructuredExecution;
                var cancellation = _structuredExecutionCancellation;
                void CancelCapturedRequest()
                {
                    try
                    {
                        if (!cancellation.IsCancellationRequested)
                            cancellation.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // The matching request may have settled while ETX was being admitted.
                    }
                }
                _structuredInterruptRequestId = requestId;
                IsStopInProgress = true;
                StatusText = "Interrupting structured editor execution...";
                AppLogger.Info("Console", $"Structured editor execution interruption requested. RequestId={requestId:N}.");
                DeveloperDiagnostics.LogUserAction(
                    "Terminal",
                    "StructuredEditorInterrupt",
                    "Interrupt reserved for request-correlated native transport before broker cancellation.",
                    new Dictionary<string, object?>
                    {
                        ["requestId"] = requestId,
                        ["interactiveInterruptAttempted"] = true,
                        ["runtimeSessionId"] = runtime?.SessionId,
                        ["runtimeGeneration"] = runtime?.Generation,
                        ["terminalGeneration"] = terminalGeneration,
                        ["processId"] = processId,
                        ["contentOmitted"] = true
                    });
                var nativeSignalFlushed = false;
                try
                {
                    if (interruptService is not null && processId is { } expectedProcessId)
                    {
                        nativeSignalFlushed = await interruptService.InterruptStructuredExecutionAsync(
                            requestId,
                            runtime?.SessionId ?? Guid.Empty,
                            runtime?.Generation,
                            terminalGeneration,
                            expectedProcessId,
                            CancelCapturedRequest).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    DeveloperDiagnostics.LogException("PSESBridge", ex, "Structured native interrupt admission failed; request-specific broker cancellation will still be requested.", new Dictionary<string, object?>
                    {
                        ["requestId"] = requestId,
                        ["terminalGeneration"] = terminalGeneration,
                        ["processId"] = processId,
                        ["contentOmitted"] = true
                    });
                }

                // A rejected or failed native write still retains the cooperative
                // request-specific cancellation path. Successful ETX writes invoke
                // this callback at the transport boundary before yielding to the UI.
                if (!nativeSignalFlushed)
                    CancelCapturedRequest();
                await PostToUiAsync(() =>
                {
                    if (_activeStructuredExecutionRequestId == requestId && _structuredInterruptRequestId == requestId)
                    {
                        StatusText = nativeSignalFlushed
                            ? "Interrupt sent; waiting for structured execution to settle..."
                            : "Cancellation requested; waiting for structured execution to settle...";
                    }
                }).ConfigureAwait(false);
                DeveloperDiagnostics.LogInfo("PSESBridge", "Structured interruption attempt finished; authoritative request settlement remains pending.", new Dictionary<string, object?>
                {
                    ["requestId"] = requestId,
                    ["nativeSignalFlushed"] = nativeSignalFlushed,
                    ["brokerCancellationRequested"] = cancellation.IsCancellationRequested,
                    ["settlementClaimed"] = false,
                    ["contentOmitted"] = true
                });
                return;
            }

            ClearDeferredStructuredPromptObservation("StopOrInterruptRequested");

            if (resetWaitingForRuntimeLease)
            {
                if (IsDebugSessionActive)
                {
                    StatusText = "Stop or continue the paused debugger to let Reset Console finish";
                    DeveloperDiagnostics.LogDecision("RuntimeBroker", "ResetDrainStopRequested",
                        "Terminal interrupt was not sent because debugger ownership requires its DAP stop or continue path.",
                        "DebuggerOwnsExecutionLease", new Dictionary<string, object?>
                        {
                            ["runtimeGeneration"] = _runtimeSessionCoordinator?.Snapshot.Generation,
                            ["contentOmitted"] = true
                        });
                    return;
                }

                if (_liveConsoleService.IsSessionRunning &&
                    (_liveConsoleService.IsCommandInProgress ||
                     _interactiveTerminalCoordinator.State is InteractiveTerminalState.InteractiveInputEditing or InteractiveTerminalState.InteractiveCommandRunning))
                {
                    // Do not use InterruptOrRestartAsync while the lease is owned:
                    // its timeout path may replace this process before lease release.
                    await _liveConsoleService.SendInterruptAsync().ConfigureAwait(false);
                    StatusText = "Graceful interrupt sent; Reset Console is waiting for execution to drain";
                    DeveloperDiagnostics.LogInfo("RuntimeBroker", "Graceful interrupt requested while reset waits for the active execution lease.", new Dictionary<string, object?>
                    {
                        ["runtimeGeneration"] = _runtimeSessionCoordinator?.Snapshot.Generation,
                        ["escalationAllowed"] = false,
                        ["contentOmitted"] = true
                    });
                }
                return;
            }

            if (!_liveConsoleService.IsSessionRunning)
            {
                IsExecutionRunning = false;
                IsStopInProgress = false;
                StatusText = "The PowerShell terminal already exited. Use Reset Console to start a new session.";
                UpdateConsoleSessionPresentation();
                RefreshCommandStates();
                AppLogger.Info("Console", "Interrupt was requested after the PowerShell terminal had already exited. Cleared stale execution state so the console can be restarted.");
                return;
            }

            var interactiveState = _interactiveTerminalCoordinator.State;
            var interactiveOperationInProgress = interactiveState is InteractiveTerminalState.InteractiveInputEditing or InteractiveTerminalState.InteractiveCommandRunning;
            if (_executionCoordinator?.ActiveExecution is null &&
                !_liveConsoleService.IsCommandInProgress && !interactiveOperationInProgress)
            {
                StatusText = "There is no running script or command to stop";
                return;
            }

            var operationId = $"Interrupt-{Guid.NewGuid():N}";
            using var scope = DeveloperDiagnostics.BeginTimedOperation(
                "Terminal",
                "InterruptRequested",
                "Interrupt requested from the shell.",
                operationId: operationId);

            StatusText = "Interrupting the current PowerShell operation...";
            AppLogger.Info("Console", $"Interrupt requested from the shell. OperationId={operationId}, SessionRunning={_liveConsoleService.IsSessionRunning}, CommandInProgress={_liveConsoleService.IsCommandInProgress}, IsExecutionRunning={IsExecutionRunning}, IsDebugSessionActive={IsDebugSessionActive}.");
            DeveloperDiagnostics.LogUserAction(
                "Terminal",
                "InterruptRequested",
                "Interrupt requested from the shell.",
                new Dictionary<string, object?>
                {
                    ["operationId"] = operationId,
                    ["sessionRunning"] = _liveConsoleService.IsSessionRunning,
                    ["commandInProgress"] = _liveConsoleService.IsCommandInProgress,
                    ["isExecutionRunning"] = IsExecutionRunning,
                    ["isDebugSessionActive"] = IsDebugSessionActive
                });
            IsStopInProgress = true;

            if (!await _consoleRecoveryGate.WaitAsync(0).ConfigureAwait(false))
            {
                PostToUi(() =>
                {
                    IsStopInProgress = false;
                    StatusText = "Another console recovery operation is already in progress";
                    RefreshCommandStates();
                });
                AppLogger.Info("Console", $"Duplicate Interrupt request rejected because another console recovery operation owns the recovery gate. OperationId={operationId}.");
                return;
            }

            var interruptGeneration = _liveConsoleService.CurrentSessionGeneration;
            var interruptProcessId = _liveConsoleService.ProcessId;
            LiveConsoleInterruptResult? completedInterruptResult = null;
            try
            {
                var interruptResult = await _liveConsoleService
                    .InterruptOrRestartAsync(AppendExecutionOutput)
                    .ConfigureAwait(false);
                completedInterruptResult = interruptResult;

                var executionResolved = _executionCoordinator?.ActiveExecution is null &&
                                        (interruptResult.CompletedGracefully ||
                                        interruptResult.SessionRestarted ||
                                        !_liveConsoleService.IsSessionRunning);

                PostToUi(() =>
                {
                    if (interruptResult.SessionRestarted)
                    {
                        StatusText = "PowerShell session restarted after interrupt timeout";
                    }
                    else if (interruptResult.CompletedGracefully)
                    {
                        StatusText = "Interrupt completed";
                    }
                    else if (interruptResult.InterruptAttempted)
                    {
                        StatusText = interruptResult.Outcome switch
                        {
                            LiveConsoleInterruptOutcome.TimedOutUnverified => "Interrupt recovery is unverified; use Reset Console before running another script.",
                            LiveConsoleInterruptOutcome.SessionReplaced => "The terminal session changed during interrupt recovery.",
                            LiveConsoleInterruptOutcome.SessionTerminated => "The PowerShell terminal ended during interrupt recovery.",
                            _ => executionResolved ? "Interrupt attempted" : "Interrupt recovery failed; use Reset Console."
                        };
                    }
                    else
                    {
                        StatusText = "Interrupt was not needed";
                    }

                    IsExecutionRunning = !executionResolved;
                    UpdateConsoleSessionPresentation();
                });

                if (executionResolved)
                {
                    RequestTerminalInteractiveStateNormalization("InterruptCompleted");
                }

                var diagnosticOutcome = interruptResult.SessionRestarted
                    ? "ForcedRestart"
                    : interruptResult.CompletedGracefully
                        ? "GracefulCompletion"
                        : executionResolved
                            ? "ResolvedWithoutRestart"
                            : "RecoveryIncomplete";
                DeveloperDiagnostics.LogDecision(
                    "Terminal",
                    "InterruptRequested",
                    interruptResult.SessionRestarted
                        ? "Interrupt escalated to a forced owned-session restart."
                        : interruptResult.CompletedGracefully
                            ? "Interrupt completed without a forced restart."
                            : executionResolved
                                ? "Interrupt target ended or was replaced without a forced restart."
                                : "Interrupt recovery did not resolve the active managed operation.",
                    diagnosticOutcome,
                    new Dictionary<string, object?>
                    {
                        ["operationId"] = operationId,
                        ["interruptAttempted"] = interruptResult.InterruptAttempted,
                        ["outcome"] = interruptResult.Outcome.ToString(),
                        ["completedGracefully"] = interruptResult.CompletedGracefully,
                        ["escalationRequired"] = interruptResult.EscalationRequired,
                        ["processTerminationSucceeded"] = interruptResult.ProcessTerminationSucceeded,
                        ["sessionRestarted"] = interruptResult.SessionRestarted,
                        ["ownedProcessId"] = interruptResult.OwnedProcessId,
                        ["gracefulTimeoutMs"] = interruptResult.GracefulTimeout.TotalMilliseconds
                    });
            }
            catch (Exception ex)
            {
                AppLogger.Error("Console", $"Interrupt or restart failed. OperationId={operationId}.", ex);
                DeveloperDiagnostics.LogException(
                    "Terminal",
                    ex,
                    "Interrupt or restart failed.",
                    new Dictionary<string, object?> { ["operationId"] = operationId });
                var executionResolved = _executionCoordinator?.ActiveExecution is null &&
                                        !_liveConsoleService.IsSessionRunning;
                PostToUi(() =>
                {
                    StatusText = executionResolved
                        ? "Interrupt recovery failed after the previous operation ended"
                        : "Interrupt recovery failed; use Reset Console";
                    AppendOutputLine($"Interrupt recovery failed: {ex.Message}");
                    IsExecutionRunning = !executionResolved;
                    UpdateConsoleSessionPresentation();
                });
            }
            finally
            {
                _consoleRecoveryGate.Release();
                PostToUi(() =>
                {
                    IsStopInProgress = false;
                    if (completedInterruptResult is
                            { CompletedGracefully: true, Outcome: LiveConsoleInterruptOutcome.RecoveredAtPrompt, SessionRestarted: false } &&
                        interruptProcessId is > 0 &&
                        completedInterruptResult.OwnedProcessId == interruptProcessId &&
                        interruptGeneration == _liveConsoleService.CurrentSessionGeneration &&
                        interruptGeneration == Volatile.Read(ref _currentTerminalGeneration) &&
                        interruptProcessId == _liveConsoleService.ProcessId &&
                        _liveConsoleService.IsSessionRunning && _liveConsoleService.IsInputWritable &&
                        !_liveConsoleService.IsCommandInProgress &&
                        _interactiveTerminalCoordinator.State != InteractiveTerminalState.InteractiveIdleAtPrompt)
                    {
                        // The backend's accepted post-interrupt prompt can arrive while
                        // IsStopInProgress still blocks prompt admission. Reconcile that
                        // same-session recovery result once the stop guard has cleared.
                        ApplyTerminalPromptReadyObservation(
                            interruptGeneration,
                            _liveConsoleService.CurrentWorkingDirectory);
                    }
                    RefreshCommandStates();
                });
            }
        }

        public Task RestartConsoleAfterProfileStartupRecoveryAsync()
            => OnRestartConsoleAsync(waitForRecoveryGate: true);

        private async Task OnRestartConsoleAsync(bool waitForRecoveryGate = false)
        {
            var recoveryGateAcquired = waitForRecoveryGate
                ? await WaitForProfileRecoveryGateAsync().ConfigureAwait(false)
                : await _consoleRecoveryGate.WaitAsync(0).ConfigureAwait(false);
            if (!recoveryGateAcquired)
            {
                CancelPendingTerminalFocusRestore("RecoveryGateBusy");
                PostToUi(() => StatusText = "Wait for the current Interrupt or Reset Console operation to finish");
                AppLogger.Info("Console", "Reset Console request rejected because another console recovery operation is still in progress.");
                return;
            }

            try
            {
                ClearDeferredResetPromptObservation();
                ClearDeferredStructuredPromptObservation("ResetConsoleStarted");
                Interlocked.Exchange(ref _resetConsoleInProgress, 1);
                PostToUi(() => IsStopInProgress = true);

                if (!_preparedTerminalFocusIntent.IsRequested)
                {
                    PrepareTerminalFocusRestoreForReset();
                }

                if (IsExecutionRunning && !_liveConsoleService.IsSessionRunning)
                {
                    AppLogger.Info("Console", "Reset Console requested while the UI still showed execution running but the PowerShell terminal process was already stopped. Clearing stale execution state before restart.");
                    IsExecutionRunning = false;
                    RefreshCommandStates();
                }

                var runtimeToUse = EffectiveRuntimeInfo;
                if (runtimeToUse is null)
                {
                    StatusText = "No PowerShell runtime is available to start the ConPTY terminal";
                    return;
                }

                StatusText = "Restarting PowerShell terminal...";
                _terminalRecoveryCircuitBreaker.ResetForManualRetry();
                AppLogger.Info("Console", $"Restarting PowerShell terminal using {runtimeToUse.DisplayName}. ActiveExecution={IsExecutionRunning}, CommandInProgress={_liveConsoleService.IsCommandInProgress}.");
                DeveloperDiagnostics.LogUserAction(
                    "Terminal",
                    "ResetConsoleManualRetry",
                    "Manual Reset Console cleared the automatic terminal recovery circuit breaker.",
                    new Dictionary<string, object?>
                    {
                        ["runtime"] = runtimeToUse.DisplayName,
                        ["runtimePath"] = runtimeToUse.ExecutablePath
                    });

                try
                {
                    await EnsureConsoleSessionAsync(runtimeToUse, forceRestart: true, logOperation: true).ConfigureAwait(false);
                    PostToUi(() =>
                    {
                        IsExecutionRunning = false;
                        StatusText = $"ConPTY terminal restarted with {runtimeToUse.DisplayName}";
                        RefreshCommandStates();
                    });
                    RequestTerminalFocusAfterReset(Volatile.Read(ref _currentTerminalGeneration), "ReplacementStarted");
                }
                catch (Exception ex)
                {
                    CancelPendingTerminalFocusRestore("ReplacementFailed");
                    PostToUi(() =>
                    {
                        StatusText = "ConPTY terminal restart failed";
                        AppendOutputLine($"ConPTY terminal restart failed: {ex.Message}");
                        UpdateConsoleSessionPresentation();
                    });
                }
            }
            finally
            {
                _consoleRecoveryGate.Release();
                PostToUi(() =>
                {
                    Interlocked.Exchange(ref _resetConsoleInProgress, 0);
                    IsStopInProgress = false;
                    ReconcileDeferredResetPromptObservation();
                    RefreshCommandStates();
                });
            }
        }

        private async Task<bool> WaitForProfileRecoveryGateAsync()
        {
            await _consoleRecoveryGate.WaitAsync().ConfigureAwait(false);
            return true;
        }

        private async Task OnClearConsoleAsync()
        {
            // Local PowerShell owns its clear command.
            var clearRequestId = Guid.NewGuid();
            var clearTimer = System.Diagnostics.Stopwatch.StartNew();
            var remoteTarget = _psesExecutionTarget.IsRemote;
            if (!_liveConsoleService.IsSessionRunning || !_liveConsoleService.IsInputWritable)
            {
                PostToUi(() => StatusText = "PowerShell session unavailable. Use Reset Console to start a new session.");
                return;
            }

            if (remoteTarget && (_clearNativeRemoteSink is null || _liveConsoleService is not INativeConsoleClear))
            {
                PostToUi(() => StatusText = "The native remote clear service is unavailable.");
                return;
            }

            if (remoteTarget)
            {
                var facts = GetEditorExecutionAdmissionFacts();
                if (facts.InteractiveState is not (InteractiveTerminalState.InteractiveIdleAtPrompt or InteractiveTerminalState.InteractiveInputEditing) ||
                    !EditorExecutionAdmissionPolicy.CanStart(InteractiveTerminalState.InteractiveIdleAtPrompt, facts) ||
                    Interlocked.CompareExchange(ref _remoteClearInProgress, 1, 0) != 0)
                {
                    PostToUi(() => StatusText = "Remote clear is unavailable while the session is busy.");
                    return;
                }

                var remoteGeneration = _liveConsoleService.CurrentSessionGeneration;
                var processId = _liveConsoleService.ProcessId;
                var target = _psesExecutionTarget;
                var success = false;
                RefreshCommandStates();
                try
                {
                    var native = (INativeConsoleClear)_liveConsoleService;
                    await _clearNativeRemoteSink!(clearRequestId,
                        token => native.RequestNativeClearAsync(clearRequestId, remoteGeneration, token)).ConfigureAwait(false);
                    success = true;
                }
                catch (Exception ex)
                {
                    DeveloperDiagnostics.LogException("Terminal", ex, "Native remote clear failed.",
                        new Dictionary<string, object?> { ["requestId"] = clearRequestId, ["contentOmitted"] = true });
                }
                finally
                {
                    Interlocked.Exchange(ref _remoteClearInProgress, 0);
                    await PostToUiAsync(() =>
                    {
                        RefreshCommandStates();
                        if (remoteGeneration == _liveConsoleService.CurrentSessionGeneration &&
                            processId == _liveConsoleService.ProcessId && Equals(target, _psesExecutionTarget))
                        {
                            _focusTerminalSink?.Invoke();
                            StatusText = success ? "Remote console cleared." : "Remote clear could not be confirmed.";
                        }
                    }).ConfigureAwait(false);
                }
                return;
            }

            if (!TryBeginInternalTerminalCommand(clearRequestId, out var generation, out var rejectionReason))
            {
                PostToUi(() => StatusText = rejectionReason);
                DeveloperDiagnostics.LogDecision("Terminal", "TerminalClearRejected", "Clear Console did not acquire centralized interactive command admission.", "AdmissionPolicy", new Dictionary<string, object?>
                {
                    ["requestId"] = clearRequestId,
                    ["terminalGeneration"] = generation,
                    ["processId"] = _liveConsoleService.ProcessId,
                    ["reason"] = rejectionReason,
                    ["contentOmitted"] = true
                });
                return;
            }

            IsExecutionRunning = true;
            PostToUi(() => _focusTerminalSink?.Invoke());
            try
            {
                var result = await _liveConsoleService.ExecuteConsoleCommandAsync("cls", AppendExecutionOutput, clearRequestId).ConfigureAwait(false);
                if (result.Outcome is not (LiveConsoleCommandOutcome.Submitted or LiveConsoleCommandOutcome.Completed))
                    throw new InvalidOperationException($"Clear Console was not accepted by the terminal transport (outcome: {result.Outcome}).");

                // Preserve the existing PowerShell-owned clear and xterm viewport
                // reconciliation, but only after the coordinated request is accepted.
                PostToUi(() => _reconcileAuthoritativeClearSink?.Invoke());
                PostToUi(() =>
                {
                    _focusTerminalSink?.Invoke();
                    if (_activeInternalTerminalCommandRequestId == clearRequestId)
                        StatusText = "Clear command submitted; waiting for a current-session prompt observation.";
                });
                DeveloperDiagnostics.LogInfo("Terminal", "Coordinated Clear Console input was submitted.", new Dictionary<string, object?>
                {
                    ["requestId"] = clearRequestId,
                    ["terminalGeneration"] = generation,
                    ["processId"] = result.ProcessId,
                    ["elapsedMilliseconds"] = clearTimer.Elapsed.TotalMilliseconds,
                    ["outcome"] = result.Outcome.ToString(),
                    ["contentOmitted"] = true
                });
                _ = ObserveClearConsoleSettlementAsync(clearRequestId, generation, result.ProcessId, clearTimer);
            }
            catch (Exception ex)
            {
                if (_liveConsoleService.IsInputWritable)
                    await PostToUiAsync(() => EndInternalTerminalCommand(clearRequestId, InteractiveTerminalState.InteractiveIdleAtPrompt, "Clear Console submission failed.", clearRunning: true)).ConfigureAwait(false);
                DeveloperDiagnostics.LogException("Terminal", ex, "Coordinated Clear Console failed; display state may be unknown.", new Dictionary<string, object?>
                {
                    ["requestId"] = clearRequestId,
                    ["terminalGeneration"] = generation,
                    ["processId"] = _liveConsoleService.ProcessId,
                    ["elapsedMilliseconds"] = clearTimer.Elapsed.TotalMilliseconds,
                    ["contentOmitted"] = true
                });
                if (!remoteTarget)
                    PostToUi(() => StatusText = "Terminal clear failed during submission. Use Reset Console if the session is unavailable.");
            }
        }

        private async Task ObserveClearConsoleSettlementAsync(Guid requestId, int generation, int? processId, System.Diagnostics.Stopwatch timer)
        {
            await Task.Delay(TimeSpan.FromSeconds(12)).ConfigureAwait(false);
            PostToUi(() =>
            {
                if (_activeInternalTerminalCommandRequestId != requestId ||
                    _activeInternalTerminalCommandGeneration != generation ||
                    _activeInternalTerminalCommandProcessId != processId)
                    return;
                StatusText = "Clear Console completion could not be confirmed. Runtime recovery is required; use Reset Console before running another command.";
                EndInternalTerminalCommand(
                    requestId,
                    InteractiveTerminalState.RecoveryRequired,
                    "Clear Console completion was not confirmed before the settlement deadline.",
                    clearRunning: true);
                DeveloperDiagnostics.LogWarning("Terminal", "Clear Console settlement deadline elapsed without matching prompt evidence; the terminal entered recovery-required state.", new Dictionary<string, object?>
                {
                    ["requestId"] = requestId,
                    ["terminalGeneration"] = generation,
                    ["processId"] = processId,
                    ["elapsedMilliseconds"] = timer.Elapsed.TotalMilliseconds,
                    ["completionEstablished"] = false,
                    ["terminalState"] = InteractiveTerminalState.RecoveryRequired.ToString(),
                    ["contentOmitted"] = true
                });
            });
        }

        private async Task OnRefreshRuntimesAsync()
        {
            await RefreshRuntimeDiscoveryAsync(logOperation: true, updateStatusText: true, requireLaunchValidation: true).ConfigureAwait(false);
        }

        private async Task RefreshRuntimeDiscoveryAsync(bool logOperation, bool updateStatusText, bool requireLaunchValidation = false)
        {
            if (IsRuntimeDiscoveryInProgress)
            {
                return;
            }

            var discoveryStopwatch = Stopwatch.StartNew();
            IsRuntimeDiscoveryInProgress = true;
            PostToUi(() =>
            {
                if (updateStatusText || EffectiveRuntimeItem is null)
                {
                    StatusText = "Checking PowerShell runtime...";
                }

                RuntimeText = updateStatusText
                    ? "Runtime: Refreshing installed PowerShell runtimes..."
                    : "Runtime: Checking PowerShell runtime...";
            });
            StartupTimingLogger.Log(
                "MainWindowViewModel",
                requireLaunchValidation
                    ? "Runtime discovery started. Mode=LaunchValidation"
                    : "Runtime discovery started. Mode=MetadataFastPath");

            try
            {
                var discoveryResult = await Task.Run(() => _runtimeService.DiscoverRuntimes(requireLaunchValidation)).ConfigureAwait(false);
                StartupTimingLogger.Log(
                    "MainWindowViewModel",
                    $"Runtime discovery finished in {discoveryStopwatch.ElapsedMilliseconds} ms with {discoveryResult.DetectedRuntimes.Count} detected runtime(s). Mode={(requireLaunchValidation ? "LaunchValidation" : "MetadataFastPath")}");

                PostToUi(() =>
                {
                    DetectedRuntimes.Clear();
                    _preferredRuntimeItem = null;

                    foreach (var runtime in discoveryResult.DetectedRuntimes)
                    {
                        var runtimeItem = new RuntimeItemViewModel(runtime);
                        DetectedRuntimes.Add(runtimeItem);

                        if (runtimeItem.IsPreferred)
                        {
                            _preferredRuntimeItem = runtimeItem;
                        }
                    }

                    // Mark discovery complete before setting the selection so IsRuntimeListEnabled
                    // is already true when SelectedRuntimeItem fires its property notifications,
                    // preventing a brief disabled-state flash on the ListBox.
                    IsRuntimeDiscoveryInProgress = false;

                    RuntimeItemViewModel? runtimeToSelect = null;

                    if (!string.IsNullOrWhiteSpace(_selectedRuntimeExecutablePathToRestore))
                    {
                        foreach (var runtimeItem in DetectedRuntimes)
                        {
                            if (string.Equals(runtimeItem.ExecutablePath, _selectedRuntimeExecutablePathToRestore, StringComparison.OrdinalIgnoreCase))
                            {
                                runtimeToSelect = runtimeItem;
                                break;
                            }
                        }
                    }

                    SelectedRuntimeItem = runtimeToSelect ?? _preferredRuntimeItem;
                    RefreshRuntimeStatePresentation();

                    OnPropertyChanged(nameof(RuntimeCountText));
                    OnPropertyChanged(nameof(RunningRuntimeCompactText));
                    OnPropertyChanged(nameof(RuntimeListHeaderText));

                    if (logOperation)
                    {
                        AppendOutputLine("PowerShell runtime discovery complete.");

                        if (_preferredRuntimeItem is null)
                        {
                            AppendOutputLine("PowerShell 7 was not found or could not be launched.");
                        }
                        else
                        {
                            AppendOutputLine($"Selected runtime: {SelectedRuntimeItem?.DisplayName ?? _preferredRuntimeItem.DisplayName}");
                        }

                        foreach (var runtimeItem in DetectedRuntimes)
                        {
                            AppendOutputLine($"Detected runtime: {runtimeItem.DisplayText} -> {runtimeItem.ExecutablePath}");
                        }
                    }

                    if (updateStatusText)
                    {
                        StatusText = _preferredRuntimeItem is null
                            ? "PowerShell 7 was not found or could not be launched"
                            : $"Runtime discovery refreshed - {SelectedRuntimeItem?.DisplayName ?? _preferredRuntimeItem.DisplayName} selected";
                    }
                    else if (_preferredRuntimeItem is null)
                    {
                        StatusText = "PowerShell 7 was not found or could not be launched";
                    }
                    else
                    {
                        StatusText = $"Runtime discovery completed - {SelectedRuntimeItem?.DisplayName ?? _preferredRuntimeItem.DisplayName} selected";
                    }

                    UpdateConsoleSessionPresentation();

                    TerminalStartupTrace.Write("RUNTIME_DISCOVERY_RESULT", $"count={discoveryResult.DetectedRuntimes.Count}; selected={(EffectiveRuntimeInfo is null ? "null" : "non-null")}; selectedPath={EffectiveRuntimeInfo?.LaunchExecutablePath ?? "(none)"}; uiThread={_uiSynchronizationContext is not null && ReferenceEquals(SynchronizationContext.Current, _uiSynchronizationContext)}");

                    if (_terminalWarmStartRequestSink is not null && EffectiveRuntimeInfo is not null && !_liveConsoleService.IsSessionRunning)
                    {
                        StartupLifecycleTrace.Write("MainWindowViewModel.RefreshRuntimeDiscoveryAsync", "TERMINAL_WARM_START_REQUESTED", $"runtime={EffectiveRuntimeInfo.LaunchExecutablePath}");
                        DeveloperDiagnostics.LogInfo("Startup", "Runtime discovery completed with a selected runtime; requesting the pending terminal warm-start.", new Dictionary<string, object?>
                        {
                            ["stage"] = "runtime-selected-terminal-start-requested",
                            ["runtimePath"] = EffectiveRuntimeInfo.LaunchExecutablePath,
                            ["managedThreadId"] = Environment.CurrentManagedThreadId,
                            ["uiSynchronizationContextAccess"] = _uiSynchronizationContext is not null && ReferenceEquals(SynchronizationContext.Current, _uiSynchronizationContext)
                        });
                        _terminalWarmStartRequestSink?.Invoke("RuntimeDiscoveryCompleted");
                    }
                });
            }
            catch (Exception ex)
            {
                StartupTimingLogger.Log("MainWindowViewModel", $"Runtime discovery failed after {discoveryStopwatch.ElapsedMilliseconds} ms: {ex}");
                PostToUi(() =>
                {
                    RuntimeText = "Runtime: Runtime discovery failed";
                    StatusText = "Runtime discovery failed";
                    AppendOutputLine($"Runtime discovery failed: {ex.Message}");
                    UpdateConsoleSessionPresentation();
                });
            }
            finally
            {
                PostToUi(() =>
                {
                    if (IsRuntimeDiscoveryInProgress)
                    {
                        IsRuntimeDiscoveryInProgress = false;
                    }
                });
            }
        }

        private async Task EnsureConsoleSessionAsync(PowerShellRuntimeInfo runtime, bool forceRestart, bool logOperation)
        {
            if (runtime is null)
            {
                TerminalStartupTrace.Write("ENSURE_CONSOLE_SESSION_EARLY_EXIT", "reason=runtime-null");
                StartupLifecycleTrace.Write("MainWindowViewModel.EnsureConsoleSessionAsync", "SKIP", "runtime=null");
                return;
            }

            StartupLifecycleTrace.Write("MainWindowViewModel.EnsureConsoleSessionAsync", "ENTER", $"runtime={runtime.LaunchExecutablePath}; sessionRunning={_liveConsoleService.IsSessionRunning}");
            TerminalStartupTrace.Write("ENSURE_CONSOLE_SESSION_ENTER", $"runtime={runtime.LaunchExecutablePath}; sessionRunning={_liveConsoleService.IsSessionRunning}; forceRestart={forceRestart}");
            var startupAttempted = false;
            var gateWaitStarted = Stopwatch.StartNew();
            TerminalStartupTrace.Write("CONSOLE_SESSION_GATE_WAIT", $"viewModelId={GetHashCode():X8}");
            await _consoleSessionGate.WaitAsync().ConfigureAwait(false);
            TerminalStartupTrace.Write("CONSOLE_SESSION_GATE_ACQUIRED", $"waitMs={gateWaitStarted.ElapsedMilliseconds}");
            try
            {
                var sessionIsCurrent = _liveConsoleService.IsSessionRunning &&
                                       _liveConsoleService.ActiveRuntime is not null &&
                                       string.Equals(_liveConsoleService.ActiveRuntime.ExecutablePath, runtime.ExecutablePath, StringComparison.OrdinalIgnoreCase);

                if (forceRestart && _runtimeSessionCoordinator is null && _liveConsoleService.IsSessionRunning)
                {
                    var stopped = await _liveConsoleService.StopConsoleAsync(AppendExecutionOutput).ConfigureAwait(false);
                    if (!stopped || _liveConsoleService.IsSessionRunning)
                    {
                        throw new InvalidOperationException("The existing PowerShell terminal session did not reach a clean teardown boundary.");
                    }

                    sessionIsCurrent = false;
                }
                else if (forceRestart && _runtimeSessionCoordinator is not null)
                {
                    // The runtime coordinator owns execution admission and performs
                    // the drain before terminal shutdown. Do not tear down its
                    // process from this outer ViewModel path.
                    sessionIsCurrent = false;
                }

                if (!sessionIsCurrent)
                {
                    var startupDirectory = GetConsoleStartupDirectory();
                    AppLogger.Info("Console", $"Starting PowerShell terminal using {runtime.DisplayName}; StartupDirectory={startupDirectory}; ForceRestart={forceRestart}; LogOperation={logOperation}");
                    startupAttempted = true;
                    if (_runtimeSessionCoordinator is not null)
                    {
                        if (forceRestart)
                        {
                            await _runtimeSessionCoordinator.RestartAsync(runtime, AppendExecutionOutput, startupDirectory).ConfigureAwait(false);
                        }
                        else
                        {
                            await _runtimeSessionCoordinator.AcquireAsync(runtime, AppendExecutionOutput, startupDirectory).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        await _liveConsoleService.StartSessionAsync(runtime, AppendExecutionOutput, startupDirectory).ConfigureAwait(false);
                    }
                    TerminalStartupTrace.Write("SESSION_RUNNING_PUBLISHED", $"serviceId={_liveConsoleService.GetHashCode():X8}; sessionRunning={_liveConsoleService.IsSessionRunning}");
                    StartupLifecycleTrace.Write("MainWindowViewModel.EnsureConsoleSessionAsync", "StartSessionCompleted", $"sessionRunning={_liveConsoleService.IsSessionRunning}");

                    PostToUi(() =>
                    {
                        UpdateConsoleSessionPresentation();
                        RefreshRuntimeStatePresentation();
                        StatusText = $"PowerShell terminal ready: {runtime.DisplayName}";
                        AppLogger.Info("Console", $"PowerShell terminal ready using {runtime.DisplayName}; CurrentDirectory={_liveConsoleService.CurrentWorkingDirectory ?? startupDirectory}");
                        DeveloperDiagnostics.LogStateTransition(
                            "Runtime",
                            "TerminalRuntime",
                            "Starting",
                            "Running",
                            "PowerShell terminal session started with the selected runtime.",
                            new Dictionary<string, object?>
                            {
                                ["selectedRuntimePath"] = SelectedRuntimeItem?.RuntimeInfo.LaunchExecutablePath,
                                ["runningRuntimePath"] = _liveConsoleService.ActiveRuntime?.LaunchExecutablePath,
                                ["runningRuntimeVersion"] = _liveConsoleService.ActiveRuntime?.VersionText,
                                ["forceRestart"] = forceRestart
                            });
                    });
                }
                else
                {
                    PostToUi(() =>
                    {
                        UpdateConsoleSessionPresentation();
                        RefreshRuntimeStatePresentation();
                    });
                }
            }
            catch (Exception ex)
            {
                if (startupAttempted)
                {
                    await HandleConsoleRuntimeLaunchFailureAsync(runtime, ex).ConfigureAwait(false);
                }
                else
                {
                    AppLogger.Error("Console", "PowerShell terminal replacement failed before a new runtime launch was attempted.", ex);
                    DeveloperDiagnostics.LogException(
                        "Terminal",
                        ex,
                        "Console replacement failed before runtime startup.",
                        new Dictionary<string, object?>
                        {
                            ["forceRestart"] = forceRestart,
                            ["sessionRunning"] = _liveConsoleService.IsSessionRunning,
                            ["commandInProgress"] = _liveConsoleService.IsCommandInProgress
                        });
                }
                throw;
            }
            finally
            {
                _consoleSessionGate.Release();
                TerminalStartupTrace.Write("CONSOLE_SESSION_GATE_RELEASED", $"sessionRunning={_liveConsoleService.IsSessionRunning}");
                StartupLifecycleTrace.Write("MainWindowViewModel.EnsureConsoleSessionAsync", "EXIT", $"sessionRunning={_liveConsoleService.IsSessionRunning}");
            }
        }

        private void ScheduleDeferredRuntimeLaunchVerification(string source)
        {
            var runtime = EffectiveRuntimeInfo;
            if (runtime is null || !runtime.IsPowerShell7OrLater || string.IsNullOrWhiteSpace(runtime.LaunchExecutablePath))
            {
                return;
            }

            var generation = Interlocked.Increment(ref _runtimeLaunchVerificationGeneration);
            CancellationTokenSource? previousCancellationTokenSource = null;
            var verificationCancellationTokenSource = new CancellationTokenSource();

            previousCancellationTokenSource = Interlocked.Exchange(
                ref _runtimeLaunchVerificationCancellationTokenSource,
                verificationCancellationTokenSource);

            try
            {
                previousCancellationTokenSource?.Cancel();
            }
            catch
            {
                // Best effort cancellation only.
            }
            finally
            {
                previousCancellationTokenSource?.Dispose();
            }

            StartupTimingLogger.Log(
                "MainWindowViewModel",
                $"Scheduled delayed PowerShell runtime launch verification for '{runtime.LaunchExecutablePath}'. Source={source}.");

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), verificationCancellationTokenSource.Token).ConfigureAwait(false);

                    if (verificationCancellationTokenSource.Token.IsCancellationRequested || generation != _runtimeLaunchVerificationGeneration)
                    {
                        return;
                    }

                    var validationStopwatch = Stopwatch.StartNew();
                    var validationResult = _runtimeService.ValidateRuntimePath(
                        runtime.LaunchExecutablePath,
                        $"Delayed runtime launch verification ({source})");
                    validationStopwatch.Stop();

                    if (verificationCancellationTokenSource.Token.IsCancellationRequested || generation != _runtimeLaunchVerificationGeneration)
                    {
                        return;
                    }

                    if (validationResult.RuntimeInfo is null || !validationResult.RuntimeInfo.IsPowerShell7OrLater)
                    {
                        StartupTimingLogger.Log(
                            "MainWindowViewModel",
                            $"Delayed PowerShell runtime launch verification failed in {validationStopwatch.ElapsedMilliseconds} ms for '{runtime.LaunchExecutablePath}'. Reason={validationResult.CandidateInfo.FailureReason}");

                        PostToUi(() => ApplyRuntimeLaunchVerificationFailure(
                            runtime,
                            validationResult.CandidateInfo.FailureReason,
                            "Delayed runtime launch verification failed.",
                            showWarning: true));
                        return;
                    }

                    StartupTimingLogger.Log(
                        "MainWindowViewModel",
                        $"Delayed PowerShell runtime launch verification succeeded in {validationStopwatch.ElapsedMilliseconds} ms for '{validationResult.RuntimeInfo.DisplayName}' ({validationResult.RuntimeInfo.LaunchExecutablePath}).");
                    AppLogger.Info(
                        "Runtime",
                        $"Delayed runtime launch verification succeeded for {validationResult.RuntimeInfo.DisplayName}. DisplayPath='{validationResult.RuntimeInfo.ExecutablePath}', LaunchPath='{validationResult.RuntimeInfo.LaunchExecutablePath}'.");
                }
                catch (OperationCanceledException)
                {
                    // Expected during shutdown or when a newer runtime verification supersedes this one.
                }
                catch (Exception ex)
                {
                    StartupTimingLogger.Log(
                        "MainWindowViewModel",
                        $"Delayed PowerShell runtime launch verification failed unexpectedly for '{runtime.LaunchExecutablePath}': {ex.GetType().Name}: {ex.Message}");
                    AppLogger.Error("Runtime", "Delayed PowerShell runtime launch verification failed unexpectedly.", ex);
                }
            });
        }

        private async Task HandleConsoleRuntimeLaunchFailureAsync(PowerShellRuntimeInfo runtime, Exception exception)
        {
            var runtimePath = runtime.LaunchExecutablePath;
            StartupTimingLogger.Log(
                "MainWindowViewModel",
                $"Console runtime launch failed for '{runtimePath}'. Verifying runtime with a real launch probe. Error={exception.GetType().Name}: {exception.Message}");
            AppLogger.Error("Console", $"PowerShell terminal launch failed for runtime '{runtimePath}'.", exception);

            RuntimeValidationResult? validationResult = null;
            try
            {
                validationResult = await Task.Run(() => _runtimeService.ValidateRuntimePath(runtimePath, "Console startup failure verification")).ConfigureAwait(false);
            }
            catch (Exception validationException)
            {
                AppLogger.Error("Runtime", $"Runtime validation after console launch failure also failed for '{runtimePath}'.", validationException);
            }

            var failureReason = validationResult?.RuntimeInfo is null
                ? validationResult?.CandidateInfo.FailureReason ?? exception.Message
                : exception.Message;

            if (validationResult?.RuntimeInfo is not null)
            {
                AppLogger.Warning("Console", $"PowerShell terminal startup failed, but the configured runtime passed an independent launch validation. RuntimePath='{runtimePath}', FailureType={exception.GetType().Name}.");
                DeveloperDiagnostics.LogDecision(
                    "Terminal",
                    "ConsoleStartupFailure",
                    "The runtime remained valid; the failure was classified as a terminal-session startup failure.",
                    "RuntimeValidated",
                    new Dictionary<string, object?>
                    {
                        ["runtimePath"] = runtimePath,
                        ["failureType"] = exception.GetType().Name
                    });
                return;
            }

            PostToUi(() =>
            {
                ApplyRuntimeLaunchVerificationFailure(
                    runtime,
                    failureReason,
                    "PowerShell terminal launch failed.",
                    showWarning: true);

                PromptForReplacementRuntimeAfterConsoleFailure(failureReason);
            });
        }

        private void ApplyRuntimeLaunchVerificationFailure(
            PowerShellRuntimeInfo runtime,
            string failureReason,
            string source,
            bool showWarning)
        {
            var failedPath = NormalizeStoredRuntimePath(runtime.LaunchExecutablePath);
            if (string.IsNullOrWhiteSpace(failedPath))
            {
                failedPath = runtime.LaunchExecutablePath;
            }

            for (var index = DetectedRuntimes.Count - 1; index >= 0; index--)
            {
                var runtimeItemPath = NormalizeStoredRuntimePath(DetectedRuntimes[index].RuntimeInfo.LaunchExecutablePath);
                if (string.Equals(runtimeItemPath, failedPath, StringComparison.OrdinalIgnoreCase))
                {
                    DetectedRuntimes.RemoveAt(index);
                }
            }

            if (SelectedRuntimeItem is not null &&
                string.Equals(NormalizeStoredRuntimePath(SelectedRuntimeItem.RuntimeInfo.LaunchExecutablePath), failedPath, StringComparison.OrdinalIgnoreCase))
            {
                SelectedRuntimeItem = null;
            }

            if (_preferredRuntimeItem is not null &&
                string.Equals(NormalizeStoredRuntimePath(_preferredRuntimeItem.RuntimeInfo.LaunchExecutablePath), failedPath, StringComparison.OrdinalIgnoreCase))
            {
                _preferredRuntimeItem = null;
            }

            if (string.Equals(NormalizeStoredRuntimePath(_selectedRuntimeExecutablePathToRestore), failedPath, StringComparison.OrdinalIgnoreCase))
            {
                _selectedRuntimeExecutablePathToRestore = null;
            }

            RuntimeText = "Runtime: PowerShell 7 runtime could not be launched";
            StatusText = "PowerShell 7 runtime could not be launched. Refresh runtimes or choose a valid pwsh.exe.";
            AppendOutputLine($"{source} The saved PowerShell runtime was marked invalid: {runtime.DisplayName}");
            AppendOutputLine($"Runtime path: {runtime.LaunchExecutablePath}");
            AppendOutputLine($"Reason: {failureReason}");
            AppendOutputLine("Use Refresh Runtimes to perform a full launch validation scan, or restart the app to choose a valid PowerShell 7 pwsh.exe path.");

            StartupTimingLogger.Log(
                "MainWindowViewModel",
                $"Runtime marked invalid after launch verification failure. Path='{runtime.LaunchExecutablePath}', Source='{source}', Reason='{failureReason}'.");

            OnPropertyChanged(nameof(RuntimeCountText));
            OnPropertyChanged(nameof(RunningRuntimeCompactText));
            OnPropertyChanged(nameof(RuntimeListHeaderText));
            OnPropertyChanged(nameof(RuntimeDetailsText));
            OnPropertyChanged(nameof(RuntimePathText));
            OnPropertyChanged(nameof(SelectedRuntimeCompactText));
            OnPropertyChanged(nameof(SelectedRuntimePathOnlyText));
            OnPropertyChanged(nameof(EffectiveRuntimeItem));
            OnPropertyChanged(nameof(EffectiveRuntimeInfo));
            OnPropertyChanged(nameof(EffectiveRuntimeExecutablePath));
            RefreshRuntimeStatePresentation();
            RefreshCommandStates();
            UpdateConsoleSessionPresentation();

            if (showWarning && !_runtimeLaunchVerificationWarningShown)
            {
                _runtimeLaunchVerificationWarningShown = true;
                _userPromptService.ShowWarningMessage(
                    "PowerShell 7 runtime could not be launched",
                    "PS7 ScriptDesk started quickly using saved pwsh.exe file metadata, but a later launch verification failed." + Environment.NewLine + Environment.NewLine +
                    $"Runtime path:" + Environment.NewLine + runtime.LaunchExecutablePath + Environment.NewLine + Environment.NewLine +
                    $"Reason:" + Environment.NewLine + failureReason + Environment.NewLine + Environment.NewLine +
                    "Use Refresh Runtimes to run a full validation scan. If PowerShell 7 was moved, removed, blocked, or corrupted, restart PS7 ScriptDesk and browse to a valid PowerShell 7 pwsh.exe.");
            }
        }

        private void PromptForReplacementRuntimeAfterConsoleFailure(string failureReason)
        {
            if (_runtimeReplacementPromptShown)
            {
                return;
            }

            _runtimeReplacementPromptShown = true;

            var replacementPath = _userPromptService.ShowOpenPowerShellExecutableDialog();
            if (string.IsNullOrWhiteSpace(replacementPath))
            {
                _runtimeReplacementPromptShown = false;
                StatusText = "PowerShell 7 runtime selection canceled";
                return;
            }

            StatusText = "Validating selected PowerShell 7 runtime...";
            AppendOutputLine($"Validating replacement PowerShell runtime: {replacementPath}");

            _ = Task.Run(() =>
            {
                RuntimeValidationResult validationResult;
                try
                {
                    validationResult = _runtimeService.ValidateRuntimePath(replacementPath, "Replacement runtime selected after console launch failure");
                }
                catch (Exception ex)
                {
                    PostToUi(() =>
                    {
                        StatusText = "Replacement PowerShell runtime validation failed";
                        AppendOutputLine($"Replacement runtime validation failed: {ex.Message}");
                        _userPromptService.ShowWarningMessage(
                            "Replacement PowerShell runtime validation failed",
                            "The selected PowerShell runtime could not be validated." + Environment.NewLine + Environment.NewLine + ex.Message);
                    });
                    return;
                }

                PostToUi(() =>
                {
                    if (validationResult.RuntimeInfo is null || !validationResult.RuntimeInfo.IsPowerShell7OrLater)
                    {
                        StatusText = "Selected PowerShell runtime was not valid";
                        AppendOutputLine($"Selected replacement runtime was rejected: {validationResult.FailureReason}");
                        _userPromptService.ShowWarningMessage(
                            "Selected PowerShell runtime was not valid",
                            "PS7 ScriptDesk requires PowerShell 7.0 or newer." + Environment.NewLine + Environment.NewLine +
                            $"Selected path:" + Environment.NewLine + replacementPath + Environment.NewLine + Environment.NewLine +
                            $"Reason:" + Environment.NewLine + validationResult.FailureReason);
                        _runtimeReplacementPromptShown = false;
                        return;
                    }

                    ApplyValidatedReplacementRuntime(validationResult.RuntimeInfo);
                    AppendOutputLine($"Replacement PowerShell runtime accepted: {validationResult.RuntimeInfo.DisplayName} -> {validationResult.RuntimeInfo.LaunchExecutablePath}");
                    StatusText = $"PowerShell runtime updated - {validationResult.RuntimeInfo.DisplayName}";
                });
            });
        }

        private void ApplyValidatedReplacementRuntime(PowerShellRuntimeInfo runtime)
        {
            var runtimeItem = new RuntimeItemViewModel(runtime);
            var runtimePath = NormalizeStoredRuntimePath(runtime.LaunchExecutablePath);

            for (var index = DetectedRuntimes.Count - 1; index >= 0; index--)
            {
                var existingPath = NormalizeStoredRuntimePath(DetectedRuntimes[index].RuntimeInfo.LaunchExecutablePath);
                if (string.Equals(existingPath, runtimePath, StringComparison.OrdinalIgnoreCase))
                {
                    DetectedRuntimes.RemoveAt(index);
                }
            }

            DetectedRuntimes.Insert(0, runtimeItem);
            _preferredRuntimeItem = runtimeItem;
            SelectedRuntimeItem = runtimeItem;
            _selectedRuntimeExecutablePathToRestore = runtime.LaunchExecutablePath;
            _runtimeLaunchVerificationWarningShown = false;
            _runtimeReplacementPromptShown = false;

            RuntimeText = $"Runtime: {runtime.DisplayName}";
            OnPropertyChanged(nameof(RuntimeCountText));
            OnPropertyChanged(nameof(RunningRuntimeCompactText));
            OnPropertyChanged(nameof(RuntimeListHeaderText));
            OnPropertyChanged(nameof(RuntimeDetailsText));
            OnPropertyChanged(nameof(RuntimePathText));
            OnPropertyChanged(nameof(SelectedRuntimeCompactText));
            OnPropertyChanged(nameof(SelectedRuntimePathOnlyText));
            OnPropertyChanged(nameof(EffectiveRuntimeItem));
            OnPropertyChanged(nameof(EffectiveRuntimeInfo));
            OnPropertyChanged(nameof(EffectiveRuntimeExecutablePath));
            RefreshRuntimeStatePresentation();
            RefreshCommandStates();
            UpdateConsoleSessionPresentation();
        }

        private string GetConsoleStartupDirectory()
        {
            var localWorkspace = HasRemoteWorkspace ? _localWorkspaceBeforeRemote : _currentWorkspaceFolderPath;
            if (!string.IsNullOrWhiteSpace(localWorkspace) && Directory.Exists(localWorkspace))
            {
                return localWorkspace;
            }

            if (SelectedTab is { IsRemoteOwned: false } && !string.IsNullOrWhiteSpace(SelectedTab.FilePath))
            {
                var directory = Path.GetDirectoryName(SelectedTab.FilePath);
                if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
                {
                    return directory;
                }
            }

            return Environment.CurrentDirectory;
        }

        private void UpdateConsoleSessionPresentation()
        {
            RefreshCommandStates();

            var runtime = _liveConsoleService.ActiveRuntime;
            var currentDirectory = _liveConsoleService.CurrentWorkingDirectory;

            if (!_liveConsoleService.IsHostAttached)
            {
                ConsoleSessionText = "ConPTY terminal: starting";
                _consolePromptText = "PS >";
                OnPropertyChanged(nameof(ConsolePromptText));
                OnPropertyChanged(nameof(RunningRuntimeCompactText));
                RefreshRuntimeStatePresentation();
                return;
            }

            if (!_liveConsoleService.IsSessionRunning || runtime is null)
            {
                ConsoleSessionText = "ConPTY terminal: not started";
                _consolePromptText = "PS >";
                OnPropertyChanged(nameof(ConsolePromptText));
                OnPropertyChanged(nameof(RunningRuntimeCompactText));
                RefreshRuntimeStatePresentation();
                return;
            }

            var runtimeSnapshot = _runtimeSessionCoordinator?.Snapshot;
            var inputRouteCurrent = runtimeSnapshot is null ||
                _runtimeSessionCoordinator!.IsCurrent(runtimeSnapshot.SessionId, runtimeSnapshot.Generation);
            if (!_liveConsoleService.IsInputWritable || !inputRouteCurrent)
            {
                ConsoleSessionText = "ConPTY terminal: input route unavailable; use Reset Console";
                RefreshRuntimeStatePresentation();
                return;
            }

            var directoryText = string.IsNullOrWhiteSpace(currentDirectory) ? "startup directory unavailable" : currentDirectory;
            var activityText = _executionCoordinator?.ActiveExecution is not null
                ? "editor execution active"
                : _liveConsoleService.IsCommandInProgress
                    ? "busy"
                    : "input pipe writable";
            ConsoleSessionText = $"ConPTY terminal: {runtime.DisplayName} running ({activityText}, {directoryText})";
            _consolePromptText = string.IsNullOrWhiteSpace(currentDirectory) ? "PS >" : $"PS {currentDirectory}>";
            OnPropertyChanged(nameof(ConsolePromptText));
            OnPropertyChanged(nameof(RunningRuntimeCompactText));
            RefreshRuntimeStatePresentation();
        }

        private void RefreshRuntimeStatePresentation()
        {
            RuntimeText = BuildRuntimeText();
            OnPropertyChanged(nameof(SelectedRuntimeCompactText));
            OnPropertyChanged(nameof(RunningRuntimeCompactText));
            OnPropertyChanged(nameof(HasRunningRuntimeCompactText));
            OnPropertyChanged(nameof(IsRuntimeListEnabled));
            OnPropertyChanged(nameof(RuntimeSelectionStatusText));
        }

        private string BuildRuntimeText()
        {
            var selectedRuntime = SelectedRuntimeItem?.RuntimeInfo;
            var runningRuntime = GetRunningRuntime();

            if (selectedRuntime is null && runningRuntime is null)
            {
                return "Runtime: none selected";
            }

            if (selectedRuntime is null)
            {
                return $"Runtime: {runningRuntime!.DisplayName} - Running";
            }

            if (runningRuntime is null)
            {
                return $"Runtime: {selectedRuntime.DisplayName} - Selected; terminal not started";
            }

            return RuntimePathsMatch(selectedRuntime, runningRuntime)
                ? $"Runtime: {runningRuntime.DisplayName} - Running"
                : $"Runtime: {runningRuntime.DisplayName} - Running; {selectedRuntime.DisplayName} - Selected";
        }

        private PowerShellRuntimeInfo? GetRunningRuntime()
        {
            return _liveConsoleService.IsSessionRunning
                ? _liveConsoleService.ActiveRuntime
                : null;
        }

        private static bool RuntimePathsMatch(PowerShellRuntimeInfo left, PowerShellRuntimeInfo right)
        {
            return string.Equals(
                NormalizeStoredRuntimePath(left.LaunchExecutablePath),
                NormalizeStoredRuntimePath(right.LaunchExecutablePath),
                StringComparison.OrdinalIgnoreCase);
        }

        private static void LogRuntimeSelectionChanged(PowerShellRuntimeInfo? previousRuntime, PowerShellRuntimeInfo? selectedRuntime)
        {
            var previousPath = previousRuntime?.LaunchExecutablePath ?? string.Empty;
            var selectedPath = selectedRuntime?.LaunchExecutablePath ?? string.Empty;

            if (string.Equals(previousPath, selectedPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            DeveloperDiagnostics.LogStateTransition(
                "Runtime",
                "RuntimeSelection",
                string.IsNullOrWhiteSpace(previousPath) ? "None" : previousRuntime?.DisplayName ?? "Unknown",
                string.IsNullOrWhiteSpace(selectedPath) ? "None" : selectedRuntime?.DisplayName ?? "Unknown",
                "Selected PowerShell runtime changed.",
                new Dictionary<string, object?>
                {
                    ["previousRuntimePath"] = previousPath,
                    ["selectedRuntimePath"] = selectedPath,
                    ["selectedRuntimeVersion"] = selectedRuntime?.VersionText
                });
        }

        private async Task OnRefreshWorkspaceAsync()
        {
            if (!HasWorkspaceLoaded)
            {
                GitNotificationStatusText = "No workspace folder open";
                return;
            }

            await ReloadWorkspaceItemsAsync(logOperation: true);
            await RefreshGitRepositoryAsync(logOperation: true);
        }

        private bool CanRefreshGitStatus()
            => _gitService is not null &&
               IsGitAvailable &&
               HasWorkspaceLoaded &&
               !IsGitRefreshInProgress;

        private bool CanOpenRepositoryFolder()
            => _gitService is not null && !IsGitMutationInProgress;

        private bool CanCloneRepository()
            => _gitService is not null && _gitSetupPromptService is not null && !IsGitMutationInProgress;

        private void RefreshGitCommands()
        {
            if (_uiSynchronizationContext is not null &&
                Environment.CurrentManagedThreadId != _uiThreadId)
            {
                _uiSynchronizationContext.Post(_ => RefreshGitCommands(), null);
                return;
            }

            _refreshGitStatusCommand.RaiseCanExecuteChanged();
            _openRepositoryFolderCommand.RaiseCanExecuteChanged();
            _stageFileCommand.RaiseCanExecuteChanged();
            _stageAllCommand.RaiseCanExecuteChanged();
            _unstageFileCommand.RaiseCanExecuteChanged();
            _unstageAllCommand.RaiseCanExecuteChanged();
            _discardFileCommand.RaiseCanExecuteChanged();
            _commitCommand.RaiseCanExecuteChanged();
            _syncCommand.RaiseCanExecuteChanged();
            _fetchCommand.RaiseCanExecuteChanged();
            _pullCommand.RaiseCanExecuteChanged();
            _pushCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(GitRefreshDisabledReason));
            OnPropertyChanged(nameof(GitRepositoryRootText));
            OnPropertyChanged(nameof(CommitDisabledReason));
            OnPropertyChanged(nameof(SyncDisabledReason));
        }

        private bool CanGitMutation()
            => _gitService is not null && IsGitAvailable &&
               !string.IsNullOrWhiteSpace(GitRepositoryRoot) &&
               !IsGitRefreshInProgress && !IsGitMutationInProgress;

        private bool CanStageFile(object? parameter)
        {
            var status = parameter as GitFileStatus ?? GetSelectedGitStatus();
            return CanGitMutation() && status is not null && (status.IsUntracked || status.HasUnstagedChanges);
        }

        private bool CanUnstageFile(object? parameter)
        {
            var status = parameter as GitFileStatus ?? GetSelectedGitStatus();
            return CanGitMutation() && status is not null && status.IsStaged;
        }

        private bool CanDiscardFile(object? parameter)
            => CanGitMutation() && parameter is GitFileStatus status && !status.IsUntracked && status.HasUnstagedChanges;

        private bool CanCommit()
            => IsGitAvailable && !string.IsNullOrWhiteSpace(GitRepositoryRoot) &&
               (_gitRepositoryState?.Changes?.Any(change => change.IsStaged) ?? false) &&
               !string.IsNullOrWhiteSpace(CommitMessage) && !IsGitRefreshInProgress && !IsGitMutationInProgress;

        public async Task CommitAsync()
        {
            if (_gitRepositoryState?.HasUnresolvedConflicts == true)
            {
                const string conflictMessage = "Commit is blocked because unresolved conflicts remain. Resolve the conflicts and mark them resolved before committing.";
                GitNotificationStatusText = "Commit blocked";
                _userPromptService.ShowWarningMessage("Commit blocked", conflictMessage);
                DeveloperDiagnostics.LogUserAction("Git", "CommitRejectedUnresolvedConflicts", "Commit was blocked because unresolved conflicts remain.");
                return;
            }

            if (!CanCommit())
            {
                GitNotificationStatusText = CommitDisabledReason;
                return;
            }

            var message = CommitMessage;
            if (await RunGitMutationAsync("Commit", "staged changes",
                    token => _gitService!.CommitAsync(GitRepositoryRoot!, message, token), "Commit completed"))
            {
                await PostToUiAsync(() => CommitMessage = string.Empty).ConfigureAwait(false);
                DeveloperDiagnostics.LogInfo("Git", "Commit message cleared after confirmed commit success.", new Dictionary<string, object?>
                {
                    ["messageLength"] = message.Length
                });
                MarkDiffsStale();
            }
        }

        public async Task StageFileAsync(GitFileStatus? status)
        {
            status ??= GetSelectedGitStatus();
            if (!CanStageFile(status))
            {
                GitNotificationStatusText = "Stage is unavailable for the selected item";
                return;
            }

            var selectedStatus = status!;
            var dirtyTab = OpenTabs.FirstOrDefault(tab =>
                tab is not DiffTabViewModel && tab.IsDirty && !string.IsNullOrWhiteSpace(tab.FilePath) &&
                string.Equals(Path.GetFullPath(tab.FilePath!), Path.GetFullPath(selectedStatus.FullPath), StringComparison.OrdinalIgnoreCase));
            if (dirtyTab is not null)
            {
                const string message = "This file has unsaved editor changes. Save the file before staging it.";
                GitNotificationStatusText = "Stage blocked";
                _userPromptService.ShowWarningMessage("Cannot stage", message);
                DeveloperDiagnostics.LogUserAction("Git", "StageRejectedDirtyDocument", "Stage was blocked to prevent staging stale on-disk content.", new Dictionary<string, object?>
                {
                    ["relativePath"] = selectedStatus.RelativePath,
                    ["filePath"] = selectedStatus.FullPath,
                    ["isDirty"] = dirtyTab.IsDirty
                });
                return;
            }

            await RunGitMutationAsync("StageFile", selectedStatus.RelativePath,
                token => _gitService!.StageFileAsync(GitRepositoryRoot!, selectedStatus.RelativePath, token),
                "File staged");
        }

        public Task StageAllAsync()
            => RunGitMutationAsync("StageAll", ".", token => _gitService!.StageAllAsync(GitRepositoryRoot!, token), "All changes staged");

        public async Task UnstageFileAsync(GitFileStatus? status)
        {
            status ??= GetSelectedGitStatus();
            if (!CanUnstageFile(status))
            {
                GitNotificationStatusText = "Unstage is unavailable for the selected item";
                return;
            }

            await RunGitMutationAsync("UnstageFile", status!.RelativePath,
                token => _gitService!.UnstageFileAsync(GitRepositoryRoot!, status.RelativePath, token),
                "File unstaged");
        }

        public Task UnstageAllAsync()
            => RunGitMutationAsync("UnstageAll", ".", token => _gitService!.UnstageAllAsync(GitRepositoryRoot!, token), "All changes unstaged");

        public async Task DiscardFileAsync(GitFileStatus? status)
        {
            status ??= GetSelectedGitStatus();
            if (status is null || status.IsUntracked)
            {
                var message = status?.IsUntracked == true
                    ? "Untracked files are not deleted by Discard."
                    : "Discard is unavailable for the selected item.";
                GitNotificationStatusText = message;
                _userPromptService.ShowWarningMessage("Discard unavailable", message);
                return;
            }

            if (!status.HasUnstagedChanges)
            {
                GitNotificationStatusText = "Discard is unavailable because the item has no unstaged working-tree change.";
                return;
            }

            var targetPath = NormalizeStoredPath(status.FullPath);
            if (targetPath is null)
            {
                GitNotificationStatusText = "Discard failed: the file path is invalid";
                return;
            }

            var openTab = OpenTabs.FirstOrDefault(tab => string.Equals(
                NormalizeStoredPath(tab.FilePath), targetPath, StringComparison.OrdinalIgnoreCase));
            if (openTab?.IsDirty == true)
            {
                const string message = "Discard is blocked because this file is open with unsaved editor changes. Save or close the dirty document before discarding the working-tree change.";
                GitNotificationStatusText = "Discard blocked";
                _userPromptService.ShowWarningMessage("Discard blocked", message);
                DeveloperDiagnostics.LogDecision("Git", "DiscardDirtyDocument", "Discard was blocked to protect unsaved editor content.", "Blocked", new Dictionary<string, object?>
                {
                    ["relativePath"] = status.RelativePath
                });
                return;
            }

            if (!_userPromptService.ShowConfirmation(
                    "Discard Working-Tree Changes",
                    $"Discard saved working-tree changes for '{status.RelativePath}'? This cannot be undone from ScriptDesk.",
                    "Discard",
                    "Cancel",
                    destructive: true))
            {
                GitNotificationStatusText = "Discard canceled";
                return;
            }

            if (await RunGitMutationAsync("DiscardFile", status.RelativePath,
                    token => _gitService!.DiscardFileAsync(GitRepositoryRoot!, status.RelativePath, token),
                    "Working-tree changes discarded") && openTab is not null)
            {
                ReloadTabAfterGitDiscard(openTab, targetPath);
            }
        }

        private async Task<bool> RunGitMutationAsync(string operationName, string pathDescription,
            Func<CancellationToken, Task<GitCommandResult>> operation, string successText, bool markDiffsStale = true)
        {
            if (!CanGitMutation())
            {
                GitNotificationStatusText = "Git operation unavailable in the current repository state";
                return false;
            }

            await _gitMutationGate.WaitAsync();
            try
            {
                IsGitMutationInProgress = true;
                if (!_syncStatusOwner) CurrentGitOperation = MapGitOperation(operationName);
                var operationId = Guid.NewGuid().ToString("N");
                DeveloperDiagnostics.LogOperationStart("Git", operationName, "Git mutation requested.", additionalProperties: new Dictionary<string, object?>
                {
                    ["operationId"] = operationId,
                    ["path"] = pathDescription
                });
                var result = await operation(CancellationToken.None).ConfigureAwait(false);
                if (!result.Success)
                {
                    if (_syncStatusOwner) _syncChildFailed = true;
                    var displayOperation = GetGitOperationDisplayName(operationName);
                    PostToUi(() =>
                    {
                        if (!_syncStatusOwner) GitNotificationStatusText = $"{displayOperation} failed";
                        if (displayOperation == operationName)
                            _userPromptService.ShowWarningMessage($"{operationName} failed", DescribeGitFailure(operationName, pathDescription, result));
                        else
                            _userPromptService.ShowWarningMessage($"{displayOperation} failed", DescribeGitFailure(operationName, pathDescription, result));
                    });
                    DeveloperDiagnostics.LogOperationStop("Git", operationName, "Git mutation returned a failure result.", (long)result.Duration.TotalMilliseconds, new Dictionary<string, object?>
                    {
                        ["operationId"] = operationId,
                        ["repositoryRoot"] = GitRepositoryRoot,
                        ["path"] = pathDescription,
                        ["exitCode"] = result.ExitCode,
                        ["failureKind"] = result.FailureKind,
                        ["stderrPreview"] = DeveloperDiagnostics.SanitizePreview(result.StandardError)
                    });
                    return false;
                }

                await RefreshGitRepositoryAsync(logOperation: false).ConfigureAwait(false);
                if (markDiffsStale) PostToUi(() => MarkDiffsStale(pathDescription == "." ? null : pathDescription));
                if (!_syncStatusOwner) PostToUi(() => GitNotificationStatusText = successText);
                DeveloperDiagnostics.LogOperationStop("Git", operationName, "Git mutation completed.", (long)result.Duration.TotalMilliseconds, new Dictionary<string, object?>
                {
                    ["operationId"] = operationId,
                    ["path"] = pathDescription,
                    ["result"] = "Succeeded"
                });
                return true;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                DeveloperDiagnostics.LogException("Git", ex, $"{operationName} failed.");
                var displayOperation = GetGitOperationDisplayName(operationName);
                await PostToUiAsync(() =>
                {
                    if (!_syncStatusOwner) GitNotificationStatusText = $"{displayOperation} failed";
                    _userPromptService.ShowWarningMessage($"{displayOperation} failed", "The Git operation could not be completed.");
                });
                return false;
            }
            finally
            {
                PostToUi(() =>
                {
                    IsGitMutationInProgress = false;
                    if (!_syncStatusOwner) CurrentGitOperation = GitOperationKind.None;
                });
                _gitMutationGate.Release();
            }
        }

        private static string DescribeGitFailure(string operationName, string pathDescription, GitCommandResult result)
        {
            var displayOperation = GetGitOperationDisplayName(operationName);
            var raw = result.StandardError?.Trim() ?? string.Empty;
            var normalized = raw.ToLowerInvariant();
            if (normalized.Contains("invalid branch name") || normalized.Contains("check-ref-format"))
                return $"{displayOperation} failed: The selected branch name is invalid.";
            if (normalized.Contains("already exists"))
                return $"{displayOperation} failed: A branch with that name already exists.";
            if (normalized.Contains("not fully merged"))
                return "Delete branch failed: The branch is not fully merged.";
            if (normalized.Contains("local changes") || normalized.Contains("would be overwritten"))
                return $"{displayOperation} failed: Working-tree changes prevent this branch operation. Save or stash the changes first.";
            if (normalized.Contains("no configured push destination") || normalized.Contains("has no upstream branch") || normalized.Contains("no upstream branch"))
                return $"{displayOperation} unavailable: the current branch has no upstream push destination. Configure an upstream branch, then try again.";
            if (normalized.Contains("does not appear to be a git repository") || normalized.Contains("no such remote") || normalized.Contains("no configured remote"))
                return $"{displayOperation} unavailable: no configured remote was found. Add a remote, then try again.";
            var detail = result.WasCancelled
                ? "The Git operation was canceled."
                : result.TimedOut
                    ? "Git did not finish before the operation timeout."
                    : string.IsNullOrWhiteSpace(result.StandardError)
                        ? "Git rejected the operation."
                        : raw;

            var target = pathDescription == "." ? string.Empty : $" '{pathDescription}'";
            return $"Unable to {GetGitOperationVerb(operationName)}{target}.\nGit returned: {detail}";
        }

        private static string GetGitOperationDisplayName(string operationName)
            => operationName switch
            {
                "SwitchBranch" => "Switch",
                "CreateBranch" => "Create branch",
                "DeleteBranch" => "Delete branch",
                "StageFile" => "Stage",
                "UnstageFile" => "Unstage",
                "DiscardFile" => "Discard",
                _ => operationName
            };

        private static string GetGitOperationVerb(string operationName)
            => operationName switch
            {
                "StageFile" => "stage",
                "UnstageFile" => "unstage",
                "DiscardFile" => "discard",
                "SwitchBranch" => "switch",
                "CreateBranch" => "create branch",
                "DeleteBranch" => "delete branch",
                _ => operationName
            };

        private static GitOperationKind MapGitOperation(string operationName)
            => operationName switch
            {
                "Fetch" => GitOperationKind.Fetch,
                "Pull" => GitOperationKind.Pull,
            "Push" => GitOperationKind.Push,
            "Sync" => GitOperationKind.Sync,
            "Initialize" => GitOperationKind.Initialize,
            "SwitchBranch" => GitOperationKind.SwitchBranch,
                "Commit" => GitOperationKind.Commit,
                "StageFile" or "StageAll" => GitOperationKind.Stage,
                "UnstageFile" or "UnstageAll" => GitOperationKind.Unstage,
                "DiscardFile" => GitOperationKind.Discard,
                "CreateBranch" or "RenameBranch" or "DeleteBranch" => GitOperationKind.Branch,
                _ => GitOperationKind.None
            };

        private static string SummarizeGitFailure(string operationName, GitCommandResult result)
        {
            var normalized = (result.StandardError ?? string.Empty).ToLowerInvariant();
            var operation = operationName switch
            {
                "Clone" => "Clone",
                "Fetch" => "Fetch",
                "Pull" => "Pull",
                "Push" => "Push",
                "Sync" => "Sync",
                "Initialize" => "Initialize",
                _ => "Git operation"
            };
            var reason = result.WasCancelled ? "operation canceled."
                : result.TimedOut ? "operation timed out."
                : normalized.Contains("authentication") || normalized.Contains("permission denied") || normalized.Contains("could not read username") ? "authentication required."
                : normalized.Contains("repository not found") || normalized.Contains("does not exist") || normalized.Contains("not a git repository") ? "repository not found."
                : normalized.Contains("local changes") || normalized.Contains("would be overwritten") ? "local changes require attention."
                : normalized.Contains("rejected") ? "remote rejected the update."
                : "Git could not complete the operation.";
            return $"{operation} failed — {reason}";
        }

        private GitFileStatus? GetSelectedGitStatus()
            => SelectedTab?.IsRemoteOwned == true || string.IsNullOrWhiteSpace(SelectedTab?.FilePath) || _gitRepositoryState?.Changes is null
                ? null
                : _gitRepositoryState.Changes.FirstOrDefault(change => string.Equals(
                    NormalizeStoredPath(change.FullPath), NormalizeStoredPath(SelectedTab!.FilePath), StringComparison.OrdinalIgnoreCase));

        private void ReloadTabAfterGitDiscard(EditorTabViewModel tab, string filePath)
        {
            try
            {
                var snapshot = _fileDocumentService.ReadSnapshot(filePath);
                tab.Content = snapshot.Content;
                tab.SetLastKnownFileState(snapshot.State.LastWriteTimeUtc, snapshot.State.Length, snapshot.ContentSha256);
                tab.MarkSaved();
                DeveloperDiagnostics.LogInfo("Git", "Open clean document reloaded after discard.", new Dictionary<string, object?>
                {
                    ["filePath"] = filePath,
                    ["contentLength"] = snapshot.Content.Length
                });
            }
            catch (Exception ex)
            {
                StartupLifecycleTrace.Write("MainWindowViewModel.ReloadTabAfterGitDiscard", "FAULT", $"exception={ex.GetType().Name}: {ex.Message}");
                DeveloperDiagnostics.LogException("Git", ex, "Open document could not be reloaded after discard.", new Dictionary<string, object?> { ["filePath"] = filePath });
                GitNotificationStatusText = "Discard completed, but the open document could not be reloaded";
            }
        }

        private async Task RefreshGitRepositoryAsync(bool logOperation)
        {
            StartupLifecycleTrace.Write("MainWindowViewModel.RefreshGitRepositoryAsync", "ENTER", $"workspace={_currentWorkspaceFolderPath ?? "(none)"}; gitService={(_gitService is null ? "none" : "present")}");
            if (_gitService is null)
            {
                _gitStatusText = "Git: unavailable";
                OnPropertyChanged(nameof(GitStatusText));
                return;
            }

            var gitContextPath = GetGitContextPath();
            if (!HasGitMetadataCandidate(gitContextPath))
            {
                var dormantCancellation = Interlocked.Exchange(ref _gitRefreshCancellationTokenSource, null);
                dormantCancellation?.Cancel();
                dormantCancellation?.Dispose();
                _gitRepositoryState = null;
                _gitStatusText = "Git: dormant";
                SourceControl.ApplyState(null, HasRemoteWorkspace ? null : _currentWorkspaceFolderPath, SelectedTab?.IsRemoteOwned == true ? null : SelectedTab?.FilePath);
                OnPropertyChanged(nameof(GitStatusText));
                OnPropertyChanged(nameof(GitRepositoryRoot));
                OnPropertyChanged(nameof(IsGitAvailable));
                RefreshGitCommands();
                StartupLifecycleTrace.Write("MainWindowViewModel.RefreshGitRepositoryAsync", "DORMANT", $"context={gitContextPath ?? "(none)"}; reason=no-git-metadata");
                DeveloperDiagnostics.LogDecision("Git", "StartupActivationGate", "Git remained dormant because no repository metadata was found in the active workspace or selected-file context.", "Dormant", new Dictionary<string, object?>
                {
                    ["contextPath"] = gitContextPath,
                    ["repositoryDetectionSkipped"] = true,
                    ["gitSubprocessStarted"] = false
                });
                return;
            }

            var previousCancellation = Interlocked.Exchange(ref _gitRefreshCancellationTokenSource, null);
            previousCancellation?.Cancel();
            previousCancellation?.Dispose();

            var cancellationSource = new CancellationTokenSource();
            _gitRefreshCancellationTokenSource = cancellationSource;
            var generation = Interlocked.Increment(ref _gitRefreshGeneration);
            await PostToUiAsync(() => IsGitRefreshInProgress = true).ConfigureAwait(false);
            if (logOperation)
            {
                DeveloperDiagnostics.LogOperationStart(
                    "Git",
                    "RefreshRepositoryState",
                    "Git repository refresh requested.",
                    additionalProperties: new Dictionary<string, object?>
                    {
                        ["workspacePath"] = _currentWorkspaceFolderPath,
                        ["generation"] = generation
                    });
            }

            try
            {
                var state = await _gitService.RefreshRepositoryStateAsync(
                    _currentWorkspaceFolderPath,
                    cancellationSource.Token).ConfigureAwait(false);
                StartupLifecycleTrace.Write("MainWindowViewModel.RefreshGitRepositoryAsync", "StateReturned", $"generation={generation}; available={state.Environment.IsAvailable}; repository={state.Repository.IsRepository}");

                if (generation != _gitRefreshGeneration || cancellationSource.IsCancellationRequested)
                {
                    return;
                }

                await PostToUiAsync(() =>
                {
                    _gitRepositoryState = state;
                    _gitWorkspaceCoordinator?.PublishState(state);
                    SourceControl.ApplyState(state, HasRemoteWorkspace ? null : _currentWorkspaceFolderPath, SelectedTab?.IsRemoteOwned == true ? null : SelectedTab?.FilePath);
                    _gitStatusText = BuildGitStatusText(state);
                    StartupLifecycleTrace.Write("MainWindowViewModel.GitStatusText", "SOURCE_CHANGED", $"viewModelId={GetHashCode():X8}; value={_gitStatusText}");
                    OnPropertyChanged(nameof(GitStatusText));
                    OnPropertyChanged(nameof(GitRepositoryRoot));
                    OnPropertyChanged(nameof(IsGitAvailable));
                    RefreshGitCommands();
                    if (logOperation)
                    {
                        GitNotificationStatusText = state.Repository.IsRepository
                            ? "Git repository detected"
                            : state.Environment.IsAvailable
                                ? "No Git repository detected"
                                : "Git is unavailable";
                    }
                }).ConfigureAwait(false);

                if (!state.Repository.IsRepository || string.IsNullOrWhiteSpace(state.Repository.WorkingTreeRoot))
                {
                    _gitWorkspaceCoordinator?.PublishRemoteState(new GitRemoteState(Array.Empty<GitRemote>(), "No Git repository detected."));
                    _gitWorkspaceCoordinator?.PublishBranchState(null);
                    DeveloperDiagnostics.LogInfo("Git", "Non-repository snapshot projected to Git Workspace consumers.", new Dictionary<string, object?>
                    {
                        ["workspacePath"] = _currentWorkspaceFolderPath,
                        ["repositoryErrorPreview"] = DeveloperDiagnostics.SanitizePreview(state.Repository.Error),
                        ["remoteCount"] = 0,
                        ["branchCount"] = 0
                    });
                    await PostToUiAsync(() =>
                    {
                        _gitBranchState = null;
                        OnPropertyChanged(nameof(GitBranchState));
                        OnPropertyChanged(nameof(BranchPickerStatusText));
                    }).ConfigureAwait(false);
                    return;
                }

                try
                {
                    var remoteState = await _gitService.GetRemotesAsync(
                        state.Repository.WorkingTreeRoot,
                        cancellationSource.Token).ConfigureAwait(false);
                    if (generation == _gitRefreshGeneration && !cancellationSource.IsCancellationRequested)
                        _gitWorkspaceCoordinator?.PublishRemoteState(remoteState);
                }
                catch (OperationCanceledException) when (cancellationSource.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    DeveloperDiagnostics.LogException("Git", ex, "Optional Git remote refresh failed while core repository status was valid.", new Dictionary<string, object?>
                    {
                        ["generation"] = generation,
                        ["required"] = false,
                        ["component"] = "remotes"
                    });
                    await PostToUiAsync(() => GitNotificationStatusText = "Git remotes could not be refreshed; repository status is available.").ConfigureAwait(false);
                }
                DeveloperDiagnostics.LogInfo("Git", "Git repository state was published to the UI.", new Dictionary<string, object?>
                {
                    ["generation"] = generation,
                    ["isAvailable"] = state.Environment.IsAvailable,
                    ["isRepository"] = state.Repository.IsRepository,
                    ["gitStatusText"] = BuildGitStatusText(state)
                });
                try
                {
                    await RefreshBranchesAsync(cancellationSource.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationSource.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    DeveloperDiagnostics.LogException("Git", ex, "Optional Git branch refresh failed while core repository status was valid.", new Dictionary<string, object?>
                    {
                        ["generation"] = generation,
                        ["required"] = false,
                        ["component"] = "branches"
                    });
                    await PostToUiAsync(() => GitNotificationStatusText = "Git branches could not be refreshed; repository status is available.").ConfigureAwait(false);
                }
                foreach (var historyTab in OpenTabs.OfType<GitHistoryTabViewModel>().Where(tab => string.Equals(tab.RepositoryRoot, state.Repository.RepositoryRoot, StringComparison.OrdinalIgnoreCase)))
                    _ = RefreshHistoryAsync(historyTab, true, cancellationSource.Token);
            }
            catch (OperationCanceledException) when (cancellationSource.IsCancellationRequested)
            {
                DeveloperDiagnostics.LogInfo("Git", "Git repository refresh canceled.", new Dictionary<string, object?>
                {
                    ["generation"] = generation,
                    ["workspacePath"] = _currentWorkspaceFolderPath
                });
            }
            catch (Exception ex)
            {
                StartupLifecycleTrace.Write("MainWindowViewModel.RefreshGitRepositoryAsync", "FAULT", $"exception={ex.GetType().Name}: {ex.Message}");
                DeveloperDiagnostics.LogException("Git", ex, "Git repository refresh failed.", new Dictionary<string, object?>
                {
                    ["generation"] = generation,
                    ["workspacePath"] = _currentWorkspaceFolderPath
                });
                if (generation == _gitRefreshGeneration)
                {
                        await PostToUiAsync(() =>
                        {
                            _gitStatusText = "Git: unavailable";
                            OnPropertyChanged(nameof(GitStatusText));
                            GitNotificationStatusText = "Git repository refresh failed";
                        }).ConfigureAwait(false);
                }
            }
            finally
            {
                var current = Interlocked.CompareExchange(ref _gitRefreshCancellationTokenSource, null, cancellationSource);
                if (ReferenceEquals(current, cancellationSource))
                {
                    cancellationSource.Dispose();
                    if (generation == _gitRefreshGeneration)
                    {
                        await PostToUiAsync(() => IsGitRefreshInProgress = false).ConfigureAwait(false);
                        DeveloperDiagnostics.LogInfo("Git", "Git availability refresh completed.", new Dictionary<string, object?>
                        {
                            ["generation"] = generation,
                            ["isCurrentGeneration"] = generation == _gitRefreshGeneration,
                            ["gitStatusText"] = GitStatusText
                        });
                    }
                }
                StartupLifecycleTrace.Write("MainWindowViewModel.RefreshGitRepositoryAsync", "EXIT", $"status={GitStatusText}");
            }
        }

        private async Task OnOpenRepositoryFolderAsync()
        {
            DeveloperDiagnostics.LogEventHandlerEntry("Git", "OpenRepositoryFolder", "Git repository folder selection requested.");
            var folderPath = _userPromptService.ShowOpenFolderDialog();
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                GitNotificationStatusText = "Git repository folder selection canceled";
                DeveloperDiagnostics.LogEventHandlerExit("Git", "OpenRepositoryFolder", "Git repository folder selection canceled.");
                return;
            }

            await LoadWorkspaceFolderAsync(folderPath);
            DeveloperDiagnostics.LogUserAction("Git", "GitRepositoryFolderSelected", "Git repository folder selected and loaded as the workspace.", new Dictionary<string, object?>
            {
                ["folderPath"] = folderPath
            });
            DeveloperDiagnostics.LogEventHandlerExit("Git", "OpenRepositoryFolder", "Git repository folder selection completed.");
        }

        private void OnGitDiagnostics()
        {
            var existing = OpenTabs.FirstOrDefault(tab =>
                tab.FilePath is null &&
                string.Equals(tab.Title, GitDiagnosticsDocumentTitle, StringComparison.Ordinal));
            if (existing is not null)
            {
                SelectedTab = existing;
                GitNotificationStatusText = "Git Diagnostics opened";
                DeveloperDiagnostics.LogUserAction("Git", "GitDiagnosticsOpened", "The existing Git diagnostics document was activated.", new Dictionary<string, object?>
                {
                    ["reusedExistingDocument"] = true,
                    ["repositoryRoot"] = GitRepositoryRoot
                });
                return;
            }

            var environment = _gitRepositoryState?.Environment;
            var repository = _gitRepositoryState?.Repository;
            var remoteState = _gitWorkspaceCoordinator?.CurrentRemoteState;
            var content = BuildGitDiagnosticsDocument(environment, repository, remoteState, _gitRepositoryState);
            var tab = new EditorTabViewModel(GitDiagnosticsDocumentTitle, content);
            tab.MarkSaved();
            OpenTabs.Add(tab);
            SelectedTab = tab;
            OnPropertyChanged(nameof(OpenTabCountText));
            OnPropertyChanged(nameof(ActiveDocumentText));
            GitNotificationStatusText = "Git Diagnostics opened";
            DeveloperDiagnostics.LogUserAction("Git", "GitDiagnosticsOpened", "A Git diagnostics document was opened in the normal general-text editor path.", new Dictionary<string, object?>
            {
                ["reusedExistingDocument"] = false,
                ["isAvailable"] = environment?.IsAvailable,
                ["executablePath"] = environment?.ExecutablePath,
                ["version"] = environment?.Version,
                ["repositoryRoot"] = repository?.RepositoryRoot,
                ["currentBranch"] = repository?.CurrentBranch,
                ["isDetachedHead"] = repository?.IsDetachedHead,
                ["contentLength"] = content.Length
            });
        }

        private static string BuildGitDiagnosticsDocument(
            GitEnvironmentInfo? environment,
            GitRepositoryInfo? repository,
            GitRemoteState? remoteState,
            GitRepositoryState? state)
        {
            var builder = new StringBuilder();
            builder.AppendLine("PS7 ScriptDesk — Git Diagnostics");
            builder.AppendLine($"Generated: {DateTimeOffset.Now:O}");
            builder.AppendLine();
            builder.AppendLine("Git environment");
            builder.AppendLine($"Available: {environment?.IsAvailable == true}");
            builder.AppendLine($"Executable: {environment?.ExecutablePath ?? "(unavailable)"}");
            builder.AppendLine($"Version: {environment?.Version ?? "(unavailable)"}");
            builder.AppendLine($"Environment error: {environment?.Error ?? "(none)"}");
            builder.AppendLine();
            builder.AppendLine("Repository");
            builder.AppendLine($"Detected: {repository?.IsRepository == true}");
            builder.AppendLine($"Repository root: {repository?.RepositoryRoot ?? "(none)"}");
            builder.AppendLine($"Working tree root: {repository?.WorkingTreeRoot ?? "(none)"}");
            builder.AppendLine($"Branch: {repository?.CurrentBranch ?? "(detached or unavailable)"}");
            builder.AppendLine($"Detached HEAD: {repository?.IsDetachedHead == true}");
            builder.AppendLine($"HEAD commit: {repository?.HeadCommit ?? "(unavailable)"}");
            builder.AppendLine($"Working tree: {(state is null ? "(unavailable)" : state.Changes.Count == 0 ? "clean" : $"{state.Changes.Count} change(s)")}");
            builder.AppendLine($"Operation: {state?.OperationState.ToString() ?? "(none)"}");
            builder.AppendLine($"Repository error: {repository?.Error ?? "(none)"}");
            builder.AppendLine();
            builder.AppendLine("Remotes");
            if (remoteState?.Remotes.Count > 0)
            {
                foreach (var remote in remoteState.Remotes)
                {
                    // Names are useful for diagnostics; URLs are intentionally omitted to avoid exposing credentials.
                    builder.AppendLine($"- {remote.Name}");
                }
            }
            else
            {
                builder.AppendLine(remoteState?.Error ?? "(none detected)");
            }

            return builder.ToString();
        }

        private static string BuildGitStatusText(GitRepositoryState state)
        {
            if (!state.Environment.IsAvailable)
            {
                return "Git: unavailable";
            }

            if (!state.Repository.IsRepository)
            {
                return "Git: No repository";
            }

            if (state.Repository.IsDetachedHead)
            {
                return "Git: detached";
            }

            var changeSuffix = state.Changes.Count == 0 ? string.Empty : $" | {state.Changes.Count} changes";
            return $"Git: {state.Repository.CurrentBranch ?? "(unknown branch)"}{changeSuffix}";
        }

        private string? GetGitContextPath()
        {
            if (HasRemoteWorkspace) return null;
            if (!string.IsNullOrWhiteSpace(_currentWorkspaceFolderPath))
            {
                return _currentWorkspaceFolderPath;
            }

            return SelectedTab is { IsRemoteOwned: false, FilePath: { Length: > 0 } filePath }
                ? Path.GetDirectoryName(filePath)
                : null;
        }

        private static bool HasGitMetadataCandidate(string? contextPath)
        {
            if (string.IsNullOrWhiteSpace(contextPath))
            {
                return false;
            }

            try
            {
                var current = Path.GetFullPath(contextPath);
                if (File.Exists(current))
                {
                    current = Path.GetDirectoryName(current) ?? current;
                }

                while (!string.IsNullOrWhiteSpace(current))
                {
                    var gitPath = Path.Combine(current, ".git");
                    if (Directory.Exists(gitPath) || File.Exists(gitPath))
                    {
                        return true;
                    }

                    var parent = Directory.GetParent(current)?.FullName;
                    if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    current = parent;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                DeveloperDiagnostics.LogInfo("Git", "Repository metadata candidate check failed closed; Git remains dormant.", new Dictionary<string, object?>
                {
                    ["contextPath"] = contextPath,
                    ["exceptionType"] = ex.GetType().Name
                });
            }

            return false;
        }

        private async Task OnBrowseWorkspaceFolderAsync()
        {
            var folderPath = _userPromptService.ShowOpenFolderDialog();

            if (string.IsNullOrWhiteSpace(folderPath))
            {
                StatusText = "Workspace folder selection canceled";
                return;
            }

            await LoadWorkspaceFolderAsync(folderPath);
        }

        private void OnShowWorkspaceFolderInExplorer()
        {
            var explorerTarget = ResolveExplorerTarget();

            if (explorerTarget is null)
            {
                StatusText = "No workspace folder available";
                return;
            }

            try
            {
                Process.Start(explorerTarget);

                StatusText = explorerTarget.Arguments.StartsWith("/select,", StringComparison.OrdinalIgnoreCase)
                    ? "Selected item in Windows Explorer"
                    : $"Opened folder: {explorerTarget.FileName}";

                AppendOutputLine(explorerTarget.Arguments.StartsWith("/select,", StringComparison.OrdinalIgnoreCase)
                    ? $"Selected item in Windows Explorer: {explorerTarget.Arguments}"
                    : $"Opened folder: {explorerTarget.FileName}");
            }
            catch (Exception ex)
            {
                StatusText = "Show in Explorer failed";
                AppendOutputLine($"Show in Explorer failed: {ex.Message}");
            }
        }

        private ProcessStartInfo? ResolveExplorerTarget()
        {
            if (HasRemoteWorkspace) return null;
            if (SelectedWorkspaceItem is not null)
            {
                if (SelectedWorkspaceItem.IsDirectory)
                {
                    return new ProcessStartInfo
                    {
                        FileName = SelectedWorkspaceItem.FullPath,
                        UseShellExecute = true
                    };
                }

                return new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{SelectedWorkspaceItem.FullPath}\"",
                    UseShellExecute = true
                };
            }

            if (!string.IsNullOrWhiteSpace(_currentWorkspaceFolderPath))
            {
                return new ProcessStartInfo
                {
                    FileName = _currentWorkspaceFolderPath,
                    UseShellExecute = true
                };
            }

            return null;
        }

        private async Task ReloadWorkspaceItemsAsync(bool logOperation)
        {
            if (HasRemoteWorkspace)
            {
                try { await RefreshRemoteWorkspaceAsync(CancellationToken.None); }
                catch (Exception ex) { StatusText = "Remote workspace refresh failed: " + ex.Message; }
                return;
            }
            using var performanceScope = PerformanceTrace.Begin("Workspace", "ReloadWorkspaceItems", properties: new Dictionary<string, object?> { ["logOperation"] = logOperation });
            var workspacePath = _currentWorkspaceFolderPath;
            if (string.IsNullOrWhiteSpace(workspacePath))
            {
                CancelPendingWorkspaceFilter();
                IsWorkspaceLoading = false;
                WorkspaceItems = new ObservableCollection<WorkspaceTreeItemViewModel>();
                SelectedWorkspaceItem = null;
                _workspaceAllItems = Array.Empty<WorkspaceItem>();
                _workspaceWarnings = Array.Empty<string>();
                _workspaceFileCount = 0;
                _workspaceFolderCount = 0;
                SetWorkspaceListingState(true, "No workspace is open.", clearRows: true);
                RaiseWorkspaceCountsChanged();
                WorkspaceText = "Workspace: none";
                OnPropertyChanged(nameof(CurrentWorkspaceText));
                OnPropertyChanged(nameof(SelectedWorkspacePathText));
                return;
            }

            CancelPendingWorkspaceFilter();

            var previousReloadCts = Interlocked.Exchange(ref _workspaceReloadCancellationTokenSource, null);
            previousReloadCts?.Cancel();
            previousReloadCts?.Dispose();

            var reloadCts = new CancellationTokenSource();
            _workspaceReloadCancellationTokenSource = reloadCts;

            var generation = Interlocked.Increment(ref _workspaceReloadGeneration);
            var workspaceStopwatch = Stopwatch.StartNew();
            var filterText = string.IsNullOrWhiteSpace(_workspaceFilterText) ? null : _workspaceFilterText.Trim();
            var recursive = !string.IsNullOrWhiteSpace(filterText);

            IsWorkspaceLoading = true;
            SetWorkspaceListingState(false, "Refreshing workspace…");

            PostToUi(() =>
            {
                WorkspaceText = $"Workspace: {workspacePath}";
                StatusText = recursive
                    ? $"Searching workspace for '{filterText}'..."
                    : "Loading workspace...";
                OnPropertyChanged(nameof(WorkspaceLoadingText));
            });

            StartupTimingLogger.Log("MainWindowViewModel", $"Workspace load started for '{workspacePath}' with filter '{filterText}' (recursive={recursive}).");

            try
            {
                var loadResult = await Task.Run(
                    () => _workspaceFolderService.GetWorkspaceItems(workspacePath, filterText, recursive, reloadCts.Token),
                    reloadCts.Token).ConfigureAwait(false);

                StartupTimingLogger.Log("MainWindowViewModel", $"Workspace enumeration completed in {workspaceStopwatch.ElapsedMilliseconds} ms for '{workspacePath}'.");

                if (generation != _workspaceReloadGeneration)
                {
                    StartupTimingLogger.Log("MainWindowViewModel", $"Discarded stale workspace results for '{workspacePath}'.");
                    return;
                }

                if (!string.Equals(workspacePath, _currentWorkspaceFolderPath, StringComparison.OrdinalIgnoreCase))
                {
                    StartupTimingLogger.Log("MainWindowViewModel", $"Workspace path changed before results were applied. Skipping '{workspacePath}'.");
                    return;
                }

                _workspaceAllItems = loadResult.Items;
                _workspaceWarnings = loadResult.Warnings;

                await ApplyWorkspaceFilterAsync(filterText, workspacePath, generation, logOperation, initialLoad: true, cancellationToken: CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                StartupTimingLogger.Log("MainWindowViewModel", $"Workspace load cancelled after {workspaceStopwatch.ElapsedMilliseconds} ms for '{workspacePath}'.");
            }
            catch (Exception ex)
            {
                StartupTimingLogger.Log("MainWindowViewModel", $"Workspace load failed after {workspaceStopwatch.ElapsedMilliseconds} ms for '{workspacePath}': {ex}");
                PostToUi(() =>
                {
                    StatusText = "Workspace load failed";
                    SetWorkspaceListingState(false,
                        IsConfirmedMissingWorkspace(ex)
                            ? "The current folder no longer exists. Reopen a verified folder."
                            : "The listing could not be refreshed. Existing rows are stale and file actions are disabled.",
                        clearRows: IsConfirmedMissingWorkspace(ex));
                    AppendOutputLine($"Workspace load failed: {ex.Message}");
                });
            }
            finally
            {
                var original = Interlocked.CompareExchange(ref _workspaceReloadCancellationTokenSource, null, reloadCts);
                if (ReferenceEquals(original, reloadCts))
                {
                    reloadCts.Dispose();
                }

                PostToUi(() =>
                {
                    if (generation == _workspaceReloadGeneration &&
                        string.Equals(workspacePath, _currentWorkspaceFolderPath, StringComparison.OrdinalIgnoreCase))
                    {
                        IsWorkspaceLoading = false;
                        OnPropertyChanged(nameof(WorkspaceLoadingText));
                    }
                });
            }
        }

        public async Task LoadWorkspaceChildrenAsync(WorkspaceTreeItemViewModel parentItem)
        {
            if (HasRemoteWorkspace) { await LoadRemoteChildrenAsync(parentItem, CancellationToken.None); return; }
            if (parentItem is null || !parentItem.TryBeginChildLoad())
            {
                return;
            }

            var workspacePath = _currentWorkspaceFolderPath;
            if (string.IsNullOrWhiteSpace(workspacePath))
            {
                parentItem.CompleteChildLoadWithoutChanges();
                return;
            }

            try
            {
                var loadResult = await Task.Run(
                    () => _workspaceFolderService.GetWorkspaceChildItems(workspacePath, parentItem.FullPath, null, CancellationToken.None))
                    .ConfigureAwait(false);

                PostToUi(() =>
                {
                    parentItem.SetChildren(loadResult.Items);
                    if (loadResult.HasWarnings)
                    {
                        foreach (var warning in loadResult.Warnings)
                        {
                            AppendOutputLine($"Workspace warning: {warning}");
                        }
                    }

                    UpdateWorkspaceCounts();
                });
            }
            catch (Exception ex)
            {
                PostToUi(() =>
                {
                    parentItem.CompleteChildLoadWithoutChanges();
                    AppendOutputLine($"Workspace child load failed: {ex.Message}");
                });
            }
        }

        private void ScheduleWorkspaceFilterRefresh()
        {
            if (!HasWorkspaceLoaded)
            {
                return;
            }

            CancelPendingWorkspaceFilter();

            var cancellationTokenSource = new CancellationTokenSource();
            _workspaceFilterDelayCancellationTokenSource = cancellationTokenSource;
            var filterTextSnapshot = _workspaceFilterText;

            PostToUi(() =>
            {
                IsWorkspaceLoading = true;
                StatusText = string.IsNullOrWhiteSpace(filterTextSnapshot)
                    ? "Restoring full workspace view..."
                    : $"Searching workspace for: {filterTextSnapshot}";
                OnPropertyChanged(nameof(WorkspaceLoadingText));
            });

            _ = ApplyWorkspaceFilterAfterDelayAsync(cancellationTokenSource.Token);
        }

        private async Task ApplyWorkspaceFilterAfterDelayAsync(CancellationToken cancellationToken)
        {
            CancellationTokenSource? ownedSource = null;

            try
            {
                await Task.Delay(350, cancellationToken).ConfigureAwait(false);

                ownedSource = Interlocked.Exchange(ref _workspaceFilterDelayCancellationTokenSource, null);
                await ReloadWorkspaceItemsAsync(logOperation: false).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                ownedSource?.Dispose();

                var currentSource = _workspaceFilterDelayCancellationTokenSource;
                if (currentSource is not null && currentSource.Token == cancellationToken)
                {
                    Interlocked.Exchange(ref _workspaceFilterDelayCancellationTokenSource, null)?.Dispose();
                }
            }
        }

        private async Task ApplyWorkspaceFilterAsync(
            string? filterText,
            string workspacePath,
            int reloadGeneration,
            bool logOperation,
            bool initialLoad,
            CancellationToken cancellationToken)
        {
            var filterGeneration = Interlocked.Increment(ref _workspaceFilterGeneration);
            var normalizedFilter = string.IsNullOrWhiteSpace(filterText) ? null : filterText.Trim();
            _ = initialLoad;

            var filteredItems = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return FilterWorkspaceItems(_workspaceAllItems, normalizedFilter, cancellationToken);
            }, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            if (reloadGeneration != _workspaceReloadGeneration)
            {
                return;
            }

            if (filterGeneration != _workspaceFilterGeneration)
            {
                return;
            }

            if (!string.Equals(workspacePath, _currentWorkspaceFolderPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!string.Equals(normalizedFilter ?? string.Empty, (_workspaceFilterText ?? string.Empty).Trim(), StringComparison.Ordinal))
            {
                return;
            }

            PostToUi(() =>
            {
                // Build view-models into a list first, then assign the collection in one shot.
                // This fires a single PropertyChanged("WorkspaceItems") instead of one
                // CollectionChanged per item, eliminating incremental TreeView renders.
                var viewModels = new List<WorkspaceTreeItemViewModel>(filteredItems.Count);
                foreach (var item in filteredItems)
                    viewModels.Add(new WorkspaceTreeItemViewModel(item));
                WorkspaceItems = new ObservableCollection<WorkspaceTreeItemViewModel>(viewModels);

                SelectedWorkspaceItem = null;
                UpdateWorkspaceCounts();
                SetWorkspaceListingState(true);

                WorkspaceText = $"Workspace: {workspacePath}";

                var hasFilter = !string.IsNullOrWhiteSpace(normalizedFilter);
                var workspaceName = Path.GetFileName(workspacePath);
                var warningSuffix = _workspaceWarnings.Count > 0
                    ? $" ({_workspaceWarnings.Count} path issue{(_workspaceWarnings.Count == 1 ? string.Empty : "s")} skipped)"
                    : string.Empty;

                if (WorkspaceItems.Count == 0)
                {
                    StatusText = hasFilter
                        ? $"Workspace filter returned no matches: {normalizedFilter}{warningSuffix}"
                        : $"Workspace loaded: {workspaceName} (no visible files or folders){warningSuffix}";
                }
                else if (hasFilter)
                {
                    StatusText = $"Workspace filtered: {normalizedFilter}{warningSuffix}";
                }
                else
                {
                    StatusText = $"Workspace loaded: {workspaceName}{warningSuffix}";
                }

                var shouldLogWarnings = logOperation || _workspaceWarnings.Count > 0;

                if (logOperation)
                {
                    var filterDescription = hasFilter
                        ? $"filter '{normalizedFilter}'"
                        : "no filter";

                    AppendOutputLine($"{workspacePath} loaded as workspace ({filterDescription})");
                }

                if (shouldLogWarnings)
                {
                    foreach (var warning in _workspaceWarnings)
                    {
                        AppendOutputLine($"Workspace warning: {warning}");
                    }
                }

                OnPropertyChanged(nameof(CurrentWorkspaceText));
                OnPropertyChanged(nameof(SelectedWorkspacePathText));
                IsWorkspaceLoading = false;
                OnPropertyChanged(nameof(WorkspaceLoadingText));
            });
        }

        private void CancelPendingWorkspaceFilter()
        {
            var cancellationTokenSource = Interlocked.Exchange(ref _workspaceFilterDelayCancellationTokenSource, null);
            if (cancellationTokenSource is null)
            {
                return;
            }

            try
            {
                cancellationTokenSource.Cancel();
                cancellationTokenSource.Dispose();
            }
            catch
            {
                // Best effort only.
            }
        }

        private static IReadOnlyList<WorkspaceItem> FilterWorkspaceItems(
            IReadOnlyList<WorkspaceItem> sourceItems,
            string? filterText,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(filterText))
            {
                return sourceItems;
            }

            var filteredItems = new List<WorkspaceItem>();

            foreach (var item in sourceItems)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var filteredItem = FilterWorkspaceItem(item, filterText, cancellationToken);
                if (filteredItem is not null)
                {
                    filteredItems.Add(filteredItem);
                }
            }

            return filteredItems;
        }

        private static WorkspaceItem? FilterWorkspaceItem(WorkspaceItem item, string filterText, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!item.IsDirectory)
            {
                return WorkspaceItemMatchesFilter(item, filterText) ? item : null;
            }

            var matchingChildren = new List<WorkspaceItem>();
            foreach (var child in item.Children)
            {
                var filteredChild = FilterWorkspaceItem(child, filterText, cancellationToken);
                if (filteredChild is not null)
                {
                    matchingChildren.Add(filteredChild);
                }
            }

            if (matchingChildren.Count == 0 && !WorkspaceItemMatchesFilter(item, filterText))
            {
                return null;
            }

            return new WorkspaceItem(item.Name, item.FullPath, item.RelativePath, isDirectory: true, children: matchingChildren);
        }

        private static bool WorkspaceItemMatchesFilter(WorkspaceItem item, string filterText)
        {
            return item.Name.Contains(filterText, StringComparison.OrdinalIgnoreCase)
                || item.RelativePath.Contains(filterText, StringComparison.OrdinalIgnoreCase);
        }

        private void UpdateWorkspaceCounts()
        {
            _workspaceFileCount = 0;
            _workspaceFolderCount = 0;

            foreach (var item in WorkspaceItems)
            {
                CountWorkspaceItems(item);
            }

            RaiseWorkspaceCountsChanged();
        }

        private void CountWorkspaceItems(WorkspaceTreeItemViewModel item)
        {
            if (item.IsPlaceholder)
            {
                return;
            }

            if (item.IsDirectory)
            {
                _workspaceFolderCount++;

                foreach (var child in item.Children)
                {
                    CountWorkspaceItems(child);
                }

                return;
            }

            _workspaceFileCount++;
        }

        private void RaiseWorkspaceCountsChanged()
        {
            OnPropertyChanged(nameof(WorkspaceFileCountText));
            OnPropertyChanged(nameof(WorkspaceFolderCountText));
        }

        // -------------------------------------------------------------------------
        // Execution completion event handlers (1A)
        // -------------------------------------------------------------------------

        private void OnTerminalSessionStarted(int generation)
        {
            ClearDeferredResetPromptObservation(generation, keepMatchingGeneration: true);
            var previousGeneration = Volatile.Read(ref _currentTerminalGeneration);
            if (!TryBindCurrentTerminalGeneration(generation))
            {
                AppLogger.Warning("Terminal", $"Ignored terminal-session start whose generation is not the current backend generation. Generation={generation}, CurrentGeneration={previousGeneration}, BackendGeneration={_liveConsoleService.CurrentSessionGeneration}.");
                return;
            }

            if (previousGeneration > 0 && previousGeneration != generation)
                ClearDeferredStructuredPromptObservation("TerminalSessionReplaced");

            _beginTerminalOutputGenerationSink?.Invoke(generation);
            _interactiveTerminalCoordinator.TryReplaceGeneration(
                generation,
                InteractiveTerminalState.Starting,
                "Interactive terminal session started.");
            _terminalOutputMultiplexer.TryReplaceInteractiveGeneration(
                generation,
                InteractiveTerminalState.Starting,
                "Interactive terminal session started.");
            var bound = _terminalFocusRestorePolicy.BindReplacementGeneration(generation);
            if (bound)
            {
                AppLogger.Info("Terminal", $"Reset Console focus intent bound to replacement terminal generation {generation}.");
                DeveloperDiagnostics.LogStateTransition(
                    "Terminal",
                    "ResetConsoleFocusRestore",
                    "FocusIntentPending",
                    "ReplacementGenerationBound",
                    "Replacement terminal session started.",
                    new Dictionary<string, object?> { ["replacementGeneration"] = generation });
            }
        }

        private void OnTerminalSessionStopping(int generation)
        {
            ClearDeferredStructuredPromptObservation("TerminalSessionStopping");
            ClearDeferredResetPromptObservation(generation, keepMatchingGeneration: false);
            if (_activeInternalTerminalCommandRequestId is { } internalRequest &&
                _activeInternalTerminalCommandGeneration == generation)
            {
                _terminalOutputMultiplexer.EndInternalCommand(
                    internalRequest,
                    generation,
                    InteractiveTerminalState.Stopping,
                    "Terminal generation changed while an internal command was pending.");
                _activeInternalTerminalCommandRequestId = null;
                _activeInternalTerminalCommandGeneration = 0;
                _activeInternalTerminalCommandProcessId = null;
                IsExecutionRunning = false;
                DeveloperDiagnostics.LogInfo("Terminal", "Pending internal command invalidated by terminal teardown.", new Dictionary<string, object?>
                {
                    ["requestId"] = internalRequest,
                    ["terminalGeneration"] = generation,
                    ["contentOmitted"] = true
                });
            }
            _invalidateTerminalOutputGenerationSink?.Invoke(generation);
            _interactiveTerminalCoordinator.TryReplaceGeneration(
                generation,
                InteractiveTerminalState.Stopping,
                "Interactive terminal session is stopping.");
            _terminalOutputMultiplexer.TryReplaceInteractiveGeneration(
                generation,
                InteractiveTerminalState.Stopping,
                "Interactive terminal session is stopping.");
        }

        private void OnTerminalPromptReadyObserved(int generation, string? path)
        {
            TerminalStartupTrace.Write("BACKEND_PROMPT_OBSERVED", $"generation={generation}; pathLength={path?.Length ?? 0}; uiThread={_uiSynchronizationContext is null || SynchronizationContext.Current == _uiSynchronizationContext}");
            DeveloperDiagnostics.LogInfo(
                "Phase2CProof",
                "PSES_PROMPT_OBSERVED",
                new Dictionary<string, object?>
                {
                    ["generation"] = generation,
                    ["authoritativeProcessId"] = _runtimeSessionCoordinator?.Snapshot.ProcessId ?? _liveConsoleService.ProcessId,
                    ["runtimeState"] = _runtimeSessionCoordinator?.Snapshot.State.ToString(),
                    ["interactiveStateBefore"] = _interactiveTerminalCoordinator.State.ToString(),
                    ["contentOmitted"] = true
                });

            if (Volatile.Read(ref _resetConsoleInProgress) != 0)
            {
                TryDeferResetPromptObservation(generation, path);
                return;
            }

            var runtime = _runtimeSessionCoordinator?.Snapshot;
            if (IsDebugSessionActive || runtime?.State == PowerShellRuntimeSessionState.Debugging)
            {
                Guid debugSessionId;
                lock (_deferredDebuggerPromptSync)
                    debugSessionId = _activeDebuggerPromptSessionId;
                if (debugSessionId != Guid.Empty &&
                    generation == _liveConsoleService.CurrentSessionGeneration &&
                    generation == Volatile.Read(ref _currentTerminalGeneration) &&
                    _liveConsoleService.IsSessionRunning && _liveConsoleService.IsInputWritable &&
                    runtime is not null && runtime.SessionId != Guid.Empty && runtime.ProcessId == _liveConsoleService.ProcessId)
                {
                    lock (_deferredDebuggerPromptSync)
                    {
                        if (_activeDebuggerPromptSessionId == debugSessionId)
                        {
                            _deferredDebuggerPromptObservation = new DeferredDebuggerPromptObservation(
                                debugSessionId, generation, path ?? string.Empty, runtime.SessionId, runtime.Generation, runtime.ProcessId);
                        }
                    }
                    DeveloperDiagnostics.LogInfo("Debugger", "Observed prompt retained for post-lease readiness reconciliation.", new Dictionary<string, object?>
                    {
                        ["debugSessionId"] = debugSessionId,
                        ["terminalGeneration"] = generation,
                        ["runtimeSessionId"] = runtime.SessionId,
                        ["runtimeGeneration"] = runtime.Generation,
                        ["promptReadinessObserved"] = true,
                        ["promptReadinessAccepted"] = false,
                        ["contentOmitted"] = true
                    });
                }
                return;
            }

            ApplyTerminalPromptReadyObservation(generation, path);
        }

        public void BeginDebuggerPromptReadinessReconciliation(Guid debugSessionId)
        {
            if (debugSessionId == Guid.Empty) return;
            lock (_deferredDebuggerPromptSync)
            {
                _activeDebuggerPromptSessionId = debugSessionId;
                _deferredDebuggerPromptObservation = null;
            }
        }

        public void ReconcileDebuggerPromptReadiness(Guid debugSessionId)
        {
            DeferredDebuggerPromptObservation? deferred;
            lock (_deferredDebuggerPromptSync)
            {
                if (debugSessionId == Guid.Empty || _activeDebuggerPromptSessionId != debugSessionId) return;
                _activeDebuggerPromptSessionId = Guid.Empty;
                deferred = _deferredDebuggerPromptObservation?.DebugSessionId == debugSessionId
                    ? _deferredDebuggerPromptObservation : null;
                _deferredDebuggerPromptObservation = null;
            }

            var runtime = _runtimeSessionCoordinator?.Snapshot;
            var identityMatches = deferred is not null &&
                deferred.TerminalGeneration == _liveConsoleService.CurrentSessionGeneration &&
                deferred.TerminalGeneration == Volatile.Read(ref _currentTerminalGeneration) &&
                deferred.ProcessId == _liveConsoleService.ProcessId && _liveConsoleService.IsSessionRunning &&
                _liveConsoleService.IsInputWritable && !_liveConsoleService.IsCommandInProgress &&
                Volatile.Read(ref _resetConsoleInProgress) == 0 && !IsStopInProgress && !IsDebugSessionActive &&
                _activeStructuredExecutionRequestId is null && _activeCoordinatorExecutionRequestId is null &&
                _executionCoordinator?.ActiveExecution is null &&
                runtime is not null && runtime.SessionId == deferred.RuntimeSessionId &&
                runtime.Generation == deferred.RuntimeGeneration && runtime.ProcessId == deferred.ProcessId &&
                runtime.State == PowerShellRuntimeSessionState.Ready &&
                runtime.LifecyclePhase == PowerShellRuntimeLifecyclePhase.Stable &&
                runtime.TerminalTransportAttached && runtime.InputWritable &&
                _runtimeSessionCoordinator!.IsCurrent(runtime.SessionId, runtime.Generation);

            var terminalBeforeReconciliation = _interactiveTerminalCoordinator.Snapshot;
            var before = terminalBeforeReconciliation.State;
            var accepted = identityMatches && ApplyTerminalPromptReadyObservation(deferred!.TerminalGeneration, deferred.Path);
            var terminalAfterReconciliation = _interactiveTerminalCoordinator.Snapshot;
            DeveloperDiagnostics.LogInfo("Debugger", "Post-lease prompt readiness reconciliation completed.", new Dictionary<string, object?>
            {
                ["debugSessionId"] = debugSessionId,
                ["terminalGeneration"] = deferred?.TerminalGeneration,
                ["runtimeStateAfterLeaseRelease"] = runtime?.State.ToString(),
                ["promptReadinessObserved"] = deferred is not null,
                ["promptReadinessAccepted"] = accepted,
                ["promptReconciliationAttempted"] = deferred is not null,
                ["promptReconciliationResult"] = accepted ? "Accepted" : identityMatches ? "PromptAdmissionRejected" : "IdentityOrReadinessGuardRejected",
                ["interactiveStateBefore"] = before.ToString(),
                ["interactiveStateAfter"] = terminalAfterReconciliation.State.ToString(),
                ["runEligibilityFailureReasons"] = GetRunEligibilityFailureSummary(),
                ["contentOmitted"] = true
            });

            // Prompt reconciliation can legitimately leave an already-idle terminal
            // unchanged. Publish command availability after the runtime lease has
            // established its final state, regardless of whether prompt admission
            // caused a terminal state transition. If reconciliation changed the
            // terminal snapshot, its existing StateChanged path already publishes
            // this refresh, so avoid a duplicate notification.
            var runEligibleBeforeRefresh = CanRunScript();
            var interruptEligibleBeforeRefresh = CanStopScript();
            var terminalTransitionWillRefreshCommands = accepted && terminalBeforeReconciliation != terminalAfterReconciliation;
            if (!terminalTransitionWillRefreshCommands)
            {
                RefreshCommandStates();
            }
            var runEligibleAfterRefresh = CanRunScript();
            var interruptEligibleAfterRefresh = CanStopScript();
            runtime = _runtimeSessionCoordinator?.Snapshot;
            DeveloperDiagnostics.LogInfo("Execution", "Post-debugger command-state synchronization completed.", new Dictionary<string, object?>
            {
                ["debugSessionId"] = debugSessionId,
                ["terminalGeneration"] = _interactiveTerminalCoordinator.Snapshot.Generation,
                ["terminalState"] = _interactiveTerminalCoordinator.State.ToString(),
                ["runtimeSessionId"] = runtime?.SessionId,
                ["runtimeGeneration"] = runtime?.Generation,
                ["runtimeState"] = runtime?.State.ToString(),
                ["lifecyclePhase"] = runtime?.LifecyclePhase.ToString(),
                ["debuggerActive"] = IsDebugSessionActive,
                ["eligibilityComputedRunBefore"] = runEligibleBeforeRefresh,
                ["eligibilityComputedInterruptBefore"] = interruptEligibleBeforeRefresh,
                ["commandStateRefreshPath"] = terminalTransitionWillRefreshCommands ? "InteractiveTerminalStateChanged" : "PostDebuggerReconciliation",
                ["eligibilityNotificationPublished"] = true,
                ["commandAvailabilityUpdatedRun"] = _runCommand.CanExecute(null),
                ["commandAvailabilityUpdatedInterrupt"] = _stopCommand.CanExecute(null),
                ["eligibilityComputedRunAfter"] = runEligibleAfterRefresh,
                ["eligibilityComputedInterruptAfter"] = interruptEligibleAfterRefresh,
                ["runEligibilityFailureReasons"] = GetRunEligibilityFailureSummary(),
                ["contentOmitted"] = true
            });
        }

        private void OnStructuredPromptReadyObserved(StructuredPromptReadyObservation observation)
        {
            var runtime = _runtimeSessionCoordinator?.Snapshot;
            var matchingActiveRequest = _activeStructuredExecutionRequestId == observation.RequestId ||
                (_activeStructuredExecutionRequestId is null && _activeCoordinatorExecutionRequestId == observation.RequestId);
            var noExecutionOwner = _activeStructuredExecutionRequestId is null &&
                _activeCoordinatorExecutionRequestId is null &&
                _executionCoordinator?.ActiveExecution is null &&
                !IsExecutionRunning &&
                !_liveConsoleService.IsCommandInProgress &&
                runtime?.State is not (PowerShellRuntimeSessionState.Executing or PowerShellRuntimeSessionState.Debugging);
            var sessionCurrent = observation.RequestId != Guid.Empty &&
                observation.TerminalGeneration > 0 &&
                observation.TerminalGeneration == _liveConsoleService.CurrentSessionGeneration &&
                observation.TerminalGeneration == Volatile.Read(ref _currentTerminalGeneration) &&
                observation.ProcessId > 0 &&
                observation.ProcessId == _liveConsoleService.ProcessId &&
                _liveConsoleService.IsSessionRunning &&
                _liveConsoleService.IsInputWritable &&
                (matchingActiveRequest || noExecutionOwner) &&
                Volatile.Read(ref _structuredPromptReconciliationInvalidated) == 0 &&
                Volatile.Read(ref _resetConsoleInProgress) == 0 &&
                !IsStopInProgress &&
                !IsDebugSessionActive &&
                (runtime is null
                    ? _runtimeSessionCoordinator is null
                    : runtime.SessionId != Guid.Empty &&
                      runtime.ProcessId == observation.ProcessId &&
                      runtime.TerminalTransportAttached &&
                      runtime.InputWritable &&
                      _runtimeSessionCoordinator!.IsCurrent(runtime.SessionId, runtime.Generation));

            if (!sessionCurrent)
            {
                if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                {
                    var failed = new List<string>();
                    if (observation.RequestId == Guid.Empty || _activeStructuredExecutionRequestId != observation.RequestId) failed.Add("request-id-mismatch");
                    if (observation.TerminalGeneration <= 0 || observation.TerminalGeneration != _liveConsoleService.CurrentSessionGeneration ||
                        observation.TerminalGeneration != Volatile.Read(ref _currentTerminalGeneration)) failed.Add("terminal-generation-mismatch");
                    if (observation.ProcessId <= 0 || observation.ProcessId != _liveConsoleService.ProcessId) failed.Add("process-identity-mismatch");
                    if (!_liveConsoleService.IsSessionRunning) failed.Add("session-not-running");
                    if (!_liveConsoleService.IsInputWritable) failed.Add("transport-not-writable");
                    if (Volatile.Read(ref _structuredPromptReconciliationInvalidated) != 0) failed.Add("reconciliation-invalidated");
                    if (Volatile.Read(ref _resetConsoleInProgress) != 0) failed.Add("reset-in-progress");
                    if (IsStopInProgress) failed.Add("stop-in-progress");
                    if (IsDebugSessionActive) failed.Add("debug-session-active");
                    if (runtime is null ? _runtimeSessionCoordinator is not null :
                        runtime.SessionId == Guid.Empty || runtime.ProcessId != observation.ProcessId ||
                        !runtime.TerminalTransportAttached || !runtime.InputWritable ||
                        !_runtimeSessionCoordinator!.IsCurrent(runtime.SessionId, runtime.Generation)) failed.Add("runtime-session-mismatch");
                    ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("UiPromptIdentityRejected",
                        RequestId: observation.RequestId, RuntimeSessionId: runtime?.SessionId,
                        RuntimeGeneration: runtime?.Generation, TerminalGeneration: observation.TerminalGeneration,
                        ProcessId: observation.ProcessId, IdentityValid: false, Reason: string.Join(",", failed),
                        InteractiveState: _interactiveTerminalCoordinator.State.ToString(), RuntimeState: runtime?.State.ToString()));
                }
                DeveloperDiagnostics.LogDecision(
                    "Terminal",
                    "StructuredPromptReadinessDeferred",
                    "Request-verified prompt was ignored because its structured request or current writable session identity did not match.",
                    "RequestOrSessionGuard",
                    new Dictionary<string, object?>
                    {
                        ["requestId"] = observation.RequestId,
                        ["promptGeneration"] = observation.TerminalGeneration,
                        ["currentGeneration"] = _liveConsoleService.CurrentSessionGeneration,
                        ["processId"] = observation.ProcessId,
                        ["runtimeGeneration"] = runtime?.Generation,
                        ["contentOmitted"] = true
                    });
                return;
            }

            var deferred = new DeferredStructuredPromptObservation(
                observation.RequestId,
                observation.TerminalGeneration,
                observation.Path ?? string.Empty,
                runtime?.SessionId ?? Guid.Empty,
                runtime?.Generation,
                observation.ProcessId);
            lock (_deferredStructuredPromptSync)
            {
                // Keep request identity until completion reconciliation. The event can
                // arrive just after the execution owner has released its reservation.
                _deferredStructuredPromptObservation = deferred;
            }
            var completionAlreadyReconciled = false;
            if (!matchingActiveRequest)
            {
                lock (_deferredStructuredPromptSync)
                    completionAlreadyReconciled = _completedStructuredPromptAwaitingObservation?.RequestId == observation.RequestId;
            }
            if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("UiPromptDeferred",
                    RequestId: observation.RequestId, RuntimeSessionId: runtime?.SessionId,
                    RuntimeGeneration: runtime?.Generation, TerminalGeneration: observation.TerminalGeneration,
                    ProcessId: observation.ProcessId, IdentityValid: true,
                    LeaseState: matchingActiveRequest ? "held" : "released",
                    InteractiveState: _interactiveTerminalCoordinator.State.ToString(), RuntimeState: runtime?.State.ToString()));
            DeveloperDiagnostics.LogInfo(
                "Terminal",
                matchingActiveRequest
                    ? "Request-verified prompt retained until its matching editor execution releases ownership."
                    : "Request-verified prompt retained for completion reconciliation after execution ownership release.",
                new Dictionary<string, object?>
                {
                    ["requestId"] = observation.RequestId,
                    ["terminalGeneration"] = observation.TerminalGeneration,
                    ["runtimeSessionId"] = runtime?.SessionId,
                    ["runtimeGeneration"] = runtime?.Generation,
                    ["processId"] = observation.ProcessId,
                    ["pathLength"] = observation.Path?.Length ?? 0,
                    ["contentOmitted"] = true
                });
            if (completionAlreadyReconciled)
                PostToUi(() => ReconcileDeferredStructuredPromptObservation(observation.RequestId, requestCompleted: true));
        }

        private void ReconcileDeferredStructuredPromptObservation(Guid completedRequestId, bool requestCompleted)
        {
            DeferredStructuredPromptObservation? deferred;
            var runtimeAtCompletion = _runtimeSessionCoordinator?.Snapshot;
            DeferredStructuredPromptObservation? completionIdentity;
            lock (_deferredStructuredPromptSync)
            {
                _completedStructuredPromptAwaitingObservation = requestCompleted
                    ? new DeferredStructuredPromptObservation(
                        completedRequestId,
                        _liveConsoleService.CurrentSessionGeneration,
                        string.Empty,
                        runtimeAtCompletion?.SessionId ?? Guid.Empty,
                        runtimeAtCompletion?.Generation,
                        _liveConsoleService.ProcessId ?? 0)
                    : null;
                completionIdentity = _completedStructuredPromptAwaitingObservation;
                deferred = _deferredStructuredPromptObservation;
                if (deferred?.RequestId == completedRequestId)
                    _deferredStructuredPromptObservation = null;
                else
                    deferred = null;
            }

            if (deferred is null)
            {
                if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                    ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("UiPromptReconciliationRejected",
                        RequestId: completedRequestId, TerminalGeneration: _liveConsoleService.CurrentSessionGeneration,
                        ProcessId: _liveConsoleService.ProcessId, Reason: "no-matching-deferred-prompt",
                        ActualReady: false, LeaseState: "released"));
                return;
            }

            var runtime = _runtimeSessionCoordinator?.Snapshot;
            var identityMatches = requestCompleted &&
                completionIdentity is not null &&
                completionIdentity.RequestId == deferred.RequestId &&
                completionIdentity.TerminalGeneration == deferred.TerminalGeneration &&
                completionIdentity.ProcessId == deferred.ProcessId &&
                completionIdentity.RuntimeSessionId == deferred.RuntimeSessionId &&
                completionIdentity.RuntimeGeneration == deferred.RuntimeGeneration &&
                _activeStructuredExecutionRequestId is null &&
                _activeCoordinatorExecutionRequestId is null &&
                _executionCoordinator?.ActiveExecution is null &&
                Volatile.Read(ref _resetConsoleInProgress) == 0 &&
                !IsStopInProgress &&
                !IsDebugSessionActive &&
                deferred.RequestId == completedRequestId &&
                deferred.TerminalGeneration == _liveConsoleService.CurrentSessionGeneration &&
                deferred.TerminalGeneration == Volatile.Read(ref _currentTerminalGeneration) &&
                deferred.ProcessId == _liveConsoleService.ProcessId &&
                _liveConsoleService.IsSessionRunning &&
                _liveConsoleService.IsInputWritable &&
                (runtime is null
                    ? _runtimeSessionCoordinator is null && deferred.RuntimeSessionId == Guid.Empty
                    : _runtimeSessionCoordinator!.TryAdmitStructuredPromptReadiness(
                        deferred.RequestId,
                        deferred.RuntimeSessionId,
                        deferred.RuntimeGeneration ?? 0,
                        deferred.TerminalGeneration,
                        deferred.ProcessId,
                        requestCompleted));

            if (!identityMatches)
            {
                if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                {
                    var failed = new List<string>();
                    if (!requestCompleted) failed.Add("request-not-completed");
                    if (_activeStructuredExecutionRequestId is not null || _activeCoordinatorExecutionRequestId is not null ||
                        _executionCoordinator?.ActiveExecution is not null) failed.Add("execution-owner-active");
                    if (Volatile.Read(ref _resetConsoleInProgress) != 0) failed.Add("reset-in-progress");
                    if (IsStopInProgress) failed.Add("stop-in-progress");
                    if (IsDebugSessionActive) failed.Add("debug-session-active");
                    if (deferred.RequestId != completedRequestId) failed.Add("request-id-mismatch");
                    if (deferred.TerminalGeneration != _liveConsoleService.CurrentSessionGeneration ||
                        deferred.TerminalGeneration != Volatile.Read(ref _currentTerminalGeneration)) failed.Add("terminal-generation-mismatch");
                    if (deferred.ProcessId != _liveConsoleService.ProcessId) failed.Add("process-identity-mismatch");
                    if (!_liveConsoleService.IsSessionRunning) failed.Add("session-not-running");
                    if (!_liveConsoleService.IsInputWritable) failed.Add("transport-not-writable");
                    if (runtime is null ? _runtimeSessionCoordinator is not null || deferred.RuntimeSessionId != Guid.Empty :
                        runtime.SessionId != deferred.RuntimeSessionId || runtime.Generation != deferred.RuntimeGeneration)
                        failed.Add("runtime-session-mismatch");
                    ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("UiPromptReconciliationRejected",
                        RequestId: completedRequestId, RuntimeSessionId: runtime?.SessionId,
                        RuntimeGeneration: runtime?.Generation, TerminalGeneration: deferred.TerminalGeneration,
                        ProcessId: deferred.ProcessId, IdentityValid: false, Reason: string.Join(",", failed),
                        ActualReady: false, LeaseState: "released", InteractiveState: _interactiveTerminalCoordinator.State.ToString(),
                        RuntimeState: runtime?.State.ToString()));
                }
                DeveloperDiagnostics.LogDecision(
                    "Terminal",
                    "StructuredPromptReadinessReconciliation",
                    "Deferred request prompt was discarded because the request did not settle normally or a request, owner, or session identity changed.",
                    "RequestOrSessionIdentityChanged",
                    new Dictionary<string, object?>
                    {
                        ["requestId"] = completedRequestId,
                        ["observationRequestId"] = deferred.RequestId,
                        ["terminalGeneration"] = deferred.TerminalGeneration,
                        ["backendGeneration"] = _liveConsoleService.CurrentSessionGeneration,
                        ["processId"] = deferred.ProcessId,
                        ["currentProcessId"] = _liveConsoleService.ProcessId,
                        ["runtimeGeneration"] = runtime?.Generation,
                        ["requestCompleted"] = requestCompleted,
                        ["contentOmitted"] = true
                    });
                return;
            }

            var stateBefore = _interactiveTerminalCoordinator.State;
            var accepted = ApplyTerminalPromptReadyObservation(deferred.TerminalGeneration, deferred.Path, completedRequestId);
            if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent(
                    accepted ? "UiPromptReconciliationAccepted" : "UiPromptReconciliationRejected",
                    RequestId: completedRequestId, RuntimeSessionId: runtime?.SessionId,
                    RuntimeGeneration: runtime?.Generation, TerminalGeneration: deferred.TerminalGeneration,
                    ProcessId: deferred.ProcessId, IdentityValid: identityMatches,
                    ActualReady: accepted, Reason: accepted ? "accepted" : "prompt-admission-rejected-see-ui-prompt-admission-rejected",
                    LeaseState: "released", InteractiveState: _interactiveTerminalCoordinator.State.ToString(),
                    RuntimeState: runtime?.State.ToString()));
            if (accepted)
            {
                lock (_deferredStructuredPromptSync)
                {
                    if (_completedStructuredPromptAwaitingObservation?.RequestId == completedRequestId)
                        _completedStructuredPromptAwaitingObservation = null;
                }
            }
            DeveloperDiagnostics.LogDecision(
                "Terminal",
                "StructuredPromptReadinessReconciliation",
                accepted
                    ? "Matching request prompt passed runtime-coordinator and UI prompt-admission checks after execution ownership release."
                    : "Matching request prompt did not pass runtime-coordinator or UI prompt-admission checks after ownership release.",
                accepted ? "Accepted" : "PromptAdmissionRejected",
                new Dictionary<string, object?>
                {
                    ["requestId"] = completedRequestId,
                    ["terminalGeneration"] = deferred.TerminalGeneration,
                    ["stateBefore"] = stateBefore.ToString(),
                    ["stateAfter"] = _interactiveTerminalCoordinator.State.ToString(),
                    ["contentOmitted"] = true
                });
        }

        private void ClearDeferredStructuredPromptObservation(string reason)
        {
            Interlocked.Exchange(ref _structuredPromptReconciliationInvalidated, 1);
            var cleared = false;
            Guid? clearedRequestId = null;
            lock (_deferredStructuredPromptSync)
            {
                cleared = _deferredStructuredPromptObservation is not null;
                clearedRequestId = _deferredStructuredPromptObservation?.RequestId;
                _nativeSelectionPromptRequestId = null;
                _deferredStructuredPromptObservation = null;
                _completedStructuredPromptAwaitingObservation = null;
            }
            if (cleared)
            {
                if (ExecutionCorrelationTelemetry.Shared.IsEnabled)
                    ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("UiPromptDeferredInvalidated",
                        RequestId: clearedRequestId, Reason: reason, TerminalGeneration: _liveConsoleService.CurrentSessionGeneration,
                        ProcessId: _liveConsoleService.ProcessId, ActualReady: false));
                DeveloperDiagnostics.LogInfo("Terminal", "Deferred request prompt was invalidated before reconciliation.", new Dictionary<string, object?>
                {
                    ["reason"] = reason,
                    ["contentOmitted"] = true
                });
            }
        }

        private bool ApplyTerminalPromptReadyObservation(int generation, string? path, Guid? requestId = null)
        {
            path ??= string.Empty;
            var snapshot = _interactiveTerminalCoordinator.Snapshot;
            var facts = GetEditorExecutionAdmissionFacts();
            if (_liveConsoleService.IsCommandInProgress ||
                Volatile.Read(ref _resetConsoleInProgress) != 0 ||
                !TryBindCurrentTerminalGeneration(generation) ||
                !EditorExecutionAdmissionPolicy.CanAcceptPromptObservation(
                    snapshot.State,
                    generation == Volatile.Read(ref _currentTerminalGeneration) &&
                    generation == _liveConsoleService.CurrentSessionGeneration &&
                    snapshot.Generation <= generation &&
                    _terminalOutputMultiplexer.InteractiveSnapshot.Generation <= generation,
                    facts,
                    isNewerTerminalGeneration: snapshot.Generation < generation))
            {
                if (DeveloperDiagnostics.IsEnabled)
                {
                    var failed = new List<string>();
                    if (_liveConsoleService.IsCommandInProgress) failed.Add("BackendCommandInProgress");
                    if (Volatile.Read(ref _resetConsoleInProgress) != 0) failed.Add("ResetInProgress");
                    if (generation != Volatile.Read(ref _currentTerminalGeneration)) failed.Add("ViewModelGenerationMismatch");
                    if (generation != _liveConsoleService.CurrentSessionGeneration) failed.Add("BackendGenerationMismatch");
                    if (snapshot.Generation > generation) failed.Add("InteractiveGenerationAhead");
                    if (_terminalOutputMultiplexer.InteractiveSnapshot.Generation > generation) failed.Add("OutputGenerationAhead");
                    if (snapshot.Generation >= generation && snapshot.State is not (InteractiveTerminalState.Unavailable or InteractiveTerminalState.Starting or InteractiveTerminalState.InteractiveCommandRunning))
                        failed.Add("InteractiveStateDoesNotAcceptPrompt");
                    if (facts.EditorExecutionRunning) failed.Add("ExecutionOwnershipActive");
                    if (!facts.SessionRunning) failed.Add("SessionNotRunning");
                    if (!facts.TransportWritable) failed.Add("TransportNotWritable");
                    if (!facts.RuntimeIdentityCurrent) failed.Add("RuntimeIdentityNotCurrent");
                    if (facts.StopInProgress) failed.Add("StopInProgress");
                    if (facts.DebugSessionActive) failed.Add("DebugSessionActive");
                    if (facts.RuntimeState is not (null or PowerShellRuntimeSessionState.Ready)) failed.Add("RuntimeNotReady");
                    if (facts.LifecyclePhase is not (null or PowerShellRuntimeLifecyclePhase.Stable)) failed.Add("RuntimeLifecycleNotStable");
                    if (requestId.HasValue && ExecutionCorrelationTelemetry.Shared.IsEnabled)
                        ExecutionCorrelationTelemetry.Shared.Record(new ExecutionCorrelationEvent("UiPromptAdmissionRejected",
                            RequestId: requestId, RuntimeSessionId: _runtimeSessionCoordinator?.Snapshot.SessionId,
                            RuntimeGeneration: _runtimeSessionCoordinator?.Snapshot.Generation,
                            TerminalGeneration: generation, ProcessId: _liveConsoleService.ProcessId,
                            Reason: failed.Count == 0 ? "policy-rejected-unclassified" : string.Join(",", failed),
                            ActualReady: false, InteractiveState: snapshot.State.ToString(),
                            RuntimeState: facts.RuntimeState?.ToString(), LeaseState: "released"));
                    DeveloperDiagnostics.LogDecision("Terminal", "PromptReadinessEvaluation", "Prompt observation was rejected by existing owner, session, or readiness checks.", string.Join(",", failed), new Dictionary<string, object?>
                    {
                        ["terminalGeneration"] = generation,
                        ["currentGeneration"] = Volatile.Read(ref _currentTerminalGeneration),
                        ["backendGeneration"] = _liveConsoleService.CurrentSessionGeneration,
                        ["interactiveState"] = snapshot.State.ToString(),
                        ["runtimeState"] = facts.RuntimeState?.ToString(),
                        ["lifecyclePhase"] = facts.LifecyclePhase?.ToString(),
                        ["executionRunning"] = IsExecutionRunning,
                        ["activeExecutionRequestId"] = _activeCoordinatorExecutionRequestId,
                        ["activeStructuredRequestId"] = _activeStructuredExecutionRequestId,
                        ["processId"] = _liveConsoleService.ProcessId,
                        ["processAlive"] = _liveConsoleService.IsSessionRunning,
                        ["promptDetected"] = true,
                        ["promptValidation"] = "Rejected",
                        ["contentOmitted"] = true
                    });
                }
                AppLogger.Warning("Terminal", $"Ignored prompt-ready observation that failed current-session/owner checks. Generation={generation}, CurrentGeneration={Volatile.Read(ref _currentTerminalGeneration)}, BackendGeneration={_liveConsoleService.CurrentSessionGeneration}, RuntimeState={facts.RuntimeState?.ToString() ?? "(none)"}, LifecyclePhase={facts.LifecyclePhase?.ToString() ?? "(none)"}, PathLength={path?.Length ?? 0}, ContentOmitted=True.");
                return false;
            }

            if (DeveloperDiagnostics.IsEnabled)
            {
                DeveloperDiagnostics.LogInfo("Terminal", "PromptReadinessEvaluation", new Dictionary<string, object?>
                {
                    ["terminalGeneration"] = generation,
                    ["interactiveStateBefore"] = snapshot.State.ToString(),
                    ["runtimeState"] = facts.RuntimeState?.ToString(),
                    ["lifecyclePhase"] = facts.LifecyclePhase?.ToString(),
                    ["executionRunning"] = IsExecutionRunning,
                    ["activeExecutionRequestId"] = _activeCoordinatorExecutionRequestId,
                    ["activeStructuredRequestId"] = _activeStructuredExecutionRequestId,
                    ["processId"] = _liveConsoleService.ProcessId,
                    ["processAlive"] = _liveConsoleService.IsSessionRunning,
                    ["promptDetected"] = true,
                    ["promptValidation"] = "Accepted",
                    ["contentOmitted"] = true
                });
            }

            _interactiveTerminalCoordinator.TryReplaceGeneration(
                generation,
                InteractiveTerminalState.InteractiveIdleAtPrompt,
                "Backend prompt heuristic observed.");
            _terminalOutputMultiplexer.TryReplaceInteractiveGeneration(
                generation,
                InteractiveTerminalState.InteractiveIdleAtPrompt,
                "Backend prompt heuristic observed.");
            PromptReadyForTerminalDiagnostics?.Invoke(generation);
            DeveloperDiagnostics.LogStateTransition(
                "Terminal",
                "InteractivePromptObservation",
                "StartingOrRunning",
                "InteractiveIdleAtPrompt",
                "Backend prompt observation marked console input idle after current-session and owner checks.",
                new Dictionary<string, object?>
                {
                    ["generation"] = generation,
                    ["pathLength"] = path?.Length ?? 0,
                    ["rendererReadyOnly"] = false,
                    ["contentOmitted"] = true
                });
            return true;
        }

        private void TryDeferResetPromptObservation(int generation, string? path)
        {
            var runtime = _runtimeSessionCoordinator?.Snapshot;
            var processId = _liveConsoleService.ProcessId;
            var runtimeIdentityMatches = runtime is null ||
                (runtime.SessionId != Guid.Empty &&
                 runtime.ProcessId == processId &&
                 runtime.TerminalTransportAttached &&
                 runtime.InputWritable &&
                 runtime.State is PowerShellRuntimeSessionState.Starting or PowerShellRuntimeSessionState.Ready);
            var currentSessionMatches = generation > 0 &&
                generation == _liveConsoleService.CurrentSessionGeneration &&
                generation == Volatile.Read(ref _currentTerminalGeneration) &&
                processId.HasValue &&
                _liveConsoleService.IsSessionRunning &&
                _liveConsoleService.IsInputWritable &&
                runtimeIdentityMatches &&
                !_liveConsoleService.IsCommandInProgress &&
                !IsDebugSessionActive &&
                !_activeCoordinatorExecutionRequestId.HasValue &&
                !_activeStructuredExecutionRequestId.HasValue &&
                _executionCoordinator?.ActiveExecution is null;

            if (!currentSessionMatches)
            {
                DeveloperDiagnostics.LogDecision(
                    "Terminal",
                    "ResetPromptReadinessDeferred",
                    "Reset-time prompt was not retained because it did not identify a current writable replacement session without an active execution owner.",
                    "SessionOrOwnerGuard",
                    new Dictionary<string, object?>
                    {
                        ["promptGeneration"] = generation,
                        ["backendGeneration"] = _liveConsoleService.CurrentSessionGeneration,
                        ["runtimeGeneration"] = runtime?.Generation,
                        ["processIdPresent"] = processId.HasValue,
                        ["sessionRunning"] = _liveConsoleService.IsSessionRunning,
                        ["inputWritable"] = _liveConsoleService.IsInputWritable,
                        ["runtimeIdentityMatches"] = runtimeIdentityMatches,
                        ["contentOmitted"] = true
                    });
                return;
            }

            var deferred = new DeferredResetPromptObservation(
                generation,
                path ?? string.Empty,
                runtime?.SessionId ?? Guid.Empty,
                runtime?.Generation,
                processId!.Value);
            var retained = false;
            lock (_deferredResetPromptSync)
            {
                if (_deferredResetPromptObservation is null ||
                    _deferredResetPromptObservation.Generation <= generation)
                {
                    _deferredResetPromptObservation = deferred;
                    retained = true;
                }
            }

            DeveloperDiagnostics.LogDecision(
                "Terminal",
                "ResetPromptReadinessDeferred",
                retained
                    ? "Current replacement prompt was retained until Reset completes."
                    : "Reset-time prompt was ignored because a newer replacement prompt is already pending.",
                retained ? "Deferred" : "NewerObservationPending",
                new Dictionary<string, object?>
                {
                    ["promptGeneration"] = generation,
                    ["runtimeSessionId"] = deferred.RuntimeSessionId,
                    ["processId"] = deferred.ProcessId,
                    ["pathLength"] = deferred.Path.Length,
                    ["contentOmitted"] = true
                });
        }

        private void ReconcileDeferredResetPromptObservation()
        {
            DeferredResetPromptObservation? deferred;
            lock (_deferredResetPromptSync)
            {
                deferred = _deferredResetPromptObservation;
                _deferredResetPromptObservation = null;
            }

            if (deferred is null)
            {
                return;
            }

            var runtime = _runtimeSessionCoordinator?.Snapshot;
            var identityMatches = Volatile.Read(ref _resetConsoleInProgress) == 0 &&
                deferred.Generation == _liveConsoleService.CurrentSessionGeneration &&
                deferred.Generation == Volatile.Read(ref _currentTerminalGeneration) &&
                deferred.ProcessId == _liveConsoleService.ProcessId &&
                _liveConsoleService.IsSessionRunning &&
                _liveConsoleService.IsInputWritable &&
                (runtime is null
                    ? deferred.RuntimeSessionId == Guid.Empty
                    : runtime.SessionId == deferred.RuntimeSessionId &&
                      runtime.Generation == deferred.RuntimeGeneration &&
                      runtime.ProcessId == deferred.ProcessId &&
                      _runtimeSessionCoordinator!.IsCurrent(runtime.SessionId, runtime.Generation));

            if (!identityMatches)
            {
                DeveloperDiagnostics.LogDecision(
                    "Terminal",
                    "ResetPromptReadinessReconciliation",
                    "Deferred replacement prompt was discarded because its session identity is no longer current and writable.",
                    "SessionIdentityChanged",
                    new Dictionary<string, object?>
                    {
                        ["promptGeneration"] = deferred.Generation,
                        ["backendGeneration"] = _liveConsoleService.CurrentSessionGeneration,
                        ["runtimeGeneration"] = runtime?.Generation,
                        ["processId"] = deferred.ProcessId,
                        ["currentProcessId"] = _liveConsoleService.ProcessId,
                        ["sessionRunning"] = _liveConsoleService.IsSessionRunning,
                        ["inputWritable"] = _liveConsoleService.IsInputWritable,
                        ["contentOmitted"] = true
                    });
                return;
            }

            var stateBefore = _interactiveTerminalCoordinator.State;
            var accepted = ApplyTerminalPromptReadyObservation(deferred.Generation, deferred.Path);
            DeveloperDiagnostics.LogDecision(
                "Terminal",
                "ResetPromptReadinessReconciliation",
                accepted
                    ? "Deferred replacement prompt was accepted after Reset completed."
                    : "Deferred replacement prompt did not pass the existing prompt-admission checks.",
                accepted ? "Accepted" : "PromptAdmissionRejected",
                new Dictionary<string, object?>
                {
                    ["promptGeneration"] = deferred.Generation,
                    ["stateBefore"] = stateBefore.ToString(),
                    ["stateAfter"] = _interactiveTerminalCoordinator.State.ToString(),
                    ["pathLength"] = deferred.Path.Length,
                    ["contentOmitted"] = true
                });
        }

        private void ClearDeferredResetPromptObservation(int generation, bool keepMatchingGeneration)
        {
            var cleared = false;
            lock (_deferredResetPromptSync)
            {
                if (_deferredResetPromptObservation is { } pending &&
                    (keepMatchingGeneration
                        ? pending.Generation < generation
                        : pending.Generation <= generation))
                {
                    _deferredResetPromptObservation = null;
                    cleared = true;
                }
            }

            if (cleared)
            {
                DeveloperDiagnostics.LogInfo("Terminal", "Deferred reset prompt was cleared because its terminal generation was replaced or stopped.", new Dictionary<string, object?>
                {
                    ["terminalGeneration"] = generation,
                    ["keepMatchingGeneration"] = keepMatchingGeneration,
                    ["contentOmitted"] = true
                });
            }
        }

        private void ClearDeferredResetPromptObservation()
        {
            var cleared = false;
            lock (_deferredResetPromptSync)
            {
                cleared = _deferredResetPromptObservation is not null;
                _deferredResetPromptObservation = null;
            }

            if (cleared)
            {
                DeveloperDiagnostics.LogInfo("Terminal", "Deferred reset prompt was cleared because recovery restarted or the terminal session terminated.", new Dictionary<string, object?>
                {
                    ["contentOmitted"] = true
                });
            }
        }

        private void OnTerminalCommandCompleted(int generation)
        {
            // Fired on a thread-pool thread by LiveConsoleService when the sentinel token
            // is detected in terminal output.  Marshal to the UI thread before touching
            // UI-bound state.
            if (!CanApplyTerminalCommandCompletion(generation))
            {
                DeveloperDiagnostics.LogDecision(
                    "Terminal",
                    "TerminalCommandCompletionIgnored",
                    "Uncorrelated terminal completion did not mutate editor/debugger-owned or lifecycle-protected state.",
                    "OwnerOrLifecycleGuard",
                    new Dictionary<string, object?>
                    {
                        ["terminalGeneration"] = generation,
                        ["runtimeState"] = _runtimeSessionCoordinator?.Snapshot.State.ToString(),
                        ["lifecyclePhase"] = _runtimeSessionCoordinator?.Snapshot.LifecyclePhase.ToString(),
                        ["editorOwnerActive"] = _activeCoordinatorExecutionRequestId.HasValue ||
                                                _activeStructuredExecutionRequestId.HasValue ||
                                                _executionCoordinator?.ActiveExecution is not null ||
                                                _runtimeSessionCoordinator?.Snapshot.State is PowerShellRuntimeSessionState.Executing or PowerShellRuntimeSessionState.Debugging ||
                                                IsDebugSessionActive,
                        ["contentOmitted"] = true
                    });
                return;
            }

            PostToUi(() =>
            {
                // Recheck at mutation time; a lease may have been acquired after the
                // thread-pool completion callback was first observed.
                if (!CanApplyTerminalCommandCompletion(generation)) return;
                IsExecutionRunning = false;
                RefreshCommandStates();
                UpdateConsoleSessionPresentation();
                _interactiveTerminalCoordinator.TryReplaceGeneration(
                    generation,
                    InteractiveTerminalState.InteractiveIdleAtPrompt,
                    "Unowned interactive terminal command completed.");
                _terminalOutputMultiplexer.TryReplaceInteractiveGeneration(
                    generation,
                    InteractiveTerminalState.InteractiveIdleAtPrompt,
                    "Unowned interactive terminal command completed.");

                RequestTerminalInteractiveStateNormalization("CommandCompleted");
                if (Volatile.Read(ref _resetConsoleInProgress) == 0)
                    RequestTerminalFocusAfterExecutionCompletion();
            });
        }

        private void OnSessionTerminated()
        {
            ClearDeferredResetPromptObservation();
            ClearDeferredStructuredPromptObservation("TerminalSessionTerminated");
            _interactiveTerminalCoordinator.SetState(
                InteractiveTerminalState.Unavailable,
                "Interactive terminal session terminated.");
            _terminalOutputMultiplexer.SetInteractiveState(
                InteractiveTerminalState.Unavailable,
                "Interactive terminal session terminated.");
            // The pwsh.exe process exited unexpectedly or the user/script called exit.
            // Ensure Run/Reset recover even if the helper sentinel was never echoed.
            var runtimeToRestart = EffectiveRuntimeInfo;
            PostToUi(() =>
            {
                ResetRemoteSessionState();
                var hadExecutionState = IsExecutionRunning;
                var hadStopState = IsStopInProgress;
                var editorOwnerActive = _activeCoordinatorExecutionRequestId.HasValue ||
                                        _activeStructuredExecutionRequestId.HasValue ||
                                        _executionCoordinator?.ActiveExecution is not null ||
                                        _runtimeSessionCoordinator?.Snapshot.State is PowerShellRuntimeSessionState.Executing or PowerShellRuntimeSessionState.Debugging ||
                                        IsDebugSessionActive;

                // The terminal can terminate while an editor/debugger request still
                // owns its completion path. Keep that state until the owner releases it.
                if (!editorOwnerActive)
                    IsExecutionRunning = false;
                IsStopInProgress = false;

                StatusText = runtimeToRestart is null
                    ? "PowerShell terminal exited. Use Refresh Runtimes or Reset Console to start a new session."
                    : "PowerShell terminal exited; restarting the embedded session...";
                AppendApplicationActivityFragmentCore(
                    runtimeToRestart is null
                        ? "PowerShell terminal exited. No selected runtime was available for automatic restart."
                        : "PowerShell terminal exited, likely because a script or command ended the session. ScriptDesk is restarting the embedded PowerShell terminal."
                    + Environment.NewLine);
                AppLogger.Info(
                    "Console",
                    $"PowerShell terminal session termination observed by ViewModel. EditorOwnerActive={editorOwnerActive}, ClearedExecutionState={!editorOwnerActive}, HadExecutionState={hadExecutionState}, HadStopState={hadStopState}, SessionRunning={_liveConsoleService.IsSessionRunning}, CommandInProgress={_liveConsoleService.IsCommandInProgress}.");

                RefreshCommandStates();
                UpdateConsoleSessionPresentation();
            });

            if (Volatile.Read(ref _resetConsoleInProgress) == 0)
            {
                RequestTerminalFocusAfterExecutionCompletion();
            }

            if (runtimeToRestart is not null && Volatile.Read(ref _resetConsoleInProgress) == 0)
            {
                _ = RestartConsoleAfterUnexpectedTerminationAsync(runtimeToRestart);
            }
        }

        private async Task RestartConsoleAfterUnexpectedTerminationAsync(PowerShellRuntimeInfo runtime)
        {
            var recoveryDecision = _terminalRecoveryCircuitBreaker.TryBeginAutomaticRestart();
            if (!recoveryDecision.IsAllowed)
            {
                PostToUi(() =>
                {
                    IsExecutionRunning = false;
                    IsStopInProgress = false;
                    StatusText = "PowerShell terminal unavailable. Automatic recovery paused; use Reset Console to retry.";
                    if (recoveryDecision.ShouldNotifyUnavailable)
                    {
                        AppendApplicationActivityFragmentCore(
                            "PowerShell terminal exited repeatedly. Automatic recovery is paused so the app stays usable. Use Reset Console to retry the embedded terminal."
                            + Environment.NewLine);
                    }

                    RefreshCommandStates();
                    UpdateConsoleSessionPresentation();
                });
                AppLogger.Warning(
                    "Console",
                    $"Automatic terminal recovery paused after repeated session exits. Attempts={recoveryDecision.AttemptCount}, MaxAttempts={recoveryDecision.MaxAttempts}, Runtime={runtime.DisplayName}.");
                DeveloperDiagnostics.LogWarning(
                    "Terminal",
                    "Automatic terminal recovery was paused after repeated session exits.",
                    new Dictionary<string, object?>
                    {
                        ["attemptCount"] = recoveryDecision.AttemptCount,
                        ["maxAttempts"] = recoveryDecision.MaxAttempts,
                        ["runtime"] = runtime.DisplayName,
                        ["runtimePath"] = runtime.ExecutablePath,
                        ["blockReason"] = recoveryDecision.BlockReason
                    });
                return;
            }

            if (!await _consoleRecoveryGate.WaitAsync(0).ConfigureAwait(false))
            {
                PostToUi(() =>
                {
                    StatusText = "PowerShell terminal exited; waiting for the current recovery operation";
                    RefreshCommandStates();
                });
                AppLogger.Info("Console", "Automatic terminal restart after process exit was skipped because another recovery operation is active.");
                return;
            }

            var recoverySucceeded = false;
            try
            {
                ClearDeferredResetPromptObservation();
                Interlocked.Exchange(ref _resetConsoleInProgress, 1);
                PostToUi(() => IsStopInProgress = true);

                if (recoveryDecision.Backoff > TimeSpan.Zero)
                {
                    AppLogger.Info(
                        "Console",
                        $"Delaying automatic terminal restart after process exit. Attempt={recoveryDecision.AttemptCount}, MaxAttempts={recoveryDecision.MaxAttempts}, BackoffMs={recoveryDecision.Backoff.TotalMilliseconds}.");
                    await Task.Delay(recoveryDecision.Backoff).ConfigureAwait(false);
                }

                AppLogger.Info("Console", $"Automatically restarting PowerShell terminal after process exit using {runtime.DisplayName}. Attempt={recoveryDecision.AttemptCount}, MaxAttempts={recoveryDecision.MaxAttempts}.");
                DeveloperDiagnostics.LogStateTransition(
                    "Terminal",
                    "AutoRestartAfterProcessExit",
                    "Terminated",
                    "RestartingSession",
                    "PowerShell terminal process exited; automatic owned-session restart started.",
                    new Dictionary<string, object?>
                    {
                        ["runtime"] = runtime.DisplayName,
                        ["runtimePath"] = runtime.ExecutablePath,
                        ["attemptCount"] = recoveryDecision.AttemptCount,
                        ["maxAttempts"] = recoveryDecision.MaxAttempts,
                        ["backoffMilliseconds"] = recoveryDecision.Backoff.TotalMilliseconds
                    });

                await EnsureConsoleSessionAsync(runtime, forceRestart: false, logOperation: true).ConfigureAwait(false);
                recoverySucceeded = true;

                DeveloperDiagnostics.LogStateTransition(
                    "Terminal",
                    "AutoRestartAfterProcessExit",
                    "RestartingSession",
                    "Running",
                    "PowerShell terminal process exit recovery completed with a replacement session.",
                    new Dictionary<string, object?>
                    {
                        ["runtime"] = runtime.DisplayName,
                        ["runtimePath"] = runtime.ExecutablePath
                    });
            }
            catch (Exception ex)
            {
                AppLogger.Error("Console", "Automatic terminal restart after process exit failed.", ex);
                DeveloperDiagnostics.LogException(
                    "Terminal",
                    ex,
                    "Automatic terminal restart after process exit failed.",
                    new Dictionary<string, object?>
                    {
                        ["runtime"] = runtime.DisplayName,
                        ["runtimePath"] = runtime.ExecutablePath
                    });

                PostToUi(() =>
                {
                    IsExecutionRunning = false;
                    IsStopInProgress = false;
                    StatusText = "PowerShell terminal exited; automatic restart failed";
                    AppendApplicationActivityFragmentCore(
                        $"PowerShell terminal exited and automatic restart failed: {ex.Message}{Environment.NewLine}");
                    RefreshCommandStates();
                    UpdateConsoleSessionPresentation();
                });
            }
            finally
            {
                // Clear the recovery gate before queuing UI presentation work so
                // an immediate subsequent process exit starts a fresh recovery.
                Interlocked.Exchange(ref _resetConsoleInProgress, 0);
                _consoleRecoveryGate.Release();
                PostToUi(() =>
                {
                    if (recoverySucceeded && _liveConsoleService.IsSessionRunning)
                    {
                        IsExecutionRunning = false;
                        StatusText = $"PowerShell terminal restarted with {runtime.DisplayName}";
                        AppendApplicationActivityFragmentCore(
                            $"PowerShell terminal restarted with {runtime.DisplayName}. You can run scripts again."
                            + Environment.NewLine);
                        UpdateConsoleSessionPresentation();
                    }

                    IsStopInProgress = false;
                    ReconcileDeferredResetPromptObservation();
                    RefreshCommandStates();
                });
            }
        }

        private void RequestTerminalFocusAfterReset(int generation, string source)
        {
            if (!_preparedTerminalFocusIntent.IsRequested)
            {
                return;
            }

            var readiness = _terminalFocusRestoreReadinessSink?.Invoke() ??
                new TerminalFocusRestoreReadiness(
                    RendererReady: false,
                    ConsoleVisible: false,
                    ApplicationActive: false,
                    ModalDialogOpen: false);
            var decision = _terminalFocusRestorePolicy.TryBeginFocusAttempt(generation, readiness);
            DeveloperDiagnostics.LogDecision(
                "Terminal",
                "ResetConsoleFocusRestore",
                "Evaluated one-time focus restoration for the replacement terminal.",
                decision.ToString(),
                new Dictionary<string, object?>
                {
                    ["source"] = source,
                    ["generation"] = generation,
                    ["rendererReady"] = readiness.RendererReady,
                    ["consoleVisible"] = readiness.ConsoleVisible,
                    ["applicationActive"] = readiness.ApplicationActive,
                    ["modalDialogOpen"] = readiness.ModalDialogOpen
                });

            if (decision == TerminalFocusRestoreDecision.Restore)
            {
                AppLogger.Info("Terminal", $"Starting verified terminal focus restoration after Reset Console. Generation={generation}, Source={source}.");
                _ = RestoreTerminalFocusAfterResetAsync(generation, source);
                return;
            }

            if (decision is TerminalFocusRestoreDecision.WaitingForReplacementGeneration or
                TerminalFocusRestoreDecision.RendererNotReady or
                TerminalFocusRestoreDecision.StaleGeneration)
            {
                return;
            }

            _preparedTerminalFocusIntent = TerminalFocusRestoreIntent.None;
            AppLogger.Info("Terminal", $"Skipped Reset Console terminal focus restoration. Decision={decision}, Generation={generation}, Source={source}.");
        }

        private async Task RestoreTerminalFocusAfterResetAsync(int generation, string source)
        {
            var restoreFocus = _restoreTerminalFocusSink;
            if (restoreFocus is null)
            {
                _focusTerminalSink?.Invoke();
                _terminalFocusRestorePolicy.CompleteFocusAttempt(generation, succeeded: true);
                _preparedTerminalFocusIntent = TerminalFocusRestoreIntent.None;
                return;
            }

            try
            {
                var result = await restoreFocus(generation, CancellationToken.None).ConfigureAwait(false);
                var retryAllowed = _terminalFocusRestorePolicy.CompleteFocusAttempt(generation, result.Succeeded);
                LogTerminalFocusRestoreResult(generation, source, attempt: 1, result, retryAllowed);
                if (result.Succeeded)
                {
                    _preparedTerminalFocusIntent = TerminalFocusRestoreIntent.None;
                    return;
                }

                if (!retryAllowed)
                {
                    CancelPendingTerminalFocusRestore("BrowserFocusVerificationFailed");
                    return;
                }

                // The first focus operation already ran at the host input priority. Yielding
                // once lets WebView2 apply that activation before the bounded same-generation retry.
                await Task.Yield();
                var readiness = _terminalFocusRestoreReadinessSink?.Invoke();
                var retryDecision = readiness is null
                    ? TerminalFocusRestoreDecision.NoPendingIntent
                    : _terminalFocusRestorePolicy.TryBeginFocusAttempt(generation, readiness.Value);
                if (retryDecision != TerminalFocusRestoreDecision.Restore)
                {
                    AppLogger.Info("Terminal", $"Skipped retrying Reset Console focus restoration. Decision={retryDecision}, Generation={generation}.");
                    return;
                }

                var retryResult = await restoreFocus(generation, CancellationToken.None).ConfigureAwait(false);
                _terminalFocusRestorePolicy.CompleteFocusAttempt(generation, retryResult.Succeeded);
                LogTerminalFocusRestoreResult(generation, source, attempt: 2, retryResult, retryAllowed: false);
                if (retryResult.Succeeded)
                {
                    _preparedTerminalFocusIntent = TerminalFocusRestoreIntent.None;
                }
                else
                {
                    CancelPendingTerminalFocusRestore("BrowserFocusVerificationFailedAfterRetry");
                }
            }
            catch (Exception ex)
            {
                _terminalFocusRestorePolicy.CompleteFocusAttempt(generation, succeeded: false);
                DeveloperDiagnostics.LogException(
                    "Terminal",
                    ex,
                    "Verified Reset Console terminal focus restoration failed.",
                    new Dictionary<string, object?> { ["generation"] = generation, ["source"] = source });
                CancelPendingTerminalFocusRestore("BrowserFocusException");
            }
        }

        private static void LogTerminalFocusRestoreResult(
            int generation,
            string source,
            int attempt,
            TerminalFocusRestoreResult result,
            bool retryAllowed)
        {
            DeveloperDiagnostics.LogDecision(
                "Terminal",
                "ResetConsoleFocusRestore",
                "Verified WPF, WebView2, and xterm focus result.",
                result.Succeeded ? "Succeeded" : "Failed",
                new Dictionary<string, object?>
                {
                    ["generation"] = generation,
                    ["source"] = source,
                    ["attempt"] = attempt,
                    ["wpfHostFocused"] = result.WpfHostFocused,
                    ["webViewFocused"] = result.WebViewFocused,
                    ["browserFocusCommandExecuted"] = result.BrowserFocusCommandExecuted,
                    ["xtermInputActive"] = result.XtermInputActive,
                    ["activeElement"] = result.ActiveElement,
                    ["failureReason"] = result.FailureReason,
                    ["retryAllowed"] = retryAllowed
                });
        }

        private void CancelPendingTerminalFocusRestore(string reason)
        {
            if (!_terminalFocusRestorePolicy.Cancel())
            {
                return;
            }

            _preparedTerminalFocusIntent = TerminalFocusRestoreIntent.None;
            AppLogger.Info("Terminal", $"Canceled pending Reset Console terminal focus restoration. Reason={reason}.");
            DeveloperDiagnostics.LogDecision(
                "Terminal",
                "ResetConsoleFocusIntent",
                "Canceled pending terminal focus restoration.",
                reason);
        }

        /// <summary>
        /// Repaints xterm's cursor layer after a completed or interrupted command without
        /// moving keyboard focus away from the editor. The delayed repeats cover the final
        /// ConPTY prompt/output chunk reaching WebView2 after the lifecycle event.
        /// </summary>
        private void RequestTerminalInteractiveStateNormalization(string source)
        {
            var normalizeTerminal = _normalizeTerminalInteractiveStateSink;
            if (normalizeTerminal is null)
            {
                return;
            }

            PostToUi(normalizeTerminal);

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(75).ConfigureAwait(false);
                    PostToUi(normalizeTerminal);

                    await Task.Delay(175).ConfigureAwait(false);
                    PostToUi(normalizeTerminal);
                }
                catch (Exception ex)
                {
                    AppLogger.Debug("Console", $"Deferred terminal interactive-state normalization failed. Source={source}, Reason={ex.Message}");
                }
            });
        }

        /// <summary>
        /// Restores keyboard focus/caret visibility after an editor-launched command completes.
        /// The ConPTY process can return to a prompt before the WebView/xterm focus layer has
        /// processed the final output chunk, so a single immediate focus request can be lost.
        /// A short staggered refocus sequence keeps the dispatch path unchanged while making
        /// the completed prompt visibly ready for typing.
        /// </summary>
        private void RequestTerminalFocusAfterExecutionCompletion()
        {
            var focusTerminal = _focusTerminalSink;
            if (focusTerminal is null)
            {
                return;
            }

            PostToUi(focusTerminal);

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(75).ConfigureAwait(false);
                    PostToUi(focusTerminal);

                    await Task.Delay(175).ConfigureAwait(false);
                    PostToUi(focusTerminal);
                }
                catch (Exception ex)
                {
                    AppLogger.Debug("Console", $"Deferred terminal focus restoration failed after execution completion. Reason={ex.Message}");
                }
            });
        }

        // -------------------------------------------------------------------------
        // Execution progress timer helpers (4C)
        // -------------------------------------------------------------------------

        private void StartProgressTimer()
        {
            _executionStopwatch = System.Diagnostics.Stopwatch.StartNew();
            ExecutionProgressText = "Running 0s";

            _progressTimer?.Stop();
            _progressTimer?.Dispose();
            var timer = new System.Timers.Timer(1000) { AutoReset = true };
            timer.Elapsed += (_, _) =>
            {
                var elapsed = _executionStopwatch?.Elapsed ?? TimeSpan.Zero;
                PostToUi(() =>
                {
                    if (IsExecutionRunning && _executionStopwatch is not null)
                        ExecutionProgressText = $"Running {(int)elapsed.TotalSeconds}s";
                });
            };
            timer.Start();
            _progressTimer = timer;
        }

        private void StopProgressTimer()
        {
            _executionStopwatch?.Stop();
            _progressTimer?.Stop();
            _progressTimer?.Dispose();
            _progressTimer = null;
            _executionStopwatch = null;
        }

        private void ShowCompletedExecutionDuration(TimeSpan duration)
        {
            if (duration < TimeSpan.Zero) return;
            ExecutionProgressText = duration.TotalMinutes >= 1
                ? $"Execution: {(int)duration.TotalMinutes}m {duration.Seconds:D2}s"
                : $"Execution: {duration.TotalSeconds:0.00}s";
        }

        // -------------------------------------------------------------------------
        // Command history helpers (4A)
        // -------------------------------------------------------------------------

        private void AddToCommandHistory(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                return;
            }

            // Remove duplicate (case-sensitive) then prepend, capped at 200 entries.
            _commandHistory.RemoveAll(h => string.Equals(h, command, StringComparison.Ordinal));
            _commandHistory.Insert(0, command);
            if (_commandHistory.Count > 200)
            {
                _commandHistory.RemoveAt(_commandHistory.Count - 1);
            }

            _commandHistoryIndex = -1;
        }

        private void AppendExecutionOutput(ExecutionOutputRecord record)
        {
            var text = record.Text ?? string.Empty;
            if (record.StreamKind != ExecutionOutputStreamKind.Lifecycle)
            {
                return;
            }

            TerminalCriticalTrace.LogStage(
                "MainWindowViewModel.AppendExecutionOutput.LifecyclePost",
                new Dictionary<string, object?>
                {
                    ["streamKind"] = record.StreamKind.ToString(),
                    ["messageLength"] = text.Length,
                    ["isTerminalReaderFailureStatus"] = text.Contains("Terminal reader stopped unexpectedly:", StringComparison.Ordinal),
                    ["contentOmitted"] = true
                });
            PostToUi(() =>
            {
                TerminalCriticalTrace.LogStage(
                    "MainWindowViewModel.AppendExecutionOutput.UiBegin",
                    new Dictionary<string, object?>
                    {
                        ["streamKind"] = record.StreamKind.ToString(),
                        ["messageLength"] = text.Length,
                        ["isTerminalReaderFailureStatus"] = text.Contains("Terminal reader stopped unexpectedly:", StringComparison.Ordinal),
                        ["contentOmitted"] = true
                    });
                if (record.StreamKind == ExecutionOutputStreamKind.Lifecycle &&
                    string.Equals(text, "__PSSTUDIO_CLEAR_TERMINAL__", StringComparison.Ordinal))
                {
                    // Delegate to the terminal control if wired; otherwise clear the
                    // fallback TerminalDisplayText buffer.
                    if (_clearTerminalSink is not null)
                        _clearTerminalSink();
                    else
                        TerminalDisplayText = string.Empty;
                    return;
                }

                if (record.StreamKind == ExecutionOutputStreamKind.Lifecycle)
                {
                    AppLogger.Info("Console", text);

                    if (ShouldSurfaceLifecycleMessageToUser(text))
                    {
                        TerminalCriticalTrace.LogStage(
                            "MainWindowViewModel.AppendExecutionOutput.StatusText",
                            new Dictionary<string, object?>
                            {
                                ["messageLength"] = text.Length,
                                ["isTerminalReaderFailureStatus"] = text.Contains("Terminal reader stopped unexpectedly:", StringComparison.Ordinal),
                                ["contentOmitted"] = true
                            });
                        StatusText = text;
                        AppendApplicationActivityFragmentCore(
                            $"{ApplicationBranding.PublicName}: {text}{Environment.NewLine}");
                        DeveloperDiagnostics.LogDecision(
                            "Console",
                            "LifecycleMessageRouting",
                            "Non-routine terminal lifecycle information was routed outside xterm.js.",
                            "StatusBarAndActivityPane",
                            new Dictionary<string, object?>
                            {
                                ["messageLength"] = record.Text?.Length ?? 0,
                                ["terminalNotificationEnabled"] = false
                            });
                    }

                    // Refresh session state on lifecycle events only (session start, stop,
                    // exit).  Calling this on every stdout chunk would raise CanExecuteChanged
                    // on five commands for each line of terminal output — far too expensive.
                    UpdateConsoleSessionPresentation();
                }
                // Non-lifecycle stdout is published through the authoritative bounded PSES
                // terminal ingress and does not enter lifecycle status projection.
            });
        }

        private static bool ShouldSurfaceLifecycleMessageToUser(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            var message = text.Trim();

            // Routine startup/status events are logged but should not appear in the
            // visible terminal. A normal PowerShell console starts with PowerShell's
            // own banner/prompt/output, not app-host lifecycle chatter.
            if (message.StartsWith("ConPTY terminal session started", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Non-routine lifecycle events should remain visible because they directly
            // affect the user's interactive session.
            return message.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("fallback", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("exited", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("stopped unexpectedly", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("restarted", StringComparison.OrdinalIgnoreCase) ||
                   message.StartsWith("Running script", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("still running", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("no console output", StringComparison.OrdinalIgnoreCase);
        }

        private void AppendOutputLine(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            PostToUi(() => AppendApplicationActivityFragmentCore(text + Environment.NewLine));
        }

        public void AppendDebugOutput(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal)
                                 .Replace("\r", "\n", StringComparison.Ordinal);

            foreach (var line in normalized.Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                AppendDebuggerOutputFragment($"[debug] {line.TrimEnd()}{Environment.NewLine}");
            }
        }

        public void ClearDebugOutput()
        {
            PostToUi(() => DebuggerOutputText = string.Empty);
        }

        private void AppendApplicationActivityFragmentCore(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            const int maxBufferLength = 500000;
            var next = _applicationActivityText + text;
            if (next.Length > maxBufferLength)
                next = next[^maxBufferLength..];
            ApplicationActivityText = next;
        }

        private void AppendDebuggerOutputFragment(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            PostToUi(() =>
            {
                const int maxBufferLength = 500000;
                var next = _debuggerOutputText + text;
                if (next.Length > maxBufferLength)
                    next = next[^maxBufferLength..];
                DebuggerOutputText = next;
            });
        }

        private void PostToUi(Action action)
        {
            if (_uiSynchronizationContext is null)
            {
                action();
                return;
            }

            _uiSynchronizationContext.Post(_ => action(), null);
        }

        private void OnCoordinatorExecutionEvent(EditorExecutionEvent executionEvent)
        {
            if (executionEvent.Kind is EditorExecutionEventKind.Accepted or
                EditorExecutionEventKind.Started or
                EditorExecutionEventKind.Completed or
                EditorExecutionEventKind.Cancelled or
                EditorExecutionEventKind.Failed or
                EditorExecutionEventKind.Rejected)
            {
                PostToUi(RefreshCommandStates);
            }
        }

        private void OnCoordinatorActiveExecutionChanged()
        {
            PostToUi(RefreshCommandStates);
        }

        private Task PostToUiAsync(Action action)
        {
            if (_uiSynchronizationContext is null)
            {
                action();
                return Task.CompletedTask;
            }

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _uiSynchronizationContext.Post(_ =>
            {
                try
                {
                    action();
                    completion.SetResult();
                }
                catch (Exception ex)
                {
                    completion.SetException(ex);
                }
            }, null);
            return completion.Task;
        }

        private void PublishExeExportProgress(ExeExportProgressUpdate update)
        {
            if (update is null)
            {
                return;
            }

            void Publish()
            {
                ExeExportProgressChanged?.Invoke(this, update);
                DeveloperDiagnostics.LogStateTransition(
                    "ExeExport",
                    "ExportProgress",
                    string.Empty,
                    update.Stage,
                    update.StatusMessage,
                    new Dictionary<string, object?>
                    {
                        ["isCompleted"] = update.IsCompleted,
                        ["succeeded"] = update.Succeeded,
                        ["destinationFileName"] = Path.GetFileName(update.OutputExecutablePath)
                    });
            }

            if (_uiSynchronizationContext is not null && SynchronizationContext.Current != _uiSynchronizationContext)
            {
                _uiSynchronizationContext.Post(_ => Publish(), null);
                return;
            }

            Publish();
        }

        private static string CreateExportActivityDetailPreview(string detailedLog)
        {
            const int maximumLength = 12000;
            if (detailedLog.Length <= maximumLength)
            {
                return detailedLog;
            }

            return $"{detailedLog[..maximumLength]}{Environment.NewLine}[Export detail output was truncated. See the application log for the complete diagnostic output.]";
        }

        private bool CanRunScript()
        {
            var hasSelectedTab = SelectedTab is not null;
            var hasRuntime = SelectedRuntimeItem is not null || _preferredRuntimeItem is not null;
            var admissionFacts = GetEditorExecutionAdmissionFacts();
            var canStartEditorExecution = EditorExecutionAdmissionPolicy.CanStart(
                admissionFacts.InteractiveState,
                admissionFacts);
            var canRun = hasSelectedTab &&
                         SelectedTab!.IsPowerShellDocument &&
                         hasRuntime &&
                         !IsExecutionRunning &&
                         _executionCoordinator?.ActiveExecution is null &&
                         !_liveConsoleService.IsCommandInProgress &&
                         canStartEditorExecution &&
                         !IsStopInProgress &&
                         !IsRuntimeDiscoveryInProgress &&
                         !IsDebugSessionActive;

            return canRun;
        }

        private EditorExecutionAdmissionFacts GetEditorExecutionAdmissionFacts()
        {
            var runtime = _runtimeSessionCoordinator?.Snapshot;
            var runtimeIdentityCurrent = runtime is null ||
                (runtime.SessionId != Guid.Empty &&
                 _runtimeSessionCoordinator!.IsCurrent(runtime.SessionId, runtime.Generation) &&
                 runtime.ProcessId.HasValue && runtime.ProcessId == _liveConsoleService.ProcessId);
            return new EditorExecutionAdmissionFacts(
                InteractiveState: _interactiveTerminalCoordinator.Snapshot.State,
                SessionRunning: _liveConsoleService.IsSessionRunning,
                TransportWritable: _liveConsoleService.IsInputWritable && (runtime?.InputWritable ?? true),
                RuntimeIdentityCurrent: runtimeIdentityCurrent,
                RuntimeState: runtime?.State,
                LifecyclePhase: runtime?.LifecyclePhase,
                EditorExecutionRunning: Volatile.Read(ref _remoteClearInProgress) != 0 ||
                                        _activeCoordinatorExecutionRequestId.HasValue ||
                                        _activeStructuredExecutionRequestId.HasValue ||
                                        _executionCoordinator?.ActiveExecution is not null ||
                                        runtime?.State is PowerShellRuntimeSessionState.Executing or PowerShellRuntimeSessionState.Debugging,
                StopInProgress: IsStopInProgress,
                DebugSessionActive: IsDebugSessionActive);
        }

        private bool CanApplyTerminalCommandCompletion(int generation)
        {
            var facts = GetEditorExecutionAdmissionFacts();
            var hasEditorOwner = _activeCoordinatorExecutionRequestId.HasValue ||
                                 _activeStructuredExecutionRequestId.HasValue ||
                                 _activeInternalTerminalCommandRequestId.HasValue ||
                                 _executionCoordinator?.ActiveExecution is not null ||
                                 _runtimeSessionCoordinator?.Snapshot.State is PowerShellRuntimeSessionState.Executing or PowerShellRuntimeSessionState.Debugging ||
                                 IsDebugSessionActive;
            return generation == Volatile.Read(ref _currentTerminalGeneration) &&
                   Volatile.Read(ref _resetConsoleInProgress) == 0 &&
                   _interactiveTerminalCoordinator.Snapshot.Generation == generation &&
                   EditorExecutionAdmissionPolicy.CanApplyInteractiveCommandCompletion(
                       callbackMatchesCurrentTerminalSession:
                           _liveConsoleService.IsSessionRunning &&
                           _liveConsoleService.IsInputWritable &&
                           generation == _liveConsoleService.CurrentSessionGeneration &&
                           (_runtimeSessionCoordinator is null ||
                            (_runtimeSessionCoordinator.IsCurrent(_runtimeSessionCoordinator.Snapshot.SessionId,
                                _runtimeSessionCoordinator.Snapshot.Generation) &&
                             _runtimeSessionCoordinator.Snapshot.ProcessId == _liveConsoleService.ProcessId)),
                        hasEditorOwner,
                       facts);
        }

        private bool TryBindCurrentTerminalGeneration(int generation)
        {
            if (generation != _liveConsoleService.CurrentSessionGeneration) return false;
            while (true)
            {
                var current = Volatile.Read(ref _currentTerminalGeneration);
                if (generation < current) return false;
                if (generation == current || Interlocked.CompareExchange(ref _currentTerminalGeneration, generation, current) == current)
                    return true;
            }
        }

        private string? GetRunDisabledReason(bool runSelection = false)
        {
            if (CanRunScript())
            {
                return null;
            }

            var terminalState = _interactiveTerminalCoordinator.State;
            if (terminalState == InteractiveTerminalState.InteractiveInputEditing)
            {
                return runSelection
                    ? "Unavailable while a command is being edited in the Console. Press Ctrl+C to cancel the console input and enable Run Selection."
                    : "Unavailable while a command is being edited in the Console. Press Ctrl+C to cancel the console input and enable Run.";
            }

            if (terminalState != InteractiveTerminalState.InteractiveIdleAtPrompt)
            {
                return EditorExecutionAdmissionPolicy.ExplainRejection(terminalState);
            }

            if (SelectedTab is null)
            {
                return runSelection ? "Run Selection is unavailable because no editor document is active." : "Run is unavailable because no editor document is active.";
            }

            if (!SelectedTab.IsPowerShellDocument)
            {
                return runSelection
                    ? "Run Selection is unavailable for non-PowerShell text documents."
                    : "Run is unavailable for non-PowerShell text documents.";
            }

            if (_preferredRuntimeItem is null && SelectedRuntimeItem is null)
            {
                return "Run is unavailable because no PowerShell 7 runtime is available.";
            }

            if (IsDebugSessionActive)
            {
                return "Editor execution is unavailable while a debug session is active.";
            }

            if (_runtimeSessionCoordinator is { } runtimeCoordinator)
            {
                var runtime = runtimeCoordinator.Snapshot;
                if (!runtimeCoordinator.IsCurrent(runtime.SessionId, runtime.Generation))
                    return "Editor execution is unavailable because the PowerShell input route is not current or writable. Use Reset Console.";
            }

            if (IsExecutionRunning || _executionCoordinator?.ActiveExecution is not null || _liveConsoleService.IsCommandInProgress)
            {
                return "Editor execution is unavailable while another command is running.";
            }

            if (IsStopInProgress)
            {
                return "Editor execution is unavailable while the terminal is stopping.";
            }

            if (IsRuntimeDiscoveryInProgress)
            {
                return "Editor execution is unavailable while PowerShell runtime discovery is in progress.";
            }

            return runSelection
                ? "Run Selection is unavailable in the current application state."
                : "Run is unavailable in the current application state.";
        }

        private void OnInteractiveTerminalStateChanged(object? sender, EventArgs e)
        {
            PostToUi(() =>
            {
                RefreshCommandStates();
                NotifyRemoteAvailability();
                OnPropertyChanged(nameof(RunDisabledReason));
                OnPropertyChanged(nameof(RunSelectionDisabledReason));
                OnPropertyChanged(nameof(IsConsoleInputActive));
                OnPropertyChanged(nameof(ConsoleInputStatusText));
            });
        }

        private bool CanExportAsExe()
        {
            return SelectedTab is { IsRemoteOwned: false } &&
                   !IsExecutionRunning &&
                   !IsStopInProgress &&
                   !IsRuntimeDiscoveryInProgress &&
                   !_isExeExportInProgress;
        }

        private bool CanPublishRestApi()
        {
            return SelectedTab is { IsRemoteOwned: false } &&
                   !IsExecutionRunning &&
                   !IsStopInProgress &&
                   !IsRuntimeDiscoveryInProgress &&
                   !_isRestApiWizardOpen;
        }

        private bool CanStopScript()
        {
            var activeCoordinatorExecution = _executionCoordinator?.ActiveExecution;
            var coordinatorCanInterrupt = activeCoordinatorExecution is not null &&
                                           (activeCoordinatorExecution.Capabilities.SupportsTerminalInterrupt ||
                                            activeCoordinatorExecution.Capabilities.SupportsCancellation);

            return (coordinatorCanInterrupt ||
                    (_activeStructuredExecutionRequestId.HasValue && _structuredExecutionCancellation is not null) ||
                    IsExecutionRunning ||
                    (_liveConsoleService.IsSessionRunning && (_liveConsoleService.IsCommandInProgress ||
                        _interactiveTerminalCoordinator.State is InteractiveTerminalState.InteractiveInputEditing or InteractiveTerminalState.InteractiveCommandRunning))) &&
                   (!IsStopInProgress || Volatile.Read(ref _resetConsoleInProgress) != 0) &&
                   !IsRuntimeDiscoveryInProgress;
        }

        private bool CanRefreshRuntimes()
        {
            return !IsRuntimeDiscoveryInProgress && !IsExecutionRunning && !IsStopInProgress;
        }

        private bool CanExecuteConsoleCommand()
        {
            return !IsExecutionRunning &&
                   !_liveConsoleService.IsCommandInProgress &&
                   !IsStopInProgress &&
                   !IsRuntimeDiscoveryInProgress &&
                   !string.IsNullOrWhiteSpace(ConsoleCommandText) &&
                   (SelectedRuntimeItem is not null || _preferredRuntimeItem is not null);
        }

        private bool CanRestartConsole()
        {
            return !IsStopInProgress &&
                   !IsRuntimeDiscoveryInProgress &&
                   (SelectedRuntimeItem is not null || _preferredRuntimeItem is not null);
        }

        public void RefreshCommandStates()
        {
            NotifyRemoteAvailability();
            _closeAllTabsCommand.RaiseCanExecuteChanged();
            _runCommand.RaiseCanExecuteChanged();
            _stopCommand.RaiseCanExecuteChanged();
            _refreshRuntimesCommand.RaiseCanExecuteChanged();
            _sendConsoleCommand.RaiseCanExecuteChanged();
            _restartConsoleCommand.RaiseCanExecuteChanged();
            (ClearConsoleCommand as RelayCommand)?.RaiseCanExecuteChanged();
            _exportAsExeCommand.RaiseCanExecuteChanged();
            _publishRestApiCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(IsRunAvailable));
            OnPropertyChanged(nameof(RunDisabledReason));
            OnPropertyChanged(nameof(RunSelectionDisabledReason));
            OnPropertyChanged(nameof(IsConsoleInputActive));
            OnPropertyChanged(nameof(ConsoleInputStatusText));
            LogRunAvailabilityIfChanged();
        }

        private void LogRunAvailabilityIfChanged()
        {
            if (!DeveloperDiagnostics.IsEnabled)
            {
                return;
            }

            var tab = SelectedTab;
            var terminal = _interactiveTerminalCoordinator.Snapshot;
            var activeExecution = _executionCoordinator?.ActiveExecution;
            var available = CanRunScript();
            var signature = string.Join('|',
                available,
                terminal.Generation,
                terminal.State,
                tab?.GetHashCode(),
                tab?.IsPowerShellDocument,
                tab?.IsDirty,
                SelectedRuntimeItem is not null || _preferredRuntimeItem is not null,
                IsExecutionRunning,
                _liveConsoleService.IsCommandInProgress,
                IsStopInProgress,
                IsRuntimeDiscoveryInProgress,
                IsDebugSessionActive,
                activeExecution?.RequestId,
                _activeCoordinatorExecutionRequestId,
                _activeStructuredExecutionRequestId,
                _activeInternalTerminalCommandRequestId,
                _runtimeSessionCoordinator?.Snapshot.State,
                _runtimeSessionCoordinator?.Snapshot.LifecyclePhase,
                _runtimeSessionCoordinator?.Snapshot.Generation,
                _liveConsoleService.IsSessionRunning,
                _liveConsoleService.IsInputWritable,
                CanStopScript());
            if (signature == _lastRunAvailabilityDiagnosticSignature)
            {
                return;
            }

            _lastRunAvailabilityDiagnosticSignature = signature;
            DeveloperDiagnostics.LogDecision(
                "Execution",
                "RunCommandAvailability",
                "Editor Run and Run Selection availability changed.",
                available ? "Available" : "Unavailable",
                new Dictionary<string, object?>
                {
                    ["disabledReason"] = available ? null : GetRunDisabledReason(),
                    ["hasSelectedTab"] = tab is not null,
                    ["isPowerShellDocument"] = tab?.IsPowerShellDocument,
                    ["isSavedDocument"] = tab?.FilePath is not null,
                    ["isDirty"] = tab?.IsDirty,
                    ["hasRuntime"] = SelectedRuntimeItem is not null || _preferredRuntimeItem is not null,
                    ["terminalState"] = terminal.State.ToString(),
                    ["terminalGeneration"] = terminal.Generation,
                    ["sessionRunning"] = _liveConsoleService.IsSessionRunning,
                    ["inputWritable"] = _liveConsoleService.IsInputWritable,
                    ["backendCommandInProgress"] = _liveConsoleService.IsCommandInProgress,
                    ["isExecutionRunning"] = IsExecutionRunning,
                    ["isStopInProgress"] = IsStopInProgress,
                    ["isRuntimeDiscoveryInProgress"] = IsRuntimeDiscoveryInProgress,
                    ["isDebugSessionActive"] = IsDebugSessionActive,
                    ["interruptEnabled"] = CanStopScript(),
                    ["runEligibilityFailedConditions"] = GetRunEligibilityFailureSummary(),
                    ["activeCoordinatorRequestId"] = _activeCoordinatorExecutionRequestId,
                    ["activeStructuredRequestId"] = _activeStructuredExecutionRequestId,
                    ["activeTerminalCommandRequestId"] = _activeInternalTerminalCommandRequestId,
                    ["runtimeState"] = _runtimeSessionCoordinator?.Snapshot.State.ToString(),
                    ["runtimeLifecyclePhase"] = _runtimeSessionCoordinator?.Snapshot.LifecyclePhase.ToString(),
                    ["processId"] = _liveConsoleService.ProcessId,
                    ["activeExecutionId"] = activeExecution?.RequestId,
                    ["activeExecutionGeneration"] = activeExecution?.SessionGeneration,
                    ["contentOmitted"] = true
                });
        }

        private void LogRunRequestRejected()
        {
            if (!DeveloperDiagnostics.IsEnabled) return;
            var terminal = _interactiveTerminalCoordinator.Snapshot;
            var runtime = _runtimeSessionCoordinator?.Snapshot;
            var activeExecution = _executionCoordinator?.ActiveExecution;
            DeveloperDiagnostics.LogDecision("Execution", "RunFileRequestRejected", "Run File request was rejected by current command eligibility.", "Rejected", new Dictionary<string, object?>
            {
                ["terminalGeneration"] = terminal.Generation,
                ["terminalState"] = terminal.State.ToString(),
                ["activeCoordinatorRequestId"] = _activeCoordinatorExecutionRequestId,
                ["activeStructuredRequestId"] = _activeStructuredExecutionRequestId,
                ["activeTerminalCommandRequestId"] = _activeInternalTerminalCommandRequestId,
                ["coordinatorRequestId"] = activeExecution?.RequestId,
                ["executionRunning"] = IsExecutionRunning,
                ["backendCommandInProgress"] = _liveConsoleService.IsCommandInProgress,
                ["sessionRunning"] = _liveConsoleService.IsSessionRunning,
                ["inputWritable"] = _liveConsoleService.IsInputWritable,
                ["runtimeGeneration"] = runtime?.Generation,
                ["runtimeState"] = runtime?.State.ToString(),
                ["stopInProgress"] = IsStopInProgress,
                ["debugSessionActive"] = IsDebugSessionActive,
                ["disabledReason"] = StatusText,
                ["contentOmitted"] = true
            });
        }

        private string GetRunEligibilityFailureSummary()
        {
            var facts = GetEditorExecutionAdmissionFacts();
            var failed = new List<string>();
            if (SelectedTab is null) failed.Add("NoSelectedTab");
            else if (!SelectedTab.IsPowerShellDocument) failed.Add("NotPowerShellDocument");
            if (SelectedRuntimeItem is null && _preferredRuntimeItem is null) failed.Add("RuntimeUnavailable");
            if (IsExecutionRunning) failed.Add("EditorExecutionFlagActive");
            if (_activeCoordinatorExecutionRequestId.HasValue || _activeStructuredExecutionRequestId.HasValue || _executionCoordinator?.ActiveExecution is not null)
                failed.Add("ExecutionOwnershipActive");
            if (_liveConsoleService.IsCommandInProgress) failed.Add("BackendCommandInProgress");
            if (facts.InteractiveState != InteractiveTerminalState.InteractiveIdleAtPrompt) failed.Add("TerminalNotIdleAtPrompt");
            if (!facts.SessionRunning) failed.Add("SessionNotRunning");
            if (!facts.TransportWritable) failed.Add("TransportNotWritable");
            if (!facts.RuntimeIdentityCurrent) failed.Add("RuntimeIdentityNotCurrent");
            if (facts.RuntimeState is not (null or PowerShellRuntimeSessionState.Ready) || facts.LifecyclePhase is not (null or PowerShellRuntimeLifecyclePhase.Stable)) failed.Add("RuntimeNotReadyOrStable");
            if (IsStopInProgress) failed.Add("StopInProgress");
            if (IsRuntimeDiscoveryInProgress) failed.Add("RuntimeDiscoveryInProgress");
            if (IsDebugSessionActive) failed.Add("DebugSessionActive");
            return string.Join(",", failed);
        }

        private static string GetApplicationVersionText()
        {
            var entryAssembly = Assembly.GetEntryAssembly();
            var informationalVersion = entryAssembly?
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion;

            var displayVersion = NormalizeApplicationVersionForDisplay(informationalVersion);
            if (!string.IsNullOrWhiteSpace(displayVersion))
            {
                return $"v{displayVersion}";
            }

            var fileVersion = entryAssembly?
                .GetCustomAttribute<AssemblyFileVersionAttribute>()?
                .Version;

            displayVersion = NormalizeApplicationVersionForDisplay(fileVersion);
            if (!string.IsNullOrWhiteSpace(displayVersion))
            {
                return $"v{displayVersion}";
            }

            var version = entryAssembly?.GetName().Version;
            if (version is null)
            {
                return "v0.0.0";
            }

            var major = Math.Max(version.Major, 0);
            var minor = Math.Max(version.Minor, 0);
            var patch = Math.Max(version.Build, 0);
            return $"v{major}.{minor}.{patch}";
        }

        private static string NormalizeApplicationVersionForDisplay(string? versionText)
        {
            if (string.IsNullOrWhiteSpace(versionText))
            {
                return string.Empty;
            }

            var trimmed = versionText.Trim();
            var metadataStartIndex = trimmed.IndexOfAny(new[] { '+', '-', ' ' });
            if (metadataStartIndex >= 0)
            {
                trimmed = trimmed[..metadataStartIndex];
            }

            if (trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[1..];
            }

            var versionParts = trimmed.Split('.');
            var displayParts = new List<string>(capacity: 3);

            foreach (var part in versionParts)
            {
                if (displayParts.Count == 3)
                {
                    break;
                }

                if (!int.TryParse(part.Trim(), out var numericPart))
                {
                    break;
                }

                displayParts.Add(Math.Max(numericPart, 0).ToString());
            }

            if (displayParts.Count == 0)
            {
                return string.Empty;
            }

            while (displayParts.Count < 3)
            {
                displayParts.Add("0");
            }

            return string.Join(".", displayParts);
        }

        private sealed class PendingRecoveryWrite
        {
            private int _saveClaimed;

            public PendingRecoveryWrite(PendingRecoverySnapshot snapshot, object? persistenceGate = null)
            {
                Snapshot = snapshot;
                PersistenceGate = persistenceGate ?? new object();
            }

            public PendingRecoverySnapshot Snapshot { get; }

            public System.Timers.Timer? Timer { get; set; }

            public object PersistenceGate { get; }

            public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public bool TryClaimSave()
                => Interlocked.CompareExchange(ref _saveClaimed, 1, 0) == 0;
        }

        private sealed record PendingRecoverySnapshot(
            string RecoveryId,
            string? OriginalFilePath,
            string DisplayName,
            IEditorTextSnapshot TextSnapshot,
            DateTime SnapshotUtc,
            DateTime? LastKnownFileWriteTimeUtc,
            long? LastKnownFileLength,
            string? LastKnownFileContentSha256,
            bool IsUntitled,
            RemoteDocumentIdentity? RemoteDocument,
            string? RemoteContentHash,
            int RemoteEncodingCodePage,
            bool RemoteEncodingPreamble)
        {
            public DocumentRecoverySnapshot ToRecoverySnapshot()
                => new(
                    RecoveryId,
                    OriginalFilePath,
                    DisplayName,
                    TextSnapshot.MaterializeText(),
                    SnapshotUtc,
                    LastKnownFileWriteTimeUtc,
                    LastKnownFileLength,
                    LastKnownFileContentSha256,
                    IsUntitled,
                    RemoteDocument, RemoteContentHash, RemoteEncodingCodePage, RemoteEncodingPreamble);
        }

        private sealed class NoOpDocumentRecoveryService : IDocumentRecoveryService
        {
            public string RecoveryStorageDirectory => string.Empty;

            public TimeSpan RecoveryWriteDelay => TimeSpan.FromSeconds(2);

            public IReadOnlyList<DocumentRecoveryCandidate> GetRecoverableDocuments()
                => Array.Empty<DocumentRecoveryCandidate>();

            public bool SaveSnapshot(DocumentRecoverySnapshot snapshot) => false;

            public bool DiscardRecovery(string recoveryId) => false;
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            if (_uiSynchronizationContext is not null &&
                Environment.CurrentManagedThreadId != _uiThreadId)
            {
                StartupLifecycleTrace.Write("MainWindowViewModel.PropertyChanged", "MARSHAL", $"viewModelId={GetHashCode():X8}; property={propertyName}; currentContext={SynchronizationContext.Current?.GetType().Name ?? "(null)"}; targetContext={_uiSynchronizationContext.GetType().Name}");
                var args = new PropertyChangedEventArgs(propertyName);
                _uiSynchronizationContext.Post(_ =>
                {
                    StartupLifecycleTrace.Write("MainWindowViewModel.PropertyChanged", "RAISE", $"viewModelId={GetHashCode():X8}; property={propertyName}");
                    PropertyChanged?.Invoke(this, args);
                }, null);
                return;
            }

            StartupLifecycleTrace.Write("MainWindowViewModel.PropertyChanged", "RAISE", $"viewModelId={GetHashCode():X8}; property={propertyName}");
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
