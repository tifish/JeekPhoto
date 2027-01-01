using JeekPhoto.Client;
using JeekPhoto.Client.Remote;
using JeekPhoto.Core;
using JeekPhoto.Services;
using JeekTools.Update;

namespace JeekPhoto.Tests;

public sealed class AutoUpdateBehaviorTests : IDisposable
{
    private readonly string _root;

    public AutoUpdateBehaviorTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"JeekPhotoAutoUpdateTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }

    private static UpdateCheckResult CreateCheckResult(int version, string sha256 = "ABCDEF0123456789", long size = 1024)
    {
        var manifest = new ReleaseManifest(
            Version: version,
            DisplayVersion: $"v{version}",
            Tag: "latest",
            FileName: "JeekPhoto-desktop-win-x64.zip",
            Size: size,
            Sha256: sha256,
            Notes: $"Release notes for v{version}");
        var source = new UpdateSource(
            "cnb",
            "https://cnb.cool/tifish-dev/JeekPhoto/-/releases/download/latest/desktop-latest.json",
            "https://cnb.cool/tifish-dev/JeekPhoto/-/releases/download/latest/JeekPhoto-desktop-win-x64.zip");
        return new UpdateCheckResult(manifest, source, [source]);
    }

    [Fact]
    public void RemoteConfig_AutoDownloadUpdates_DefaultsTrueAndPersists()
    {
        var path = Path.Combine(_root, "Pairing.json");
        File.WriteAllText(path, """{"ServerName":"PC","Fingerprint":"abcd","ProtectedToken":"x"}""");
        var legacy = new RemoteConfig();
        Assert.True(legacy.AutoDownloadUpdates);

        var config = new RemoteConfig
        {
            ServerName = "PC",
            Fingerprint = "0123456789abcdef",
            Token = "secret-token",
            AutoDownloadUpdates = false,
        };
        config.Save(path);

        var reloaded = RemoteConfig.Load(path);
        Assert.NotNull(reloaded);
        Assert.False(reloaded!.AutoDownloadUpdates);

        // Legacy JSON missing AutoDownloadUpdates field must default to true.
        var jsonWithoutField = File.ReadAllText(path).Replace("\"AutoDownloadUpdates\": false,", "");
        File.WriteAllText(path, jsonWithoutField);
        var migrated = RemoteConfig.Load(path);
        Assert.NotNull(migrated);
        Assert.True(migrated!.AutoDownloadUpdates);
    }

    [Fact]
    public void IdlePolicy_DesktopServer_BlocksOnBrowserOrAnyBackgroundTask_AndAllowsWhenCompletelyIdle()
    {
        var idle = new DesktopAutoUpdateIdleState(AutoDownloadEnabled: true);
        var ok = AutoUpdateIdlePolicy.EvaluateDesktopServer(idle);
        Assert.True(ok.CanAutoInstall);
        Assert.Empty(ok.Reasons);

        AssertBlocked(idle with { AutoDownloadEnabled = false }, AutoUpdateBlockReason.AutoDownloadDisabled);
        AssertBlocked(idle with { IsDevBuild = true }, AutoUpdateBlockReason.DevBuild);
        AssertBlocked(idle with { BrowserWindowOpen = true }, AutoUpdateBlockReason.BrowserWindowOpen);
        AssertBlocked(idle with { InteractiveWindowOpen = true }, AutoUpdateBlockReason.InteractiveWindowOpen);
        AssertBlocked(idle with { Scanning = true }, AutoUpdateBlockReason.Scanning);
        AssertBlocked(idle with { ActiveImageWorkers = 2 }, AutoUpdateBlockReason.ImageGenerationActive);
        AssertBlocked(idle with { VideoConversionActive = true }, AutoUpdateBlockReason.VideoConversionActive);
        AssertBlocked(idle with { ContentIndexingActive = true }, AutoUpdateBlockReason.ContentIndexingActive);
        AssertBlocked(idle with { FaceProcessingActive = true }, AutoUpdateBlockReason.FaceProcessingActive);
        AssertBlocked(idle with { SyncActive = true }, AutoUpdateBlockReason.SyncActive);
        AssertBlocked(idle with { ClientRequestActive = true }, AutoUpdateBlockReason.ClientRequestActive);
        AssertBlocked(idle with { ModelInstallActive = true }, AutoUpdateBlockReason.ModelInstallActive);
        AssertBlocked(idle with { CompanionApkSyncActive = true }, AutoUpdateBlockReason.CompanionApkSyncActive);

        static void AssertBlocked(DesktopAutoUpdateIdleState state, AutoUpdateBlockReason expected)
        {
            var decision = AutoUpdateIdlePolicy.EvaluateDesktopServer(state);
            Assert.False(decision.CanAutoInstall);
            Assert.Contains(expected, decision.Reasons);
        }
    }

