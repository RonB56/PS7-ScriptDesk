using System.Text.Json;
using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.PowerShell.Services;

public sealed partial class PsesOwnedInteractiveSessionService
{
    private static readonly JsonSerializerOptions FilesystemJson = new(JsonSerializerDefaults.Web);

    public event Action? AvailabilityChanged;

    public async Task<FilesystemResult> ExecuteAsync(PsesExecutionTargetInfo target, FilesystemRequest request,
        CancellationToken cancellationToken)
    {
        if (!target.IsVerified || target.RunspaceInstanceId == Guid.Empty || target != CurrentExecutionTarget)
            throw new InvalidOperationException("The filesystem target is unavailable or stale.");
        if (!await _structuredExecutionGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The console is busy.");
        var admitted = false;
        try
        {
            var client = _editorBridgeClient;
            var generation = SessionGeneration;
            lock (_syncRoot)
            {
                if (client is null || !IsSessionRunning || !IsInputWritable || _commandInProgress ||
                    _shutdownRequested || _sessionFaulted || target != CurrentExecutionTarget)
                    throw new InvalidOperationException("The console is not ready for filesystem operations.");
                _commandInProgress = true;
                admitted = true;
            }
            PublishFilesystemAvailabilityChanged();
            var bridgeGeneration = _runtimeGeneration ?? generation;
            var readiness = await client!.GetExecutionReadinessAsync(bridgeGeneration, cancellationToken).ConfigureAwait(false);
            var observed = client.CurrentExecutionTarget;
            if (!readiness.IsReady || observed.RunspaceInstanceId != target.RunspaceInstanceId ||
                observed.Generation != target.Generation || target != CurrentExecutionTarget)
                throw new InvalidOperationException("The filesystem target changed before admission.");
            var json = JsonSerializer.Serialize(request with { }, FilesystemJson);
            if (json.Length > 3000000) throw new InvalidOperationException("Filesystem request exceeds the transfer limit.");
            var result = await client.ExecuteFilesystemAsync(Guid.NewGuid(), bridgeGeneration, json, cancellationToken,
                new EditorExecutionTarget(target.RunspaceInstanceId, target.Generation))
                .ConfigureAwait(false);
            if (target != CurrentExecutionTarget || client.CurrentExecutionTarget.RunspaceInstanceId != target.RunspaceInstanceId ||
                client.CurrentExecutionTarget.Generation != target.Generation)
                throw new InvalidOperationException("The filesystem target changed. The operation outcome could not be confirmed.");
            if (result.Status != BridgeExecutionStatus.Completed || result.FilesystemResult is null)
            {
                string errorKind = string.IsNullOrEmpty(result.Error)
                    ? "None"
                    : result.Error.Length <= 64 && result.Error.All(static character =>
                        char.IsLetterOrDigit(character) || character is '.' or '+' or '_')
                        ? result.Error
                        : "BridgeMessage";
                DeveloperDiagnostics.LogWarning("PSESFilesystem",
                    "A native filesystem operation did not complete in the authenticated PSES bridge.",
                    new Dictionary<string, object?>
                    {
                        ["status"] = result.Status.ToString(),
                        ["errorKind"] = errorKind,
                        ["filesystemResultPresent"] = result.FilesystemResult is not null,
                        ["contentOmitted"] = true
                    });
                var detail = errorKind switch
                {
                    "NativePrincipalNotFound" => "The selected Linux user or group does not exist on the remote system.",
                    "NativePrincipalLookupUnsupported" => "Name lookup is unavailable on the remote system. Enter a numeric UID or GID.",
                    "NativeAclRead" => "The native ACL could not be retrieved from the remote file.",
                    "NativeAclReadBackRetrieval" => "The ACL change ran, but native read-back failed. Refresh Properties before editing again.",
                    "NativeAclReadBack" => "Native read-back did not confirm the requested ACL entry.",
                    _ => $"The filesystem operation failed or could not be confirmed ({result.Status}, {errorKind})."
                };
                throw new IOException(detail);
            }
            return JsonSerializer.Deserialize<FilesystemResult>(result.FilesystemResult, FilesystemJson)
                ?? throw new InvalidDataException("Invalid filesystem response.");
        }
        finally
        {
            if (admitted) lock (_syncRoot) _commandInProgress = false;
            _structuredExecutionGate.Release();
            if (admitted) PublishFilesystemAvailabilityChanged();
        }
    }

    private void PublishFilesystemAvailabilityChanged()
    {
        var handlers = AvailabilityChanged;
        if (handlers is null) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try { handler(); }
            catch (Exception exception)
            {
                DeveloperDiagnostics.LogWarning("PSES", "A filesystem availability observer failed.",
                    new Dictionary<string, object?> { ["exceptionType"] = exception.GetType().Name });
            }
        }
    }
}
