using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using Dapper;
using JeekPhoto.Core;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Content;
using JeekPhoto.Core.Imaging;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Media;
using JeekPhoto.Core.People;
using JeekPhoto.Core.Security;
using JeekPhoto.Core.Sync;
using Microsoft.Data.Sqlite;
using NetVips;

namespace JeekPhoto.Tests;

public sealed class SyncedPhoneAiAndOrganizeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "JeekPhotoPhoneAiOrg_" + Guid.NewGuid().ToString("N"));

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

    private static void WriteTestJpeg(string path, DateTime localTime, byte r = 180, byte g = 120, byte b = 80)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var img = Image.Black(128, 96, bands: 3).Linear([1, 1, 1], [r, g, b]).Cast(Enums.BandFormat.Uchar);
        img.Jpegsave(path, q: 90);
        File.SetLastWriteTimeUtc(path, localTime.ToUniversalTime());
    }

    private static byte[] MakeNormalizedVectorBytes(int dim, int hotIndex)
    {
        var floats = new float[dim];
        floats[hotIndex] = 1f;
        var half = new Half[dim];
        TensorPrimitives.ConvertToHalf(floats, half);
        return MemoryMarshal.AsBytes(half.AsSpan()).ToArray();
    }

    private static float[] MakeNormalizedVector(int dim, int hotIndex)
    {
        var floats = new float[dim];
        floats[hotIndex] = 1f;
        return floats;
    }

    [Fact]
    public void Organize_naming_and_form_state_match_mobile_rules()
    {
        // ServerSettings must have no leftover DefaultOrganizeDirectory property.
        Assert.Null(typeof(ServerSettings).GetProperty("DefaultOrganizeDirectory"));

        var today = new DateOnly(2026, 12, 14);

        // Single day
        var single = PhoneOrganizeNaming.ComputeDefaults(["2026-12-10T09:00:00", "2026-12-10T18:30:00"], today);
        Assert.Equal("2026", single.Year);
        Assert.Equal("1210", single.DatePrefix);
        Assert.Equal("2026年12月10日", single.DaySummary);

        // Multi-day same year
        var multi = PhoneOrganizeNaming.ComputeDefaults(["2026-12-10T09:00:00", "2026-12-12T18:00:00"], today);
        Assert.Equal("2026", multi.Year);
        Assert.Equal("1210~1212", multi.DatePrefix);
        Assert.Equal("2026年12月10日 ~ 12月12日", multi.DaySummary);

        // Cross-year
        var cross = PhoneOrganizeNaming.ComputeDefaults(["2025-12-30T09:00:00", "2026-01-02T10:00:00"], today);
        Assert.Equal("2026", cross.Year);
        Assert.Equal("0102", cross.DatePrefix);
        Assert.Equal("2025年12月30日 ~ 2026年1月2日", cross.DaySummary);

        // Unknown date
        var unknown = PhoneOrganizeNaming.ComputeDefaults(["", null], today);
        Assert.Equal("2026", unknown.Year);
        Assert.Equal("", unknown.DatePrefix);
        Assert.Equal("日期未知", unknown.DaySummary);

        // Folder naming & sanitization (matches Android's sanitizeFolderPart: invalid chars -> space, collapsed)
        Assert.Equal("1210.成都.宽窄 巷子", PhoneOrganizeNaming.BuildFolderName("1210", " 成都/ ", "  宽窄:巷子.. "));
        Assert.Equal("1210~1212.川西", PhoneOrganizeNaming.BuildFolderName("1210~1212", "川西", ""));

        // Auto-selection: single-day prefers non-range over range; multi-day requires exact range prefix.
        var existing = new[] { "1210~1212.周末", "1210.日常" };
        Assert.Equal("1210.日常", PhoneOrganizeNaming.SelectAutoExistingFolder("1210", existing));
        Assert.Equal("1210~1212.周末", PhoneOrganizeNaming.SelectAutoExistingFolder("1210~1212", existing));
        Assert.Null(PhoneOrganizeNaming.SelectAutoExistingFolder("1210~1211", existing));
        Assert.Null(PhoneOrganizeNaming.SelectAutoExistingFolder("", existing));

        // Validation rules match mobile / Windows path constraints.
        Assert.Null(PhoneOrganizeNaming.ValidateYear("2026"));
        Assert.NotNull(PhoneOrganizeNaming.ValidateYear("20"));
        Assert.NotNull(PhoneOrganizeNaming.ValidateYear("1899"));
        Assert.Null(PhoneOrganizeNaming.ValidateFolderName("1210.成都"));
        Assert.NotNull(PhoneOrganizeNaming.ValidateFolderName(""));
        Assert.NotNull(PhoneOrganizeNaming.ValidateFolderName(".hidden"));
        Assert.NotNull(PhoneOrganizeNaming.ValidateFolderName("CON.trip"));
        Assert.NotNull(PhoneOrganizeNaming.ValidateFolderName("bad/name"));

        // Form state auto-selects existing folder, clears auto-select when user edits location/note, and switches on chip click.
        var form = OrganizeFolderFormState.Create(single);
        Assert.Equal("1210", form.FolderName);
        Assert.Equal("1210", form.QueryPrefix);

        form = form.OnExistingFoldersLoaded(existing);
        Assert.Equal("1210.日常", form.AutoSelectedFolder);
        Assert.Equal("1210.日常", form.FolderName);
        Assert.True(form.MatchesExisting);

        form = form.OnLocationChanged("成都");
        Assert.Null(form.AutoSelectedFolder);
        Assert.Equal("1210.成都", form.FolderName);
        Assert.False(form.MatchesExisting);

        form = form.OnNoteChanged("博物馆");
        Assert.Equal("1210.成都.博物馆", form.FolderName);

        form = form.OnExistingFolderClicked("1210~1212.周末");
        Assert.Equal("1210~1212.周末", form.FolderName);
        Assert.True(form.MatchesExisting);

        // Server-side auto & explicit target resolution directly under PhotoRoot.
        var root = Path.Combine(_dir, "RulesLib");
        Directory.CreateDirectory(Path.Combine(root, "2026", "1210.日常"));
        Directory.CreateDirectory(Path.Combine(root, "2026", "1210~1212.周末"));

        Assert.Throws<InvalidOperationException>(() => PhotoOrganizeRules.ResolveAutoTargetRelativePath("", "2026-12-10T09:00:00"));
        Assert.Throws<InvalidOperationException>(() => PhotoOrganizeRules.ResolveAutoTargetRelativePath(Path.Combine(_dir, "Missing"), "2026-12-10T09:00:00"));
        Assert.Equal("2026/1210.日常", PhotoOrganizeRules.ResolveAutoTargetRelativePath(root, "2026-12-10T09:00:00"));
        Assert.Equal("2026/1211", PhotoOrganizeRules.ResolveAutoTargetRelativePath(root, "2026-12-11T09:00:00"));
        Assert.Equal("2026/1210.成都.春熙路", PhotoOrganizeRules.ResolveExplicitTargetRelativePath("2026", "1210.成都.春熙路"));
        Assert.Throws<ArgumentException>(() => PhotoOrganizeRules.ResolveExplicitTargetRelativePath("bad", "1210"));
        Assert.Throws<ArgumentException>(() => PhotoOrganizeRules.ResolveExplicitTargetRelativePath("2026", "../escape"));
    }

    [Fact]
    public async Task Synced_phone_photos_enter_ai_and_people_pipelines_without_polluting_main_library()
    {
        var photoRoot = Path.Combine(_dir, "Photo");
        Directory.CreateDirectory(Path.Combine(photoRoot, "2026", "0101.主库"));
        WriteTestJpeg(Path.Combine(photoRoot, "2026", "0101.主库", "LIB_001.jpg"), new DateTime(2026, 1, 1, 10, 0, 0), 40, 80, 200);

        // External synced phone directory (outside PhotoRoot) + one directory inside PhotoRoot (must not double-index).
        var extCam = Path.Combine(_dir, "PhoneSync", "Pixel", "Camera");
        var inLibCam = Path.Combine(photoRoot, "Mobile.Inside");
        WriteTestJpeg(Path.Combine(extCam, "IMG_20261210_090000.jpg"), new DateTime(2026, 12, 10, 9, 0, 0), 220, 60, 60);
        WriteTestJpeg(Path.Combine(inLibCam, "IMG_20261211_090000.jpg"), new DateTime(2026, 12, 11, 9, 0, 0), 60, 220, 60);

        var cacheDir = Path.Combine(_dir, "Cache");
        var dataDir = Path.Combine(_dir, "Data");
        Directory.CreateDirectory(dataDir);
        var settings = new ServerSettings
        {
            PhotoRoot = photoRoot,
            CacheDirectory = cacheDir,
            DeviceSyncFolders =
            [
                new DeviceSyncConfig { DeviceId = "ext1", PhotosDirectory = extCam },
                new DeviceSyncConfig { DeviceId = "in1", PhotosDirectory = inLibCam },
            ],
        };
        var devices = new List<PairedDevice> { Phone("ext1", "Pixel"), Phone("in1", "InsidePhone") };

        var ffmpeg = new FfmpegTools(_dir);
        var inspector = new MediaInspector(ffmpeg);
        var renderer = new ImageRenderer(ffmpeg);
        var db = new LibraryDatabase(Path.Combine(cacheDir, "Index.db"));
        var peopleStore = new PeopleStore(Path.Combine(dataDir, "People.json"));
        using var library = new PhotoLibrary(photoRoot, db, inspector, getExcludedRelativeDirs: settings.GetExcludedPhoneRelativeDirectories);
        await library.ScanAsync();

        using var sync = new PhotoSyncService(() => settings, Path.Combine(dataDir, "SyncState.json"), () => library, Path.Combine(dataDir, "SyncIndex"));
        using var synced = new SyncedPhoneLibrary(cacheDir, () => settings, () => devices, sync, () => library, inspector, renderer, peopleStore: peopleStore);
        using var images = new ImageService(cacheDir, library, renderer, new FixedGovernor(), () => 2);
        using var content = new ContentSearch(Path.Combine(_dir, "NoModels"), library, images, new FixedGovernor(), synced);
        using var people = new PeopleService(Path.Combine(_dir, "NoModels"), peopleStore, library, images, new FixedGovernor(), synced);
        using (db)
        {
            await synced.RefreshAsync();

            // Main library timeline/folders must only contain LIB_001.jpg (1 item): both extCam and nested inLibCam are excluded so there are zero duplicates!
            var mainDays = library.GetDays(favoritesOnly: false);
            Assert.Equal(1, mainDays.Sum(d => d.Count));
            Assert.DoesNotContain(mainDays, d => d.Day == "2026-12-10");
            Assert.DoesNotContain(mainDays, d => d.Day == "2026-12-11");

            var extItem = Assert.Single(synced.GetAllMedia("ext1", SyncCategory.Photos)!);
            var inLibItem = Assert.Single(synced.GetAllMedia("in1", SyncCategory.Photos)!);
            Assert.True(extItem.Id < 0);
            Assert.True(inLibItem.Id < 0);

            // Render synced phone items -> both external and nested phone directories are uniquely indexed via SyncedPhoneLibrary without duplicating in PhotoLibrary.
            var rendered = await synced.RenderExternalMediaAsync();
            Assert.Equal(2, rendered);
            var externalAi = synced.GetRenderedExternalMedia();
            Assert.Equal(2, externalAi.Count);
            Assert.Contains(externalAi, x => x.PublicId == extItem.Id);
            Assert.Contains(externalAi, x => x.PublicId == inLibItem.Id);
            Assert.True(content.IsPending(extItem.Id));
            Assert.True(people.IsPending(extItem.Id));

            // Seed CLIP vector and Face detection for the negative synced ID (simulating completed AI inference).
            var aiItem = externalAi.Single(x => x.PublicId == extItem.Id);
            using (var conn = db.Open())
            {
                conn.Execute(
                    "INSERT OR REPLACE INTO content_vectors(media_id, thumb_stamp, image_rev, vector) VALUES (@Id, @Stamp, @Rev, @Vec)",
                    new { Id = aiItem.PublicId, Stamp = aiItem.ThumbStamp, Rev = aiItem.ImageRev, Vec = MakeNormalizedVectorBytes(ClipModel.Dimensions, 7) });
                var faceId = conn.ExecuteScalar<long>(
                    "INSERT INTO faces(media_id, x, y, w, h, score, size, embedding, cluster) VALUES (@MediaId, 0.2, 0.2, 0.3, 0.3, 0.95, 80, @Emb, 1) RETURNING id",
                    new { MediaId = aiItem.PublicId, Emb = MakeNormalizedVectorBytes(FaceModel.Dimensions, 3) });
                conn.Execute("UPDATE faces SET cluster = @faceId WHERE id = @faceId", new { faceId });
                conn.Execute(
                    "INSERT OR REPLACE INTO face_scans(media_id, thumb_stamp, image_rev, face_count) VALUES (@Id, @Stamp, @Rev, 1)",
                    new { Id = aiItem.PublicId, Stamp = aiItem.ThumbStamp, Rev = aiItem.ImageRev });
            }

            content.Load();
            people.Load();

            Assert.False(content.IsPending(extItem.Id));
            Assert.False(people.IsPending(extItem.Id));
            Assert.True(content.HasVector(extItem.Id));
            Assert.Equal(1, content.CountSyncedIndexed());
            Assert.Equal(1, people.CountSyncedFaces());

            // Vector search (with and without date filter) finds the synced phone photo.
            var queryVec = MakeNormalizedVector(ClipModel.Dimensions, 7);
            var allMatches = content.SearchByVector(queryVec);
            Assert.Contains(allMatches, m => m.Id == extItem.Id);
            var decMatches = content.SearchByVector(queryVec, dates: ["2026-12"]);
            Assert.Contains(decMatches, m => m.Id == extItem.Id);
            var janMatches = content.SearchByVector(queryVec, dates: ["2026-01"]);
            Assert.DoesNotContain(janMatches, m => m.Id == extItem.Id);

            // Naming the face group assigns the synced phone photo to the person, and MatchQuery finds it.
            var faceIds = people.GetFaceIdsForMedia(extItem.Id);
            var faceIdSingle = Assert.Single(faceIds);
            var named = people.NameGroup(faceIdSingle, "妈妈");
            Assert.NotNull(named);
            Assert.Contains(extItem.Id, named!.MediaIds);
            var (matchedPeople, remaining, within) = people.MatchQuery("妈妈 海边");
            Assert.Single(matchedPeople);
            Assert.Equal("海边", remaining);
            Assert.NotNull(within);
            Assert.Contains(extItem.Id, within!);
            Assert.Contains(content.SearchByVector(queryVec, within: within), m => m.Id == extItem.Id);
        }
    }

    [Fact]
    public async Task Organizing_phone_photo_to_photo_root_blocks_unconfigured_and_migrates_ai_and_people_without_rescan()
    {
        var photoRoot = Path.Combine(_dir, "Photo");
        Directory.CreateDirectory(Path.Combine(photoRoot, "2026", "1210.川西"));
        var cam = Path.Combine(_dir, "PhoneSync", "Vivo", "Camera");
        WriteTestJpeg(Path.Combine(cam, "IMG_20261210_080000.jpg"), new DateTime(2026, 12, 10, 8, 0, 0), 210, 140, 90);
        WriteTestJpeg(Path.Combine(cam, "IMG_20261211_080000.jpg"), new DateTime(2026, 12, 11, 8, 0, 0), 90, 140, 210);

        var cacheDir = Path.Combine(_dir, "Cache");
        var dataDir = Path.Combine(_dir, "Data");
        Directory.CreateDirectory(dataDir);
        var settings = new ServerSettings
        {
            PhotoRoot = photoRoot,
            CacheDirectory = cacheDir,
            DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "vivo1", PhotosDirectory = cam }],
        };
        var devices = new List<PairedDevice> { Phone("vivo1", "vivo") };

        var ffmpeg = new FfmpegTools(_dir);
        var inspector = new MediaInspector(ffmpeg);
        var renderer = new ImageRenderer(ffmpeg);
        var db = new LibraryDatabase(Path.Combine(cacheDir, "Index.db"));
        var peopleStore = new PeopleStore(Path.Combine(dataDir, "People.json"));
        using var unconfiguredLibrary = new PhotoLibrary("", db, inspector);
        Assert.False(unconfiguredLibrary.HasValidRoot);
        await unconfiguredLibrary.ScanAsync(); // Must not throw when PhotoRoot is empty.

        using var library = new PhotoLibrary(photoRoot, db, inspector);
        Assert.True(library.HasValidRoot);
        await library.ScanAsync();

        using var sync = new PhotoSyncService(() => settings, Path.Combine(dataDir, "SyncState.json"), () => library, Path.Combine(dataDir, "SyncIndex"));
        using var synced = new SyncedPhoneLibrary(cacheDir, () => settings, () => devices, sync, () => library, inspector, renderer, peopleStore: peopleStore);
        using var images = new ImageService(cacheDir, library, renderer, new FixedGovernor(), () => 2);
        using var content = new ContentSearch(Path.Combine(_dir, "NoModels"), library, images, new FixedGovernor(), synced);
        using var people = new PeopleService(Path.Combine(_dir, "NoModels"), peopleStore, library, images, new FixedGovernor(), synced);
        var manager = new LibraryManager(library, null, peopleStore, () => people);
        using (db)
        {
            await synced.RefreshAsync();
            Assert.Equal(2, await synced.RenderExternalMediaAsync());

            var items = synced.GetAllMedia("vivo1", SyncCategory.Photos)!;
            var dec10 = items.Single(i => i.TakenAt.StartsWith("2026-12-10"));
            var dec11 = items.Single(i => i.TakenAt.StartsWith("2026-12-11"));

            // Unconfigured PhotoRoot must be blocked cleanly without moving anything.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                synced.OrganizeToLibraryAsync([dec10.Id], unconfiguredLibrary, null, null, images, content, people, peopleStore, manager));
            Assert.True(File.Exists(Path.Combine(cam, "IMG_20261210_080000.jpg")));

            // Seed AI data (CLIP vector + Face + Named person) on dec10.
            var aiDec10 = synced.GetRenderedExternalMedia().Single(x => x.PublicId == dec10.Id);
            long originalFaceId;
            using (var conn = db.Open())
            {
                conn.Execute(
                    "INSERT INTO content_vectors(media_id, thumb_stamp, image_rev, vector) VALUES (@Id, @Stamp, @Rev, @Vec)",
                    new { Id = aiDec10.PublicId, Stamp = aiDec10.ThumbStamp, Rev = aiDec10.ImageRev, Vec = MakeNormalizedVectorBytes(ClipModel.Dimensions, 11) });
                originalFaceId = conn.ExecuteScalar<long>(
                    "INSERT INTO faces(media_id, x, y, w, h, score, size, embedding, cluster) VALUES (@MediaId, 0.25, 0.25, 0.3, 0.3, 0.96, 90, @Emb, 1) RETURNING id",
                    new { MediaId = aiDec10.PublicId, Emb = MakeNormalizedVectorBytes(FaceModel.Dimensions, 5) });
                conn.Execute("UPDATE faces SET cluster = @originalFaceId WHERE id = @originalFaceId", new { originalFaceId });
                conn.Execute(
                    "INSERT INTO face_scans(media_id, thumb_stamp, image_rev, face_count) VALUES (@Id, @Stamp, @Rev, 1)",
                    new { Id = aiDec10.PublicId, Stamp = aiDec10.ThumbStamp, Rev = aiDec10.ImageRev });
            }

            content.Load();
            people.Load();
            var namedBefore = people.NameGroup(originalFaceId, "爸爸");
            Assert.NotNull(namedBefore);
            Assert.Contains(dec10.Id, namedBefore!.MediaIds);

            // Organize dec10 + dec11 directly into PhotoRoot (reusing existing 2026/1210.川西 and creating 2026/1211).
            var result = await synced.OrganizeToLibraryAsync([dec10.Id, dec11.Id], library, null, null, images, content, people, peopleStore, manager);
            Assert.NotNull(result);
            Assert.Equal(2, result!.Moved.Count);
            Assert.Equal(1, result.MigratedContentVectors);
            Assert.Equal(1, result.MigratedFacePhotos);
            Assert.Contains("2026/1210.川西", result.TargetPaths);
            Assert.Contains("2026/1211", result.TargetPaths);

            // Files moved cleanly on disk and removed from synced index.
            Assert.True(File.Exists(Path.Combine(photoRoot, "2026", "1210.川西", "IMG_20261210_080000.jpg")));
            Assert.True(File.Exists(Path.Combine(photoRoot, "2026", "1211", "IMG_20261211_080000.jpg")));
            Assert.False(File.Exists(Path.Combine(cam, "IMG_20261210_080000.jpg")));
            Assert.Empty(synced.GetAllMedia("vivo1", SyncCategory.Photos)!);

            // Locate the migrated main library item for dec10.
            var newDec10 = result.Moved.Single(m => m.TakenAt.StartsWith("2026-12-10"));
            Assert.True(newDec10.Id > 0);

            // Cached thumb & preview were migrated, and media.thumb_stamp matches mtime -> zero re-rendering!
            var libRec = library.GetMediaRecord(newDec10.Id)!;
            Assert.Equal(libRec.Mtime, libRec.ThumbStamp);
            Assert.True(File.Exists(images.ThumbPathOf(newDec10.Id)));
            Assert.True(File.Exists(images.PreviewPathOf(newDec10.Id, libRec.Hdr)));

            // AI data migrated to positive newDec10.Id and NOT pending for re-scan!
            Assert.False(content.HasVector(dec10.Id));
            Assert.True(content.HasVector(newDec10.Id));
            Assert.False(content.IsPending(newDec10.Id));
            Assert.Contains(content.SearchByVector(MakeNormalizedVector(ClipModel.Dimensions, 11)), m => m.Id == newDec10.Id);

            Assert.Empty(people.GetFaceIdsForMedia(dec10.Id));
            Assert.Equal([originalFaceId], people.GetFaceIdsForMedia(newDec10.Id));
            Assert.False(people.IsPending(newDec10.Id));

            // Named person now points to positive newDec10.Id, and People.json path was rewritten to library rel_path!
            var dad = people.People.Single(p => p.Name == "爸爸");
            Assert.Contains(newDec10.Id, dad.MediaIds);
            Assert.DoesNotContain(dec10.Id, dad.MediaIds);
            var storedFace = Assert.Single(peopleStore.Snapshot().Single(p => p.Name == "爸爸").Faces);
            Assert.Equal(@"2026\1210.川西\IMG_20261210_080000.jpg", storedFace.Path);

            // Reloading from SQLite (simulating app restart) preserves all migrated AI data with zero orphans.
            content.Load();
            people.Load();
            Assert.True(content.HasVector(newDec10.Id));
            Assert.False(content.IsPending(newDec10.Id));
            Assert.Equal([originalFaceId], people.GetFaceIdsForMedia(newDec10.Id));
            Assert.False(people.IsPending(newDec10.Id));
            Assert.Contains(newDec10.Id, people.People.Single(p => p.Name == "爸爸").MediaIds);
        }
    }

    [Fact]
    public async Task Synced_phone_rename_and_delete_keep_ai_vectors_faces_and_people_store_consistent()
    {
        var photoRoot = Path.Combine(_dir, "Photo");
        Directory.CreateDirectory(photoRoot);
        var cam = Path.Combine(_dir, "PhoneSync", "Mi", "Camera");
        WriteTestJpeg(Path.Combine(cam, "IMG_A.jpg"), new DateTime(2026, 12, 12, 10, 0, 0), 150, 150, 150);
        WriteTestJpeg(Path.Combine(cam, "IMG_B.jpg"), new DateTime(2026, 12, 12, 11, 0, 0), 120, 180, 120);

        var cacheDir = Path.Combine(_dir, "Cache");
        var dataDir = Path.Combine(_dir, "Data");
        Directory.CreateDirectory(dataDir);
        var settings = new ServerSettings
        {
            PhotoRoot = photoRoot,
            CacheDirectory = cacheDir,
            DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "mi1", PhotosDirectory = cam }],
        };
        var devices = new List<PairedDevice> { Phone("mi1", "Xiaomi") };

        var ffmpeg = new FfmpegTools(_dir);
        var inspector = new MediaInspector(ffmpeg);
        var renderer = new ImageRenderer(ffmpeg);
        var db = new LibraryDatabase(Path.Combine(cacheDir, "Index.db"));
        var peopleStore = new PeopleStore(Path.Combine(dataDir, "People.json"));
        using var library = new PhotoLibrary(photoRoot, db, inspector);
        await library.ScanAsync();

        using var sync = new PhotoSyncService(() => settings, Path.Combine(dataDir, "SyncState.json"), () => library, Path.Combine(dataDir, "SyncIndex"));
        using var synced = new SyncedPhoneLibrary(
            cacheDir,
            () => settings,
            () => devices,
            sync,
            () => library,
            inspector,
            renderer,
            sendToRecycleBin: p => { if (File.Exists(p)) File.Delete(p); },
            peopleStore: peopleStore);
        using var images = new ImageService(cacheDir, library, renderer, new FixedGovernor(), () => 2);
        using var content = new ContentSearch(Path.Combine(_dir, "NoModels"), library, images, new FixedGovernor(), synced);
        using var people = new PeopleService(Path.Combine(_dir, "NoModels"), peopleStore, library, images, new FixedGovernor(), synced);
        using (db)
        {
            await synced.RefreshAsync();
            await synced.RenderExternalMediaAsync();
            var aiItems = synced.GetRenderedExternalMedia();
            var aiA = aiItems.Single(x => x.FacePath.EndsWith("/IMG_A.jpg", StringComparison.OrdinalIgnoreCase));
            var aiB = aiItems.Single(x => x.FacePath.EndsWith("/IMG_B.jpg", StringComparison.OrdinalIgnoreCase));

            long faceA, faceB;
            using (var conn = db.Open())
            {
                foreach (var ai in new[] { aiA, aiB })
                {
                    conn.Execute(
                        "INSERT INTO content_vectors(media_id, thumb_stamp, image_rev, vector) VALUES (@Id, @Stamp, @Rev, @Vec)",
                        new { Id = ai.PublicId, Stamp = ai.ThumbStamp, Rev = ai.ImageRev, Vec = MakeNormalizedVectorBytes(ClipModel.Dimensions, 4) });
                }
                faceA = conn.ExecuteScalar<long>(
                    "INSERT INTO faces(media_id, x, y, w, h, score, size, embedding, cluster) VALUES (@MediaId, 0.2, 0.2, 0.3, 0.3, 0.95, 80, @Emb, 1) RETURNING id",
                    new { MediaId = aiA.PublicId, Emb = MakeNormalizedVectorBytes(FaceModel.Dimensions, 2) });
                faceB = conn.ExecuteScalar<long>(
                    "INSERT INTO faces(media_id, x, y, w, h, score, size, embedding, cluster) VALUES (@MediaId, 0.2, 0.2, 0.3, 0.3, 0.95, 80, @Emb, 1) RETURNING id",
                    new { MediaId = aiB.PublicId, Emb = MakeNormalizedVectorBytes(FaceModel.Dimensions, 2) });
                conn.Execute("UPDATE faces SET cluster = @faceA WHERE id IN (@faceA, @faceB)", new { faceA, faceB });
                conn.Execute("INSERT INTO face_scans(media_id, thumb_stamp, image_rev, face_count) VALUES (@Id, @Stamp, @Rev, 1)",
                    new { Id = aiA.PublicId, Stamp = aiA.ThumbStamp, Rev = aiA.ImageRev });
                conn.Execute("INSERT INTO face_scans(media_id, thumb_stamp, image_rev, face_count) VALUES (@Id, @Stamp, @Rev, 1)",
                    new { Id = aiB.PublicId, Stamp = aiB.ThumbStamp, Rev = aiB.ImageRev });
            }

            content.Load();
            people.Load();
            var person = people.NameGroup(faceA, "小明");
            Assert.NotNull(person);
            Assert.Equal(2, person!.MediaIds.Count);

            // 1. Rename IMG_A.jpg -> IMG_A_RENAMED.jpg: PeopleStore path & person assignment must survive!
            await synced.RenameMediaAsync(aiA.PublicId, "IMG_A_RENAMED");
            var storedAfterRename = peopleStore.Snapshot().Single(p => p.Name == "小明").Faces;
            Assert.Contains(storedAfterRename, f => f.Path.EndsWith("/IMG_A_RENAMED.jpg", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(storedAfterRename, f => f.Path.EndsWith("/IMG_A.jpg", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(aiA.PublicId, people.People.Single(p => p.Name == "小明").MediaIds);

            // 2. Delete IMG_A_RENAMED.jpg via DeleteMediaAsync: AI vector, face, and PeopleStore ref must be cleaned up!
            await synced.DeleteMediaAsync([aiA.PublicId]);
            Assert.False(content.HasVector(aiA.PublicId));
            Assert.Empty(people.GetFaceIdsForMedia(aiA.PublicId));
            Assert.DoesNotContain(aiA.PublicId, people.People.Single(p => p.Name == "小明").MediaIds);
            Assert.DoesNotContain(peopleStore.Snapshot().Single(p => p.Name == "小明").Faces,
                f => f.Path.EndsWith("/IMG_A_RENAMED.jpg", StringComparison.OrdinalIgnoreCase));

            // 3. Remove IMG_B.jpg directly on disk + Reconcile (incremental sync deletion): AI & PeopleStore cleaned up!
            File.Delete(Path.Combine(cam, "IMG_B.jpg"));
            await synced.RefreshAsync();
            Assert.False(content.HasVector(aiB.PublicId));
            Assert.Empty(people.GetFaceIdsForMedia(aiB.PublicId));
            Assert.Empty(peopleStore.Snapshot().Single(p => p.Name == "小明").Faces);
            using (var conn = db.Open())
            {
                Assert.Equal(0, conn.ExecuteScalar<long>("SELECT COUNT(*) FROM content_vectors WHERE media_id < 0"));
                Assert.Equal(0, conn.ExecuteScalar<long>("SELECT COUNT(*) FROM faces WHERE media_id < 0"));
                Assert.Equal(0, conn.ExecuteScalar<long>("SELECT COUNT(*) FROM face_scans WHERE media_id < 0"));
            }
        }
    }

    [Fact]
    public async Task Organize_handles_explicit_mobile_target_name_conflicts_duplicates_and_move_to_library_ai_migration()
    {
        var photoRoot = Path.Combine(_dir, "Photo");
        var existingTargetDir = Path.Combine(photoRoot, "2026", "1210.成都.聚餐");
        WriteTestJpeg(Path.Combine(existingTargetDir, "IMG_DUP.jpg"), new DateTime(2026, 12, 10, 8, 0, 0), 10, 20, 30);
        WriteTestJpeg(Path.Combine(existingTargetDir, "IMG_SAME.jpg"), new DateTime(2026, 12, 10, 8, 5, 0), 50, 120, 180);

        var cam = Path.Combine(_dir, "PhoneSync", "Cam");
        // Different pixel content with the same filename -> must auto-rename to IMG_DUP_2.jpg, never overwrite.
        WriteTestJpeg(Path.Combine(cam, "IMG_DUP.jpg"), new DateTime(2026, 12, 10, 9, 0, 0), 240, 200, 10);
        // Byte-identical file with the same filename -> deduplicated (recycled without creating IMG_SAME_2.jpg).
        File.Copy(Path.Combine(existingTargetDir, "IMG_SAME.jpg"), Path.Combine(cam, "IMG_SAME.jpg"));
        // Third photo to test explicit MoveToLibraryAsync AI migration.
        WriteTestJpeg(Path.Combine(cam, "IMG_MOVE.jpg"), new DateTime(2026, 12, 10, 10, 0, 0), 100, 150, 200);

        var cacheDir = Path.Combine(_dir, "Cache");
        var dataDir = Path.Combine(_dir, "Data");
        Directory.CreateDirectory(dataDir);
        var settings = new ServerSettings
        {
            PhotoRoot = photoRoot,
            CacheDirectory = cacheDir,
            DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "p1", PhotosDirectory = cam }],
        };
        var devices = new List<PairedDevice> { Phone("p1", "Phone") };
        var recycled = new List<string>();

        var ffmpeg = new FfmpegTools(_dir);
        var inspector = new MediaInspector(ffmpeg);
        var renderer = new ImageRenderer(ffmpeg);
        var db = new LibraryDatabase(Path.Combine(cacheDir, "Index.db"));
        var peopleStore = new PeopleStore(Path.Combine(dataDir, "People.json"));
        using var library = new PhotoLibrary(photoRoot, db, inspector);
        await library.ScanAsync();

        using var sync = new PhotoSyncService(() => settings, Path.Combine(dataDir, "SyncState.json"), () => library, Path.Combine(dataDir, "SyncIndex"));
        using var synced = new SyncedPhoneLibrary(
            cacheDir,
            () => settings,
            () => devices,
            sync,
            () => library,
            inspector,
            renderer,
            sendToRecycleBin: p => { recycled.Add(p); if (File.Exists(p)) File.Delete(p); },
            peopleStore: peopleStore);
        using var images = new ImageService(cacheDir, library, renderer, new FixedGovernor(), () => 2);
        using var content = new ContentSearch(Path.Combine(_dir, "NoModels"), library, images, new FixedGovernor(), synced);
        using var people = new PeopleService(Path.Combine(_dir, "NoModels"), peopleStore, library, images, new FixedGovernor(), synced);
        var manager = new LibraryManager(library, null, peopleStore, () => people);
        using (db)
        {
            await synced.RefreshAsync();
            await synced.RenderExternalMediaAsync();
            var aiItems = synced.GetRenderedExternalMedia();
            var dupAi = aiItems.Single(x => x.FacePath.EndsWith("/IMG_DUP.jpg", StringComparison.OrdinalIgnoreCase));
            var sameAi = aiItems.Single(x => x.FacePath.EndsWith("/IMG_SAME.jpg", StringComparison.OrdinalIgnoreCase));
            var moveAi = aiItems.Single(x => x.FacePath.EndsWith("/IMG_MOVE.jpg", StringComparison.OrdinalIgnoreCase));

            using (var conn = db.Open())
            {
                foreach (var ai in new[] { dupAi, moveAi })
                {
                    conn.Execute(
                        "INSERT INTO content_vectors(media_id, thumb_stamp, image_rev, vector) VALUES (@Id, @Stamp, @Rev, @Vec)",
                        new { Id = ai.PublicId, Stamp = ai.ThumbStamp, Rev = ai.ImageRev, Vec = MakeNormalizedVectorBytes(ClipModel.Dimensions, 9) });
                    var fid = conn.ExecuteScalar<long>(
                        "INSERT INTO faces(media_id, x, y, w, h, score, size, embedding, cluster) VALUES (@MediaId, 0.2, 0.2, 0.3, 0.3, 0.95, 80, @Emb, 1) RETURNING id",
                        new { MediaId = ai.PublicId, Emb = MakeNormalizedVectorBytes(FaceModel.Dimensions, 6) });
                    conn.Execute("UPDATE faces SET cluster = @fid WHERE id = @fid", new { fid });
                    conn.Execute("INSERT INTO face_scans(media_id, thumb_stamp, image_rev, face_count) VALUES (@Id, @Stamp, @Rev, 1)",
                        new { Id = ai.PublicId, Stamp = ai.ThumbStamp, Rev = ai.ImageRev });
                }
            }

            content.Load();
            people.Load();

            // 1. Organize IMG_DUP.jpg and IMG_SAME.jpg into explicit mobile-style target 2026/1210.成都.聚餐:
            //    - IMG_DUP.jpg (different bytes) -> auto-renamed to IMG_DUP_2.jpg with AI migrated.
            //    - IMG_SAME.jpg (identical bytes) -> deduplicated (recycled, no IMG_SAME_2.jpg).
            var org = await synced.OrganizeToLibraryAsync([dupAi.PublicId, sameAi.PublicId], library, "2026", "1210.成都.聚餐", images, content, people, peopleStore, manager);
            Assert.NotNull(org);
            Assert.Equal(["2026/1210.成都.聚餐"], org!.TargetPaths);
            Assert.Equal(1, org.MigratedContentVectors);
            Assert.Equal(1, org.MigratedFacePhotos);
            Assert.True(File.Exists(Path.Combine(existingTargetDir, "IMG_DUP_2.jpg")));
            Assert.True(File.Exists(Path.Combine(existingTargetDir, "IMG_DUP.jpg")));
            Assert.False(File.Exists(Path.Combine(existingTargetDir, "IMG_SAME_2.jpg")));
            Assert.Contains(recycled, p => p.EndsWith("IMG_SAME.jpg", StringComparison.OrdinalIgnoreCase));
            var newDupId = org.Moved.First(m => library.GetMediaRecord(m.Id)!.RelPath.EndsWith("IMG_DUP_2.jpg", StringComparison.OrdinalIgnoreCase)).Id;
            Assert.True(content.HasVector(newDupId));
            Assert.False(content.IsPending(newDupId));
            Assert.False(people.IsPending(newDupId));
            Assert.Single(people.GetFaceIdsForMedia(newDupId));

            // 2. Regular MoveToLibraryAsync on IMG_MOVE.jpg -> also migrates AI data in place without re-scan.
            var moved = await synced.MoveToLibraryAsync([moveAi.PublicId], library, null, "2026/0808.旅行", default, images, content, people, peopleStore, manager);
            Assert.NotNull(moved);
            var newMoveId = Assert.Single(moved!.Moved).Id;
            Assert.True(content.HasVector(newMoveId));
            Assert.False(content.IsPending(newMoveId));
            Assert.False(people.IsPending(newMoveId));
            Assert.Single(people.GetFaceIdsForMedia(newMoveId));
        }
    }

    [Fact]
    public async Task PhotoServer_blocks_organize_when_photo_root_unconfigured_and_continues_after_setting_photo_root()
    {
        var appDir = Path.Combine(_dir, "App");
        var photoRoot = Path.Combine(_dir, "NewPhotoRoot");
        var cam = Path.Combine(_dir, "PhoneSync", "PixelCam");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(photoRoot);
        Directory.CreateDirectory(Path.Combine(photoRoot, "2026", "1210.旅行"));
        WriteTestJpeg(Path.Combine(cam, "IMG_20261210_120000.jpg"), new DateTime(2026, 12, 10, 12, 0, 0), 180, 90, 60);

        var paths = new AppPaths(appDir);
        var initialSettings = new ServerSettings
        {
            PhotoRoot = "", // Unconfigured!
            ServerEnabled = false,
        };
        initialSettings.Save(paths);

        await using var server = new PhotoServer(paths, initialSettings, defaultPort: 0);
        var (phoneDev, _) = server.Devices.AddOrAuthorize(null, "Pixel 10", role: "phone");
        initialSettings.DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = phoneDev.Id, PhotosDirectory = cam }];
        await server.ApplySettingsAsync(initialSettings);
        var initialSettingsJson = await File.ReadAllTextAsync(paths.SettingsFile);

        await server.StartAsync();
        await server.SyncedPhones.RefreshAsync();

        // Status reports PhotoRootConfigured = false; organize and import folder lookup are blocked.
        Assert.False(server.IsPhotoRootConfigured);
        Assert.False(server.GetStatus().PhotoRootConfigured);
        var syncedItems = server.Api.GetPhonePhotoAllMedia(phoneDev.Id, SyncCategory.Photos);
        Assert.NotNull(syncedItems);
        var item = Assert.Single(syncedItems!);
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.Api.OrganizePhonePhotosAsync([item.Id], "2026", "1210.旅行"));
        Assert.Throws<DirectoryNotFoundException>(() => server.Api.GetImportFolders("2026", "1210"));

