using JeekPhoto.Client;
using JeekPhoto.Core;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Security;
using JeekPhoto.Core.Sync;
using JeekPhoto.ViewModels;

namespace JeekPhoto.Tests;

public sealed class SyncDirectionAndUiTests
{
    private static PairedDevice PhoneDevice(string id = "phone-1", string name = "Pixel 10") =>
        new() { Id = id, Name = name, Role = "phone" };

    private static PairedDevice PeerPcDevice(string id = "pc-peer-1", string name = "Office-PC") =>
        new() { Id = id, Name = name, Role = "server" };

    [Fact]
    public void PhoneSync_explicit_direction_inverts_phone_perspective_to_local_pc_perspective()
    {
        // Phone uploading to PC => PC is Downloading (receiving).
        var phoneUploading = new SyncProgressReport(
            Active: true, Category: SyncCategory.Photos, Phase: "上传",
            Done: 1, Total: 5, CurrentFile: "IMG_1.jpg",
            Uploaded: 0, Downloaded: 0, DeletedRemote: 0, DeletedLocal: 0,
            Direction: SyncTransferDirection.Upload);
        Assert.Equal(SyncTransferDirection.Download, PhotoSyncService.ResolveLocalDirection(phoneUploading, null));

        // Phone downloading from PC => PC is Uploading (sending).
        var phoneDownloading = new SyncProgressReport(
            Active: true, Category: SyncCategory.Photos, Phase: "下载",
            Done: 2, Total: 5, CurrentFile: "IMG_2.jpg",
            Uploaded: 0, Downloaded: 0, DeletedRemote: 0, DeletedLocal: 0,
            Direction: SyncTransferDirection.Download);
        Assert.Equal(SyncTransferDirection.Upload, PhotoSyncService.ResolveLocalDirection(phoneDownloading, null));

        // Non-transfer action (e.g. rename/delete/compare) => None.
        var nonTransfer = new SyncProgressReport(
            Active: true, Category: SyncCategory.Photos, Phase: "重命名电脑文件",
            Done: 3, Total: 5, CurrentFile: "IMG_3.jpg",
            Uploaded: 1, Downloaded: 1, DeletedRemote: 0, DeletedLocal: 0,
            Direction: SyncTransferDirection.None);
        Assert.Equal(SyncTransferDirection.None, PhotoSyncService.ResolveLocalDirection(nonTransfer, null));

        // Completed report => None.
        var completed = phoneUploading with { Active = false };
        Assert.Equal(SyncTransferDirection.None, PhotoSyncService.ResolveLocalDirection(completed, null));
    }

    [Fact]
    public void PhoneSync_legacy_client_without_direction_infers_from_phase_live_api_and_deltas()
    {
        // 1. Legacy phase text ("上传" => PC Download; "下载" => PC Upload; "扫描" => None).
        var legacyUploadPhase = new SyncProgressReport(
            Active: true, Category: SyncCategory.Photos, Phase: "上传",
            Done: 0, Total: 3, CurrentFile: "a.jpg", 0, 0, 0, 0, Direction: null);
        Assert.Equal(SyncTransferDirection.Download, PhotoSyncService.ResolveLocalDirection(legacyUploadPhase, null));

        var legacyDownloadPhase = new SyncProgressReport(
            Active: true, Category: SyncCategory.Screenshots, Phase: "下载",
            Done: 0, Total: 3, CurrentFile: "b.png", 0, 0, 0, 0, Direction: null);
        Assert.Equal(SyncTransferDirection.Upload, PhotoSyncService.ResolveLocalDirection(legacyDownloadPhase, null));

        var legacyNonTransferPhase = new SyncProgressReport(
            Active: true, Category: SyncCategory.Photos, Phase: "正在扫描…",
            Done: 0, Total: 0, CurrentFile: "", 0, 0, 0, 0, Direction: null);
        Assert.Equal(SyncTransferDirection.None, PhotoSyncService.ResolveLocalDirection(legacyNonTransferPhase, null));

        // 2. Legacy client with neutral/custom phase falls back to live SyncApi direction.
        var neutralPhase = new SyncProgressReport(
            Active: true, Category: SyncCategory.Photos, Phase: "同步中",
            Done: 1, Total: 4, CurrentFile: "c.jpg", 0, 0, 0, 0, Direction: null);
        Assert.Equal(SyncTransferDirection.Upload,
            PhotoSyncService.ResolveLocalDirection(neutralPhase, null, liveApiLocalDirection: SyncTransferDirection.Upload));
        Assert.Equal(SyncTransferDirection.Download,
            PhotoSyncService.ResolveLocalDirection(neutralPhase, null, liveApiLocalDirection: SyncTransferDirection.Download));

        // 3. Counter delta fallback when phase is generic and no live API transfer is active.
        var previous = new DeviceSyncStatus { Active = true, Uploaded = 2, Downloaded = 1 };
        var uploadDeltaReport = new SyncProgressReport(
            Active: true, Category: SyncCategory.Photos, Phase: "同步中",
            Done: 4, Total: 10, CurrentFile: "d.jpg", Uploaded: 3, Downloaded: 1, 0, 0, Direction: null);
        Assert.Equal(SyncTransferDirection.Download, PhotoSyncService.ResolveLocalDirection(uploadDeltaReport, previous));

        var downloadDeltaReport = new SyncProgressReport(
            Active: true, Category: SyncCategory.Photos, Phase: "同步中",
            Done: 5, Total: 10, CurrentFile: "e.jpg", Uploaded: 2, Downloaded: 2, 0, 0, Direction: null);
        Assert.Equal(SyncTransferDirection.Upload, PhotoSyncService.ResolveLocalDirection(downloadDeltaReport, previous));
    }

