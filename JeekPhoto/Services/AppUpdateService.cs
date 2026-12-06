using JeekPhoto.Core;
using JeekTools;
using JeekTools.Update;
using Microsoft.Extensions.Logging;
using ZLogger;
using AppPaths = JeekPhoto.Core.AppPaths;

namespace JeekPhoto.Services;

/// <summary>
/// Manages desktop self-update (CNB + GitHub fixed latest channel with EXE --apply-update)
/// and companion Android QR download resolution (CNB vs GitHub speed probe).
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

    private readonly AppUpdateClient _client;
    private readonly CompanionDownloadResolver _mobileResolver;
    private readonly CompanionPackageSync _companionApk;

    public AppUpdateService(AppPaths paths)
    {
        var userAgent = $"JeekPhoto/{AppVersion.Major}";
        var preferredSourceCachePath = Path.Combine(paths.DataDirectory, "update-source.json");
        _client = new AppUpdateClient(new UpdateOptions
        {
            Sources = UpdateSources.ForGitHubAndCnb(
                githubRepo: GitHubRepo,
                cnbRepo: CnbRepo,
                releaseTag: ReleaseTag,
                manifestFileName: DesktopManifestFile,
                packageFileName: DesktopPackageFile),
            AppExeName = "JeekPhoto.exe",
            StagingRoot = Path.Combine(paths.DataDirectory, "update"),
            PreferredSourceCachePath = preferredSourceCachePath,
            UserAgent = userAgent,
        });

        var androidSources = UpdateSources.ForGitHubAndCnb(
            githubRepo: GitHubRepo,
            cnbRepo: CnbRepo,
            releaseTag: ReleaseTag,
            manifestFileName: AndroidManifestFile,
            packageFileName: AndroidPackageFile);

        _mobileResolver = new CompanionDownloadResolver(androidSources, userAgent: userAgent);
        _companionApk = new CompanionPackageSync(new CompanionPackageSyncOptions
        {
            Sources = androidSources,
            Directory = paths.AndroidDirectory,
            ApplicationId = AndroidApplicationId,
            ApkFileName = AndroidPackageFile,
            UserAgent = userAgent,
            PreferredSourceCachePath = preferredSourceCachePath,
            LogInfo = message => Log.ZLogInformation($"{message}"),
            LogWarning = (message, ex) => Log.ZLogWarning(ex, $"{message}"),
        });
    }

    public CompanionDownloadResolver MobileDownloadResolver => _mobileResolver;

    public CompanionPackageSync CompanionApk => _companionApk;

    /// <summary>Ensures the PC's Android APK directory always holds at least the latest published APK.</summary>
    public Task<CompanionSyncResult> SyncCompanionApkAsync(
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        _companionApk.SyncLatestAsync(progress, cancellationToken);

    public UpdateCheckResult? Available { get; private set; }

    public event Action<UpdateCheckResult?>? AvailableChanged;

    /// <summary>Preserves runtime user data, cache, models, logs, and deployed LAN packages during self-update.</summary>
    public static bool IsUpdatePayloadFile(string relativePath) => UpdateChannels.IsDesktopPayloadFile(relativePath);

    public void CleanUp() => _client.CleanUp(AppContext.BaseDirectory);

    public async Task<UpdateCheckResult?> CheckAsync(bool manual = false, CancellationToken cancellationToken = default)
    {
        var result = await _client.CheckAsync(allowDevCheck: manual, cancellationToken).ConfigureAwait(false);
        if (result is not null && !AppVersion.IsDev)
        {
            Available = result;
            AvailableChanged?.Invoke(result);
        }
        else if (manual && result is not null)
        {
            Available = result;
            AvailableChanged?.Invoke(result);
        }

        return result;
    }

    public async Task<string> DownloadAndApplyAsync(
        UpdateCheckResult check,
        Func<Task> prepareShutdown,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var targetDir = AppContext.BaseDirectory;
        if (!SelfUpdateApplier.IsDirectoryWritable(targetDir))
            throw new InvalidOperationException($"无法写入程序目录 {targetDir}，请手动下载最新版本覆盖安装。");

        var (stagedExe, winner) = await _client.DownloadAndStageAsync(check, progress, cancellationToken).ConfigureAwait(false);
        Log.ZLogInformation($"Downloaded JeekPhoto v{check.Manifest.Version} from {winner.Name}; preparing self-update");
        await prepareShutdown().ConfigureAwait(false);
        _client.LaunchApplyUpdate(stagedExe, targetDir);
        Environment.Exit(0);
        return winner.Name;
    }
}
