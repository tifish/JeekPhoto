using JeekPhoto.Core;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Security;
using JeekPhoto.Core.Sync;
using JeekTools.Sync;

namespace JeekPhoto.Tests;

public class PhotoSyncTests
{
    private static PairedDevice TestDevice(string id = "dev1", string name = "Pixel 10") => new()
    {
        Id = id,
        Name = name,
        CreatedAt = DateTimeOffset.Now,
    };

    [Fact]
    public void Per_device_sync_folders_never_fallback_to_global_or_PhotoRoot_and_load_legacy_settings_cleanly()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var rootA = Path.Combine(temp.FullName, "RootA");
            var phoneACam = Path.Combine(temp.FullName, "PhoneA", "Camera");
            var phoneAShots = Path.Combine(temp.FullName, "PhoneA", "Screenshots");
            var phoneBCam = Path.Combine(temp.FullName, "PhoneB", "Camera");
            var phoneCShots = Path.Combine(temp.FullName, "PhoneC", "Screenshots");
            var underRootCam = Path.Combine(rootA, ServerSettings.DefaultPhonePhotosFolderName);
            Directory.CreateDirectory(rootA);
            Directory.CreateDirectory(phoneACam);
            Directory.CreateDirectory(phoneAShots);
            Directory.CreateDirectory(phoneBCam);
            Directory.CreateDirectory(phoneCShots);
            Directory.CreateDirectory(underRootCam);

            var settings = new ServerSettings { PhotoRoot = rootA, PhoneSyncEnabled = true };
            settings.SetDevicePhoneSyncFolders("dev-a", phoneACam, phoneAShots);
            settings.SetDevicePhoneSyncFolders("dev-b", phoneBCam, "");
            settings.SetDevicePhoneSyncFolders("dev-c", "", phoneCShots);
            // Explicitly setting a path under PhotoRoot\手机照片 is kept verbatim (never collapsed away).
            settings.SetDevicePhoneSyncFolders("dev-under-root", underRootCam, "");

            using var service = new PhotoSyncService(() => settings, Path.Combine(temp.FullName, "SyncState.json"), () => null);
            var devA = TestDevice("dev-a", "Phone A");
            var devB = TestDevice("dev-b", "Phone B");
            var devC = TestDevice("dev-c", "Phone C");
            var devUnset = TestDevice("dev-unset", "Phone Unset");
            var devUnderRoot = TestDevice("dev-under-root", "Phone Root");

            // Phone A: both Photos and Screenshots configured.
            Assert.Equal(Path.GetFullPath(phoneACam), service.ResolveDirectory(devA.Id, devA.Name, SyncCategory.Photos, createFallbackIfRootExists: true));
            Assert.Equal(Path.GetFullPath(phoneAShots), service.ResolveDirectory(devA.Id, devA.Name, SyncCategory.Screenshots, createFallbackIfRootExists: true));
            var cfgA = service.GetConfig(devA);
            Assert.All(cfgA.Categories, c => Assert.True(c.Configured));

            // Phone B: only Photos configured -> Screenshots stays null (does not fall back to PhotoRoot or Phone A).
            Assert.Equal(Path.GetFullPath(phoneBCam), service.ResolveDirectory(devB.Id, devB.Name, SyncCategory.Photos));
            Assert.Null(service.ResolveDirectory(devB.Id, devB.Name, SyncCategory.Screenshots, createFallbackIfRootExists: true));
            var cfgB = service.GetConfig(devB);
            Assert.True(cfgB.Categories.Single(c => c.Category == SyncCategory.Photos).Configured);
            Assert.False(cfgB.Categories.Single(c => c.Category == SyncCategory.Screenshots).Configured);
            Assert.Throws<DirectoryNotFoundException>(() => service.GetManifest(devB, SyncCategory.Screenshots));

