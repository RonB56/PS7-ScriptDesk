using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Application.Utilities;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.PowerShell.Services;

public sealed class ApiLocalTestHostService : IApiLocalTestHostService
{
    private const int DefaultReadinessTimeoutSeconds = 30;
    private const int MaximumRetainedLogLines = 200;
    private const int MaximumRetainedLogCharacters = 64 * 1024;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _processOwnershipSync = new();
    private readonly IApiProjectGenerator _projectGenerator;
    private readonly HttpClient _httpClient;
    private readonly ApiLocalTestLogBuffer _logs = new(MaximumRetainedLogLines, MaximumRetainedLogCharacters);
    private readonly object _disposeSync = new();
    private Process? _process;
    private string? _localTestWorkspaceDirectory;
    private Task? _disposeTask;
    private bool _stopRequested;
    private bool _processStarted;
    private volatile bool _disposed;
    private ApiLocalTestHostStatus _status = new();

    public ApiLocalTestHostService()
        : this(new ApiProjectGenerator(), new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }))
    {
    }

    internal ApiLocalTestHostService(IApiProjectGenerator projectGenerator, HttpClient httpClient)
    {
        _projectGenerator = projectGenerator ?? throw new ArgumentNullException(nameof(projectGenerator));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    public event EventHandler<ApiLocalTestHostStatus>? StatusChanged;

    public ApiLocalTestHostStatus CurrentStatus => _status;

    public async Task<ApiLocalTestHostStartResult> StartAsync(
        ApiLocalTestHostRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_process is not null && IsOwnedProcessRunning(_process))
            {
                var duplicateStatus = Snapshot(
                    ApiLocalTestHostState.Running,
                    "A local API test host is already running.",
                    _status.BaseUrl,
                    _status.OpenApiUrl,
                    _status.SwaggerUrl,
                    _status.ProjectDirectory,
                    _process.Id);
                return ApiLocalTestHostStartResult.Failure(
                    "A local API test host is already running.",
                    "Stop or restart the existing local API test host before starting another one.",
                    duplicateStatus);
            }

            CleanupExitedProcessUnderGate();
            _logs.Clear();
            var operationId = $"ApiLocalTest-{Guid.NewGuid():N}";
            var stopwatch = Stopwatch.StartNew();
            using var scope = DeveloperDiagnostics.BeginScope(operationId: operationId);
            DeveloperDiagnostics.LogOperationStart(
                "ApiLocalTestHost",
                "Start",
                "Starting local API test host.",
                operationId,
                new Dictionary<string, object?>
                {
                    ["sourceFileName"] = Path.GetFileName(request.SourceScriptPath),
                    ["requestedPort"] = request.Port
                });

            try
            {
                SetStatus(ApiLocalTestHostState.Generating, "Generating local API project.");
                var projectDirectory = ResolveProjectDirectory();
                _localTestWorkspaceDirectory = projectDirectory;
                var readinessToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                var startupTimeout = request.ReadinessTimeout is { } configuredTimeout && configuredTimeout > TimeSpan.Zero
                    ? configuredTimeout
                    : TimeSpan.FromSeconds(DefaultReadinessTimeoutSeconds);
                using var startupCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                startupCancellation.CancelAfter(startupTimeout);
                var projectName = string.IsNullOrWhiteSpace(request.ProjectName) ? "LocalPowerShellApi" : request.ProjectName!;
                var generation = await _projectGenerator.GenerateAsync(
                    new ApiProjectGenerationRequest(
                        request.SourceScriptPath,
                        request.Configuration,
                        projectDirectory,
                        projectName,
                        request.OverwriteExistingGeneratedProject),
                    startupCancellation.Token).ConfigureAwait(false);

                if (!generation.Succeeded)
                {
                    CleanupOwnedLocalTestWorkspace();
                    var failed = Snapshot(ApiLocalTestHostState.Failed, generation.SummaryMessage, projectDirectory: projectDirectory);
                    DeveloperDiagnostics.LogWarning(
                        "ApiLocalTestHost",
                        "Local API project generation failed.",
                        new Dictionary<string, object?>
                        {
                            ["operationId"] = operationId,
                            ["errorCount"] = generation.ValidationErrors.Count
                        });
                    SetStatus(failed);
                    return ApiLocalTestHostStartResult.Failure(generation.SummaryMessage, generation.DetailedLog, failed);
                }

                SetStatus(ApiLocalTestHostState.Preparing, "Preparing local API host process.", projectDirectory: generation.DestinationDirectory);
                var hostExecutablePath = ResolveHostExecutablePath(request.HostExecutablePath);
                var port = request.Port ?? GetFreeLoopbackPort();
                var baseUrl = new Uri($"http://127.0.0.1:{port}");
                var openApiUrl = new Uri(baseUrl, "/openapi/v1.json");
                var swaggerUrl = ShouldExposeSwaggerUi(request.Configuration)
                    ? new Uri(baseUrl, "/swagger")
                    : null;

                SetStatus(
                    ApiLocalTestHostState.Starting,
                    "Starting local API host process.",
                    baseUrl,
                    openApiUrl,
                    swaggerUrl,
                    generation.DestinationDirectory);

                var process = CreateProcess(hostExecutablePath, generation.DestinationDirectory, port, readinessToken);
                lock (_processOwnershipSync)
                {
                    _stopRequested = false;
                    _process = process;
                }
                AttachProcessHandlers(process, operationId);
                if (!process.Start())
                {
                    throw new InvalidOperationException("The local API host process could not be started.");
                }
                _processStarted = true;

                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                SetStatus(
                    ApiLocalTestHostState.Starting,
                    "Waiting for local API readiness.",
                    baseUrl,
                    openApiUrl,
                    swaggerUrl,
                    generation.DestinationDirectory,
                    process.Id);

                var ready = await WaitForReadinessAsync(
                    process,
                    new Uri(baseUrl, "/healthz"),
                    readinessToken,
                    startupCancellation.Token).ConfigureAwait(false);
                if (!ready)
                {
                    var failed = Snapshot(
                        ApiLocalTestHostState.Failed,
                        "The local API did not become ready before the timeout.",
                        baseUrl,
                        openApiUrl,
                        swaggerUrl,
                        generation.DestinationDirectory,
                        IsOwnedProcessRunning(process) ? SafeProcessId(process) : null,
                        SafeExitCode(process));
                    SetStatus(failed);
                    var stopped = await StopProcessUnderGateAsync(process, CancellationToken.None).ConfigureAwait(false);
                    if (!stopped)
                    {
                        failed = Snapshot(
                            ApiLocalTestHostState.Stopping,
                            "The local API failed readiness and its process is still owned by ScriptDesk.",
                            baseUrl,
                            openApiUrl,
                            swaggerUrl,
                            generation.DestinationDirectory,
                            SafeProcessId(process));
                        SetStatus(failed);
                    }
                    return ApiLocalTestHostStartResult.Failure(
                        "The local API did not become ready before the timeout.",
                        string.Join(Environment.NewLine, _logs.Snapshot()),
                        failed);
                }

                if (!TryGetHasExited(process, out var processExited) || processExited)
                {
                    var failedAfterReadiness = Snapshot(
                        ApiLocalTestHostState.Exited,
                        "The local API host exited while readiness was being verified.",
                        baseUrl,
                        openApiUrl,
                        swaggerUrl,
                        generation.DestinationDirectory,
                        null,
                        SafeExitCode(process));
                    SetStatus(failedAfterReadiness);
                    await StopProcessUnderGateAsync(process, CancellationToken.None).ConfigureAwait(false);
                    return ApiLocalTestHostStartResult.Failure(
                        failedAfterReadiness.StatusMessage,
                        string.Join(Environment.NewLine, _logs.Snapshot()),
                        failedAfterReadiness);
                }

                var running = Snapshot(
                    ApiLocalTestHostState.Running,
                    "Local API test host is running.",
                    baseUrl,
                    openApiUrl,
                    swaggerUrl,
                    generation.DestinationDirectory,
                    process.Id);
                SetStatus(running);
                stopwatch.Stop();
                DeveloperDiagnostics.LogOperationStop(
                    "ApiLocalTestHost",
                    "Start",
                    "Local API test host started.",
                    stopwatch.ElapsedMilliseconds,
                    new Dictionary<string, object?>
                    {
                        ["operationId"] = operationId,
                        ["port"] = port,
                        ["processId"] = process.Id
                    });

                return ApiLocalTestHostStartResult.Success(running, $"Local API is ready at {baseUrl}");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                DeveloperDiagnostics.LogWarning(
                    "ApiLocalTestHost",
                    "Local API test host startup was canceled.",
                    new Dictionary<string, object?> { ["operationId"] = operationId });
                var process = _process;
                var workspace = _localTestWorkspaceDirectory;
                var stopped = await StopProcessUnderGateAsync(process, CancellationToken.None).ConfigureAwait(false);
                var canceled = Snapshot(
                    stopped ? ApiLocalTestHostState.NotRunning : ApiLocalTestHostState.Stopping,
                    stopped ? "Local API test host startup was canceled." : "Startup was canceled; the child process is still owned and stopping.",
                    projectDirectory: workspace,
                    processId: stopped ? null : SafeProcessId(process),
                    exitCode: SafeExitCode(process));
                SetStatus(canceled);
                throw;
            }
            catch (OperationCanceledException)
            {
                var process = _process;
                var workspace = _localTestWorkspaceDirectory;
                var stopped = await StopProcessUnderGateAsync(process, CancellationToken.None).ConfigureAwait(false);
                var timedOut = Snapshot(
                    stopped ? ApiLocalTestHostState.Failed : ApiLocalTestHostState.Stopping,
                    stopped ? "The local API host exceeded its startup deadline." : "The startup deadline expired and the child process is still owned and stopping.",
                    projectDirectory: workspace,
                    processId: stopped ? null : SafeProcessId(process),
                    exitCode: SafeExitCode(process));
                SetStatus(timedOut);
                return ApiLocalTestHostStartResult.Failure(timedOut.StatusMessage, string.Join(Environment.NewLine, _logs.Snapshot()), timedOut);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                DeveloperDiagnostics.LogException(
                    "ApiLocalTestHost",
                    exception,
                    "Local API test host startup failed.",
                    new Dictionary<string, object?> { ["operationId"] = operationId });
                var process = _process;
                var workspace = _localTestWorkspaceDirectory;
                var stopped = await StopProcessUnderGateAsync(process, CancellationToken.None).ConfigureAwait(false);
                var failed = Snapshot(
                    stopped ? ApiLocalTestHostState.Failed : ApiLocalTestHostState.Stopping,
                    stopped ? exception.Message : "Startup failed and the child process is still owned and stopping.",
                    projectDirectory: workspace,
                    processId: stopped ? null : SafeProcessId(process),
                    exitCode: SafeExitCode(process));
                SetStatus(failed);
                return ApiLocalTestHostStartResult.Failure(
                    "Local API test host startup failed.",
                    exception.Message,
                    failed);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ApiLocalTestHostStartResult> RestartAsync(
        ApiLocalTestHostRequest request,
        CancellationToken cancellationToken = default)
    {
        var stopped = await StopAsync(cancellationToken).ConfigureAwait(false);
        if (stopped.State != ApiLocalTestHostState.NotRunning)
        {
            return ApiLocalTestHostStartResult.Failure(
                "The existing local API host still owns a process.",
                "The host cannot restart until shutdown is verified.",
                stopped);
        }
        return await StartAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ApiLocalTestHostStatus> StopAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            SetStatus(ApiLocalTestHostState.Stopping, "Stopping local API test host.");
            var process = _process;
            var verifiedStopped = await StopProcessUnderGateAsync(process, cancellationToken).ConfigureAwait(false);
            var stopped = Snapshot(
                verifiedStopped ? ApiLocalTestHostState.NotRunning : ApiLocalTestHostState.Stopping,
                verifiedStopped ? "Local API test host is not running." : "The child process is still owned; another host cannot start yet.",
                processId: verifiedStopped ? null : SafeProcessId(process));
            SetStatus(stopped);
            if (verifiedStopped)
            {
                DeveloperDiagnostics.LogInfo("ApiLocalTestHost", "Local API test host stopped.");
            }
            else
            {
                DeveloperDiagnostics.LogWarning("ApiLocalTestHost", "Local API test host remains owned because process termination was not verified.");
            }
            return stopped;
        }
        finally
        {
            _gate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeSync)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            if (_disposeTask is { IsCompleted: false } existing)
            {
                return new ValueTask(existing);
            }

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposeTask = completion.Task;
            _ = CompleteDisposalAsync(completion);
            return new ValueTask(completion.Task);
        }
    }

    private async Task CompleteDisposalAsync(TaskCompletionSource completion)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                completion.TrySetResult();
                return;
            }

            var process = _process;
            if (!await StopProcessUnderGateAsync(process, CancellationToken.None).ConfigureAwait(false))
            {
                SetStatus(Snapshot(
                    ApiLocalTestHostState.Stopping,
                    "Local API host disposal is incomplete because the child process is still owned.",
                    _status.BaseUrl,
                    _status.OpenApiUrl,
                    _status.SwaggerUrl,
                    _status.ProjectDirectory,
                    SafeProcessId(process),
                    SafeExitCode(process)));
                throw new InvalidOperationException("Local API host disposal could not verify child-process termination. The process remains owned and may be stopped or disposal retried.");
            }

            _httpClient.Dispose();
            _disposed = true;
            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> WaitForReadinessAsync(
        Process process,
        Uri readinessUri,
        string readinessToken,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryGetHasExited(process, out var hasExited) || hasExited)
            {
                return false;
            }

            try
            {
                using var response = await _httpClient.GetAsync(readinessUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                var responseUri = response.RequestMessage?.RequestUri;
                if (response.IsSuccessStatusCode && responseUri is not null &&
                    responseUri.Scheme == readinessUri.Scheme &&
                    string.Equals(responseUri.Host, readinessUri.Host, StringComparison.OrdinalIgnoreCase) &&
                    responseUri.Port == readinessUri.Port &&
                    response.Content.Headers.ContentLength is not > 4096)
                {
                    var body = await ReadBoundedReadinessBodyAsync(response.Content, cancellationToken).ConfigureAwait(false);
                    using var document = System.Text.Json.JsonDocument.Parse(body);
                    if (document.RootElement.TryGetProperty("token", out var token) &&
                        string.Equals(token.GetString(), readinessToken, StringComparison.Ordinal) &&
                        TryGetHasExited(process, out hasExited) && !hasExited)
                    {
                        return true;
                    }
                }
            }
            catch (HttpRequestException)
            {
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return false;
    }

    private static Process CreateProcess(string executablePath, string projectDirectory, int port, string readinessToken)
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                WorkingDirectory = Path.GetDirectoryName(executablePath) ?? projectDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            },
            EnableRaisingEvents = true
        };
        process.StartInfo.ArgumentList.Add("--content-root");
        process.StartInfo.ArgumentList.Add(projectDirectory);
        process.StartInfo.ArgumentList.Add("--config");
        process.StartInfo.ArgumentList.Add(Path.Combine("Config", "api.ps7api.json"));
        process.StartInfo.ArgumentList.Add("--url");
        process.StartInfo.ArgumentList.Add($"http://127.0.0.1:{port}");
        process.StartInfo.ArgumentList.Add("--health-token");
        process.StartInfo.ArgumentList.Add(readinessToken);
        return process;
    }

    private void AttachProcessHandlers(Process process, string operationId)
    {
        process.OutputDataReceived += (_, eventArgs) => AddLog(process, "stdout", eventArgs.Data);
        process.ErrorDataReceived += (_, eventArgs) => AddLog(process, "stderr", eventArgs.Data);
        process.Exited += (_, _) =>
        {
            ApiLocalTestHostStatus status;
            bool stopping;
            int? exitCode;
            lock (_processOwnershipSync)
            {
                if (!ReferenceEquals(_process, process))
                {
                    return;
                }

                stopping = _stopRequested;
                exitCode = SafeExitCode(process);
                status = Snapshot(
                    stopping ? ApiLocalTestHostState.NotRunning : ApiLocalTestHostState.Exited,
                    stopping ? "Local API test host termination was observed." : "The local API test host exited unexpectedly.",
                    _status.BaseUrl,
                    _status.OpenApiUrl,
                    _status.SwaggerUrl,
                    _status.ProjectDirectory,
                    null,
                    exitCode);
                _status = status;
            }

            if (!stopping)
            {
                DeveloperDiagnostics.LogWarning(
                    "ApiLocalTestHost",
                    "Local API test host exited unexpectedly.",
                    new Dictionary<string, object?>
                    {
                        ["operationId"] = operationId,
                        ["exitCode"] = exitCode
                    });
            }
            StatusChanged?.Invoke(this, status);
        };
    }

    private async Task<bool> StopProcessUnderGateAsync(Process? process, CancellationToken cancellationToken)
    {
        lock (_processOwnershipSync)
        {
            _stopRequested = true;
        }
        if (process is null)
        {
            lock (_processOwnershipSync)
            {
                _process = null;
            }
            _processStarted = false;
            CleanupOwnedLocalTestWorkspace();
            return true;
        }

        if (!ReferenceEquals(_process, process) || !_processStarted)
        {
            process.Dispose();
            if (ReferenceEquals(_process, process))
            {
                lock (_processOwnershipSync)
                {
                    if (ReferenceEquals(_process, process))
                    {
                        _process = null;
                    }
                }
                _processStarted = false;
            }
            CleanupOwnedLocalTestWorkspace();
            return true;
        }

        try
        {
            if (!TryGetHasExited(process, out var hasExited))
            {
                return false;
            }

            if (!hasExited)
            {
                process.Kill(entireProcessTree: true);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            DeveloperDiagnostics.LogWarning("ApiLocalTestHost", "Local API process shutdown was canceled before exit could be verified.");
        }
        catch (Exception exception)
        {
            DeveloperDiagnostics.LogException(
                "ApiLocalTestHost",
                exception,
                "Local API test host process cleanup failed.");
        }
        if (TryGetHasExited(process, out var exited) && exited)
        {
            process.Dispose();
            lock (_processOwnershipSync)
            {
                if (ReferenceEquals(_process, process))
                {
                    _process = null;
                    _processStarted = false;
                }
            }
            CleanupOwnedLocalTestWorkspace();
            return true;
        }

        return false;
    }

    private void CleanupExitedProcessUnderGate()
    {
        if (_process is null)
        {
            return;
        }

        if (_processStarted && (!TryGetHasExited(_process, out var exited) || !exited))
        {
            return;
        }

        _process.Dispose();
        lock (_processOwnershipSync)
        {
            _process = null;
            _processStarted = false;
        }
        CleanupOwnedLocalTestWorkspace();
    }

    private static string ResolveProjectDirectory()
        => Path.Combine(
            ExternalProcessPathContract.ApplicationDataRoot,
            "Temp",
            "ApiLocalTest",
            Guid.NewGuid().ToString("N"),
            "project");

    private void CleanupOwnedLocalTestWorkspace()
    {
        if (string.IsNullOrWhiteSpace(_localTestWorkspaceDirectory))
        {
            return;
        }

        var workspace = Path.GetFullPath(_localTestWorkspaceDirectory);
        var root = Path.GetFullPath(Path.Combine(ExternalProcessPathContract.ApplicationDataRoot, "Temp", "ApiLocalTest"));
        var relative = Path.GetRelativePath(root, workspace);
        var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (segments.Length != 2 || !Guid.TryParseExact(segments[0], "N", out _) ||
            !string.Equals(segments[1], "project", StringComparison.OrdinalIgnoreCase))
        {
            DeveloperDiagnostics.LogWarning("ApiLocalTestHost", "Local test workspace cleanup was skipped because the path was outside its owned instance folder.");
            return;
        }

        var instanceDirectory = Path.GetDirectoryName(workspace)!;
        if (Directory.Exists(instanceDirectory))
        {
            if (!RecoverableArtifactTransaction.IsSafeDirectoryTree(instanceDirectory))
            {
                DeveloperDiagnostics.LogWarning("ApiLocalTestHost", "Local test workspace cleanup was skipped because the owned instance directory contains an unsafe path.");
                return;
            }

            try
            {
                Directory.Delete(instanceDirectory, recursive: true);
            }
            catch (Exception exception)
            {
                DeveloperDiagnostics.LogException("ApiLocalTestHost", exception, "Owned local test workspace cleanup failed.");
                return;
            }
        }

        _localTestWorkspaceDirectory = null;
    }

    private static int? SafeProcessId(Process? process)
    {
        try { return process is { HasExited: false } ? process.Id : null; }
        catch { return null; }
    }

    private static string ResolveHostExecutablePath(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var fullPath = Path.GetFullPath(explicitPath);
            if (File.Exists(fullPath) && string.Equals(Path.GetExtension(fullPath), ".exe", StringComparison.OrdinalIgnoreCase))
            {
                return fullPath;
            }

            throw new FileNotFoundException("The local API host executable was not found.", Path.GetFileName(explicitPath));
        }

        var runtimeIdentifier = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "win-x64",
            Architecture.Arm64 => "win-arm64",
            _ => string.Empty
        };
        var runtimeDirectory = string.IsNullOrEmpty(runtimeIdentifier)
            ? null
            : new RestApiHostRuntimeLocator().Resolve(runtimeIdentifier);
        var executablePath = runtimeDirectory is null
            ? null
            : Path.Combine(runtimeDirectory, "PS7ScriptDesk.RestApiProofHost.exe");
        if (!string.IsNullOrWhiteSpace(executablePath) && File.Exists(executablePath))
        {
            return executablePath;
        }

        throw new FileNotFoundException("The local API host executable was not found in the current runtime catalog.");
    }

    private static int GetFreeLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static bool ShouldExposeSwaggerUi(ApiPublishConfiguration configuration)
        => configuration.OpenApi.IsEnabled &&
           (configuration.Security.Mode == ApiSecurityMode.LocalTestNoAuthentication &&
            configuration.Security.AllowNoAuthenticationForLocalTest
               ? configuration.OpenApi.EnableSwaggerUiForLocalTest
               : configuration.OpenApi.EnableSwaggerUiForPublishedApi);

    private void AddLog(Process process, string streamName, string? line)
    {
        if (line is null)
        {
            return;
        }

        ApiLocalTestHostStatus status;
        lock (_processOwnershipSync)
        {
            if (!ReferenceEquals(_process, process))
            {
                return;
            }

            _logs.Add($"{streamName}: {line}");
            status = Snapshot(
                _status.State,
                _status.StatusMessage,
                _status.BaseUrl,
                _status.OpenApiUrl,
                _status.SwaggerUrl,
                _status.ProjectDirectory,
                _status.ProcessId,
                _status.ExitCode);
            _status = status;
        }

        StatusChanged?.Invoke(this, status);
    }

    private void SetStatus(
        ApiLocalTestHostState state,
        string message,
        Uri? baseUrl = null,
        Uri? openApiUrl = null,
        Uri? swaggerUrl = null,
        string? projectDirectory = null,
        int? processId = null,
        int? exitCode = null)
        => SetStatus(Snapshot(state, message, baseUrl, openApiUrl, swaggerUrl, projectDirectory, processId, exitCode));

    private void SetStatus(ApiLocalTestHostStatus status)
    {
        lock (_processOwnershipSync)
        {
            _status = status;
        }
        StatusChanged?.Invoke(this, status);
    }

    private ApiLocalTestHostStatus Snapshot(
        ApiLocalTestHostState state,
        string message,
        Uri? baseUrl = null,
        Uri? openApiUrl = null,
        Uri? swaggerUrl = null,
        string? projectDirectory = null,
        int? processId = null,
        int? exitCode = null)
        => new()
        {
            State = state,
            StatusMessage = string.IsNullOrWhiteSpace(message) ? state.ToString() : message,
            BaseUrl = baseUrl,
            OpenApiUrl = openApiUrl,
            SwaggerUrl = swaggerUrl,
            ProjectDirectory = projectDirectory ?? string.Empty,
            ProcessId = processId,
            ExitCode = exitCode,
            Logs = _logs.Snapshot()
        };

    private static int? SafeExitCode(Process? process)
    {
        if (process is null)
        {
            return null;
        }

        try
        {
            return TryGetHasExited(process, out var exited) && exited ? process.ExitCode : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsOwnedProcessRunning(Process process)
        => TryGetHasExited(process, out var hasExited) && !hasExited;

    private static bool TryGetHasExited(Process process, out bool hasExited)
    {
        try
        {
            hasExited = process.HasExited;
            return true;
        }
        catch (ObjectDisposedException)
        {
            hasExited = false;
            return false;
        }
        catch (InvalidOperationException)
        {
            hasExited = true;
            return true;
        }
    }

    private static async Task<string> ReadBoundedReadinessBodyAsync(HttpContent content, CancellationToken cancellationToken)
    {
        const int maximumBytes = 4096;
        await using var source = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var body = new MemoryStream(capacity: maximumBytes);
        var buffer = new byte[1024];
        while (true)
        {
            var remainingWithOverflowProbe = checked(maximumBytes - (int)body.Length + 1);
            var read = await source.ReadAsync(
                buffer.AsMemory(0, Math.Min(buffer.Length, remainingWithOverflowProbe)),
                cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return System.Text.Encoding.UTF8.GetString(body.GetBuffer(), 0, checked((int)body.Length));
            }

            if (body.Length + read > maximumBytes)
            {
                throw new InvalidDataException("The local API readiness response exceeded the 4096-byte limit.");
            }

            body.Write(buffer, 0, read);
        }
    }

}

internal sealed class ApiLocalTestLogBuffer
{
    private const int MaximumLineLength = 2048;
    private readonly int _maximumLines;
    private readonly int _maximumCharacters;
    private readonly Queue<string> _lines = new();
    private readonly object _sync = new();
    private int _characters;

    public ApiLocalTestLogBuffer(int maximumLines, int maximumCharacters)
    {
        _maximumLines = Math.Max(1, maximumLines);
        _maximumCharacters = Math.Max(1, maximumCharacters);
    }

    public void Add(string line)
    {
        var value = line.Length <= MaximumLineLength ? line : line[..MaximumLineLength];
        lock (_sync)
        {
            _lines.Enqueue(value);
            _characters += value.Length;
            while (_lines.Count > _maximumLines || _characters > _maximumCharacters)
            {
                _characters -= _lines.Dequeue().Length;
            }
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _lines.Clear();
            _characters = 0;
        }
    }

    public IReadOnlyList<string> Snapshot()
    {
        lock (_sync)
        {
            return _lines.ToArray();
        }
    }
}
