using Jeek.Avalonia.Localization;
using JeekPhoto.Client;
using JeekPhoto.Core;
using JeekTools;
using JeekTools.Update;
using Microsoft.Extensions.Logging;
using ZLogger;
using AppPaths = JeekPhoto.Core.AppPaths;

namespace JeekPhoto.Services;

public enum DesktopUpdateState
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    ReadyToInstall,
    Applying,
    Error,
}

public enum DesktopUpdateErrorKind
{
    None,
    Check,
    Download,
}

public sealed record DesktopUpdateSnapshot(
    DesktopUpdateState State,
    UpdateCheckResult? Available,
    CompanionSyncResult? LastCompanionSync,
    string? LastError,
    UpdateDownloadProgress? DownloadProgress,
    DateTimeOffset? LastCheckedAt,
    bool DisableMirror,
    DesktopUpdateErrorKind LastErrorKind = DesktopUpdateErrorKind.None,
    bool AutoDownloadEnabled = true,
    StagedUpdateRecord? StagedUpdate = null,
    AutoUpdateBlockReason DeferredReason = AutoUpdateBlockReason.None)
{
    public bool IsChecking => State == DesktopUpdateState.Checking;
    public bool IsDownloading => State == DesktopUpdateState.Downloading;
    public bool IsReadyToInstall => State == DesktopUpdateState.ReadyToInstall && StagedUpdate is not null;
    public bool IsApplying => State == DesktopUpdateState.Applying;
    public bool IsBusy => IsChecking || IsDownloading || IsApplying;
    public bool HasAvailableUpdate => Available is not null;
}

public sealed record DesktopUpdateCheckOutcome(
    UpdateCheckResult? Desktop,
    Exception? DesktopError,
    CompanionSyncResult? Companion,
    Exception? CompanionError);

internal interface IDesktopUpdateBackend
{
    int CurrentVersion { get; }
    bool IsDev { get; }
    string TargetDirectory { get; }
    string StagingRoot { get; }
    CompanionPackageSync? CompanionApk { get; }
    void ConfigureSources(bool disableMirror);
    Task<UpdateCheckResult?> CheckAsync(bool allowDevCheck, CancellationToken cancellationToken);
    Task<(string StagedExePath, UpdateSource WinnerSource)> DownloadAndStageAsync(
        UpdateCheckResult check,
        IProgress<UpdateDownloadProgress>? progress,
        Action<UpdateCheckResult>? onManifestRefreshed,
        CancellationToken cancellationToken);
    Task<CompanionSyncResult> SyncCompanionApkAsync(
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken cancellationToken);
    bool IsTargetDirectoryWritable(string targetDir);
    void LaunchApplyUpdate(string stagedExePath, string targetAppDir);
    void CleanUp(string currentAppDir);
    void ExitProcess();
}

/// <summary>
/// Manages desktop self-update (CNB + GitHub fixed latest channel with EXE --apply-update)
/// and companion Android APK synchronization, sharing unified state and cache across the
/// tray menu, management window, About dialog, browser top bar, and Debug MCP.
/// </summary>
public sealed class AppUpdateService
{
    public const string GitHubRepo = UpdateChannels.GitHubRepo;
    public const string CnbRepo = UpdateChannels.CnbRepo;
    public const string ReleaseTag = UpdateChannels.ReleaseTag;
    public const string DesktopManifestFile = UpdateChannels.DesktopManifestFile;
    public const string DesktopPackageFile = UpdateChannels.DesktopPackageFile;
    public const string AndroidManifestFile = UpdateChannels.AndroidManifestFile;
    public const string AndroidPackageFile = UpdateChannels.AndroidPackageFile;
    public const string AndroidApplicationId = "com.tinyfish.jeekphoto";