    [Fact]
    public void PhotoSyncService_BeginTransfer_surfaces_active_status_even_without_progress_post_and_clears_on_dispose()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var settings = new ServerSettings();
            var stateFile = Path.Combine(temp.FullName, "SyncState.json");
            using var service = new PhotoSyncService(() => settings, stateFile, () => null);
            var device = PhoneDevice();
            var events = 0;
            service.StatusChanged += () => events++;

            using (service.BeginTransfer(device, SyncTransferDirection.Download, SyncCategory.Photos, "IMG_001.jpg"))
            {
                var active = Assert.Single(service.GetStatuses());
                Assert.True(active.Active);
                Assert.Equal(device.Name, active.DeviceName);
                Assert.Equal(SyncTransferDirection.Download, active.Direction);
                Assert.Equal("IMG_001.jpg", active.CurrentFile);
                Assert.True(events >= 1);
            }

            // Once transfer completes with no active /progress session, no ghost active status remains.
            Assert.Empty(service.GetStatuses());

            using (service.BeginTransfer(device, SyncTransferDirection.Upload, SyncCategory.Screenshots, "Shot_01.png"))
            {
                var active = Assert.Single(service.GetStatuses());
                Assert.True(active.Active);
                Assert.Equal(SyncTransferDirection.Upload, active.Direction);
                Assert.Equal(SyncCategory.Screenshots, active.Category);
                Assert.Equal("Shot_01.png", active.CurrentFile);
            }

            Assert.Empty(service.GetStatuses());
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MeshSyncService_tracks_initiator_and_passive_responder_directions_and_cleans_up_expired_sessions()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            await using var server = new PhotoServer(new AppPaths(temp.FullName), new ServerSettings(), 0);
            var meshSync = server.MeshSync;
            var now = new DateTimeOffset(2026, 4, 1, 10, 0, 0, TimeSpan.Zero);
            meshSync.UtcNow = () => now;
            meshSync.PassiveGraceWindow = TimeSpan.FromSeconds(2);

            var changedCount = 0;
            meshSync.Changed += () => changedCount++;

            // 1. Active initiator lifecycle: comparing -> Upload (push) -> Download (pull) -> end.
            using (meshSync.BeginInitiatorSyncScope("pc-a", "Desktop-A", SyncTransferDirection.None, "database", "comparing"))
            {
                var s1 = Assert.Single(meshSync.GetActiveSyncs());
                Assert.Equal("Desktop-A", s1.PeerName);
                Assert.Equal(MeshSyncRole.Initiator, s1.Role);
                Assert.Equal(SyncTransferDirection.None, s1.Direction);

                meshSync.UpdateInitiatorSync("pc-a", SyncTransferDirection.Upload, "root", "root", "2026/a.jpg", 1, 4);
                var s2 = Assert.Single(meshSync.GetActiveSyncs());
                Assert.Equal(SyncTransferDirection.Upload, s2.Direction);
                Assert.Equal("2026/a.jpg", s2.CurrentFile);
                Assert.Equal(1, s2.Done);
                Assert.Equal(4, s2.Total);

                meshSync.UpdateInitiatorSync("pc-a", SyncTransferDirection.Download, "root", "root", "2026/b.jpg", 2, 4);
                var s3 = Assert.Single(meshSync.GetActiveSyncs());
                Assert.Equal(SyncTransferDirection.Download, s3.Direction);
                Assert.Equal("2026/b.jpg", s3.CurrentFile);
            }

            Assert.Empty(meshSync.GetActiveSyncs());
            Assert.True(changedCount >= 4);

            // 2. Passive responder lifecycle: peer pulling => local Upload; peer pushing => local Download.
            var peer = PeerPcDevice("pc-b", "Laptop-B");
            using (meshSync.BeginPassiveSync(peer, SyncTransferDirection.Upload, "root", "root", "2026/out.jpg"))
            {
                var passiveUpload = Assert.Single(meshSync.GetActiveSyncs());
                Assert.Equal("Laptop-B", passiveUpload.PeerName);
                Assert.Equal(MeshSyncRole.Responder, passiveUpload.Role);
                Assert.Equal(SyncTransferDirection.Upload, passiveUpload.Direction);
                Assert.Equal("2026/out.jpg", passiveUpload.CurrentFile);
            }

            // Within grace window right after completion, still visible briefly to avoid flicker.
            Assert.Single(meshSync.GetActiveSyncs());

