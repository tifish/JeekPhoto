using JeekPhoto.Core;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Imaging;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Media;
using JeekPhoto.Core.Security;
using JeekPhoto.Core.Sync;
using Microsoft.Data.Sqlite;

namespace JeekPhoto.Tests;

public sealed class SyncedPhoneLibraryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "JeekPhotoSyncLibTests_" + Guid.NewGuid().ToString("N"));

    private static readonly byte[] MinimalJpeg =
    [
        0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01,
        0x00, 0x01, 0x00, 0x00, 0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x01, 0x00, 0x01, 0x01, 0x01, 0x11,
        0x00, 0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0x7F, 0xFF, 0xD9,
    ];

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir))
        {
            try { Directory.Delete(_dir, recursive: true); }
            catch (IOException) { }
        }
    }

    private static PairedDevice Phone(string id, string name) => new()
    {
        Id = id,
        Name = name,
        Role = "phone",
        CreatedAt = DateTimeOffset.Now,
    };

    private static void WriteJpeg(string path, DateTime localTime)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, MinimalJpeg);
        File.SetLastWriteTimeUtc(path, localTime.ToUniversalTime());
    }

    private (SyncedPhoneLibrary Synced, PhotoSyncService Sync, List<string> Recycled) CreateSynced(
        ServerSettings settings,
        List<PairedDevice> devices,
        PhotoLibrary? library = null)
    {
        var cache = Path.Combine(_dir, "Cache");
        var data = Path.Combine(_dir, "Data");
        Directory.CreateDirectory(data);
        var sync = new PhotoSyncService(() => settings, Path.Combine(data, "SyncState.json"), () => library, Path.Combine(data, "SyncIndex"));
        var recycled = new List<string>();
        var ffmpeg = new FfmpegTools(_dir);
        var synced = new SyncedPhoneLibrary(
            cache,
            () => settings,
            () => devices,
            sync,
            () => library,
            new MediaInspector(ffmpeg),
            new ImageRenderer(ffmpeg),
            path =>
            {
                recycled.Add(path);
                if (File.Exists(path))
                    File.Delete(path);
            });
        return (synced, sync, recycled);
    }

    [Fact]
    public async Task Empty_when_no_per_device_sync_directories_configured_even_if_PhotoRoot_subfolders_exist()
    {
        var settings = new ServerSettings { PhotoRoot = "" };
        var devices = new List<PairedDevice> { Phone("p1", "Pixel 10"), Phone("p2", "Pixel 11") };
        var (synced, sync, _) = CreateSynced(settings, devices);
        using (synced)
        using (sync)
        {
            await synced.RefreshAsync();
            Assert.Empty(synced.GetSources().Devices);

            // Setting PhotoRoot and even creating <PhotoRoot>\手机照片 on disk must NOT pull in unconfigured phones.
            var photoRoot = Path.Combine(_dir, "PhotoRoot");
            var camDir = Path.Combine(photoRoot, ServerSettings.DefaultPhonePhotosFolderName);
            WriteJpeg(Path.Combine(camDir, "IMG_20261201_100000.jpg"), new DateTime(2026, 12, 1, 10, 0, 0));
            settings.PhotoRoot = photoRoot;
            await synced.RefreshAsync();
            Assert.Empty(synced.GetSources().Devices);

            // Explicitly configuring p1's Photos directory makes ONLY p1 and ONLY Photos appear.
            settings.SetDevicePhoneSyncFolders("p1", camDir, "");
            await synced.RefreshAsync();
            var after = synced.GetSources();
            var dev = Assert.Single(after.Devices);
            Assert.Equal("p1", dev.DeviceId);
            Assert.Equal(1, dev.TotalCount);
            Assert.Single(dev.Categories);
            Assert.Equal(SyncCategory.Photos, dev.Categories[0].Category);
        }
    }

    [Fact]
    public async Task Multi_phone_indexing_days_months_and_negative_ids_work()
    {
        var vivoCam = Path.Combine(_dir, "Mobile", "Vivo", "Camera");
        var vivoShot = Path.Combine(_dir, "Mobile", "Vivo", "Screenshots");
        var miCam = Path.Combine(_dir, "Mobile", "Xiaomi", "Camera");
        WriteJpeg(Path.Combine(vivoCam, "IMG_20261210_090000.jpg"), new DateTime(2026, 12, 10, 9, 0, 0));
        WriteJpeg(Path.Combine(vivoCam, "IMG_20261105_120000.jpg"), new DateTime(2026, 11, 5, 12, 0, 0));
        WriteJpeg(Path.Combine(vivoShot, "Screenshot_20261211_080000.jpg"), new DateTime(2026, 12, 11, 8, 0, 0));
        WriteJpeg(Path.Combine(miCam, "IMG_20261212_150000.jpg"), new DateTime(2026, 12, 12, 15, 0, 0));

        var settings = new ServerSettings
        {
            PhotoRoot = "",
            DeviceSyncFolders =
            [
                new DeviceSyncConfig { DeviceId = "vivo1", PhotosDirectory = vivoCam, ScreenshotsDirectory = vivoShot },
                new DeviceSyncConfig { DeviceId = "mi1", PhotosDirectory = miCam },
            ],
        };
        var devices = new List<PairedDevice>
        {
            Phone("vivo1", "vivo V2454DA"),
            Phone("mi1", "Xiaomi 2210132C"),
        };

        var (synced, sync, _) = CreateSynced(settings, devices);
        using (synced)
        using (sync)
        {
            await synced.RefreshAsync();

            var sources = synced.GetSources();
            Assert.Equal(2, sources.Devices.Count);
            Assert.Equal("vivo1", sources.Devices[0].DeviceId);
            Assert.Equal(3, sources.Devices[0].TotalCount);
            Assert.Equal(2, sources.Devices[0].Categories.Count);
            Assert.Equal(2, sources.Devices[0].Categories[0].MediaCount);
            Assert.Equal(1, sources.Devices[0].Categories[1].MediaCount);

            Assert.Equal("mi1", sources.Devices[1].DeviceId);
            Assert.Equal(1, sources.Devices[1].TotalCount);
            Assert.Single(sources.Devices[1].Categories);

            var days = synced.GetDays("vivo1", SyncCategory.Photos);
            Assert.NotNull(days);
            Assert.Equal(2, days!.TotalCount);
            Assert.Equal(["2026-12-10", "2026-11-05"], days.Days.Select(d => d.Day).ToArray());

            var decItems = synced.GetMonthMedia("vivo1", SyncCategory.Photos, "2026-12");
            Assert.NotNull(decItems);
            Assert.Single(decItems!);
            Assert.True(decItems![0].Id < 0);

            var detail = synced.GetMediaDetail(decItems[0].Id);
            Assert.NotNull(detail);
            Assert.Equal("IMG_20261210_090000.jpg", detail!.FileName);
            Assert.Contains("vivo V2454DA", detail.FolderTitle);
            Assert.Equal(Path.Combine(vivoCam, "IMG_20261210_090000.jpg"), synced.GetFullPath(decItems[0].Id));
        }
    }

    [Fact]
    public async Task Incremental_sync_upload_updates_index_and_fires_changed()
    {
        var cam = Path.Combine(_dir, "SyncCam");
        Directory.CreateDirectory(cam);
        var settings = new ServerSettings
        {
            PhotoRoot = "",
            DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "dev1", PhotosDirectory = cam }],
        };
        var device = Phone("dev1", "Pixel 10");
        var (synced, sync, _) = CreateSynced(settings, [device]);
        using (synced)
        using (sync)
        {
            await synced.RefreshAsync();
            Assert.Equal(0, synced.GetSources().Devices[0].TotalCount);

            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            synced.Changed += () =>
            {
                if (synced.GetSources().Devices[0].TotalCount == 1)
                    changed.TrySetResult();
            };

            var mtimeMs = new DateTimeOffset(2026, 12, 14, 10, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            await sync.SaveUploadAsync(device, SyncCategory.Photos, "IMG_20261214_103000.jpg",
                new MemoryStream(MinimalJpeg), mtimeMs, overwrite: false, CancellationToken.None);

            await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var days = synced.GetDays("dev1", SyncCategory.Photos);
            Assert.NotNull(days);
            Assert.Equal(1, days!.TotalCount);
        }
    }

    [Fact]
    public async Task Rename_delete_and_move_to_library_work_safely()
    {
        var photoRoot = Path.Combine(_dir, "Photo");
        Directory.CreateDirectory(Path.Combine(photoRoot, "2026", "0808.川西"));
        var libDb = new LibraryDatabase(Path.Combine(_dir, "LibCache", "Index.db"));
        using var library = new PhotoLibrary(photoRoot, libDb, new MediaInspector(new FfmpegTools(_dir)));
        await library.ScanAsync();

        var cam = Path.Combine(_dir, "PhoneCam");
        WriteJpeg(Path.Combine(cam, "IMG_001.jpg"), new DateTime(2026, 12, 10, 8, 0, 0));
        WriteJpeg(Path.Combine(cam, "IMG_002.jpg"), new DateTime(2026, 12, 10, 9, 0, 0));

        var settings = new ServerSettings
        {
            PhotoRoot = photoRoot,
            DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "dev1", PhotosDirectory = cam }],
        };
        var (synced, sync, recycled) = CreateSynced(settings, [Phone("dev1", "Pixel 10")], library);
        using (synced)
        using (sync)
        using (libDb)
        {
            await synced.RefreshAsync();
            var items = synced.GetAllMedia("dev1", SyncCategory.Photos)!;
            Assert.Equal(2, items.Count);

            // Rename IMG_001.jpg -> IMG_RENAMED.jpg
            var item1 = items.Single(i => synced.GetMediaDetail(i.Id)!.FileName == "IMG_001.jpg");
            var renamed = await synced.RenameMediaAsync(item1.Id, "IMG_RENAMED");
            Assert.NotNull(renamed);
            Assert.Equal("IMG_RENAMED.jpg", renamed!.Detail.FileName);
            Assert.True(File.Exists(Path.Combine(cam, "IMG_RENAMED.jpg")));
            Assert.False(File.Exists(Path.Combine(cam, "IMG_001.jpg")));

            // Move IMG_RENAMED.jpg to PhotoLibrary 2026/0808.川西
            var moved = await synced.MoveToLibraryAsync([item1.Id], library, null, "2026/0808.川西");
            Assert.NotNull(moved);
            Assert.Single(moved!.Moved);
            Assert.True(moved.Moved[0].Id > 0);
            Assert.True(File.Exists(Path.Combine(photoRoot, "2026", "0808.川西", "IMG_RENAMED.jpg")));
            Assert.False(File.Exists(Path.Combine(cam, "IMG_RENAMED.jpg")));
            Assert.Equal(1, synced.GetSources().Devices[0].TotalCount);

            // Delete remaining IMG_002.jpg -> recycled
            var item2 = synced.GetAllMedia("dev1", SyncCategory.Photos)!.Single();
            var deleted = await synced.DeleteMediaAsync([item2.Id]);
            Assert.Equal([item2.Id], deleted.DeletedIds);
            Assert.Single(recycled);
            Assert.Equal(0, synced.GetSources().Devices[0].TotalCount);
        }
    }

#if DEBUG
    [Fact]
    public async Task Test_devices_override_supports_empty_and_reset()
    {
        var cam = Path.Combine(_dir, "RealCam");
        WriteJpeg(Path.Combine(cam, "IMG_001.jpg"), new DateTime(2026, 12, 10, 8, 0, 0));
        var settings = new ServerSettings
        {
            PhotoRoot = "",
            DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "real1", PhotosDirectory = cam }],
        };
        var (synced, sync, _) = CreateSynced(settings, [Phone("real1", "Real Phone")]);
        using (synced)
        using (sync)
        {
            await synced.RefreshAsync();
            Assert.Single(synced.GetSources().Devices);

            synced.SetTestDevicesForTesting([]);
            Assert.True(synced.IsTestDevicesOverridden);
            Assert.Empty(synced.GetSources().Devices);

            synced.SetTestDevicesForTesting(null);
            Assert.False(synced.IsTestDevicesOverridden);
            Assert.Single(synced.GetSources().Devices);
        }
    }
#endif
}
