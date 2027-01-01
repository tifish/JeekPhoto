namespace JeekPhoto.Core;

/// <summary>Reasons that temporarily prevent background automatic update installation and restart.</summary>
public enum AutoUpdateBlockReason
{
    None,
    AutoDownloadDisabled,
    DevBuild,
    BrowserWindowOpen,
    InteractiveWindowOpen,
    Scanning,
    ImageGenerationActive,
    VideoConversionActive,
    ContentIndexingActive,
    FaceProcessingActive,
    SyncActive,
    ClientRequestActive,
    ModelInstallActive,
    CompanionApkSyncActive,
    OfflineDownloadActive,
    VideoPlaybackActive,
}

/// <summary>Snapshot of desktop server window and background activity used to gate idle auto-update.</summary>
public sealed record DesktopAutoUpdateIdleState(
    bool AutoDownloadEnabled = true,
    bool IsDevBuild = false,
    bool BrowserWindowOpen = false,
    bool InteractiveWindowOpen = false,
    bool Scanning = false,
    int ActiveImageWorkers = 0,
    bool VideoConversionActive = false,
    bool ContentIndexingActive = false,
    bool FaceProcessingActive = false,
    bool SyncActive = false,
    bool ClientRequestActive = false,
    bool ModelInstallActive = false,
    bool CompanionApkSyncActive = false);

/// <summary>Snapshot of standalone JeekPhotoViewer window and background activity used to gate idle auto-update.</summary>
public sealed record ViewerAutoUpdateIdleState(
    bool AutoDownloadEnabled = true,
    bool IsDevBuild = false,
    bool BrowserWindowOpen = false,
    bool PairOrDialogWindowOpen = false,
    bool OfflineDownloadActive = false,
    bool VideoPlaybackActive = false);

/// <summary>Evaluation result of whether a staged update can be automatically installed right now.</summary>
public sealed record AutoUpdateIdleDecision(
    bool CanAutoInstall,
    IReadOnlyList<AutoUpdateBlockReason> Reasons)
{
    public static AutoUpdateIdleDecision Ready { get; } = new(true, []);

    public AutoUpdateBlockReason PrimaryReason => Reasons.Count > 0 ? Reasons[0] : AutoUpdateBlockReason.None;
}

/// <summary>
/// Pure policy deciding whether desktop automatic update installation may proceed without
/// disrupting active browsing or in-flight background work.
/// </summary>
public static class AutoUpdateIdlePolicy
{
    public static AutoUpdateIdleDecision EvaluateDesktopServer(DesktopAutoUpdateIdleState state, bool allowDev = false)
    {
        var reasons = new List<AutoUpdateBlockReason>();

        if (!state.AutoDownloadEnabled)
            reasons.Add(AutoUpdateBlockReason.AutoDownloadDisabled);
        if (state.IsDevBuild && !allowDev)
            reasons.Add(AutoUpdateBlockReason.DevBuild);
        if (state.BrowserWindowOpen)
            reasons.Add(AutoUpdateBlockReason.BrowserWindowOpen);
        if (state.InteractiveWindowOpen)
            reasons.Add(AutoUpdateBlockReason.InteractiveWindowOpen);
        if (state.Scanning)
            reasons.Add(AutoUpdateBlockReason.Scanning);
        if (state.ActiveImageWorkers > 0)
            reasons.Add(AutoUpdateBlockReason.ImageGenerationActive);
        if (state.VideoConversionActive)
            reasons.Add(AutoUpdateBlockReason.VideoConversionActive);
        if (state.ContentIndexingActive)
            reasons.Add(AutoUpdateBlockReason.ContentIndexingActive);
        if (state.FaceProcessingActive)
            reasons.Add(AutoUpdateBlockReason.FaceProcessingActive);
        if (state.SyncActive)
            reasons.Add(AutoUpdateBlockReason.SyncActive);
        if (state.ClientRequestActive)
            reasons.Add(AutoUpdateBlockReason.ClientRequestActive);
        if (state.ModelInstallActive)
            reasons.Add(AutoUpdateBlockReason.ModelInstallActive);
        if (state.CompanionApkSyncActive)
            reasons.Add(AutoUpdateBlockReason.CompanionApkSyncActive);

        return reasons.Count == 0
            ? AutoUpdateIdleDecision.Ready
            : new AutoUpdateIdleDecision(false, reasons);
    }

    public static AutoUpdateIdleDecision EvaluateViewer(ViewerAutoUpdateIdleState state, bool allowDev = false)
    {
        var reasons = new List<AutoUpdateBlockReason>();

        if (!state.AutoDownloadEnabled)
            reasons.Add(AutoUpdateBlockReason.AutoDownloadDisabled);
        if (state.IsDevBuild && !allowDev)
            reasons.Add(AutoUpdateBlockReason.DevBuild);
        if (state.BrowserWindowOpen)
            reasons.Add(AutoUpdateBlockReason.BrowserWindowOpen);
        if (state.PairOrDialogWindowOpen)
            reasons.Add(AutoUpdateBlockReason.InteractiveWindowOpen);
        if (state.OfflineDownloadActive)
            reasons.Add(AutoUpdateBlockReason.OfflineDownloadActive);
        if (state.VideoPlaybackActive)
            reasons.Add(AutoUpdateBlockReason.VideoPlaybackActive);

        return reasons.Count == 0
            ? AutoUpdateIdleDecision.Ready
            : new AutoUpdateIdleDecision(false, reasons);
    }
}