            // Switching to peer pushing => local Download.
            using (meshSync.BeginPassiveSync(peer, SyncTransferDirection.Download, "database", "database"))
            {
                var passiveDownload = Assert.Single(meshSync.GetActiveSyncs());
                Assert.Equal(SyncTransferDirection.Download, passiveDownload.Direction);
                Assert.Equal("database", passiveDownload.Scope);
            }

            // Advancing clock past PassiveGraceWindow cleans up passive entry with no ghost state.
            now = now.AddSeconds(5);
            Assert.Empty(meshSync.GetActiveSyncs());
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void SyncStatusFormatter_formats_active_sessions_tooltips_and_summaries_in_chinese_and_english()
    {
        AppLocalization.Initialize("zh");
        AppLocalization.ApplyLanguage("zh");

        var phoneStatuses = new List<DeviceSyncStatus>
        {
            new()
            {
                DeviceId = "phone-1",
                DeviceName = "Pixel 10",
                Active = true,
                Direction = SyncTransferDirection.Download,
                Category = SyncCategory.Photos,
                Phase = "上传", // Phone-perspective text must never leak when PC direction is Download!
                Done = 3,
                Total = 10,
                CurrentFile = "IMG_003.jpg",
            },
        };
        var meshSyncs = new List<MeshActiveSyncStatus>
        {
            new()
            {
                PeerId = "pc-1",
                PeerName = "Office-PC",
                Role = MeshSyncRole.Initiator,
                Direction = SyncTransferDirection.Upload,
                Scope = "root",
                Phase = "root",
                CurrentFile = "2026/0401/DSC_001.JPG",
                Done = 5,
                Total = 20,
            },
            new()
            {
                PeerId = "pc-2",
                PeerName = "Laptop-PC",
                Role = MeshSyncRole.Responder,
                Direction = SyncTransferDirection.None,
                Scope = "database",
                Phase = "comparing",
            },
        };

        var zhSessions = SyncStatusFormatter.BuildActiveSessions(phoneStatuses, meshSyncs);
        Assert.Equal(3, zhSessions.Count);

        var zhPhone = zhSessions[0];
        Assert.True(zhPhone.IsPhone);
        Assert.True(zhPhone.IsDownload);
        Assert.False(zhPhone.IsUpload);
        Assert.Equal("手机", zhPhone.DeviceTypeLabel);
        Assert.Equal("下载", zhPhone.DirectionBadgeText);
        Assert.Equal("3/10", zhPhone.ProgressText);
        Assert.Contains("IMG_003.jpg", zhPhone.DetailText);

        var zhPcUpload = zhSessions[1];
        Assert.False(zhPcUpload.IsPhone);
        Assert.True(zhPcUpload.IsUpload);
        Assert.Equal("电脑", zhPcUpload.DeviceTypeLabel);
        Assert.Equal("上传", zhPcUpload.DirectionBadgeText);
        Assert.Equal("5/20", zhPcUpload.ProgressText);

        var zhPcComparing = zhSessions[2];
        Assert.True(zhPcComparing.IsResponder);
        Assert.True(zhPcComparing.IsNeutralPhase);
        Assert.Equal("对比中", zhPcComparing.DirectionBadgeText);
        Assert.Contains("对端连接", zhPcComparing.DetailText);

        var zhTooltip = SyncStatusFormatter.FormatBrowserSyncTooltip(zhSessions);
        Assert.Contains("Pixel 10", zhTooltip);
        Assert.Contains("下载", zhTooltip);
        Assert.Contains("2", zhTooltip);

        var zhTray = SyncStatusFormatter.FormatTraySyncText("JeekPhoto", zhSessions);
        Assert.Contains("Pixel 10", zhTray);
        Assert.Contains("下载", zhTray);

        var zhStatusCard = SyncStatusFormatter.FormatStatusCardActiveText(zhSessions);
        Assert.Contains("Pixel 10", zhStatusCard);
        Assert.Contains("下载", zhStatusCard);

        // Ensure indeterminate mesh session never duplicates its scope label in status card summary.
        var zhMeshStatusCard = SyncStatusFormatter.FormatStatusCardActiveText([zhPcComparing]);
        Assert.Equal("同步：正在与 Laptop-PC 同步（对比中 · 数据库 · 对端连接）", zhMeshStatusCard);

        // Idle tooltip in Chinese.
        Assert.Equal("同步", SyncStatusFormatter.FormatBrowserSyncTooltip([]));

        // Switch to English and verify all formatted outputs update cleanly.
        AppLocalization.ApplyLanguage("en");
        var enSessions = SyncStatusFormatter.BuildActiveSessions(phoneStatuses, meshSyncs);
        Assert.Equal("Phone", enSessions[0].DeviceTypeLabel);
        Assert.Equal("Downloading", enSessions[0].DirectionBadgeText);
        Assert.Equal("PC", enSessions[1].DeviceTypeLabel);
        Assert.Equal("Uploading", enSessions[1].DirectionBadgeText);
        Assert.Equal("Comparing", enSessions[2].DirectionBadgeText);
        Assert.Contains("Downloading", SyncStatusFormatter.FormatBrowserSyncTooltip([enSessions[0]]));
        Assert.Equal("Sync", SyncStatusFormatter.FormatBrowserSyncTooltip([]));
    }
}