            // Phone C: only Screenshots configured -> Photos stays null.
            Assert.Null(service.ResolveDirectory(devC.Id, devC.Name, SyncCategory.Photos, createFallbackIfRootExists: true));
            Assert.Equal(Path.GetFullPath(phoneCShots), service.ResolveDirectory(devC.Id, devC.Name, SyncCategory.Screenshots));
            var cfgC = service.GetConfig(devC);
            Assert.False(cfgC.Categories.Single(c => c.Category == SyncCategory.Photos).Configured);
            Assert.True(cfgC.Categories.Single(c => c.Category == SyncCategory.Screenshots).Configured);
            Assert.Throws<DirectoryNotFoundException>(() => service.GetManifest(devC, SyncCategory.Photos));

            // Unset phone: neither category resolves or auto-creates folders under PhotoRoot.
            Assert.Null(service.ResolveDirectory(devUnset.Id, devUnset.Name, SyncCategory.Photos, createFallbackIfRootExists: true));
            Assert.Null(service.ResolveDirectory(devUnset.Id, devUnset.Name, SyncCategory.Screenshots, createFallbackIfRootExists: true));
            Assert.False(Directory.Exists(Path.Combine(rootA, ServerSettings.DefaultPhoneScreenshotsFolderName)));
            var cfgUnset = service.GetConfig(devUnset);
            Assert.True(cfgUnset.PhoneSyncEnabled);
            Assert.All(cfgUnset.Categories, c => Assert.False(c.Configured));
            Assert.Throws<DirectoryNotFoundException>(() => service.GetManifest(devUnset, SyncCategory.Photos));

            // Phone explicitly configured to <PhotoRoot>\手机照片 keeps that explicit path.
            Assert.Equal(Path.GetFullPath(underRootCam), service.ResolveDirectory(devUnderRoot.Id, devUnderRoot.Name, SyncCategory.Photos));
            Assert.Null(service.ResolveDirectory(devUnderRoot.Id, devUnderRoot.Name, SyncCategory.Screenshots));

            // Legacy Settings.json containing obsolete PhonePhotosDirectory / PhoneScreenshotsDirectory / SyncDirectory
            // deserializes without error and NEVER silently applies old global directories to unconfigured phones.
            var legacyAppDir = Path.Combine(temp.FullName, "LegacyApp");
            var paths = new AppPaths(legacyAppDir);
            Directory.CreateDirectory(paths.DataDirectory);
            var legacyCam = Path.Combine(temp.FullName, "LegacyCam");
            var oldGlobalCam = Path.Combine(temp.FullName, "OldGlobalCam");
            var oldGlobalShots = Path.Combine(temp.FullName, "OldGlobalShots");
            File.WriteAllText(paths.SettingsFile, $$"""
            {
              "PhotoRoot": "{{rootA.Replace("\\", "\\\\")}}",
              "SyncDirectory": "Z:\\ObsoleteSyncRoot",
              "PhonePhotosDirectory": "{{oldGlobalCam.Replace("\\", "\\\\")}}",
              "PhoneScreenshotsDirectory": "{{oldGlobalShots.Replace("\\", "\\\\")}}",
              "DeviceSyncFolders": [
                { "DeviceId": "dev-legacy", "PhotosDirectory": "{{legacyCam.Replace("\\", "\\\\")}}", "ScreenshotsDirectory": "" }
              ]
            }
            """);
            var loaded = ServerSettings.Load(paths);
            Assert.Equal(rootA, loaded.PhotoRoot);
            Assert.Single(loaded.DeviceSyncFolders);
            using var legacyService = new PhotoSyncService(() => loaded, Path.Combine(temp.FullName, "LegacyState.json"), () => null);
            Assert.Equal(legacyCam, legacyService.ResolveDirectory("dev-legacy", "Old Phone", SyncCategory.Photos));
            Assert.Null(legacyService.ResolveDirectory("dev-legacy", "Old Phone", SyncCategory.Screenshots));
            Assert.Null(legacyService.ResolveDirectory("dev-new", "New Phone", SyncCategory.Photos));
            Assert.Null(legacyService.ResolveDirectory("dev-new", "New Phone", SyncCategory.Screenshots));
            Assert.Equal([legacyCam], loaded.GetAllConfiguredPhoneSyncDirectories());
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public async Task Multiple_phones_support_independent_sync_directories_and_clearing_stops_sync_without_conflict()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var photoRoot = Path.Combine(temp.FullName, "Root");
            var phoneAPhotos = Path.Combine(temp.FullName, "PhoneA", "Photos");
            var phoneAShots = Path.Combine(temp.FullName, "PhoneA", "Shots");
            var phoneBPhotos = Path.Combine(temp.FullName, "PhoneB", "Photos");
            Directory.CreateDirectory(photoRoot);
            Directory.CreateDirectory(phoneAPhotos);
            Directory.CreateDirectory(phoneAShots);
            Directory.CreateDirectory(phoneBPhotos);