    [Fact]
    public void IdlePolicy_Viewer_BlocksOnBrowserDialogOfflineOrPlayback_AndAllowsWhenIdle()
    {
        var idle = new ViewerAutoUpdateIdleState(AutoDownloadEnabled: true);
        var ok = AutoUpdateIdlePolicy.EvaluateViewer(idle);
        Assert.True(ok.CanAutoInstall);
        Assert.Empty(ok.Reasons);

        Assert.Contains(AutoUpdateBlockReason.AutoDownloadDisabled,
            AutoUpdateIdlePolicy.EvaluateViewer(idle with { AutoDownloadEnabled = false }).Reasons);
        Assert.Contains(AutoUpdateBlockReason.BrowserWindowOpen,
            AutoUpdateIdlePolicy.EvaluateViewer(idle with { BrowserWindowOpen = true }).Reasons);
        Assert.Contains(AutoUpdateBlockReason.InteractiveWindowOpen,
            AutoUpdateIdlePolicy.EvaluateViewer(idle with { PairOrDialogWindowOpen = true }).Reasons);
        Assert.Contains(AutoUpdateBlockReason.OfflineDownloadActive,
            AutoUpdateIdlePolicy.EvaluateViewer(idle with { OfflineDownloadActive = true }).Reasons);
        Assert.Contains(AutoUpdateBlockReason.VideoPlaybackActive,
            AutoUpdateIdlePolicy.EvaluateViewer(idle with { VideoPlaybackActive = true }).Reasons);
    }

    [Fact]
    public void StagedUpdateStore_SavesMatchesReusesAndCleansUpTempAndObsoleteFiles()
    {
        var stagingRoot = Path.Combine(_root, "staging");
        var extractedDir = Path.Combine(stagingRoot, "new");
        Directory.CreateDirectory(extractedDir);
        var exePath = Path.Combine(extractedDir, "JeekPhoto.exe");
        File.WriteAllText(exePath, "fake-exe");
        var tempZip = Path.Combine(stagingRoot, "update.zip");
        File.WriteAllText(tempZip, "temp-zip");

        var store = new StagedUpdateStore(stagingRoot, "JeekPhoto.exe");
        var check = CreateCheckResult(version: 200);
        store.Save(check.Manifest, exePath, "cnb");

        // Temp archive should be cleaned up on Save.
        Assert.False(File.Exists(tempZip));
        Assert.True(store.TryMatchManifest(check.Manifest, currentVersion: 199, out var matched));
        Assert.NotNull(matched);
        Assert.Equal(200, matched!.Version);

        // Mismatched version or hash must not match.
        var newer = CreateCheckResult(version: 201);
        Assert.False(store.TryMatchManifest(newer.Manifest, currentVersion: 199, out _));

        // Startup cleanup preserves newer staged update on release build.
        var appDir = Path.Combine(_root, "app");
        Directory.CreateDirectory(appDir);
        store.CleanUpOnStartup(currentVersion: 199, isDev: false, currentAppDir: appDir);
        Assert.True(File.Exists(exePath));

        // Once updated to v200, startup cleanup removes obsolete staging directory.
        store.CleanUpOnStartup(currentVersion: 200, isDev: false, currentAppDir: appDir);
        Assert.False(Directory.Exists(stagingRoot));
    }

    [Fact]
    public async Task AutoDownloadDisabled_BackgroundCheckOnlyNotifies_NeverDownloadsOrAutoInstalls()
    {
        var backend = new FakeUpdateBackend(_root, currentVersion: 100)
        {
            NextCheckResult = CreateCheckResult(105),
        };
        var service = new AppUpdateService(backend, disableMirror: false, autoDownloadUpdates: false);

        var found = await service.CheckAsync(manual: false);
        Assert.NotNull(found);
        await Task.Delay(100);

        Assert.Equal(DesktopUpdateState.Available, service.Snapshot.State);
        Assert.False(service.Snapshot.AutoDownloadEnabled);
        Assert.Equal(0, backend.DownloadCallCount);
        Assert.Equal(0, backend.LaunchApplyCallCount);

        var applied = await service.TryAutoApplyIfIdleAsync(new DesktopAutoUpdateIdleState(AutoDownloadEnabled: false), () => Task.CompletedTask);
        Assert.False(applied);
        Assert.Equal(0, backend.LaunchApplyCallCount);
    }

