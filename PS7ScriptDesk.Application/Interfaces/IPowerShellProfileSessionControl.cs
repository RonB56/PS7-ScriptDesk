namespace PS7ScriptDesk.Application.Interfaces;

/// <summary>Profile-specific controls over the authoritative interactive PSES session.</summary>
public interface IPowerShellProfileSessionControl
{
    int CurrentSessionGeneration { get; }

    bool LoadProfilesAtStartup { get; set; }

    bool IsSessionStartupInProgress { get; }

    /// <summary>True only while the owned profile-loading generation can accept native terminal keystrokes before PSES readiness.</summary>
    bool IsProfileStartupInputAvailable { get; }

    event Func<int, string, bool, Task<bool>>? EditorOpenRequested;

    event Action<int, string>? ProfileStartupStatusChanged;

    /// <summary>Stops the current startup and suppresses profile loading for the next session generation.</summary>
    bool CancelStartupAndSuppressProfilesForNextSession();

    Task<string> GetCurrentUserCurrentHostProfilePathAsync(CancellationToken cancellationToken = default);
}
