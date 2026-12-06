using System.IO.Compression;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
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
    public const string GitHubRepo = "tifish/JeekPhoto";
    public const string CnbRepo = "tifish-dev/JeekPhoto";
    public const string ReleaseTag = "latest";
    public const string ViewerManifestFile = "viewer-latest.json";
    public const string ViewerPackageFile = "JeekPhotoViewer-win-x64.zip";
    public const string AndroidManifestFile = "android-latest.json";
    public const string AndroidPackageFile = "JeekPhoto-android.apk";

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
                using var response = await _source.Connection.SendAsync(host => new HttpRequestMessage(HttpMethod.Get, host + "/api/v1/app/windows"));
                if (response.IsSuccessStatusCode)
                {
                    var candidate = await response.Content.ReadFromJsonAsync(ApiJsonContext.Default.AppRelease, cancellationToken);
                    if (candidate is not null && candidate.VersionCode > CurrentVersion)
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
                _browser.Update = new PageAction($"更新到 v{serverRelease.VersionCode}", () => InstallFromServerAsync(serverRelease));
            return serverRelease;
        }

        if (onlineRelease is not null)
        {
            Available = null;
            AvailableOnline = onlineRelease;
            if (_browser is not null)
                _browser.Update = new PageAction($"更新到 {onlineRelease.Manifest.DisplayVersion}", () => InstallFromOnlineAsync(onlineRelease, progress: null));
            return new AppRelease("JeekPhotoViewer", onlineRelease.Manifest.Version, onlineRelease.Manifest.DisplayVersion, onlineRelease.Manifest.Size, onlineRelease.Manifest.Sha256 ?? "");
        }

        return null;
    }

    /// <summary>Installs the offered release (the update button; Debug MCP).</summary>
    public Task InstallAvailableAsync(IProgress<UpdateDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (Available is { } serverRelease)
            return InstallFromServerAsync(serverRelease, cancellationToken);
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
            _browser?.ShowToast($"不能写入 {target}，请手动下载最新版本覆盖安装。");
            return;
        }

        try
        {
            _browser?.ShowToast($"正在下载 {check.Manifest.DisplayVersion}…");
            var (stagedExe, winner) = await _onlineClient.DownloadAndStageAsync(check, progress, cancellationToken);
            Log.ZLogInformation($"Updating JeekPhotoViewer to v{check.Manifest.Version} from {winner.Name}; exiting");
            _onlineClient.LaunchApplyUpdate(stagedExe, target);
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Online update failed");
            _browser?.ShowToast($"更新失败：{ex.Message}");
            throw;
        }
    }

    private async Task InstallFromServerAsync(AppRelease release, CancellationToken cancellationToken = default)
    {
        if (_source is null)
            return;

        var target = AppContext.BaseDirectory;
        if (!SelfUpdateApplier.IsDirectoryWritable(target))
        {
            _browser?.ShowToast($"不能写入 {target}，请在浏览器里从服务器的下载页下载新版本。");
            return;
        }

        var work = Path.Combine(Program.DataDirectory, "update");
        try
        {
            if (Directory.Exists(work))
                Directory.Delete(work, recursive: true);
            Directory.CreateDirectory(work);
            var zip = Path.Combine(work, "JeekPhotoViewer.zip");
            _browser?.ShowToast($"正在下载 {release.Size / 1024.0 / 1024:0} MB…");
            using (var response = await _source.Connection.SendAsync(host => new HttpRequestMessage(HttpMethod.Get, host + "/api/v1/app/windows/zip"),
                       HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                await using var file = File.Create(zip);
                await response.Content.CopyToAsync(file, cancellationToken);
            }

            string sha256;
            await using (var stream = File.OpenRead(zip))
                sha256 = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
            if (!sha256.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                _browser?.ShowToast("下载的文件校验失败，请稍后再试。");
                return;
            }

            var unpacked = Path.Combine(work, "extracted");
            await Task.Run(() => ZipFile.ExtractToDirectory(zip, unpacked), cancellationToken);
            var stagedExe = Directory.EnumerateFiles(unpacked, "JeekPhotoViewer.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (stagedExe is null)
            {
                _browser?.ShowToast("安装包不完整。");
                return;
            }

            Log.ZLogInformation($"Updating JeekPhotoViewer to v{release.VersionCode} from paired server; exiting");
            SelfUpdateApplier.LaunchApplyUpdate(stagedExe, target);
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Update failed");
            _browser?.ShowToast($"更新失败：{ex.Message}");
        }
    }
}