    [Fact]
    public async Task AutoDownloadEnabled_BackgroundCheckDownloadsStagesAndAutoInstallsOnlyWhenIdle()
    {
        var backend = new FakeUpdateBackend(_root, currentVersion: 100)
        {
            NextCheckResult = CreateCheckResult(105),
        };
        var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new AppUpdateService(backend, disableMirror: false, autoDownloadUpdates: true);
        service.StateChanged += snap =>
        {
            if (snap.IsReadyToInstall)
                readyTcs.TrySetResult();
        };

        var found = await service.CheckAsync(manual: false);
        Assert.NotNull(found);

        await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(DesktopUpdateState.ReadyToInstall, service.Snapshot.State);
        Assert.Equal(1, backend.DownloadCallCount);

        // Second background check for the same version reuses staged cache without re-downloading.
        await service.CheckAsync(manual: false);
        Assert.Equal(1, backend.DownloadCallCount);
        Assert.Equal(DesktopUpdateState.ReadyToInstall, service.Snapshot.State);

        var shutdownCalls = 0;
        Task PrepareShutdown()
        {
            shutdownCalls++;
            return Task.CompletedTask;
        }

        // Browser window open blocks auto-install and records DeferredReason.
        var appliedWhileBrowserOpen = await service.TryAutoApplyIfIdleAsync(
            new DesktopAutoUpdateIdleState(AutoDownloadEnabled: true, BrowserWindowOpen: true),
            PrepareShutdown);
        Assert.False(appliedWhileBrowserOpen);
        Assert.Equal(AutoUpdateBlockReason.BrowserWindowOpen, service.Snapshot.DeferredReason);
        Assert.Equal(0, backend.LaunchApplyCallCount);

        // Background task active (e.g. scanning or sync) blocks auto-install.
        var appliedWhileBusy = await service.TryAutoApplyIfIdleAsync(
            new DesktopAutoUpdateIdleState(AutoDownloadEnabled: true, BrowserWindowOpen: false, SyncActive: true),
            PrepareShutdown);
        Assert.False(appliedWhileBusy);
        Assert.Equal(AutoUpdateBlockReason.SyncActive, service.Snapshot.DeferredReason);
        Assert.Equal(0, backend.LaunchApplyCallCount);

        // Turning off AutoDownloadUpdates prevents auto-install even when idle.
        service.Configure(disableMirror: false, autoDownloadUpdates: false);
        var appliedWhileDisabled = await service.TryAutoApplyIfIdleAsync(
            new DesktopAutoUpdateIdleState(AutoDownloadEnabled: true),
            PrepareShutdown);
        Assert.False(appliedWhileDisabled);
        Assert.Equal(0, backend.LaunchApplyCallCount);

        // Re-enabling AutoDownloadUpdates and becoming completely idle triggers auto-install once.
        service.Configure(disableMirror: false, autoDownloadUpdates: true);
        var appliedWhenIdle = await service.TryAutoApplyIfIdleAsync(
            new DesktopAutoUpdateIdleState(AutoDownloadEnabled: true),
            PrepareShutdown);
        Assert.True(appliedWhenIdle);
        Assert.Equal(1, shutdownCalls);
        Assert.Equal(1, backend.LaunchApplyCallCount);
        Assert.Equal(1, backend.ExitCallCount);
    }

    [Fact]
    public async Task ManualCheckAndUpdate_OneStepDownloadsAndAppliesWithoutConfirmation()
    {
        var backend = new FakeUpdateBackend(_root, currentVersion: 100)
        {
            NextCheckResult = CreateCheckResult(110),
        };
        var service = new AppUpdateService(backend, disableMirror: false, autoDownloadUpdates: false);
        var shutdownCalls = 0;

        var outcome = await service.ManualCheckAndUpdateAsync(() =>
        {
            shutdownCalls++;
            return Task.CompletedTask;
        });

        Assert.NotNull(outcome.Desktop);
        Assert.Null(outcome.DesktopError);
        Assert.Equal(1, backend.CheckCallCount);
        Assert.Equal(1, backend.DownloadCallCount);
        Assert.Equal(1, shutdownCalls);
        Assert.Equal(1, backend.LaunchApplyCallCount);
        Assert.Equal(1, backend.ExitCallCount);
    }