    private static readonly ILogger Log = LogManager.CreateLogger(nameof(AppUpdateService));
    private static readonly TimeSpan[] BackgroundRetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)];
    private static readonly TimeSpan[] BackgroundDownloadBackoff =
    [
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30),
    ];

    private readonly IDesktopUpdateBackend _backend;
    private readonly StagedUpdateStore _stagedStore;
    private readonly bool _allowDevAutoUpdate;
    private readonly Lock _gate = new();

    private DesktopUpdateSnapshot _snapshot;
    private CancellationTokenSource? _activeDownloadCts;
    private Task<StagedUpdateRecord>? _activeDownloadTask;
    private int _activeDownloadVersion;
    private bool _activeDownloadIsBackground;
    private readonly List<IProgress<UpdateDownloadProgress>> _downloadProgressListeners = [];
    private int _backgroundDownloadFailures;
    private DateTimeOffset? _nextBackgroundDownloadRetryUtc;
    private int _activeCompanionSyncs;

    public AppUpdateService(AppPaths paths, bool disableMirror = false, bool autoDownloadUpdates = true)
        : this(new RealDesktopUpdateBackend(paths, disableMirror), disableMirror, autoDownloadUpdates, allowDevAutoUpdate: false)
    {
    }

    internal AppUpdateService(
        IDesktopUpdateBackend backend,
        bool disableMirror = false,
        bool autoDownloadUpdates = true,
        bool allowDevAutoUpdate = false)
    {
        _backend = backend;
        _allowDevAutoUpdate = allowDevAutoUpdate;
        _stagedStore = new StagedUpdateStore(backend.StagingRoot, "JeekPhoto.exe");
        _snapshot = new DesktopUpdateSnapshot(
            DesktopUpdateState.Idle,
            Available: null,
            LastCompanionSync: null,
            LastError: null,
            DownloadProgress: null,
            LastCheckedAt: null,
            DisableMirror: disableMirror,
            LastErrorKind: DesktopUpdateErrorKind.None,
            AutoDownloadEnabled: autoDownloadUpdates,
            StagedUpdate: null,
            DeferredReason: AutoUpdateBlockReason.None);
    }

    public CompanionPackageSync CompanionApk =>
        _backend.CompanionApk ?? throw new InvalidOperationException("Companion APK sync is unavailable in this backend.");

    public bool IsCompanionSyncing => Volatile.Read(ref _activeCompanionSyncs) > 0;

    public DesktopUpdateSnapshot Snapshot
    {
        get
        {
            lock (_gate)
                return _snapshot;
        }
    }

    public UpdateCheckResult? Available => Snapshot.Available;

    public event Action<UpdateCheckResult?>? AvailableChanged;

    public event Action<DesktopUpdateSnapshot>? StateChanged;

    public void Configure(bool disableMirror) => Configure(disableMirror, Snapshot.AutoDownloadEnabled);

    public void Configure(bool disableMirror, bool autoDownloadUpdates)
    {
        DesktopUpdateSnapshot? next = null;
        CancellationTokenSource? cancelBackgroundCts = null;
        UpdateCheckResult? triggerDownload = null;
        bool mirrorChanged;
        bool autoDownloadChanged;

        lock (_gate)
        {
            mirrorChanged = _snapshot.DisableMirror != disableMirror;
            autoDownloadChanged = _snapshot.AutoDownloadEnabled != autoDownloadUpdates;
            if (!mirrorChanged && !autoDownloadChanged)
                return;

            if (mirrorChanged)
                _backend.ConfigureSources(disableMirror);

            if (autoDownloadChanged)
            {
                _backgroundDownloadFailures = 0;
                _nextBackgroundDownloadRetryUtc = null;
            }

            if (!autoDownloadUpdates && _activeDownloadIsBackground && _activeDownloadCts is not null)
                cancelBackgroundCts = _activeDownloadCts;

            next = _snapshot = _snapshot with
            {
                DisableMirror = disableMirror,
                AutoDownloadEnabled = autoDownloadUpdates,
                DeferredReason = autoDownloadUpdates ? _snapshot.DeferredReason : AutoUpdateBlockReason.None,
            };

            if (autoDownloadChanged
                && autoDownloadUpdates
                && (!_backend.IsDev || _allowDevAutoUpdate)
                && _snapshot.Available is { } available
                && _snapshot.State is DesktopUpdateState.Available or DesktopUpdateState.Error)
            {
                triggerDownload = available;
            }
        }

        if (mirrorChanged || autoDownloadChanged)
            Log.ZLogInformation($"Updated update configuration: disableMirror={disableMirror}, autoDownloadUpdates={autoDownloadUpdates}");

        if (cancelBackgroundCts is not null)
        {
            try { cancelBackgroundCts.Cancel(); } catch (ObjectDisposedException) { }
        }

        if (next is not null)
            StateChanged?.Invoke(next);

        if (triggerDownload is not null)
            _ = StartBackgroundDownloadAsync(triggerDownload);
    }

    /// <summary>Ensures the PC's Android APK directory always holds at least the latest published APK.</summary>
    public async Task<CompanionSyncResult> SyncCompanionApkAsync(
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _activeCompanionSyncs);
        try
        {
            return await _backend.SyncCompanionApkAsync(progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _activeCompanionSyncs);
        }
    }

    /// <summary>Preserves runtime user data, cache, models, logs, and deployed LAN packages during self-update.</summary>
    public static bool IsUpdatePayloadFile(string relativePath) => UpdateChannels.IsDesktopPayloadFile(relativePath);

    public void CleanUp() =>
        _stagedStore.CleanUpOnStartup(
            _backend.CurrentVersion,
            _backend.IsDev && !_allowDevAutoUpdate,
            _backend.TargetDirectory,
            _backend.CleanUp);

    public async Task<UpdateCheckResult?> CheckAsync(bool manual = false, CancellationToken cancellationToken = default)
    {
        var outcome = await CheckCoreAsync(manual, includeCompanion: false, cancellationToken).ConfigureAwait(false);
        if (outcome.DesktopError is not null)
            throw outcome.DesktopError;
        return outcome.Desktop;
    }

    public Task<DesktopUpdateCheckOutcome> CheckWithCompanionAsync(bool manual = false, CancellationToken cancellationToken = default) =>
        CheckCoreAsync(manual, includeCompanion: true, cancellationToken);

    /// <summary>
    /// One-step manual check and update: checks for updates and, if a newer release is found,
    /// immediately downloads (or reuses staged cache) and applies without secondary confirmation.
    /// </summary>
    public async Task<DesktopUpdateCheckOutcome> ManualCheckAndUpdateAsync(
        Func<Task> prepareShutdown,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var outcome = await CheckCoreAsync(manual: true, includeCompanion: true, cancellationToken).ConfigureAwait(false);
        if (outcome.DesktopError is not null || outcome.Desktop is null)
            return outcome;

        await DownloadAndApplyAsync(outcome.Desktop, prepareShutdown, progress, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    /// <summary>
    /// Ensures a background download starts for <paramref name="check"/> when auto-download is enabled.
    /// Deduplicated, reuses valid staged cache, and respects failure retry backoff.
    /// </summary>
    public Task<StagedUpdateRecord?> StartBackgroundDownloadAsync(
        UpdateCheckResult check,
        CancellationToken cancellationToken = default)
    {
        return StartBackgroundDownloadCoreAsync(check, cancellationToken);
    }

    private async Task<StagedUpdateRecord?> StartBackgroundDownloadCoreAsync(
        UpdateCheckResult check,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_snapshot.AutoDownloadEnabled)
                return null;
            if (_snapshot.State == DesktopUpdateState.Applying)
                return null;
            if (_nextBackgroundDownloadRetryUtc is { } retryAt
                && DateTimeOffset.UtcNow < retryAt
                && _snapshot.Available?.Manifest.Version == check.Manifest.Version)
            {
                return null;
            }
        }

        try
        {
            return await EnsureDownloadStagedAsync(check, isBackground: true, progress: null, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Background desktop update download failed: {ex.Message}");
            return null;
        }
    }

    private async Task<DesktopUpdateCheckOutcome> CheckCoreAsync(
        bool manual,
        bool includeCompanion,
        CancellationToken cancellationToken)
    {
        var shouldTrackDesktopState = manual || !_backend.IsDev || _allowDevAutoUpdate;
        DesktopUpdateSnapshot? checkingSnapshot = null;

        lock (_gate)
        {
            if (shouldTrackDesktopState && _snapshot.State is not (DesktopUpdateState.Downloading or DesktopUpdateState.Applying))
            {
                checkingSnapshot = _snapshot = _snapshot with
                {
                    State = DesktopUpdateState.Checking,
                    LastError = null,
                    LastErrorKind = DesktopUpdateErrorKind.None,
                    DownloadProgress = null,
                };
            }
        }

        if (checkingSnapshot is not null)
            StateChanged?.Invoke(checkingSnapshot);

        var companionTask = includeCompanion
            ? SyncCompanionSafeAsync(cancellationToken)
            : Task.FromResult<(CompanionSyncResult? Result, Exception? Error)>((null, null));

        UpdateCheckResult? desktopResult = null;
        Exception? desktopError = null;
        try
        {
            desktopResult = await _backend.CheckAsync(allowDevCheck: manual || _allowDevAutoUpdate, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            RestoreStateAfterCheckCancel();
            throw;
        }
        catch (Exception ex)
        {
            desktopError = ex;
            if (manual)
                Log.ZLogWarning(ex, $"Manual desktop update check failed: {ex.Message}");
            else
                Log.ZLogWarning(ex, $"Background desktop update check failed: {ex.Message}");
        }

        var (companionResult, companionError) = await companionTask.ConfigureAwait(false);

        StagedUpdateRecord? matchedStaged = null;
        if (desktopResult is not null
            && shouldTrackDesktopState
            && _stagedStore.TryMatchManifest(desktopResult.Manifest, _backend.CurrentVersion, out var onDisk))
        {
            matchedStaged = onDisk;
        }

        UpdateCheckResult? previousAvailable;
        UpdateCheckResult? nextAvailable;
        DesktopUpdateSnapshot nextSnapshot;
        UpdateCheckResult? autoDownloadTarget = null;
        var now = DateTimeOffset.UtcNow;

        lock (_gate)
        {
            previousAvailable = _snapshot.Available;
            var latestCompanion = companionResult ?? _snapshot.LastCompanionSync;

            if (_snapshot.State is DesktopUpdateState.Downloading or DesktopUpdateState.Applying)
            {
                nextSnapshot = _snapshot = _snapshot with
                {
                    LastCompanionSync = latestCompanion,
                };
                nextAvailable = nextSnapshot.Available;
            }
            else if (desktopError is not null)
            {
                if (manual)
                {
                    nextSnapshot = _snapshot = _snapshot with
                    {
                        State = DesktopUpdateState.Error,
                        LastCompanionSync = latestCompanion,
                        LastError = ErrorDiagnostics.Format(
                            summary: "检查更新失败",
                            operation: "检查桌面端更新",
                            error: desktopError,
                            extra: [("镜像", _snapshot.DisableMirror ? "仅 GitHub" : "CNB + GitHub")]),
                        LastErrorKind = DesktopUpdateErrorKind.Check,
                        LastCheckedAt = now,
                    };
                }
                else
                {
                    var fallbackState = _snapshot.StagedUpdate is not null && _snapshot.Available is not null
                        ? DesktopUpdateState.ReadyToInstall
                        : _snapshot.Available is not null
                            ? DesktopUpdateState.Available
                            : DesktopUpdateState.Idle;
                    nextSnapshot = _snapshot = _snapshot with
                    {
                        State = fallbackState,
                        LastCompanionSync = latestCompanion,
                        LastCheckedAt = now,
                    };
                }
                nextAvailable = nextSnapshot.Available;
            }
            else if (desktopResult is not null && shouldTrackDesktopState)
            {
                if (!Equals(_snapshot.Available?.Manifest.Version, desktopResult.Manifest.Version))
                {
                    _backgroundDownloadFailures = 0;
                    _nextBackgroundDownloadRetryUtc = null;
                }

                if (matchedStaged is not null)
                {
                    nextSnapshot = _snapshot = _snapshot with
                    {
                        State = DesktopUpdateState.ReadyToInstall,
                        Available = desktopResult,
                        StagedUpdate = matchedStaged,
                        LastCompanionSync = latestCompanion,
                        LastError = null,
                        LastErrorKind = DesktopUpdateErrorKind.None,
                        LastCheckedAt = now,
                    };
                }
                else
                {
                    nextSnapshot = _snapshot = _snapshot with
                    {
                        State = DesktopUpdateState.Available,
                        Available = desktopResult,
                        StagedUpdate = null,
                        DeferredReason = AutoUpdateBlockReason.None,
                        LastCompanionSync = latestCompanion,
                        LastError = null,
                        LastErrorKind = DesktopUpdateErrorKind.None,
                        LastCheckedAt = now,
                    };

                    if (!manual && _snapshot.AutoDownloadEnabled)
                        autoDownloadTarget = desktopResult;
                }
                nextAvailable = desktopResult;
            }
            else if (shouldTrackDesktopState)
            {
                nextSnapshot = _snapshot = _snapshot with
                {
                    State = DesktopUpdateState.UpToDate,
                    Available = null,
                    StagedUpdate = null,
                    DeferredReason = AutoUpdateBlockReason.None,
                    LastCompanionSync = latestCompanion,
                    LastError = null,
                    LastErrorKind = DesktopUpdateErrorKind.None,
                    LastCheckedAt = now,
                };
                nextAvailable = null;
            }
            else
            {
                nextSnapshot = _snapshot = _snapshot with
                {
                    LastCompanionSync = latestCompanion,
                    LastCheckedAt = now,
                };
                nextAvailable = nextSnapshot.Available;
            }
        }

        if (desktopResult is not null && shouldTrackDesktopState)
        {
            Log.ZLogInformation($"Desktop update available: {desktopResult.Manifest.DisplayVersion} (local v{_backend.CurrentVersion}, source {desktopResult.ManifestSource.Name}, staged={matchedStaged is not null})");
        }
        else if (desktopError is null && shouldTrackDesktopState)
        {
            Log.ZLogInformation($"Desktop update check: already up to date (local v{_backend.CurrentVersion})");
        }

        StateChanged?.Invoke(nextSnapshot);
        if (!Equals(previousAvailable?.Manifest.Version, nextAvailable?.Manifest.Version)
            || (previousAvailable is null) != (nextAvailable is null))
        {
            AvailableChanged?.Invoke(nextAvailable);
        }

        if (autoDownloadTarget is not null)
            _ = StartBackgroundDownloadCoreAsync(autoDownloadTarget, CancellationToken.None);

        return new DesktopUpdateCheckOutcome(desktopResult, desktopError, companionResult, companionError);
    }

    public void CancelDownload()
    {
        CancellationTokenSource? cts;
        lock (_gate)
            cts = _activeDownloadCts;
        if (cts is null)
            return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Downloads (reusing valid staged cache or joining an in-flight download) and immediately applies
    /// the update without secondary confirmation.
    /// </summary>
    public async Task<string> DownloadAndApplyAsync(
        UpdateCheckResult check,
        Func<Task> prepareShutdown,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var targetDir = _backend.TargetDirectory;
        if (!_backend.IsTargetDirectoryWritable(targetDir))
        {
            var err = Localizer.Get(LocKeys.Update_DirNotWritable, targetDir);
            UpdateErrorState(err, check, DesktopUpdateErrorKind.Download);
            throw new InvalidOperationException(err);
        }

        var staged = await EnsureDownloadStagedAsync(check, isBackground: false, progress, cancellationToken).ConfigureAwait(false);
        await ApplyStagedRecordAsync(staged, Snapshot.Available ?? check, prepareShutdown, cancellationToken).ConfigureAwait(false);
        return staged.SourceName;
    }

    /// <summary>
    /// Automatically installs and restarts when a staged update is ready, auto-download is enabled,
    /// and the app is completely idle (no browser/interactive windows and no active background tasks).
    /// </summary>
    public async Task<bool> TryAutoApplyIfIdleAsync(
        DesktopAutoUpdateIdleState idleState,
        Func<Task> prepareShutdown,
        CancellationToken cancellationToken = default)
    {
        StagedUpdateRecord? staged;
        UpdateCheckResult? available;
        bool autoDownloadEnabled;

        lock (_gate)
        {
            autoDownloadEnabled = _snapshot.AutoDownloadEnabled;
            if (!autoDownloadEnabled || !_snapshot.IsReadyToInstall || _snapshot.StagedUpdate is null)
                return false;
            staged = _snapshot.StagedUpdate;
            available = _snapshot.Available;
        }

        var effectiveIdle = idleState with
        {
            AutoDownloadEnabled = autoDownloadEnabled,
            IsDevBuild = _backend.IsDev,
        };
        var decision = AutoUpdateIdlePolicy.EvaluateDesktopServer(effectiveIdle, allowDev: _allowDevAutoUpdate);
        if (!decision.CanAutoInstall)
        {
            UpdateDeferredReason(decision.PrimaryReason);
            return false;
        }

        if (!File.Exists(staged.StagedExePath))
        {
            Log.ZLogWarning($"Staged update executable missing at {staged.StagedExePath}; clearing cache");
            _stagedStore.CleanUpIncomplete();
            DesktopUpdateSnapshot? resetSnapshot = null;
            lock (_gate)
            {
                if (_snapshot.State == DesktopUpdateState.ReadyToInstall)
                {
                    resetSnapshot = _snapshot = _snapshot with
                    {
                        State = _snapshot.Available is not null ? DesktopUpdateState.Available : DesktopUpdateState.Idle,
                        StagedUpdate = null,
                        DeferredReason = AutoUpdateBlockReason.None,
                    };
                }
            }
            if (resetSnapshot is not null)
                StateChanged?.Invoke(resetSnapshot);
            return false;
        }

        var targetDir = _backend.TargetDirectory;
        if (!_backend.IsTargetDirectoryWritable(targetDir))
        {
            var err = Localizer.Get(LocKeys.Update_DirNotWritable, targetDir);
            UpdateErrorState(err, available, DesktopUpdateErrorKind.Download);
            return false;
        }

        Log.ZLogInformation($"Desktop is idle; automatically applying staged update {staged.DisplayVersion}");
        await ApplyStagedRecordAsync(staged, available, prepareShutdown, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<StagedUpdateRecord> EnsureDownloadStagedAsync(
        UpdateCheckResult check,
        bool isBackground,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (_stagedStore.TryMatchManifest(check.Manifest, _backend.CurrentVersion, out var cached) && cached is not null)
        {
            DesktopUpdateSnapshot? readySnapshot = null;
            lock (_gate)
            {
                if (_snapshot.State != DesktopUpdateState.ReadyToInstall || _snapshot.StagedUpdate?.StagedExePath != cached.StagedExePath)
                {
                    readySnapshot = _snapshot = _snapshot with
                    {
                        State = DesktopUpdateState.ReadyToInstall,
                        Available = check,
                        StagedUpdate = cached,
                        LastError = null,
                        LastErrorKind = DesktopUpdateErrorKind.None,
                        DownloadProgress = null,
                    };
                }
            }
            if (readySnapshot is not null)
                StateChanged?.Invoke(readySnapshot);
            Log.ZLogInformation($"Reusing already-staged update {cached.DisplayVersion} from {cached.StagedExePath}");
            return cached;
        }

        Task<StagedUpdateRecord>? existingTask = null;
        CancellationTokenSource? staleBackgroundCts = null;

        lock (_gate)
        {
            if (_snapshot.State == DesktopUpdateState.Applying)
                throw new InvalidOperationException(Localizer.Get(LocKeys.Update_AlreadyDownloading));

            if (_activeDownloadTask is not null && !_activeDownloadTask.IsCompleted)
            {
                if (_activeDownloadVersion == check.Manifest.Version)
                {
                    if (!isBackground)
                        _activeDownloadIsBackground = false;
                    if (progress is not null)
                        _downloadProgressListeners.Add(progress);
                    existingTask = _activeDownloadTask;
                }
                else if (_activeDownloadIsBackground && !isBackground)
                {
                    staleBackgroundCts = _activeDownloadCts;
                }
                else
                {
                    existingTask = _activeDownloadTask;
                }
            }
        }

        if (staleBackgroundCts is not null)
        {
            try { staleBackgroundCts.Cancel(); } catch (ObjectDisposedException) { }
            if (_activeDownloadTask is { } prev)
            {
                try { await prev.ConfigureAwait(false); } catch { }
            }
        }

        if (existingTask is not null)
        {
            try
            {
                return await existingTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (progress is not null)
                {
                    lock (_gate)
                        _downloadProgressListeners.Remove(progress);
                }
            }
        }

        CancellationTokenSource downloadCts;
        DesktopUpdateSnapshot downloadingSnapshot;
        Task<StagedUpdateRecord> downloadTask;

        lock (_gate)
        {
            if (_activeDownloadTask is not null && !_activeDownloadTask.IsCompleted && _activeDownloadVersion == check.Manifest.Version)
            {
                if (!isBackground)
                    _activeDownloadIsBackground = false;
                if (progress is not null)
                    _downloadProgressListeners.Add(progress);
                existingTask = _activeDownloadTask;
                downloadTask = existingTask;
                downloadCts = null!;
                downloadingSnapshot = null!;
            }
            else
            {
                downloadCts = isBackground
                    ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                    : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _activeDownloadCts = downloadCts;
                _activeDownloadVersion = check.Manifest.Version;
                _activeDownloadIsBackground = isBackground;
                _downloadProgressListeners.Clear();
                if (progress is not null)
                    _downloadProgressListeners.Add(progress);

                downloadingSnapshot = _snapshot = _snapshot with
                {
                    State = DesktopUpdateState.Downloading,
                    Available = check,
                    StagedUpdate = null,
                    DeferredReason = AutoUpdateBlockReason.None,
                    LastError = null,
                    LastErrorKind = DesktopUpdateErrorKind.None,
                    DownloadProgress = null,
                };

                downloadTask = RunDownloadAndStageAsync(check, downloadCts);
                _activeDownloadTask = downloadTask;
            }
        }

        if (existingTask is not null)
        {
            try
            {
                return await existingTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (progress is not null)
                {
                    lock (_gate)
                        _downloadProgressListeners.Remove(progress);
                }
            }
        }

        StateChanged?.Invoke(downloadingSnapshot);
        return await downloadTask.ConfigureAwait(false);
    }

    private async Task<StagedUpdateRecord> RunDownloadAndStageAsync(
        UpdateCheckResult check,
        CancellationTokenSource downloadCts)
    {
        var combinedProgress = new Progress<UpdateDownloadProgress>(p =>
        {
            DesktopUpdateSnapshot? progressSnapshot = null;
            IProgress<UpdateDownloadProgress>[] listeners;
            lock (_gate)
            {
                if (_snapshot.State != DesktopUpdateState.Downloading)
                    return;
                progressSnapshot = _snapshot = _snapshot with { DownloadProgress = p };
                listeners = _downloadProgressListeners.ToArray();
            }
            StateChanged?.Invoke(progressSnapshot);
            foreach (var listener in listeners)
                listener.Report(p);
        });

        var effectiveCheck = check;
        try
        {
            var (stagedExe, winner) = await _backend.DownloadAndStageAsync(
                check,
                combinedProgress,
                refreshed =>
                {
                    effectiveCheck = refreshed;
                    DesktopUpdateSnapshot refreshedSnapshot;
                    lock (_gate)
                    {
                        _activeDownloadVersion = refreshed.Manifest.Version;
                        refreshedSnapshot = _snapshot = _snapshot with { Available = refreshed };
                    }
                    StateChanged?.Invoke(refreshedSnapshot);
                    AvailableChanged?.Invoke(refreshed);
                },
                downloadCts.Token).ConfigureAwait(false);

            var record = _stagedStore.Save(effectiveCheck.Manifest, stagedExe, winner.Name);
            DesktopUpdateSnapshot readySnapshot;
            lock (_gate)
            {
                _backgroundDownloadFailures = 0;
                _nextBackgroundDownloadRetryUtc = null;
                readySnapshot = _snapshot = _snapshot with
                {
                    State = DesktopUpdateState.ReadyToInstall,
                    Available = effectiveCheck,
                    StagedUpdate = record,
                    DeferredReason = AutoUpdateBlockReason.None,
                    LastError = null,
                    LastErrorKind = DesktopUpdateErrorKind.None,
                    DownloadProgress = null,
                };
            }
            Log.ZLogInformation($"Downloaded and staged JeekPhoto {record.DisplayVersion} from {winner.Name}");
            StateChanged?.Invoke(readySnapshot);
            return record;
        }
        catch (OperationCanceledException)
        {
            _stagedStore.CleanUpIncomplete();
            DesktopUpdateSnapshot restored;
            lock (_gate)
            {
                restored = _snapshot = _snapshot with
                {
                    State = _snapshot.Available is not null ? DesktopUpdateState.Available : DesktopUpdateState.Idle,
                    StagedUpdate = null,
                    DownloadProgress = null,
                };
            }
            StateChanged?.Invoke(restored);
            throw;
        }
        catch (Exception ex)
        {
            _stagedStore.CleanUpIncomplete();
            Log.ZLogWarning(ex, $"Desktop update download/stage failed: {ex.Message}");
            var formatted = ErrorDiagnostics.Format(
                summary: "下载或安装更新失败",
                operation: "下载并准备桌面端更新",
                error: ex,
                extra: effectiveCheck is null ? null : [("目标版本", $"v{effectiveCheck.Manifest.Version}")]);

            lock (_gate)
            {
                if (_activeDownloadIsBackground)
                {
                    var delayIndex = Math.Min(_backgroundDownloadFailures, BackgroundDownloadBackoff.Length - 1);
                    _backgroundDownloadFailures++;
                    _nextBackgroundDownloadRetryUtc = DateTimeOffset.UtcNow + BackgroundDownloadBackoff[delayIndex];
                }
            }

            UpdateErrorState(formatted, effectiveCheck, DesktopUpdateErrorKind.Download);
            throw;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_activeDownloadCts, downloadCts))
                {
                    _activeDownloadCts = null;
                    _activeDownloadTask = null;
                    _activeDownloadVersion = 0;
                    _activeDownloadIsBackground = false;
                    _downloadProgressListeners.Clear();
                }
            }
            downloadCts.Dispose();
        }
    }

    private async Task ApplyStagedRecordAsync(
        StagedUpdateRecord staged,
        UpdateCheckResult? available,
        Func<Task> prepareShutdown,
        CancellationToken cancellationToken)
    {
        var targetDir = _backend.TargetDirectory;
        if (!_backend.IsTargetDirectoryWritable(targetDir))
        {
            var err = Localizer.Get(LocKeys.Update_DirNotWritable, targetDir);
            UpdateErrorState(err, available, DesktopUpdateErrorKind.Download);
            throw new InvalidOperationException(err);
        }

        if (!File.Exists(staged.StagedExePath))
        {
            var err = Localizer.Get(LocKeys.Update_IncompletePackage);
            _stagedStore.CleanUpIncomplete();
            UpdateErrorState(err, available, DesktopUpdateErrorKind.Download);
            throw new FileNotFoundException(err, staged.StagedExePath);
        }

        DesktopUpdateSnapshot applyingSnapshot;
        lock (_gate)
        {
            if (_snapshot.State == DesktopUpdateState.Applying)
                return;
            applyingSnapshot = _snapshot = _snapshot with
            {
                State = DesktopUpdateState.Applying,
                StagedUpdate = staged,
                DeferredReason = AutoUpdateBlockReason.None,
                LastError = null,
                LastErrorKind = DesktopUpdateErrorKind.None,
                DownloadProgress = null,
            };
        }
        StateChanged?.Invoke(applyingSnapshot);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Log.ZLogInformation($"Applying JeekPhoto {staged.DisplayVersion} from {staged.SourceName}; preparing shutdown");
            await prepareShutdown().ConfigureAwait(false);
            _backend.LaunchApplyUpdate(staged.StagedExePath, targetDir);
            _backend.ExitProcess();
        }
        catch (OperationCanceledException)
        {
            DesktopUpdateSnapshot restored;
            lock (_gate)
            {
                restored = _snapshot = _snapshot with
                {
                    State = DesktopUpdateState.ReadyToInstall,
                    StagedUpdate = staged,
                };
            }
            StateChanged?.Invoke(restored);
            throw;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Desktop update apply failed: {ex.Message}");
            var formatted = ErrorDiagnostics.Format(
                summary: "安装更新失败",
                operation: "应用桌面端更新",
                error: ex,
                extra: [("目标版本", staged.DisplayVersion)]);
            UpdateErrorState(formatted, available, DesktopUpdateErrorKind.Download);
            throw;
        }
    }

    private void UpdateDeferredReason(AutoUpdateBlockReason reason)
    {
        DesktopUpdateSnapshot? changed = null;
        lock (_gate)
        {
            if (_snapshot.State != DesktopUpdateState.ReadyToInstall || _snapshot.DeferredReason == reason)
                return;
            changed = _snapshot = _snapshot with { DeferredReason = reason };
        }
        StateChanged?.Invoke(changed);
    }

    private void UpdateErrorState(string message, UpdateCheckResult? keepAvailable, DesktopUpdateErrorKind errorKind)
    {
        DesktopUpdateSnapshot errorSnapshot;
        lock (_gate)
        {
            errorSnapshot = _snapshot = _snapshot with
            {
                State = DesktopUpdateState.Error,
                Available = keepAvailable ?? _snapshot.Available,
                StagedUpdate = errorKind == DesktopUpdateErrorKind.Download ? null : _snapshot.StagedUpdate,
                DeferredReason = AutoUpdateBlockReason.None,
                LastError = message,
                LastErrorKind = errorKind,
                DownloadProgress = null,
            };
        }
        StateChanged?.Invoke(errorSnapshot);
    }

    private void RestoreStateAfterCheckCancel()
    {
        DesktopUpdateSnapshot? restored = null;
        lock (_gate)
        {
            if (_snapshot.State != DesktopUpdateState.Checking)
                return;
            restored = _snapshot = _snapshot with
            {
                State = _snapshot.StagedUpdate is not null && _snapshot.Available is not null
                    ? DesktopUpdateState.ReadyToInstall
                    : _snapshot.Available is not null
                        ? DesktopUpdateState.Available
                        : DesktopUpdateState.Idle,
                DownloadProgress = null,
            };
        }
        if (restored is not null)
            StateChanged?.Invoke(restored);
    }

    private async Task<(CompanionSyncResult? Result, Exception? Error)> SyncCompanionSafeAsync(CancellationToken ct)
    {
        try
        {
            return (await SyncCompanionApkAsync(cancellationToken: ct).ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (null, null);
        }
        catch (Exception ex)
        {
            Log.ZLogDebug($"Companion APK sync failed: {ex.Message}");
            return (null, ex);
        }
    }

    public static IReadOnlyList<UpdateSource> SelectSources(IReadOnlyList<UpdateSource> allSources, bool disableMirror)
    {
        if (!disableMirror)
            return allSources;
        var githubOnly = allSources
            .Where(s => string.Equals(s.Name, UpdateSources.GitHubName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return githubOnly.Length > 0 ? githubOnly : allSources;
    }

    private sealed class RealDesktopUpdateBackend : IDesktopUpdateBackend
    {
        private readonly AppPaths _paths;
        private readonly string _userAgent;
        private readonly string _preferredSourceCachePath;
        private readonly Lock _gate = new();
        private AppUpdateClient _client = null!;
        private CompanionPackageSync _companionApk = null!;

        public RealDesktopUpdateBackend(AppPaths paths, bool disableMirror)
        {
            _paths = paths;
            _userAgent = $"JeekPhoto/{AppVersion.Major}";
            _preferredSourceCachePath = Path.Combine(paths.DataDirectory, "update-source.json");
            StagingRoot = Path.Combine(paths.DataDirectory, "update");
            ConfigureSources(disableMirror);
        }

        public int CurrentVersion => AppVersion.Major;
        public bool IsDev => AppVersion.IsDev;
        public string TargetDirectory => AppContext.BaseDirectory;
        public string StagingRoot { get; }

        public CompanionPackageSync? CompanionApk
        {
            get
            {
                lock (_gate)
                    return _companionApk;
            }
        }

        public void ConfigureSources(bool disableMirror)
        {
            var desktopSources = SelectSources(
                UpdateSources.ForGitHubAndCnb(
                    githubRepo: GitHubRepo,
                    cnbRepo: CnbRepo,
                    releaseTag: ReleaseTag,
                    manifestFileName: DesktopManifestFile,
                    packageFileName: DesktopPackageFile),
                disableMirror);

            var client = new AppUpdateClient(new UpdateOptions
            {
                Sources = desktopSources,
                AppExeName = "JeekPhoto.exe",
                StagingRoot = StagingRoot,
                PreferredSourceCachePath = _preferredSourceCachePath,
                UserAgent = _userAgent,
                ManifestRetryDelays = BackgroundRetryDelays,
                LogInfo = message => Log.ZLogInformation($"{message}"),
                LogWarning = (message, ex) => Log.ZLogWarning(ex, $"{message}"),
            });

            var androidSources = SelectSources(
                UpdateSources.ForGitHubAndCnb(
                    githubRepo: GitHubRepo,
                    cnbRepo: CnbRepo,
                    releaseTag: ReleaseTag,
                    manifestFileName: AndroidManifestFile,
                    packageFileName: AndroidPackageFile),
                disableMirror);

            var companionApk = new CompanionPackageSync(new CompanionPackageSyncOptions
            {
                Sources = androidSources,
                Directory = _paths.AndroidDirectory,
                ApplicationId = AndroidApplicationId,
                ApkFileName = AndroidPackageFile,
                UserAgent = _userAgent,
                PreferredSourceCachePath = _preferredSourceCachePath,
                LogInfo = message => Log.ZLogInformation($"{message}"),
                LogWarning = (message, ex) => Log.ZLogWarning(ex, $"{message}"),
            });

            lock (_gate)
            {
                _client = client;
                _companionApk = companionApk;
            }
        }

        public Task<UpdateCheckResult?> CheckAsync(bool allowDevCheck, CancellationToken cancellationToken)
        {
            AppUpdateClient client;
            lock (_gate)
                client = _client;
            return client.CheckAsync(allowDevCheck: allowDevCheck, cancellationToken);
        }

        public Task<(string StagedExePath, UpdateSource WinnerSource)> DownloadAndStageAsync(
            UpdateCheckResult check,
            IProgress<UpdateDownloadProgress>? progress,
            Action<UpdateCheckResult>? onManifestRefreshed,
            CancellationToken cancellationToken)
        {
            AppUpdateClient client;
            lock (_gate)
                client = _client;
            return client.DownloadAndStageAsync(check, progress, onManifestRefreshed, cancellationToken);
        }

        public Task<CompanionSyncResult> SyncCompanionApkAsync(
            IProgress<UpdateDownloadProgress>? progress,
            CancellationToken cancellationToken)
        {
            CompanionPackageSync companion;
            lock (_gate)
                companion = _companionApk;
            return companion.SyncLatestAsync(progress, cancellationToken);
        }

        public bool IsTargetDirectoryWritable(string targetDir) => SelfUpdateApplier.IsDirectoryWritable(targetDir);

        public void LaunchApplyUpdate(string stagedExePath, string targetAppDir)
        {
            AppUpdateClient client;
            lock (_gate)
                client = _client;
            client.LaunchApplyUpdate(stagedExePath, targetAppDir);
        }

        public void CleanUp(string currentAppDir)
        {
            AppUpdateClient client;
            lock (_gate)
                client = _client;
            client.CleanUp(currentAppDir);
        }

        public void ExitProcess() => Environment.Exit(0);
    }
}