            var settings = new ServerSettings { PhotoRoot = photoRoot, PhoneSyncEnabled = true };
            settings.SetDevicePhoneSyncFolders("phone-a", phoneAPhotos, phoneAShots);
            settings.SetDevicePhoneSyncFolders("phone-b", phoneBPhotos, "");

            var devA = TestDevice("phone-a", "Pixel A");
            var devB = TestDevice("phone-b", "Xiaomi B");
            var devC = TestDevice("phone-c", "Unconfigured C");

            using var service = new PhotoSyncService(() => settings, Path.Combine(temp.FullName, "SyncState.json"), () => null, Path.Combine(temp.FullName, "SyncIndex"));

            Assert.Equal(Path.GetFullPath(phoneAPhotos), service.ResolveDirectory(devA.Id, devA.Name, SyncCategory.Photos));
            Assert.Equal(Path.GetFullPath(phoneAShots), service.ResolveDirectory(devA.Id, devA.Name, SyncCategory.Screenshots));
            Assert.Equal(Path.GetFullPath(phoneBPhotos), service.ResolveDirectory(devB.Id, devB.Name, SyncCategory.Photos));
            Assert.Null(service.ResolveDirectory(devB.Id, devB.Name, SyncCategory.Screenshots));
            Assert.Null(service.ResolveDirectory(devC.Id, devC.Name, SyncCategory.Photos));
            Assert.Null(service.ResolveDirectory(devC.Id, devC.Name, SyncCategory.Screenshots));

            // Uploads to phone-a and phone-b stay completely isolated in their own directories.
            using (var msA = new MemoryStream([0xFF, 0xD8, 0xFF, 0xD9]))
                await service.SaveUploadAsync(devA, SyncCategory.Photos, "A_001.jpg", msA, null, false, CancellationToken.None);
            using (var msB = new MemoryStream([0xFF, 0xD8, 0xFF, 0xE0, 0xFF, 0xD9]))
                await service.SaveUploadAsync(devB, SyncCategory.Photos, "B_001.jpg", msB, null, false, CancellationToken.None);

