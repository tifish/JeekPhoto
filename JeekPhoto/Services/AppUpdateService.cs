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
    DesktopUpdateErrorKind LastErrorKind = DesktopUpdateErrorKind.None)
{
    public bool IsChecking => State == DesktopUpdateState.Checking;
    public bool IsDownloading => State == DesktopUpdateState.Downloading;
    public bool HasAvailableUpdate => Available is not null;
}

public sealed record DesktopUpdateCheckOutcome(
    UpdateCheckResult? Desktop,
    Exception? DesktopError,
    CompanionSyncResult? Companion,
    Exception? CompanionError);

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

    private readonly AppPaths _paths;
    private readonly string _userAgent;
    private readonly string _preferredSourceCachePath;
    private readonly Lock _gate = new();

    private AppUpdateClient _client = null!;
    private CompanionPackageSync _companionApk = null!;
    private DesktopUpdateSnapshot _snapshot;
    private CancellationTokenSource? _activeDownloadCts;

    public AppUpdateService(AppPaths paths, bool disableMirror = false)
    {
        _paths = paths;
        _userAgent = $"JeekPhoto/{AppVersion.Major}";
        _preferredSourceCachePath = Path.Combine(paths.DataDirectory, "update-source.json");
        _snapshot = new DesktopUpdateSnapshot(
            DesktopUpdateState.Idle,
            Available: null,
            LastCompanionSync: null,
            LastError: null,
            DownloadProgress: null,
            LastCheckedAt: null,
            DisableMirror: disableMirror);
        BuildClients(disableMirror);
    }

    public CompanionPackageSync CompanionApk
    {
        get
        {
            lock (_gate)
                return _companionApk;
        }
    }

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

    public void Configure(bool disableMirror)
    {
        DesktopUpdateSnapshot next;
        lock (_gate)
        {
            if (_snapshot.DisableMirror == disableMirror)
                return;
            BuildClients(disableMirror);
            next = _snapshot = _snapshot with { DisableMirror = disableMirror };
        }
        Log.ZLogInformation($"Updated update source configuration: disableMirror={disableMirror}");
        StateChanged?.Invoke(next);
    }

    /// <summary>Ensures the PC's Android APK directory always holds at least the latest published APK.</summary>
    public Task<CompanionSyncResult> SyncCompanionApkAsync(
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        CompanionApk.SyncLatestAsync(progress, cancellationToken);

    /// <summary>Preserves runtime user data, cache, models, logs, and deployed LAN packages during self-update.</summary>
    public static bool IsUpdatePayloadFile(string relativePath) => UpdateChannels.IsDesktopPayloadFile(relativePath);

    public void CleanUp()
    {
        AppUpdateClient client;
        lock (_gate)
            client = _client;
        client.CleanUp(AppContext.BaseDirectory);
    }

    public async Task<UpdateCheckResult?> CheckAsync(bool manual = false, CancellationToken cancellationToken = default)
    {
        var outcome = await CheckCoreAsync(manual, includeCompanion: false, cancellationToken).ConfigureAwait(false);
        if (outcome.DesktopError is not null)
            throw outcome.DesktopError;
        return outcome.Desktop;
    }

    public Task<DesktopUpdateCheckOutcome> CheckWithCompanionAsync(bool manual = false, CancellationToken cancellationToken = default) =>
        CheckCoreAsync(manual, includeCompanion: true, cancellationToken);

    private async Task<DesktopUpdateCheckOutcome> CheckCoreAsync(
        bool manual,
        bool includeCompanion,
        CancellationToken cancellationToken)
    {
        AppUpdateClient client;
        var shouldTrackDesktopState = manual || !AppVersion.IsDev;
        DesktopUpdateSnapshot? checkingSnapshot = null;

        lock (_gate)
        {
            client = _client;
            if (shouldTrackDesktopState && _snapshot.State != DesktopUpdateState.Downloading)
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
            desktopResult = await client.CheckAsync(allowDevCheck: manual, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            RestoreIdleOrAvailableAfterCancel();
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

        UpdateCheckResult? previousAvailable;
        UpdateCheckResult? nextAvailable;
        DesktopUpdateSnapshot nextSnapshot;
        var now = DateTimeOffset.UtcNow;

        lock (_gate)
        {
            previousAvailable = _snapshot.Available;
            var latestCompanion = companionResult ?? _snapshot.LastCompanionSync;

            if (_snapshot.State == DesktopUpdateState.Downloading)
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
                    nextSnapshot = _snapshot = _snapshot with
                    {
                        State = _snapshot.Available is not null ? DesktopUpdateState.Available : DesktopUpdateState.Idle,
                        LastCompanionSync = latestCompanion,
                        LastCheckedAt = now,
                    };
                }
                nextAvailable = nextSnapshot.Available;
            }
            else if (desktopResult is not null && shouldTrackDesktopState)
            {
                nextSnapshot = _snapshot = _snapshot with
                {
                    State = DesktopUpdateState.Available,
                    Available = desktopResult,
                    LastCompanionSync = latestCompanion,
                    LastError = null,
                    LastErrorKind = DesktopUpdateErrorKind.None,
                    LastCheckedAt = now,
                };
                nextAvailable = desktopResult;
            }
            else if (shouldTrackDesktopState)
            {
                nextSnapshot = _snapshot = _snapshot with
                {
                    State = DesktopUpdateState.UpToDate,
                    Available = null,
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
            Log.ZLogInformation($"Desktop update available: {desktopResult.Manifest.DisplayVersion} (local v{AppVersion.Major}, source {desktopResult.ManifestSource.Name})");
        }
        else if (desktopError is null && shouldTrackDesktopState)
        {
            Log.ZLogInformation($"Desktop update check: already up to date (local v{AppVersion.Major})");
        }

        StateChanged?.Invoke(nextSnapshot);
        if (!Equals(previousAvailable?.Manifest.Version, nextAvailable?.Manifest.Version)
            || (previousAvailable is null) != (nextAvailable is null))
        {
            AvailableChanged?.Invoke(nextAvailable);
        }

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

    public async Task<string> DownloadAndApplyAsync(
        UpdateCheckResult check,
        Func<Task> prepareShutdown,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var targetDir = AppContext.BaseDirectory;
        if (!SelfUpdateApplier.IsDirectoryWritable(targetDir))
        {
            var err = Localizer.Get(LocKeys.Update_DirNotWritable, targetDir);
            UpdateErrorState(err, check, DesktopUpdateErrorKind.Download);
            throw new InvalidOperationException(err);
        }

        AppUpdateClient client;
        CancellationTokenSource linkedCts;
        DesktopUpdateSnapshot downloadingSnapshot;
        lock (_gate)
        {
            if (_snapshot.State == DesktopUpdateState.Downloading)
                throw new InvalidOperationException(Localizer.Get(LocKeys.Update_AlreadyDownloading));
            client = _client;
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _activeDownloadCts = linkedCts;
            downloadingSnapshot = _snapshot = _snapshot with
            {
                State = DesktopUpdateState.Downloading,
                Available = check,
                LastError = null,
                LastErrorKind = DesktopUpdateErrorKind.None,
                DownloadProgress = null,
            };
        }
        StateChanged?.Invoke(downloadingSnapshot);

        var combinedProgress = new Progress<UpdateDownloadProgress>(p =>
        {
            DesktopUpdateSnapshot progressSnapshot;
            lock (_gate)
            {
                if (_snapshot.State != DesktopUpdateState.Downloading)
                    return;
                progressSnapshot = _snapshot = _snapshot with { DownloadProgress = p };
            }
            StateChanged?.Invoke(progressSnapshot);
            progress?.Report(p);
        });

        var effectiveCheck = check;
        try
        {
            var (stagedExe, winner) = await client.DownloadAndStageAsync(
                check,
                combinedProgress,
                refreshed =>
                {
                    effectiveCheck = refreshed;
                    DesktopUpdateSnapshot refreshedSnapshot;
                    lock (_gate)
                    {
                        refreshedSnapshot = _snapshot = _snapshot with { Available = refreshed };
                    }
                    StateChanged?.Invoke(refreshedSnapshot);
                    AvailableChanged?.Invoke(refreshed);
                },
                linkedCts.Token).ConfigureAwait(false);
            Log.ZLogInformation($"Downloaded JeekPhoto v{effectiveCheck.Manifest.Version} from {winner.Name}; preparing self-update");
            await prepareShutdown().ConfigureAwait(false);
            client.LaunchApplyUpdate(stagedExe, targetDir);
            Environment.Exit(0);
            return winner.Name;
        }
        catch (OperationCanceledException)
        {
            DesktopUpdateSnapshot restored;
            lock (_gate)
            {
                restored = _snapshot = _snapshot with
                {
                    State = _snapshot.Available is not null ? DesktopUpdateState.Available : DesktopUpdateState.Idle,
                    DownloadProgress = null,
                };
            }
            StateChanged?.Invoke(restored);
            throw;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Desktop update download/apply failed: {ex.Message}");
            var formatted = ErrorDiagnostics.Format(
                summary: "下载或安装更新失败",
                operation: "下载并应用桌面端更新",
                error: ex,
                extra: effectiveCheck is null ? null : [("目标版本", $"v{effectiveCheck.Manifest.Version}")]);
            UpdateErrorState(formatted, effectiveCheck, DesktopUpdateErrorKind.Download);
            throw;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_activeDownloadCts, linkedCts))
                    _activeDownloadCts = null;
            }
            linkedCts.Dispose();
        }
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
                LastError = message,
                LastErrorKind = errorKind,
                DownloadProgress = null,
            };
        }
        StateChanged?.Invoke(errorSnapshot);
    }

    private void RestoreIdleOrAvailableAfterCancel()
    {
        DesktopUpdateSnapshot restored;
        lock (_gate)
        {
            if (_snapshot.State != DesktopUpdateState.Checking)
                return;
            restored = _snapshot = _snapshot with
            {
                State = _snapshot.Available is not null ? DesktopUpdateState.Available : DesktopUpdateState.Idle,
                DownloadProgress = null,
            };
        }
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

    private void BuildClients(bool disableMirror)
    {
        var desktopSources = SelectSources(
            UpdateSources.ForGitHubAndCnb(
                githubRepo: GitHubRepo,
                cnbRepo: CnbRepo,
                releaseTag: ReleaseTag,
                manifestFileName: DesktopManifestFile,
                packageFileName: DesktopPackageFile),
            disableMirror);

        _client = new AppUpdateClient(new UpdateOptions
        {
            Sources = desktopSources,
            AppExeName = "JeekPhoto.exe",
            StagingRoot = Path.Combine(_paths.DataDirectory, "update"),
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

        _companionApk = new CompanionPackageSync(new CompanionPackageSyncOptions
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
}