    [Fact]
    public async Task ManualCheckAndUpdate_JoinsInFlightBackgroundDownloadWithoutDuplicating()
    {
        var downloadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var downloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeUpdateBackend(_root, currentVersion: 100)
        {
            NextCheckResult = CreateCheckResult(112),
            OnDownloadStarted = () => downloadStarted.TrySetResult(),
            DownloadGate = downloadGate.Task,
        };

        var service = new AppUpdateService(backend, disableMirror: false, autoDownloadUpdates: true);
        await service.CheckAsync(manual: false);
        await downloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(DesktopUpdateState.Downloading, service.Snapshot.State);

        var shutdownCalls = 0;
        var manualTask = service.ManualCheckAndUpdateAsync(() =>
        {
            shutdownCalls++;
            return Task.CompletedTask;
        });

        // Release the single in-flight download; manual update must reuse it and apply immediately.
        downloadGate.TrySetResult();
        await manualTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, backend.DownloadCallCount);
        Assert.Equal(1, shutdownCalls);
        Assert.Equal(1, backend.LaunchApplyCallCount);
        Assert.Equal(1, backend.ExitCallCount);
    }

    [Fact]
    public async Task ManualCheckAndUpdate_UpToDateOrFailures_DoNotApplyAndCleanUpTempFiles()
    {
        var backend = new FakeUpdateBackend(_root, currentVersion: 100)
        {
            NextCheckResult = null,
        };
        var service = new AppUpdateService(backend, disableMirror: false, autoDownloadUpdates: true);

        // Up-to-date case.
        var upToDate = await service.ManualCheckAndUpdateAsync(() => Task.CompletedTask);
        Assert.Null(upToDate.Desktop);
        Assert.Equal(DesktopUpdateState.UpToDate, service.Snapshot.State);
        Assert.Equal(0, backend.DownloadCallCount);
        Assert.Equal(0, backend.LaunchApplyCallCount);

        // Check failure case.
        backend.CheckException = new HttpRequestException("offline");
        var checkFail = await service.ManualCheckAndUpdateAsync(() => Task.CompletedTask);
        Assert.NotNull(checkFail.DesktopError);
        Assert.Equal(DesktopUpdateState.Error, service.Snapshot.State);
        Assert.Equal(DesktopUpdateErrorKind.Check, service.Snapshot.LastErrorKind);
        Assert.Equal(0, backend.LaunchApplyCallCount);

        // Download failure cleans up temp files, keeps Available for retry, does not apply.
        backend.CheckException = null;
        backend.NextCheckResult = CreateCheckResult(115);
        backend.DownloadException = new IOException("connection reset");

        await Assert.ThrowsAsync<IOException>(() => service.ManualCheckAndUpdateAsync(() => Task.CompletedTask));
        Assert.Equal(DesktopUpdateState.Error, service.Snapshot.State);
        Assert.Equal(DesktopUpdateErrorKind.Download, service.Snapshot.LastErrorKind);
        Assert.NotNull(service.Snapshot.Available);
        Assert.False(service.Snapshot.IsReadyToInstall);
        Assert.False(Directory.Exists(backend.StagingRoot));
        Assert.Equal(0, backend.LaunchApplyCallCount);

        // Subsequent retry succeeds cleanly.
        backend.DownloadException = null;
        await service.DownloadAndApplyAsync(service.Snapshot.Available!, () => Task.CompletedTask);
        Assert.Equal(1, backend.LaunchApplyCallCount);
        Assert.Equal(1, backend.ExitCallCount);
    }

    [Fact]
    public async Task DisablingAutoDownload_CancelsInFlightBackgroundDownload()
    {
        var downloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeUpdateBackend(_root, currentVersion: 100)
        {
            NextCheckResult = CreateCheckResult(120),
            OnDownloadStarted = () => downloadStarted.TrySetResult(),
            OnDownloadCancelled = () => cancelledTcs.TrySetResult(),
            WaitForCancellation = true,
        };

        var service = new AppUpdateService(backend, disableMirror: false, autoDownloadUpdates: true);
        await service.CheckAsync(manual: false);
        await downloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        service.Configure(disableMirror: false, autoDownloadUpdates: false);
        await cancelledTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Give state transition a brief moment to settle.
        for (var i = 0; i < 20 && service.Snapshot.IsDownloading; i++)
            await Task.Delay(25);

        Assert.Equal(DesktopUpdateState.Available, service.Snapshot.State);
        Assert.False(service.Snapshot.AutoDownloadEnabled);
        Assert.Equal(0, backend.LaunchApplyCallCount);
    }

    private sealed class FakeUpdateBackend : IDesktopUpdateBackend
    {
        public FakeUpdateBackend(string root, int currentVersion, bool isDev = false)
        {
            CurrentVersion = currentVersion;
            IsDev = isDev;
            TargetDirectory = Path.Combine(root, "target");
            StagingRoot = Path.Combine(root, "staging");
            Directory.CreateDirectory(TargetDirectory);
        }

        public int CurrentVersion { get; }
        public bool IsDev { get; }
        public string TargetDirectory { get; }
        public string StagingRoot { get; }
        public CompanionPackageSync? CompanionApk => null;

        public UpdateCheckResult? NextCheckResult { get; set; }
        public Exception? CheckException { get; set; }
        public Exception? DownloadException { get; set; }
        public bool TargetWritable { get; set; } = true;
        public Task? DownloadGate { get; set; }
        public bool WaitForCancellation { get; set; }
        public Action? OnDownloadStarted { get; set; }
        public Action? OnDownloadCancelled { get; set; }

        public int CheckCallCount { get; private set; }
        public int DownloadCallCount { get; private set; }
        public int LaunchApplyCallCount { get; private set; }
        public int ExitCallCount { get; private set; }

        public void ConfigureSources(bool disableMirror)
        {
        }

        public Task<UpdateCheckResult?> CheckAsync(bool allowDevCheck, CancellationToken cancellationToken)
        {
            CheckCallCount++;
            if (CheckException is not null)
                return Task.FromException<UpdateCheckResult?>(CheckException);
            return Task.FromResult(NextCheckResult);
        }

        public async Task<(string StagedExePath, UpdateSource WinnerSource)> DownloadAndStageAsync(
            UpdateCheckResult check,
            IProgress<UpdateDownloadProgress>? progress,
            Action<UpdateCheckResult>? onManifestRefreshed,
            CancellationToken cancellationToken)
        {
            DownloadCallCount++;
            OnDownloadStarted?.Invoke();

            Directory.CreateDirectory(StagingRoot);
            var partialZip = Path.Combine(StagingRoot, "update.zip");
            await File.WriteAllTextAsync(partialZip, "partial", cancellationToken);

            try
            {
                if (WaitForCancellation)
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                if (DownloadGate is not null)
                    await DownloadGate.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                OnDownloadCancelled?.Invoke();
                throw;
            }

            if (DownloadException is not null)
                throw DownloadException;

            progress?.Report(new UpdateDownloadProgress(check.ManifestSource.Name, 1, 1, check.Manifest.Size, check.Manifest.Size, 1024 * 1024));
            var extractDir = Path.Combine(StagingRoot, "new");
            Directory.CreateDirectory(extractDir);
            var exePath = Path.Combine(extractDir, "JeekPhoto.exe");
            await File.WriteAllTextAsync(exePath, $"v{check.Manifest.Version}", cancellationToken);
            return (exePath, check.ManifestSource);
        }

        public Task<CompanionSyncResult> SyncCompanionApkAsync(
            IProgress<UpdateDownloadProgress>? progress,
            CancellationToken cancellationToken) =>
            Task.FromResult(new CompanionSyncResult(
                new CompanionPackageRelease("com.tinyfish.jeekphoto", 1, "v1", 1, "abc", "", "app.apk"),
                Downloaded: false,
                SourceName: null));

        public bool IsTargetDirectoryWritable(string targetDir) => TargetWritable;

        public void LaunchApplyUpdate(string stagedExePath, string targetAppDir) => LaunchApplyCallCount++;

        public void CleanUp(string currentAppDir)
        {
            if (Directory.Exists(StagingRoot))
                Directory.Delete(StagingRoot, recursive: true);
        }

        public void ExitProcess() => ExitCallCount++;
    }
}