#if DEBUG
        // Non-polluting Debug test override: sets PhotoRoot in memory, allows organizing, and leaves Settings.json untouched on reset!
        await server.SetPhotoRootForTestingAsync(photoRoot);
        Assert.True(server.IsPhotoRootConfigured);
        Assert.True(server.GetStatus().PhotoRootConfigured);
        Assert.Equal(initialSettingsJson, await File.ReadAllTextAsync(paths.SettingsFile));

        var folders = server.Api.GetImportFolders("2026", "1210");
        Assert.Equal(["1210.旅行"], folders.ExistingFolders);

        var org = await server.Api.OrganizePhonePhotosAsync([item.Id], "2026", "1210.旅行");
        Assert.NotNull(org);
        Assert.Equal(["2026/1210.旅行"], org!.TargetPaths);
        Assert.True(File.Exists(Path.Combine(photoRoot, "2026", "1210.旅行", "IMG_20261210_120000.jpg")));
        Assert.False(File.Exists(Path.Combine(cam, "IMG_20261210_120000.jpg")));

        await server.ResetPhotoRootTestAsync();
        Assert.False(server.IsPhotoRootConfigured);
        Assert.Equal(initialSettingsJson, await File.ReadAllTextAsync(paths.SettingsFile));
#endif
    }

    [Fact]
    public async Task Organize_deletes_synced_media_before_library_notify_and_cleans_duplicate_people_paths()
    {
        var photoRoot = Path.Combine(_dir, "Photo");
        var targetDir = Path.Combine(photoRoot, "2026", "1210.聚会");
        WriteTestJpeg(Path.Combine(targetDir, "IMG_DUP_EXISTING.jpg"), new DateTime(2026, 12, 10, 8, 0, 0), 50, 120, 180);

        var cam = Path.Combine(_dir, "PhoneSync", "Cam");
        WriteTestJpeg(Path.Combine(cam, "IMG_MIGRATE.jpg"), new DateTime(2026, 12, 10, 9, 0, 0), 210, 140, 70);
        File.Copy(Path.Combine(targetDir, "IMG_DUP_EXISTING.jpg"), Path.Combine(cam, "IMG_DUP_EXISTING.jpg"));

        var cacheDir = Path.Combine(_dir, "Cache");
        var dataDir = Path.Combine(_dir, "Data");
        Directory.CreateDirectory(dataDir);
        var settings = new ServerSettings
        {
            PhotoRoot = photoRoot,
            CacheDirectory = cacheDir,
            DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "p1", PhotosDirectory = cam }],
        };
        var devices = new List<PairedDevice> { Phone("p1", "Phone") };
        var recycled = new List<string>();

        var ffmpeg = new FfmpegTools(_dir);
        var inspector = new MediaInspector(ffmpeg);
        var renderer = new ImageRenderer(ffmpeg);
        var db = new LibraryDatabase(Path.Combine(cacheDir, "Index.db"));
        var peopleStore = new PeopleStore(Path.Combine(dataDir, "People.json"));
        using var library = new PhotoLibrary(photoRoot, db, inspector);
        await library.ScanAsync();

        using var sync = new PhotoSyncService(() => settings, Path.Combine(dataDir, "SyncState.json"), () => library, Path.Combine(dataDir, "SyncIndex"));
        using var synced = new SyncedPhoneLibrary(
            cacheDir,
            () => settings,
            () => devices,
            sync,
            () => library,
            inspector,
            renderer,
            sendToRecycleBin: p => { recycled.Add(p); if (File.Exists(p)) File.Delete(p); },
            peopleStore: peopleStore);
        using var images = new ImageService(cacheDir, library, renderer, new FixedGovernor(), () => 2);
        using var content = new ContentSearch(Path.Combine(_dir, "NoModels"), library, images, new FixedGovernor(), synced);
        using var people = new PeopleService(Path.Combine(_dir, "NoModels"), peopleStore, library, images, new FixedGovernor(), synced);
        var manager = new LibraryManager(library, null, peopleStore, () => people);

        using (db)
        {
            await synced.RefreshAsync();
            await synced.RenderExternalMediaAsync();

            var existingLibId = library.Database.Open().ExecuteScalar<long>(
                "SELECT id FROM media WHERE rel_path = '2026\\1210.聚会\\IMG_DUP_EXISTING.jpg' COLLATE NOCASE");
            var existingRecord = library.GetMediaRecord(existingLibId)!;
            var aiItems = synced.GetRenderedExternalMedia();
            var migrateAi = aiItems.Single(x => x.FacePath.EndsWith("/IMG_MIGRATE.jpg", StringComparison.OrdinalIgnoreCase));
            var dupAi = aiItems.Single(x => x.FacePath.EndsWith("/IMG_DUP_EXISTING.jpg", StringComparison.OrdinalIgnoreCase));

            using (var conn = db.Open())
            {
                // Pre-populate AI records for the existing main-library duplicate target so targetHasContent && targetHasFaces == true.
                conn.Execute("UPDATE media SET thumb_stamp = mtime WHERE id = @Id", new { Id = existingLibId });
                conn.Execute(
                    "INSERT INTO content_vectors(media_id, thumb_stamp, image_rev, vector) VALUES (@Id, @Stamp, @Rev, @Vec)",
                    new { Id = existingLibId, Stamp = existingRecord.Mtime, Rev = existingRecord.ImageRev, Vec = MakeNormalizedVectorBytes(ClipModel.Dimensions, 3) });
                var existingFaceId = conn.ExecuteScalar<long>(
                    "INSERT INTO faces(media_id, x, y, w, h, score, size, embedding, cluster) VALUES (@MediaId, 0.1, 0.1, 0.2, 0.2, 0.95, 80, @Emb, 1) RETURNING id",
                    new { MediaId = existingLibId, Emb = MakeNormalizedVectorBytes(FaceModel.Dimensions, 3) });
                conn.Execute("UPDATE faces SET cluster = @fid WHERE id = @fid", new { fid = existingFaceId });
                conn.Execute(
                    "INSERT INTO face_scans(media_id, thumb_stamp, image_rev, face_count) VALUES (@Id, @Stamp, @Rev, 1)",
                    new { Id = existingLibId, Stamp = existingRecord.Mtime, Rev = existingRecord.ImageRev });

                // Pre-populate AI records for both synced phone photos (negative IDs).
                foreach (var (ai, hot) in new[] { (migrateAi, 7), (dupAi, 11) })
                {
                    conn.Execute(
                        "INSERT INTO content_vectors(media_id, thumb_stamp, image_rev, vector) VALUES (@Id, @Stamp, @Rev, @Vec)",
                        new { Id = ai.PublicId, Stamp = ai.ThumbStamp, Rev = ai.ImageRev, Vec = MakeNormalizedVectorBytes(ClipModel.Dimensions, hot) });
                    var fid = conn.ExecuteScalar<long>(
                        "INSERT INTO faces(media_id, x, y, w, h, score, size, embedding, cluster) VALUES (@MediaId, 0.2, 0.2, 0.3, 0.3, 0.95, 80, @Emb, 1) RETURNING id",
                        new { MediaId = ai.PublicId, Emb = MakeNormalizedVectorBytes(FaceModel.Dimensions, hot) });
                    conn.Execute("UPDATE faces SET cluster = @fid WHERE id = @fid", new { fid });
                    conn.Execute(
                        "INSERT INTO face_scans(media_id, thumb_stamp, image_rev, face_count) VALUES (@Id, @Stamp, @Rev, 1)",
                        new { Id = ai.PublicId, Stamp = ai.ThumbStamp, Rev = ai.ImageRev });
                }
            }

            peopleStore.Update(list =>
            {
                list.Add(new PersonRecord
                {
                    Id = "person-hong",
                    Name = "小红",
                    Faces = [new FaceRef(migrateAi.FacePath, 0.2f, 0.2f, 0.3f, 0.3f)],
                });
                list.Add(new PersonRecord
                {
                    Id = "person-ming",
                    Name = "小明",
                    Faces =
                    [
                        new FaceRef(existingRecord.RelPath, 0.1f, 0.1f, 0.2f, 0.2f),
                        new FaceRef(dupAi.FacePath, 0.2f, 0.2f, 0.3f, 0.3f),
                    ],
                });
                return true;
            });

            content.Load();
            people.Load();

            Assert.True(File.Exists(migrateAi.ThumbPath));
            Assert.True(File.Exists(migrateAi.PreviewPath));

            var notifyObserved = false;
            Exception? notifyCheckError = null;
            library.Changed += () =>
            {
                notifyObserved = true;
                try
                {
                    // At the exact instant library.NotifyChanged() wakes ContentSearch & PeopleService,
                    // synced_media must ALREADY have dropped the old negative IDs, old cache must be cleaned,
                    // and neither old nor new IDs may be pending AI re-scan.
                    var externalIds = synced.GetAllExternalPublicIds();
                    Assert.DoesNotContain(migrateAi.PublicId, externalIds);
                    Assert.DoesNotContain(dupAi.PublicId, externalIds);
                    Assert.Empty(synced.GetRenderedExternalMedia());
                    Assert.Equal(0, content.CountPending());
                    Assert.Equal(0, people.CountPending());
                    Assert.False(File.Exists(migrateAi.ThumbPath));
                    Assert.False(File.Exists(migrateAi.PreviewPath));
                    Assert.False(File.Exists(dupAi.ThumbPath));
                    Assert.False(File.Exists(dupAi.PreviewPath));
                }
                catch (Exception ex)
                {
                    notifyCheckError = ex;
                }
            };

            var org = await synced.OrganizeToLibraryAsync(
                [migrateAi.PublicId, dupAi.PublicId],
                library,
                "2026",
                "1210.聚会",
                images,
                content,
                people,
                peopleStore,
                manager);

            Assert.NotNull(org);
            Assert.True(notifyObserved);
            Assert.Null(notifyCheckError);

            var newMigrateId = org!.Moved.Single(m => m.Id != existingLibId).Id;
            Assert.True(content.HasVector(newMigrateId));
            Assert.False(content.HasVector(migrateAi.PublicId));
            Assert.False(content.HasVector(dupAi.PublicId));
            Assert.True(content.HasVector(existingLibId));
            Assert.Single(people.GetFaceIdsForMedia(newMigrateId));
            Assert.Empty(people.GetFaceIdsForMedia(migrateAi.PublicId));
            Assert.Empty(people.GetFaceIdsForMedia(dupAi.PublicId));
            Assert.Single(people.GetFaceIdsForMedia(existingLibId));

            // No orphan negative-ID AI rows in SQLite.
            using (var conn = db.Open())
            {
                Assert.Equal(0, conn.ExecuteScalar<long>("SELECT COUNT(*) FROM content_vectors WHERE media_id < 0"));
                Assert.Equal(0, conn.ExecuteScalar<long>("SELECT COUNT(*) FROM faces WHERE media_id < 0"));
                Assert.Equal(0, conn.ExecuteScalar<long>("SELECT COUNT(*) FROM face_scans WHERE media_id < 0"));
            }

            // People.json: migrated item updated to new rel_path, duplicate's stale phone:// path removed!
            var snapshot = peopleStore.Snapshot();
            var hong = snapshot.Single(p => p.Id == "person-hong");
            Assert.Single(hong.Faces);
            Assert.Equal("2026\\1210.聚会\\IMG_MIGRATE.jpg", hong.Faces[0].Path);

            var ming = snapshot.Single(p => p.Id == "person-ming");
            Assert.Single(ming.Faces);
            Assert.Equal(existingRecord.RelPath, ming.Faces[0].Path);
            Assert.DoesNotContain(ming.Faces, f => f.Path.StartsWith("phone://", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task Switching_cache_directory_and_disposing_synced_library_produces_no_unobserved_task_exceptions()
    {
        var cam = Path.Combine(_dir, "PhoneSync", "DisposeRaceCam");
        for (var i = 0; i < 16; i++)
            WriteTestJpeg(Path.Combine(cam, $"IMG_{i:D3}.jpg"), new DateTime(2026, 12, 10, 9, i, 0), (byte)(40 + i * 10), 120, 80);

        var unobserved = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            unobserved.Add(e.Exception);
            e.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            var dataDir = Path.Combine(_dir, "Data");
            Directory.CreateDirectory(dataDir);
            var settings = new ServerSettings
            {
                DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "p1", PhotosDirectory = cam }],
            };
            var devices = new List<PairedDevice> { Phone("p1", "Phone") };
            var ffmpeg = new FfmpegTools(_dir);
            var inspector = new MediaInspector(ffmpeg);
            var renderer = new ImageRenderer(ffmpeg);
            using var sync = new PhotoSyncService(() => settings, Path.Combine(dataDir, "SyncState.json"), () => null, Path.Combine(dataDir, "SyncIndex"));

            for (var i = 0; i < 6; i++)
            {
                var cacheDir = Path.Combine(_dir, $"Cache_{i}");
                var synced = new SyncedPhoneLibrary(
                    cacheDir,
                    () => settings,
                    () => devices,
                    sync,
                    () => null,
                    inspector,
                    renderer,
                    _ => { });
                synced.StartBackgroundScan();
                synced.ReloadSources();
                _ = synced.GetSources();
                await Task.Delay(5);
                synced.Dispose();
            }

#if DEBUG
            // Also exercise PhotoServer cache-directory switching (SetPhotoRootForTestingAsync / ResetPhotoRootTestAsync).
            var appDir = Path.Combine(_dir, "ServerApp");
            var photoRoot = Path.Combine(_dir, "ServerPhotoRoot");
            Directory.CreateDirectory(appDir);
            Directory.CreateDirectory(photoRoot);
            var paths = new AppPaths(appDir);
            var serverSettings = new ServerSettings { PhotoRoot = "", ServerEnabled = false };
            serverSettings.Save(paths);
            await using (var server = new PhotoServer(paths, serverSettings, defaultPort: 0))
            {
                await server.StartAsync();
                server.SyncedPhones.SetTestDevicesForTesting([new SyncedPhoneTestDevice("p1", "Phone", cam)]);
                for (var i = 0; i < 3; i++)
                {
                    await server.SetPhotoRootForTestingAsync(photoRoot);
                    await server.ResetPhotoRootTestAsync();
                }
            }
#endif

            // Force finalization so any unobserved faulted tasks surface immediately.
            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                await Task.Delay(20);
            }

            Assert.Empty(unobserved);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

#if DEBUG
    [Fact]
    public async Task Test_devices_override_and_concurrent_reconcile_return_deterministic_counts()
    {
        var dataDir = Path.Combine(_dir, "Data");
        var cacheDir = Path.Combine(_dir, "Cache");
        Directory.CreateDirectory(dataDir);
        var settings = new ServerSettings();
        var devices = new List<PairedDevice>();
        var ffmpeg = new FfmpegTools(_dir);
        var inspector = new MediaInspector(ffmpeg);
        var renderer = new ImageRenderer(ffmpeg);
        using var sync = new PhotoSyncService(() => settings, Path.Combine(dataDir, "SyncState.json"), () => null, Path.Combine(dataDir, "SyncIndex"));
        using var synced = new SyncedPhoneLibrary(
            cacheDir,
            () => settings,
            () => devices,
            sync,
            () => null,
            inspector,
            renderer,
            _ => { });

        for (var round = 0; round < 5; round++)
        {
            var cam = Path.Combine(_dir, $"TestSources_{round}");
            for (var i = 0; i < 10; i++)
                WriteTestJpeg(Path.Combine(cam, $"IMG_{i:D2}.jpg"), new DateTime(2026, 12, 10, 10, i, 0), (byte)(80 + i * 10), 100, 140);

            // Even when SetTestDevicesForTesting triggers a background ReloadSources right before RefreshAsync,
            // ReconcileDirectoryAsync must wait for the in-flight scan instead of returning early with totalCount = 0.
            synced.SetTestDevicesForTesting([new SyncedPhoneTestDevice($"dev-{round}", $"Phone {round}", cam)], triggerReload: true);
            await synced.RefreshAsync();
            var sources = synced.GetSources();
            var dev = Assert.Single(sources.Devices);
            Assert.Equal(10, dev.TotalCount);
        }

        // Passing triggerReload: false followed by RefreshAsync (used by phone_photos_test_sources) is also deterministic.
        var directCam = Path.Combine(_dir, "TestSources_Direct");
        for (var i = 0; i < 8; i++)
            WriteTestJpeg(Path.Combine(directCam, $"SHOT_{i:D2}.jpg"), new DateTime(2026, 12, 11, 11, i, 0), 90, 160, 200);
        synced.SetTestDevicesForTesting([new SyncedPhoneTestDevice("dev-direct", "Direct Phone", directCam)], triggerReload: false);
        await synced.RefreshAsync();
        Assert.Equal(8, Assert.Single(synced.GetSources().Devices).TotalCount);

        // Concurrent direct ReconcileDirectoryAsync callers must all observe the completed scan.
        var concurrentCam = Path.Combine(_dir, "TestSources_Concurrent");
        for (var i = 0; i < 6; i++)
            WriteTestJpeg(Path.Combine(concurrentCam, $"CONC_{i:D2}.jpg"), new DateTime(2026, 12, 12, 12, i, 0), 150, 90, 170);
        synced.SetTestDevicesForTesting([new SyncedPhoneTestDevice("dev-conc", "Concurrent Phone", concurrentCam)], triggerReload: false);
        var t1 = synced.ReconcileDirectoryAsync(concurrentCam);
        var t2 = synced.ReconcileDirectoryAsync(concurrentCam);
        var t3 = synced.ReconcileDirectoryAsync(concurrentCam);
        await Task.WhenAll(t1, t2, t3);
        Assert.Equal(6, Assert.Single(synced.GetSources().Devices).TotalCount);
    }
#endif

    [Fact]
    public async Task Unconfigured_photo_root_exposes_CanOrganize_false_blocks_api_and_hides_client_organize_ui()
    {
        JeekPhoto.Client.AppLocalization.EnsureInitialized();
        var appDir = Path.Combine(_dir, "OrganizeVisibilityApp");
        var phoneCam = Path.Combine(_dir, "OrganizeVisibilityPhoneCam");
        WriteTestJpeg(Path.Combine(phoneCam, "IMG_20261215_100000.jpg"), new DateTime(2026, 12, 15, 10, 0, 0), 190, 120, 90);

        var settings = new ServerSettings
        {
            PhotoRoot = "",
            PhoneSyncEnabled = true,
            ServerEnabled = false,
            DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "phone-org", PhotosDirectory = phoneCam }],
        };
        await using var server = new PhotoServer(new AppPaths(appDir), settings, 0);
        server.Devices.AddOrAuthorize("phone-org", "Pixel Org", role: "phone");
        await server.StartAsync();
        await server.RescanAsync();
        await server.SyncedPhones.RefreshAsync();

        // 1) Server API reports CanOrganize=false and PhotoRootConfigured=false, and blocks organize requests.
        var sourcesUnset = server.Api.GetPhonePhotoSources();
        Assert.False(sourcesUnset.CanOrganize);
        Assert.False(server.Api.GetStatus().PhotoRootConfigured);
        var dev = Assert.Single(sourcesUnset.Devices);
        var media = Assert.Single(server.Api.GetPhonePhotoAllMedia(dev.DeviceId, SyncCategory.Photos)!);
        Assert.True(media.Id < 0);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            server.Api.OrganizePhonePhotosAsync([media.Id]));
        Assert.Equal(PhotoOrganizeRules.PhotoRootNotConfiguredMessage, ex.Message);
        Assert.True(File.Exists(Path.Combine(phoneCam, "IMG_20261215_100000.jpg")));

        // 2) Client ViewModels hide all organize entries when PhotoRoot is unset.
        using var localSource = new JeekPhoto.Services.LocalPhotoSource(server);
        using var session = new JeekPhoto.Client.BrowserSession(localSource, Path.Combine(_dir, "BrowserOrg.json"));
        using var browser = new JeekPhoto.Client.ViewModels.BrowserViewModel(session);
        var phoneVm = new JeekPhoto.Client.ViewModels.PhonePhotosViewModel(browser);
        try
        {
            await phoneVm.LoadAsync(silent: false);
            Assert.False(browser.CanOrganizePhonePhotos);
            Assert.False(phoneVm.CanOrganize);
            var section = Assert.Single(phoneVm.Sections);
            Assert.Null(section.ActionLabel);
            Assert.DoesNotContain(phoneVm.SelectionActions, a => a.Label.Contains("整理") || a.Label.Contains("Organize", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(phoneVm.SelectionActions, a => a.Label.Contains("照片库") || a.Label.Contains("Library", StringComparison.OrdinalIgnoreCase));

            browser.OpenViewer(new JeekPhoto.Client.Models.FixedMediaList([media]), 0);
            Assert.NotNull(browser.Viewer);
            Assert.True(browser.Viewer!.IsPhonePhoto);
            Assert.False(browser.Viewer.CanOrganizePhonePhoto);
            Assert.False(browser.Viewer.CanMoveItem);

            // 3) Configuring a valid PhotoRoot restores CanOrganize=true and all organize UI entries.
            var nextRoot = Path.Combine(_dir, "RestoredPhotoRoot");
            var nextSettings = server.Settings.Clone();
            nextSettings.PhotoRoot = nextRoot;
            await server.ApplySettingsAsync(nextSettings);
            await server.RescanAsync();

            var sourcesReady = server.Api.GetPhonePhotoSources();
            Assert.True(sourcesReady.CanOrganize);
            Assert.True(server.Api.GetStatus().PhotoRootConfigured);

            await phoneVm.LoadAsync(silent: false);
            Assert.True(browser.CanOrganizePhonePhotos);
            Assert.True(phoneVm.CanOrganize);
            var restoredSection = Assert.Single(phoneVm.Sections);
            Assert.NotNull(restoredSection.ActionLabel);
            Assert.Contains(phoneVm.SelectionActions, a => a.Label == Jeek.Avalonia.Localization.Localizer.Get(JeekPhoto.Client.LocKeys.Phone_OrganizeToLibrary));
            Assert.True(browser.Viewer.CanOrganizePhonePhoto);
            Assert.True(browser.Viewer.CanMoveItem);
        }
        finally
        {
            phoneVm.Dispose();
        }
    }
}
