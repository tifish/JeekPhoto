using System.IO.Compression;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client;
using JeekPhoto.Client.Remote;
using JeekPhoto.Client.ViewModels;
using JeekPhoto.Core;
using JeekPhoto.Core.Api;
using JeekTools;
using JeekTools.Update;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhotoViewer;

/// <summary>
/// Self-update of the standalone PC viewer: checks both the paired server (/api/v1/app/windows)
/// and the fixed CNB + GitHub latest channel (viewer-latest.json), picking the highest available
/// version. Supports background auto-download with staging reuse, idle-gated auto-install,
/// and one-step manual check/update without secondary confirmation.
/// </summary>
internal sealed class ViewerUpdater
{
    public const string GitHubRepo = UpdateChannels.GitHubRepo;
    public const string CnbRepo = UpdateChannels.CnbRepo;
    public const string ReleaseTag = UpdateChannels.ReleaseTag;
    public const string ViewerManifestFile = UpdateChannels.ViewerManifestFile;
    public const string ViewerPackageFile = UpdateChannels.ViewerPackageFile;
    public const string AndroidManifestFile = UpdateChannels.AndroidManifestFile;
    public const string AndroidPackageFile = UpdateChannels.AndroidPackageFile;

    private static readonly ILogger Log = LogManager.CreateLogger(nameof(ViewerUpdater));
    private static readonly TimeSpan[] BackgroundDownloadBackoff =
    [
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30),
    ];

    private readonly RemotePhotoSource? _source;
    private readonly BrowserViewModel? _browser;
    private readonly Func<ViewerAutoUpdateIdleState>? _captureIdleState;
    private readonly AppUpdateClient _onlineClient;
    private readonly StagedUpdateStore _stagedStore;
    private readonly Lock _gate = new();

    private bool _autoDownloadUpdates;
    private StagedUpdateRecord? _stagedUpdate;
    private CancellationTokenSource? _activeDownloadCts;
    private Task<StagedUpdateRecord>? _activeDownloadTask;
    private int _activeDownloadVersion;
    private bool _activeDownloadIsBackground;
    private bool _applying;
    private int _backgroundDownloadFailures;
    private DateTimeOffset? _nextBackgroundDownloadRetryUtc;

    public ViewerUpdater(
        RemotePhotoSource? source,
        BrowserViewModel? browser,
        Func<ViewerAutoUpdateIdleState>? captureIdleState = null)
    {
        _source = source;
        _browser = browser;
        _captureIdleState = captureIdleState;
        _autoDownloadUpdates = source?.Config.AutoDownloadUpdates ?? true;
        var stagingRoot = Path.Combine(Program.DataDirectory, "update");
        _stagedStore = new StagedUpdateStore(stagingRoot, "JeekPhotoViewer.exe");
        _onlineClient = new AppUpdateClient(new UpdateOptions
        {
            Sources = UpdateSources.ForGitHubAndCnb(
                githubRepo: GitHubRepo,
                cnbRepo: CnbRepo,
                releaseTag: ReleaseTag,
                manifestFileName: ViewerManifestFile,
                packageFileName: ViewerPackageFile),
            AppExeName = "JeekPhotoViewer.exe",
            StagingRoot = stagingRoot,
            PreferredSourceCachePath = Path.Combine(Program.DataDirectory, "update-source.json"),
            UserAgent = $"JeekPhotoViewer/{CurrentVersion}",
        });
    }

    public static int CurrentVersion => UpdateVersion.ReadMajor(Assembly.GetEntryAssembly());

    public static bool IsDev => UpdateVersion.IsDevVersion(CurrentVersion);

    public static DateTimeOffset? BuildTime { get; } = UpdateVersion.ReadBuildTime(Assembly.GetEntryAssembly());

    public static string? BuildTimeText { get; } = UpdateVersion.FormatBuildTime(BuildTime);

    public static string DisplayVersion { get; } = UpdateVersion.FormatVersionDisplay(CurrentVersion, BuildTime);

    public static CompanionDownloadResolver CreateMobileDownloadResolver() => new(
        UpdateSources.ForGitHubAndCnb(
            githubRepo: GitHubRepo,
            cnbRepo: CnbRepo,
            releaseTag: ReleaseTag,
            manifestFileName: AndroidManifestFile,
            packageFileName: AndroidPackageFile),
        userAgent: $"JeekPhotoViewer/{CurrentVersion}");

    /// <summary>The paired-server release offered when it is newer than this build.</summary>
    public AppRelease? Available { get; private set; }

    /// <summary>The CNB/GitHub release offered when it is newer than this build.</summary>
    public UpdateCheckResult? AvailableOnline { get; private set; }

    public StagedUpdateRecord? StagedUpdate
    {
        get
        {
            lock (_gate)
                return _stagedUpdate;
        }
    }

    public bool IsReadyToInstall => StagedUpdate is { } staged && File.Exists(staged.StagedExePath);

    public void CleanUp() =>
        _stagedStore.CleanUpOnStartup(CurrentVersion, IsDev, AppContext.BaseDirectory, _onlineClient.CleanUp);

    public void SetAutoDownloadUpdates(bool enabled)
    {
        CancellationTokenSource? cancelBackground = null;
        bool shouldStartDownload = false;

        lock (_gate)
        {
            if (_autoDownloadUpdates == enabled)
                return;
            _autoDownloadUpdates = enabled;
            _backgroundDownloadFailures = 0;
            _nextBackgroundDownloadRetryUtc = null;
            if (!enabled && _activeDownloadIsBackground && _activeDownloadCts is not null)
                cancelBackground = _activeDownloadCts;
            else if (enabled && !IsDev && !_applying && _stagedUpdate is null && (Available is not null || AvailableOnline is not null))
                shouldStartDownload = true;
        }

        if (cancelBackground is not null)
        {
            try { cancelBackground.Cancel(); } catch (ObjectDisposedException) { }
        }

        if (shouldStartDownload)
            _ = StartBackgroundDownloadAsync();
        else if (enabled && IsReadyToInstall)
            _ = TryAutoApplyIfIdleAsync();
    }

    public async Task<AppRelease?> CheckAsync(bool manual = false, CancellationToken cancellationToken = default)
    {
        AppRelease? serverRelease = null;
        if (_source is not null)
        {
            try
            {
                using var response = await _source.Connection.SendAsync(host => new HttpRequestMessage(HttpMethod.Get, host + "/api/v1/app/windows"), cancellationToken: cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    var candidate = await response.Content.ReadFromJsonAsync(ApiJsonContext.Default.AppRelease, cancellationToken);
                    if (candidate is not null && (manual || !IsDev) && candidate.VersionCode > CurrentVersion)
                        serverRelease = candidate;
                }
            }
            catch (Exception ex)
            {
                Log.ZLogDebug($"Paired server update check failed: {ex.Message}");
            }
        }

        UpdateCheckResult? onlineRelease = null;
        try
        {
            onlineRelease = await _onlineClient.CheckAsync(allowDevCheck: manual, cancellationToken);
        }
        catch (Exception ex)
        {
            Log.ZLogDebug($"Online update check failed: {ex.Message}");
        }

        if (serverRelease is not null && (onlineRelease is null || serverRelease.VersionCode >= onlineRelease.Manifest.Version))
        {
            Available = serverRelease;
            AvailableOnline = null;
            StagedUpdateRecord? cached = null;
            if (_stagedStore.TryMatchRelease((int)serverRelease.VersionCode, serverRelease.Size, serverRelease.Sha256, CurrentVersion, out var matched))
                cached = matched;

            bool autoDownload;
            lock (_gate)
            {
                _stagedUpdate = cached;
                autoDownload = _autoDownloadUpdates;
            }

            UpdateBrowserAction();
            if (!manual && autoDownload && !IsDev)
            {
                if (cached is not null)
                    _ = TryAutoApplyIfIdleAsync();
                else
                    _ = StartBackgroundDownloadAsync();
            }
            return serverRelease;
        }

        if (onlineRelease is not null)
        {
            Available = null;
            AvailableOnline = onlineRelease;
            StagedUpdateRecord? cached = null;
            if (_stagedStore.TryMatchManifest(onlineRelease.Manifest, CurrentVersion, out var matched))
                cached = matched;

            bool autoDownload;
            lock (_gate)
            {
                _stagedUpdate = cached;
                autoDownload = _autoDownloadUpdates;
            }

            UpdateBrowserAction();
            if (!manual && autoDownload && !IsDev)
            {
                if (cached is not null)
                    _ = TryAutoApplyIfIdleAsync();
                else
                    _ = StartBackgroundDownloadAsync();
            }
            return new AppRelease("JeekPhotoViewer", onlineRelease.Manifest.Version, onlineRelease.Manifest.DisplayVersion, onlineRelease.Manifest.Size, onlineRelease.Manifest.Sha256 ?? "");
        }

        return null;
    }

    public void RefreshActionLabel() => UpdateBrowserAction();

    private void UpdateBrowserAction()
    {
        if (_browser is null)
            return;

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_browser is null)
                return;
            var ready = IsReadyToInstall;
            if (Available is { } serverRelease)
            {
                var label = ready
                    ? Localizer.Get(LocKeys.Update_ActionReadyLabelV, serverRelease.VersionCode)
                    : Localizer.Get(LocKeys.Update_ActionLabelV, serverRelease.VersionCode);
                _browser.Update = new PageAction(label, () => InstallAvailableAsync());
            }
            else if (AvailableOnline is { } onlineRelease)
            {
                var label = ready
                    ? Localizer.Get(LocKeys.Update_ActionReadyLabel, onlineRelease.Manifest.DisplayVersion)
                    : Localizer.Get(LocKeys.Update_ActionLabel, onlineRelease.Manifest.DisplayVersion);
                _browser.Update = new PageAction(label, () => InstallAvailableAsync());
            }
        });
    }

    /// <summary>Installs the offered release directly (reusing staged package if ready; no confirmation).</summary>
    public async Task InstallAvailableAsync(IProgress<UpdateDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var staged = await EnsureAvailableStagedAsync(isBackground: false, progress, cancellationToken);
        if (staged is null)
            return;
        await ApplyStagedAsync(staged, showToastOnError: true, cancellationToken);
    }

    public async Task<bool> TryAutoApplyIfIdleAsync(CancellationToken cancellationToken = default)
    {
        StagedUpdateRecord? staged;
        bool autoDownload;
        lock (_gate)
        {
            autoDownload = _autoDownloadUpdates;
            staged = _stagedUpdate;
            if (!autoDownload || _applying || staged is null)
                return false;
        }

        if (_captureIdleState is null)
            return false;

        var idleState = await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(_captureIdleState);
        var decision = AutoUpdateIdlePolicy.EvaluateViewer(
            idleState with { AutoDownloadEnabled = autoDownload, IsDevBuild = IsDev });
        if (!decision.CanAutoInstall)
            return false;

        if (!File.Exists(staged.StagedExePath))
        {
            _stagedStore.CleanUpIncomplete();
            lock (_gate)
                _stagedUpdate = null;
            UpdateBrowserAction();
            return false;
        }

        if (!SelfUpdateApplier.IsDirectoryWritable(AppContext.BaseDirectory))
            return false;

        Log.ZLogInformation($"JeekPhotoViewer is idle; automatically applying staged update {staged.DisplayVersion}");
        await ApplyStagedAsync(staged, showToastOnError: false, cancellationToken);
        return true;
    }

    private async Task StartBackgroundDownloadAsync()
    {
        lock (_gate)
        {
            if (!_autoDownloadUpdates || _applying)
                return;
            if (_nextBackgroundDownloadRetryUtc is { } retryAt && DateTimeOffset.UtcNow < retryAt)
                return;
        }

        try
        {
            var staged = await EnsureAvailableStagedAsync(isBackground: true, progress: null, CancellationToken.None);
            if (staged is not null)
            {
                UpdateBrowserAction();
                await TryAutoApplyIfIdleAsync();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Background viewer update download failed: {ex.Message}");
        }
    }

    private async Task<StagedUpdateRecord?> EnsureAvailableStagedAsync(
        bool isBackground,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var serverRelease = Available;
        var onlineRelease = AvailableOnline;
        if (serverRelease is null && onlineRelease is null)
            return null;

        var targetVersion = serverRelease is not null ? (int)serverRelease.VersionCode : onlineRelease!.Manifest.Version;

        // Reuse valid staged package if already on disk.
        if (serverRelease is not null
            && _stagedStore.TryMatchRelease((int)serverRelease.VersionCode, serverRelease.Size, serverRelease.Sha256, CurrentVersion, out var cachedServer)
            && cachedServer is not null)
        {
            lock (_gate)
                _stagedUpdate = cachedServer;
            return cachedServer;
        }

        if (onlineRelease is not null
            && _stagedStore.TryMatchManifest(onlineRelease.Manifest, CurrentVersion, out var cachedOnline)
            && cachedOnline is not null)
        {
            lock (_gate)
                _stagedUpdate = cachedOnline;
            return cachedOnline;
        }

        Task<StagedUpdateRecord>? existingTask = null;
        CancellationTokenSource? staleBackgroundCts = null;

        lock (_gate)
        {
            if (_activeDownloadTask is not null && !_activeDownloadTask.IsCompleted)
            {
                if (_activeDownloadVersion == targetVersion)
                {
                    if (!isBackground)
                        _activeDownloadIsBackground = false;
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
                try { await prev; } catch { }
            }
        }

        if (existingTask is not null)
            return await existingTask.WaitAsync(cancellationToken);

        CancellationTokenSource downloadCts;
        Task<StagedUpdateRecord> downloadTask;

        lock (_gate)
        {
            if (_activeDownloadTask is not null && !_activeDownloadTask.IsCompleted && _activeDownloadVersion == targetVersion)
            {
                if (!isBackground)
                    _activeDownloadIsBackground = false;
                existingTask = _activeDownloadTask;
                downloadCts = null!;
                downloadTask = existingTask;
            }
            else
            {
                downloadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _activeDownloadCts = downloadCts;
                _activeDownloadVersion = targetVersion;
                _activeDownloadIsBackground = isBackground;
                downloadTask = serverRelease is not null
                    ? StageFromServerAsync(serverRelease, isBackground, progress, downloadCts)
                    : StageFromOnlineAsync(onlineRelease!, isBackground, progress, downloadCts);
                _activeDownloadTask = downloadTask;
            }
        }

        if (existingTask is not null)
            return await existingTask.WaitAsync(cancellationToken);

        return await downloadTask;
    }

    private async Task<StagedUpdateRecord> StageFromOnlineAsync(
        UpdateCheckResult check,
        bool isBackground,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationTokenSource downloadCts)
    {
        var effectiveCheck = check;
        try
        {
            if (!isBackground)
                _browser?.ShowToast(Localizer.Get(LocKeys.Update_DownloadingToast, effectiveCheck.Manifest.DisplayVersion));

            var (stagedExe, winner) = await _onlineClient.DownloadAndStageAsync(
                check,
                progress,
                refreshed =>
                {
                    effectiveCheck = refreshed;
                    AvailableOnline = refreshed;
                    lock (_gate)
                        _activeDownloadVersion = refreshed.Manifest.Version;
                    UpdateBrowserAction();
                    if (!isBackground)
                    {
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                            _browser?.ShowToast(Localizer.Get(LocKeys.Update_DownloadingToast, refreshed.Manifest.DisplayVersion)));
                    }
                },
                downloadCts.Token);

            var record = _stagedStore.Save(effectiveCheck.Manifest, stagedExe, winner.Name);
            lock (_gate)
            {
                _stagedUpdate = record;
                _backgroundDownloadFailures = 0;
                _nextBackgroundDownloadRetryUtc = null;
            }
            Log.ZLogInformation($"Staged JeekPhotoViewer v{effectiveCheck.Manifest.Version} from {winner.Name}");
            return record;
        }
        catch (OperationCanceledException)
        {
            _stagedStore.CleanUpIncomplete();
            throw;
        }
        catch (Exception ex)
        {
            _stagedStore.CleanUpIncomplete();
            RecordBackgroundFailureIfNeeded();
            Log.ZLogWarning(ex, $"Online update download failed");
            if (!isBackground)
                _browser?.ShowToast(Localizer.Get(LocKeys.About_UpdateFailed, ex.Message));
            throw;
        }
        finally
        {
            ReleaseDownloadSlot(downloadCts);
        }
    }

    private async Task<StagedUpdateRecord> StageFromServerAsync(
        AppRelease release,
        bool isBackground,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationTokenSource downloadCts)
    {
        if (_source is null)
        {
            ReleaseDownloadSlot(downloadCts);
            throw new InvalidOperationException(Localizer.Get(LocKeys.Update_NotConnected));
        }

        var work = _stagedStore.StagingRoot;
        try
        {
            if (Directory.Exists(work))
                Directory.Delete(work, recursive: true);
            Directory.CreateDirectory(work);
            var zip = Path.Combine(work, "JeekPhotoViewer.zip");
            if (!isBackground)
                _browser?.ShowToast(Localizer.Get(LocKeys.Update_DownloadingMbToast, release.Size / 1024.0 / 1024));

            using (var response = await _source.Connection.SendAsync(host => new HttpRequestMessage(HttpMethod.Get, host + "/api/v1/app/windows/zip"),
                       HttpCompletionOption.ResponseHeadersRead, downloadCts.Token))
            {
                response.EnsureSuccessStatusCode();
                var totalBytes = response.Content.Headers.ContentLength ?? (release.Size > 0 ? release.Size : (long?)null);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                await using var input = await response.Content.ReadAsStreamAsync(downloadCts.Token);
                await using var file = File.Create(zip);
                var buffer = new byte[81920];
                long received = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, downloadCts.Token)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), downloadCts.Token);
                    received += read;
                    var elapsed = sw.Elapsed.TotalSeconds;
                    progress?.Report(new UpdateDownloadProgress("paired", 1, 1, received, totalBytes, elapsed > 0.05 ? received / elapsed : 0));
                }
            }

            string sha256;
            await using (var stream = File.OpenRead(zip))
                sha256 = Convert.ToHexString(await SHA256.HashDataAsync(stream, downloadCts.Token));
            if (!sha256.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                var msg = Localizer.Get(LocKeys.Update_HashMismatch);
                if (!isBackground)
                    _browser?.ShowToast(msg);
                throw new InvalidOperationException(msg);
            }

            var unpacked = Path.Combine(work, "extracted");
            await Task.Run(() => ZipFile.ExtractToDirectory(zip, unpacked), downloadCts.Token);
            var stagedExe = Directory.EnumerateFiles(unpacked, "JeekPhotoViewer.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (stagedExe is null)
            {
                var msg = Localizer.Get(LocKeys.Update_IncompletePackage);
                if (!isBackground)
                    _browser?.ShowToast(msg);
                throw new InvalidOperationException(msg);
            }

            var record = new StagedUpdateRecord
            {
                Version = (int)release.VersionCode,
                DisplayVersion = $"v{release.VersionCode}",
                Size = release.Size,
                Sha256 = release.Sha256 ?? "",
                FileName = ViewerPackageFile,
                StagedExePath = Path.GetFullPath(stagedExe),
                SourceName = "paired",
                StagedAtUtc = DateTimeOffset.UtcNow,
            };
            _stagedStore.Save(record);

            lock (_gate)
            {
                _stagedUpdate = record;
                _backgroundDownloadFailures = 0;
                _nextBackgroundDownloadRetryUtc = null;
            }
            Log.ZLogInformation($"Staged JeekPhotoViewer v{release.VersionCode} from paired server");
            return record;
        }
        catch (OperationCanceledException)
        {
            _stagedStore.CleanUpIncomplete();
            throw;
        }
        catch (Exception ex)
        {
            _stagedStore.CleanUpIncomplete();
            RecordBackgroundFailureIfNeeded();
            Log.ZLogWarning(ex, $"Paired server update download failed");
            if (!isBackground)
                _browser?.ShowToast(Localizer.Get(LocKeys.About_UpdateFailed, ex.Message));
            throw;
        }
        finally
        {
            ReleaseDownloadSlot(downloadCts);
        }
    }

    private async Task ApplyStagedAsync(StagedUpdateRecord staged, bool showToastOnError, CancellationToken cancellationToken)
    {
        var target = AppContext.BaseDirectory;
        if (!SelfUpdateApplier.IsDirectoryWritable(target))
        {
            var msg = Localizer.Get(LocKeys.Update_ViewerDirNotWritable, target);
            if (showToastOnError)
                _browser?.ShowToast(msg);
            throw new InvalidOperationException(msg);
        }

        if (!File.Exists(staged.StagedExePath))
        {
            _stagedStore.CleanUpIncomplete();
            lock (_gate)
                _stagedUpdate = null;
            var msg = Localizer.Get(LocKeys.Update_IncompletePackage);
            if (showToastOnError)
                _browser?.ShowToast(msg);
            throw new FileNotFoundException(msg, staged.StagedExePath);
        }

        lock (_gate)
        {
            if (_applying)
                return;
            _applying = true;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Log.ZLogInformation($"Updating JeekPhotoViewer to {staged.DisplayVersion} from {staged.SourceName}; exiting");
            await PrepareForExitAsync();
            SelfUpdateApplier.LaunchApplyUpdate(staged.StagedExePath, target);
            Environment.Exit(0);
        }
        catch
        {
            lock (_gate)
                _applying = false;
            throw;
        }
    }

    private void RecordBackgroundFailureIfNeeded()
    {
        lock (_gate)
        {
            if (_activeDownloadIsBackground)
            {
                var idx = Math.Min(_backgroundDownloadFailures, BackgroundDownloadBackoff.Length - 1);
                _backgroundDownloadFailures++;
                _nextBackgroundDownloadRetryUtc = DateTimeOffset.UtcNow + BackgroundDownloadBackoff[idx];
            }
        }
    }

    private void ReleaseDownloadSlot(CancellationTokenSource downloadCts)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_activeDownloadCts, downloadCts))
            {
                _activeDownloadCts = null;
                _activeDownloadTask = null;
                _activeDownloadVersion = 0;
                _activeDownloadIsBackground = false;
            }
        }
        downloadCts.Dispose();
    }

    private async Task PrepareForExitAsync()
    {
        try
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                _browser?.CloseViewer();
            });
            await JeekPhoto.Client.Controls.VideoPlayer.StopAllAsync();
            _source?.Dispose();
        }
        catch (Exception)
        {
        }
    }
}
