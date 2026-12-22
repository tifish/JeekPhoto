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
/// version. Replaces files via the newly extracted EXE's --apply-update mode (no PowerShell script).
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

    private readonly RemotePhotoSource? _source;
    private readonly BrowserViewModel? _browser;
    private readonly AppUpdateClient _onlineClient;

    public ViewerUpdater(RemotePhotoSource? source, BrowserViewModel? browser)
    {
        _source = source;
        _browser = browser;
        _onlineClient = new AppUpdateClient(new UpdateOptions
        {
            Sources = UpdateSources.ForGitHubAndCnb(
                githubRepo: GitHubRepo,
                cnbRepo: CnbRepo,
                releaseTag: ReleaseTag,
                manifestFileName: ViewerManifestFile,
                packageFileName: ViewerPackageFile),
            AppExeName = "JeekPhotoViewer.exe",
            StagingRoot = Path.Combine(Program.DataDirectory, "update"),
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

    public void CleanUp() => _onlineClient.CleanUp(AppContext.BaseDirectory);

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
            if (_browser is not null)
                _browser.Update = new PageAction(Localizer.Get(LocKeys.Update_ActionLabelV, serverRelease.VersionCode), () => InstallFromServerAsync(serverRelease, progress: null));
            return serverRelease;
        }

        if (onlineRelease is not null)
        {
            Available = null;
            AvailableOnline = onlineRelease;
            if (_browser is not null)
                _browser.Update = new PageAction(Localizer.Get(LocKeys.Update_ActionLabel, onlineRelease.Manifest.DisplayVersion), () => InstallFromOnlineAsync(onlineRelease, progress: null));
            return new AppRelease("JeekPhotoViewer", onlineRelease.Manifest.Version, onlineRelease.Manifest.DisplayVersion, onlineRelease.Manifest.Size, onlineRelease.Manifest.Sha256 ?? "");
        }

        return null;
    }

    public void RefreshActionLabel()
    {
        if (_browser?.Update is null)
            return;
        if (Available is { } serverRelease)
            _browser.Update = _browser.Update with { Label = Localizer.Get(LocKeys.Update_ActionLabelV, serverRelease.VersionCode) };
        else if (AvailableOnline is { } onlineRelease)
            _browser.Update = _browser.Update with { Label = Localizer.Get(LocKeys.Update_ActionLabel, onlineRelease.Manifest.DisplayVersion) };
    }

    /// <summary>Installs the offered release (the update button; Debug MCP).</summary>
    public Task InstallAvailableAsync(IProgress<UpdateDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (Available is { } serverRelease)
            return InstallFromServerAsync(serverRelease, progress, cancellationToken);
        if (AvailableOnline is { } onlineRelease)
            return InstallFromOnlineAsync(onlineRelease, progress, cancellationToken);
        return Task.CompletedTask;
    }

    private async Task InstallFromOnlineAsync(
        UpdateCheckResult check,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        var target = AppContext.BaseDirectory;
        if (!SelfUpdateApplier.IsDirectoryWritable(target))
        {
            var msg = Localizer.Get(LocKeys.Update_DirNotWritable, target);
            _browser?.ShowToast(msg);
            throw new InvalidOperationException(msg);
        }

        var effectiveCheck = check;
        try
        {
            _browser?.ShowToast(Localizer.Get(LocKeys.Update_DownloadingToast, effectiveCheck.Manifest.DisplayVersion));
            var (stagedExe, winner) = await _onlineClient.DownloadAndStageAsync(
                check,
                progress,
                refreshed =>
                {
                    effectiveCheck = refreshed;
                    AvailableOnline = refreshed;
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        RefreshActionLabel();
                        _browser?.ShowToast(Localizer.Get(LocKeys.Update_DownloadingToast, refreshed.Manifest.DisplayVersion));
                    });
                },
                cancellationToken);
            Log.ZLogInformation($"Updating JeekPhotoViewer to v{effectiveCheck.Manifest.Version} from {winner.Name}; exiting");
            await PrepareForExitAsync();
            _onlineClient.LaunchApplyUpdate(stagedExe, target);
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Online update failed");
            _browser?.ShowToast(Localizer.Get(LocKeys.About_UpdateFailed, ex.Message));
            throw;
        }
    }

    private async Task InstallFromServerAsync(AppRelease release, IProgress<UpdateDownloadProgress>? progress, CancellationToken cancellationToken = default)
    {
        if (_source is null)
            throw new InvalidOperationException(Localizer.Get(LocKeys.Update_NotConnected));

        var target = AppContext.BaseDirectory;
        if (!SelfUpdateApplier.IsDirectoryWritable(target))
        {
            var msg = Localizer.Get(LocKeys.Update_ViewerDirNotWritable, target);
            _browser?.ShowToast(msg);
            throw new InvalidOperationException(msg);
        }

        var work = Path.Combine(Program.DataDirectory, "update");
        try
        {
            if (Directory.Exists(work))
                Directory.Delete(work, recursive: true);
            Directory.CreateDirectory(work);
            var zip = Path.Combine(work, "JeekPhotoViewer.zip");
            _browser?.ShowToast(Localizer.Get(LocKeys.Update_DownloadingMbToast, release.Size / 1024.0 / 1024));
            using (var response = await _source.Connection.SendAsync(host => new HttpRequestMessage(HttpMethod.Get, host + "/api/v1/app/windows/zip"),
                       HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                response.EnsureSuccessStatusCode();
                var totalBytes = response.Content.Headers.ContentLength ?? (release.Size > 0 ? release.Size : (long?)null);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var file = File.Create(zip);
                var buffer = new byte[81920];
                long received = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    received += read;
                    var elapsed = sw.Elapsed.TotalSeconds;
                    progress?.Report(new UpdateDownloadProgress("paired", 1, 1, received, totalBytes, elapsed > 0.05 ? received / elapsed : 0));
                }
            }

            string sha256;
            await using (var stream = File.OpenRead(zip))
                sha256 = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
            if (!sha256.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                var msg = Localizer.Get(LocKeys.Update_HashMismatch);
                _browser?.ShowToast(msg);
                throw new InvalidOperationException(msg);
            }

            var unpacked = Path.Combine(work, "extracted");
            await Task.Run(() => ZipFile.ExtractToDirectory(zip, unpacked), cancellationToken);
            var stagedExe = Directory.EnumerateFiles(unpacked, "JeekPhotoViewer.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (stagedExe is null)
            {
                var msg = Localizer.Get(LocKeys.Update_IncompletePackage);
                _browser?.ShowToast(msg);
                throw new InvalidOperationException(msg);
            }

            Log.ZLogInformation($"Updating JeekPhotoViewer to v{release.VersionCode} from paired server; exiting");
            await PrepareForExitAsync();
            SelfUpdateApplier.LaunchApplyUpdate(stagedExe, target);
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Update failed");
            _browser?.ShowToast(Localizer.Get(LocKeys.About_UpdateFailed, ex.Message));
            throw;
        }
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