            // Unconfigured category or unconfigured phone cannot upload.
            using (var msBShot = new MemoryStream([0xFF, 0xD8, 0xFF, 0xD9]))
                await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
                    service.SaveUploadAsync(devB, SyncCategory.Screenshots, "B_SHOT.jpg", msBShot, null, false, CancellationToken.None));
            using (var msC = new MemoryStream([0xFF, 0xD8, 0xFF, 0xD9]))
                await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
                    service.SaveUploadAsync(devC, SyncCategory.Photos, "C_001.jpg", msC, null, false, CancellationToken.None));

            Assert.Contains(service.GetManifest(devA, SyncCategory.Photos).Files, f => f.FileName == "A_001.jpg");
            Assert.DoesNotContain(service.GetManifest(devA, SyncCategory.Photos).Files, f => f.FileName == "B_001.jpg");
            Assert.Contains(service.GetManifest(devB, SyncCategory.Photos).Files, f => f.FileName == "B_001.jpg");
            Assert.DoesNotContain(service.GetManifest(devB, SyncCategory.Photos).Files, f => f.FileName == "A_001.jpg");

            // Clearing phone-a removes its sync folders without falling back and without affecting phone-b.
            settings.SetDevicePhoneSyncFolders("phone-a", "", "");
            Assert.Null(service.ResolveDirectory(devA.Id, devA.Name, SyncCategory.Photos));
            Assert.Null(service.ResolveDirectory(devA.Id, devA.Name, SyncCategory.Screenshots));
            Assert.Equal(Path.GetFullPath(phoneBPhotos), service.ResolveDirectory(devB.Id, devB.Name, SyncCategory.Photos));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public async Task Disabling_phone_sync_blocks_all_phone_sync_operations_and_releases_watchers()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var camDir = Path.Combine(temp.FullName, "PhoneCam");
            Directory.CreateDirectory(camDir);
            var settings = new ServerSettings
            {
                PhotoRoot = "",
                PhoneSyncEnabled = true,
                DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "phone-1", PhotosDirectory = camDir }],
            };
            var dev = TestDevice("phone-1", "Pixel");
            using var service = new PhotoSyncService(() => settings, Path.Combine(temp.FullName, "SyncState.json"), () => null, Path.Combine(temp.FullName, "SyncIndex"));
            service.ReloadWatchers([dev]);
            Assert.True(service.WatchedDirectoryCount > 0);

            var cfgOn = service.GetConfig(dev);
            Assert.True(cfgOn.PhoneSyncEnabled);
            Assert.True(cfgOn.Categories.Single(c => c.Category == SyncCategory.Photos).Configured);

            // Turn off phone directory sync independently of PhotoRoot.
            settings.PhoneSyncEnabled = false;
            service.ReloadWatchers([dev]);
            Assert.Equal(0, service.WatchedDirectoryCount);

            var cfgOff = service.GetConfig(dev);
            Assert.False(cfgOff.PhoneSyncEnabled);
            Assert.All(cfgOff.Categories, c => Assert.False(c.Configured));

            Assert.Throws<PhoneSyncDisabledException>(() => service.GetManifest(dev, SyncCategory.Photos));
            using var ms = new MemoryStream([0xFF, 0xD8, 0xFF, 0xD9]);
            await Assert.ThrowsAsync<PhoneSyncDisabledException>(() =>
                service.SaveUploadAsync(dev, SyncCategory.Photos, "blocked.jpg", ms, null, false, CancellationToken.None));
            await Assert.ThrowsAsync<PhoneSyncDisabledException>(() =>
                service.DeleteFileAsync(dev, SyncCategory.Photos, "blocked.jpg", 4, 0, CancellationToken.None));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public async Task Upload_manifest_delete_safety_and_conflict_rename_work_end_to_end()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var photosDir = Path.Combine(temp.FullName, "Camera");
            var screenshotsDir = Path.Combine(temp.FullName, "Screenshots");
            Directory.CreateDirectory(photosDir);
            Directory.CreateDirectory(screenshotsDir);

            var settings = new ServerSettings
            {
                DeviceSyncFolders =
                [
                    new DeviceSyncConfig
                    {
                        DeviceId = "dev1",
                        PhotosDirectory = photosDir,
                        ScreenshotsDirectory = screenshotsDir,
                    },
                ],
            };
            var stateFile = Path.Combine(temp.FullName, "SyncState.json");
            using var service = new PhotoSyncService(() => settings, stateFile, () => null);
            var device = TestDevice();

            // Config reports both directories configured and existing.
            var cfg = service.GetConfig(device);
            Assert.Equal(2, cfg.Categories.Count);
            Assert.All(cfg.Categories, c =>
            {
                Assert.True(c.Configured);
                Assert.True(c.DirectoryExists);
                Assert.NotEmpty(c.DirectoryKey);
            });

            // Upload preserves timestamp.
            var bytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 10, 20, 30, 40 };
            var mtimeMs = new DateTimeOffset(2026, 11, 20, 8, 15, 30, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var uploaded = await service.SaveUploadAsync(
                device, SyncCategory.Photos, "IMG_001.jpg", new MemoryStream(bytes), mtimeMs, overwrite: false, CancellationToken.None);
            Assert.Equal("IMG_001.jpg", uploaded.FileName);
            Assert.Equal(bytes.Length, uploaded.Size);
            Assert.True(Math.Abs(uploaded.LastModifiedMs - mtimeMs) <= 2000);

            // Idempotent re-upload with same size + time succeeds without overwrite.
            var idempotent = await service.SaveUploadAsync(
                device, SyncCategory.Photos, "IMG_001.jpg", new MemoryStream(bytes), mtimeMs + 500, overwrite: false, CancellationToken.None);
            Assert.Equal(bytes.Length, idempotent.Size);

            // Different content without overwrite raises ConflictException.
            var bytes2 = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 99, 88, 77, 66, 55 };
            await Assert.ThrowsAsync<SyncConflictException>(() =>
                service.SaveUploadAsync(device, SyncCategory.Photos, "IMG_001.jpg", new MemoryStream(bytes2), mtimeMs + 10_000, overwrite: false, CancellationToken.None));

            // Manifest lists only valid non-hidden media files.
            await File.WriteAllTextAsync(Path.Combine(photosDir, "notes.txt"), "ignore me");
            await File.WriteAllBytesAsync(Path.Combine(photosDir, ".hidden.jpg"), bytes);
            var manifest = service.GetManifest(device, SyncCategory.Photos);
            Assert.Single(manifest.Files);
            Assert.Equal("IMG_001.jpg", manifest.Files[0].FileName);

            // Conflict rename preserves original timestamp under _conflict_1.
            var renamed = await service.RenameConflictAsync(device, SyncCategory.Photos, "IMG_001.jpg", CancellationToken.None);
            Assert.Equal("IMG_001_conflict_1.jpg", renamed.NewFileName);
            Assert.False(File.Exists(Path.Combine(photosDir, "IMG_001.jpg")));
            Assert.True(File.Exists(Path.Combine(photosDir, "IMG_001_conflict_1.jpg")));
            Assert.True(Math.Abs(renamed.LastModifiedMs - mtimeMs) <= 2000);

            // Delete skips when size or timestamp does not match expected baseline.
            var skipped = await service.DeleteFileAsync(
                device, SyncCategory.Photos, "IMG_001_conflict_1.jpg", expectedSize: bytes.Length + 1, expectedLastModifiedMs: renamed.LastModifiedMs, CancellationToken.None);
            Assert.False(skipped.Deleted);
            Assert.True(skipped.SkippedModified);
            Assert.True(File.Exists(Path.Combine(photosDir, "IMG_001_conflict_1.jpg")));

            // Delete succeeds when size and timestamp match within tolerance.
            var deleted = await service.DeleteFileAsync(
                device, SyncCategory.Photos, "IMG_001_conflict_1.jpg", expectedSize: bytes.Length, expectedLastModifiedMs: renamed.LastModifiedMs - 900, CancellationToken.None);
            Assert.True(deleted.Deleted);
            Assert.False(deleted.SkippedModified);
            Assert.False(File.Exists(Path.Combine(photosDir, "IMG_001_conflict_1.jpg")));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public void Missing_configured_directory_throws_instead_of_returning_empty_manifest()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var missingDir = Path.Combine(temp.FullName, "UnpluggedDriveCamera");
            var settings = new ServerSettings
            {
                DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "dev1", PhotosDirectory = missingDir }],
            };
            using var service = new PhotoSyncService(() => settings, Path.Combine(temp.FullName, "SyncState.json"), () => null);
            var device = TestDevice();

            var cfg = service.GetConfig(device);
            var photosCfg = Assert.Single(cfg.Categories, c => c.Category == SyncCategory.Photos);
            Assert.True(photosCfg.Configured);
            Assert.False(photosCfg.DirectoryExists);

            Assert.Throws<DirectoryNotFoundException>(() => service.GetManifest(device, SyncCategory.Photos));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public async Task ImportFromSync_copies_locally_when_size_and_time_match_and_skips_when_mismatched()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var syncDir = Path.Combine(temp.FullName, "SyncCamera");
            var libraryRoot = Path.Combine(temp.FullName, "PhotoLibrary");
            Directory.CreateDirectory(syncDir);
            Directory.CreateDirectory(libraryRoot);

            var bytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 5, 6 };
            var syncedPath = Path.Combine(syncDir, "IMG_20261204_120000.jpg");
            await File.WriteAllBytesAsync(syncedPath, bytes);
            var mtimeUtc = new DateTime(2026, 12, 4, 4, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(syncedPath, mtimeUtc);
            var mtimeMs = new DateTimeOffset(mtimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();

            // Size mismatch -> not matched.
            var wrongSize = await PhotoImporter.ImportFromSyncAsync(
                syncDir, libraryRoot, "2026", "1204.杭州", "IMG_20261204_120000.jpg",
                expectedSize: bytes.Length + 10, expectedLastModifiedMs: mtimeMs, photoLastModifiedMs: mtimeMs, CancellationToken.None);
            Assert.False(wrongSize.Matched);
            Assert.Null(wrongSize.ImportResult);

            // Time mismatch beyond tolerance -> not matched.
            var wrongTime = await PhotoImporter.ImportFromSyncAsync(
                syncDir, libraryRoot, "2026", "1204.杭州", "IMG_20261204_120000.jpg",
                expectedSize: bytes.Length, expectedLastModifiedMs: mtimeMs + 5000, photoLastModifiedMs: mtimeMs, CancellationToken.None);
            Assert.False(wrongTime.Matched);

            // Exact size and mtime within 2s tolerance -> matched and copied locally!
            var matched = await PhotoImporter.ImportFromSyncAsync(
                syncDir, libraryRoot, "2026", "1204.杭州", "IMG_20261204_120000.jpg",
                expectedSize: bytes.Length, expectedLastModifiedMs: mtimeMs - 1000, photoLastModifiedMs: mtimeMs, CancellationToken.None);
            Assert.True(matched.Matched);
            Assert.NotNull(matched.ImportResult);
            Assert.Equal(ImportPhotoStatus.Saved, matched.ImportResult!.Status);
            Assert.Equal("2026/1204.杭州/IMG_20261204_120000.jpg", matched.ImportResult.RelativePath);

            var destPath = Path.Combine(libraryRoot, "2026", "1204.杭州", "IMG_20261204_120000.jpg");
            Assert.Equal(bytes, await File.ReadAllBytesAsync(destPath));
            // Sync copy stays untouched until phone deletes original and syncs.
            Assert.True(File.Exists(syncedPath));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public void ReportProgress_tracks_active_progress_and_persists_last_summary()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var settings = new ServerSettings();
            var stateFile = Path.Combine(temp.FullName, "SyncState.json");
            using var service = new PhotoSyncService(() => settings, stateFile, () => null);
            var device = TestDevice();

            service.ReportProgress(device, new SyncProgressReport(
                Active: true, Category: SyncCategory.Photos, Phase: "上传", Done: 2, Total: 5,
                CurrentFile: "IMG_2.jpg", Uploaded: 2, Downloaded: 0, DeletedRemote: 0, DeletedLocal: 0));
            var active = Assert.Single(service.GetStatuses());
            Assert.True(active.Active);
            Assert.Equal(2, active.Done);
            Assert.Equal(5, active.Total);
            Assert.Equal("IMG_2.jpg", active.CurrentFile);

            service.ReportProgress(device, new SyncProgressReport(
                Active: false, Category: SyncCategory.Photos, Phase: "完成", Done: 5, Total: 5,
                CurrentFile: "", Uploaded: 3, Downloaded: 1, DeletedRemote: 1, DeletedLocal: 0));
            var completed = Assert.Single(service.GetStatuses());
            Assert.False(completed.Active);
            Assert.NotNull(completed.LastCompletedAt);
            Assert.Contains("上传 3", completed.LastSummary);
            Assert.Contains("下载 1", completed.LastSummary);
            Assert.Contains("电脑删除 1", completed.LastSummary);

            // Reloading from disk preserves last summary.
            using var reloaded = new PhotoSyncService(() => settings, stateFile, () => null);
            var persisted = Assert.Single(reloaded.GetStatuses());
            Assert.False(persisted.Active);
            Assert.Equal(completed.LastSummary, persisted.LastSummary);
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public async Task FileSystemWatcher_updates_manifest_revision_and_supports_sinceRevision_short_circuit()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var photosDir = Path.Combine(temp.FullName, "Camera");
            Directory.CreateDirectory(photosDir);

            var settings = new ServerSettings
            {
                DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "dev1", PhotosDirectory = photosDir }],
            };
            using var service = new PhotoSyncService(() => settings, Path.Combine(temp.FullName, "SyncState.json"), () => null);
            var device = TestDevice();

            var tcs = new TaskCompletionSource<SyncDirectoryChange>(TaskCreationOptions.RunContinuationsAsynchronously);
            service.DirectoryChanged += change =>
            {
                if (change.OriginDeviceId is null)
                    tcs.TrySetResult(change);
            };

            // Initial manifest establishes revision >= 1 and starts the FileSystemWatcher.
            var initial = service.GetManifest(device, SyncCategory.Photos);
            Assert.False(initial.Unchanged);
            Assert.Empty(initial.Files);
            Assert.True(initial.Revision >= 1);

            // Passing matching sinceRevision short-circuits with Unchanged = true and empty list.
            var unchanged = service.GetManifest(device, SyncCategory.Photos, sinceRevision: initial.Revision);
            Assert.True(unchanged.Unchanged);
            Assert.Equal(initial.Revision, unchanged.Revision);
            Assert.Empty(unchanged.Files);

            // External file creation on PC is picked up by FileSystemWatcher without forceRefresh.
            var bytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4 };
            await File.WriteAllBytesAsync(Path.Combine(photosDir, "PC_ADDED.jpg"), bytes);

            var change = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(change.Revision > initial.Revision);
            Assert.Null(change.OriginDeviceId);

            var updated = service.GetManifest(device, SyncCategory.Photos, sinceRevision: initial.Revision);
            Assert.False(updated.Unchanged);
            Assert.True(updated.IsDelta);
            Assert.Equal(change.Revision, updated.Revision);
            var item = Assert.Single(updated.Files);
            Assert.Equal("PC_ADDED.jpg", item.FileName);
            Assert.Equal(bytes.Length, item.Size);
            Assert.Null(updated.DeletedFiles);

            // Seed a second file, then delete the first file externally: delta should contain ONLY the delta, not unchanged files.
            var bytes2 = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 9, 8, 7, 6, 5 };
            var up2 = await service.SaveUploadAsync(device, SyncCategory.Photos, "KEEP.jpg", new MemoryStream(bytes2), null, overwrite: false, CancellationToken.None);
            var revAfterKeep = up2.Revision;

            var delTcs = new TaskCompletionSource<SyncDirectoryChange>(TaskCreationOptions.RunContinuationsAsynchronously);
            service.DirectoryChanged += c =>
            {
                if (c.OriginDeviceId is null && c.Revision > revAfterKeep)
                    delTcs.TrySetResult(c);
            };
            File.Delete(Path.Combine(photosDir, "PC_ADDED.jpg"));
            var delChange = await delTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var deltaAfterDelete = service.GetManifest(device, SyncCategory.Photos, sinceRevision: revAfterKeep);
            Assert.False(deltaAfterDelete.Unchanged);
            Assert.True(deltaAfterDelete.IsDelta);
            Assert.Equal(delChange.Revision, deltaAfterDelete.Revision);
            Assert.Empty(deltaAfterDelete.Files); // KEEP.jpg is NOT resent!
            Assert.Equal(["PC_ADDED.jpg"], deltaAfterDelete.DeletedFiles);
        }
        finally
        {
            temp.Delete(true);
        }
    }
}
