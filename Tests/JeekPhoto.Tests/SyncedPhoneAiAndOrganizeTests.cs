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
        SyncEnabled = true,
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
    public void Organize_rules_normalize_and_resolve_matching_mobile_archive_convention()
    {
        var root = Path.Combine(_dir, "RulesLib");
        Directory.CreateDirectory(Path.Combine(root, "2026", "1210.日常"));
        Directory.CreateDirectory(Path.Combine(root, "2026", "1210~1212.周末"));
        Directory.CreateDirectory(Path.Combine(root, "手机整理", "2026", "1215.聚餐"));

        Assert.Equal("", PhotoOrganizeRules.NormalizeDefaultDirectory(""));
        Assert.Equal("", PhotoOrganizeRules.NormalizeDefaultDirectory("   "));
        Assert.Equal(".", PhotoOrganizeRules.NormalizeDefaultDirectory("."));
        Assert.Equal(".", PhotoOrganizeRules.NormalizeDefaultDirectory("/"));
        Assert.Equal("手机整理/日常", PhotoOrganizeRules.NormalizeDefaultDirectory(@" 手机整理\日常\ "));
        Assert.Throws<ArgumentException>(() => PhotoOrganizeRules.NormalizeDefaultDirectory("../escape"));

        // Unconfigured rejects organize.
        Assert.Throws<InvalidOperationException>(() => PhotoOrganizeRules.ResolveTargetRelativePath(root, "", "2026-12-10T09:00:00"));

        // Library root "." reuses non-range existing same-day folder over range folder.
        Assert.Equal("2026/1210.日常", PhotoOrganizeRules.ResolveTargetRelativePath(root, ".", "2026-12-10T09:00:00"));
        Assert.Equal("2026/1211", PhotoOrganizeRules.ResolveTargetRelativePath(root, ".", "2026-12-11T09:00:00"));

        // Year directory places MMDD directly inside year without duplicating YYYY/YYYY.
        Assert.Equal("2026/1210.日常", PhotoOrganizeRules.ResolveTargetRelativePath(root, "2026", "2026-12-10T09:00:00"));
        Assert.Equal("2026/1212", PhotoOrganizeRules.ResolveTargetRelativePath(root, "2026", "2026-12-12T09:00:00"));

        // Specific dated album places directly inside that album.
        Assert.Equal("2026/0808.川西", PhotoOrganizeRules.ResolveTargetRelativePath(root, "2026/0808.川西", "2026-12-10T09:00:00"));

        // General directory archives under <dir>/<YYYY>/<existing-or-MMDD>.
        Assert.Equal("手机整理/2026/1215.聚餐", PhotoOrganizeRules.ResolveTargetRelativePath(root, "手机整理", "2026-12-15T18:00:00"));
        Assert.Equal("手机整理/2026/1216", PhotoOrganizeRules.ResolveTargetRelativePath(root, "手机整理", "2026-12-16T18:00:00"));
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
        using var library = new PhotoLibrary(photoRoot, db, inspector);
        await library.ScanAsync();

        using var sync = new PhotoSyncService(() => settings, Path.Combine(dataDir, "SyncState.json"), () => library, Path.Combine(dataDir, "SyncIndex"));
        using var synced = new SyncedPhoneLibrary(cacheDir, () => settings, () => devices, sync, () => library, inspector, renderer, peopleStore: peopleStore);
        using var images = new ImageService(cacheDir, library, renderer, new FixedGovernor(), () => 2);
        using var content = new ContentSearch(Path.Combine(_dir, "NoModels"), library, images, new FixedGovernor(), synced);
        using var people = new PeopleService(Path.Combine(_dir, "NoModels"), peopleStore, library, images, new FixedGovernor(), synced);
        using (db)
        {
            await synced.RefreshAsync();

            // Main library timeline/folders must only contain LIB_001.jpg + inLibCam (2 items), never extCam.
            var mainDays = library.GetDays(favoritesOnly: false);
            Assert.Equal(2, mainDays.Sum(d => d.Count));
            Assert.DoesNotContain(mainDays, d => d.Day == "2026-12-10");

            var extItem = Assert.Single(synced.GetAllMedia("ext1", SyncCategory.Photos)!);
            Assert.True(extItem.Id < 0);

            // Render external synced phone item -> becomes eligible & pending in both ContentSearch and PeopleService.
            // The directory inside PhotoRoot is excluded from GetRenderedExternalMedia so it is never duplicated.
            var rendered = await synced.RenderExternalMediaAsync();
            Assert.Equal(1, rendered);
            var externalAi = synced.GetRenderedExternalMedia();
            Assert.Single(externalAi);
            Assert.Equal(extItem.Id, externalAi[0].PublicId);
            Assert.True(content.IsPending(extItem.Id));
            Assert.True(people.IsPending(extItem.Id));

            // Seed CLIP vector and Face detection for the negative synced ID (simulating completed AI inference).
            var aiItem = externalAi[0];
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
    public async Task Organizing_phone_photo_to_default_directory_migrates_ai_and_people_without_rescan()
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
            DefaultOrganizeDirectory = "", // Initially unspecified!
            DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "vivo1", PhotosDirectory = cam }],
        };
        var devices = new List<PairedDevice> { Phone("vivo1", "vivo") };

        var ffmpeg = new FfmpegTools(_dir);
        var inspector = new MediaInspector(ffmpeg);
        var renderer = new ImageRenderer(ffmpeg);
        var db = new LibraryDatabase(Path.Combine(cacheDir, "Index.db"));
        var peopleStore = new PeopleStore(Path.Combine(dataDir, "People.json"));
        using var library = new PhotoLibrary(photoRoot, db, inspector);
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

            // Unspecified default directory must be blocked cleanly.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                synced.OrganizeToDefaultAsync([dec10.Id], library, settings.DefaultOrganizeDirectory, images, content, people, peopleStore, manager));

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

            // Configure default organize directory to "." (library root, matching mobile Year/MMDD rule) and organize both photos.
            settings.DefaultOrganizeDirectory = PhotoOrganizeRules.NormalizeDefaultDirectory(".");
            var result = await synced.OrganizeToDefaultAsync([dec10.Id, dec11.Id], library, settings.DefaultOrganizeDirectory, images, content, people, peopleStore, manager);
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
    public async Task Organize_handles_name_conflicts_and_move_to_library_migrates_ai_data()
    {
        var photoRoot = Path.Combine(_dir, "Photo");
        var existingConflictDir = Path.Combine(photoRoot, "手机整理", "2026", "1210");
        WriteTestJpeg(Path.Combine(existingConflictDir, "IMG_DUP.jpg"), new DateTime(2026, 12, 10, 8, 0, 0), 10, 20, 30);

        var cam = Path.Combine(_dir, "PhoneSync", "Cam");
        // Different pixel content with the same filename -> must auto-rename to IMG_DUP_2.jpg, never overwrite.
        WriteTestJpeg(Path.Combine(cam, "IMG_DUP.jpg"), new DateTime(2026, 12, 10, 9, 0, 0), 240, 200, 10);
        // Second photo to test explicit MoveToLibraryAsync AI migration.
        WriteTestJpeg(Path.Combine(cam, "IMG_MOVE.jpg"), new DateTime(2026, 12, 10, 10, 0, 0), 100, 150, 200);

        var cacheDir = Path.Combine(_dir, "Cache");
        var dataDir = Path.Combine(_dir, "Data");
        Directory.CreateDirectory(dataDir);
        var settings = new ServerSettings
        {
            PhotoRoot = photoRoot,
            CacheDirectory = cacheDir,
            DefaultOrganizeDirectory = "手机整理",
            DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "p1", PhotosDirectory = cam }],
        };
        var devices = new List<PairedDevice> { Phone("p1", "Phone") };

        var ffmpeg = new FfmpegTools(_dir);
        var inspector = new MediaInspector(ffmpeg);
        var renderer = new ImageRenderer(ffmpeg);
        var db = new LibraryDatabase(Path.Combine(cacheDir, "Index.db"));
        var peopleStore = new PeopleStore(Path.Combine(dataDir, "People.json"));
        using var library = new PhotoLibrary(photoRoot, db, inspector);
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
            await synced.RenderExternalMediaAsync();
            var aiItems = synced.GetRenderedExternalMedia();
            var dupAi = aiItems.Single(x => x.FacePath.EndsWith("/IMG_DUP.jpg", StringComparison.OrdinalIgnoreCase));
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

            // 1. Organize IMG_DUP.jpg into "手机整理" -> auto-renamed to 手机整理/2026/1210/IMG_DUP_2.jpg with AI migrated.
            var org = await synced.OrganizeToDefaultAsync([dupAi.PublicId], library, settings.DefaultOrganizeDirectory, images, content, people, peopleStore, manager);
            Assert.NotNull(org);
            Assert.Equal(["手机整理/2026/1210"], org!.TargetPaths);
            Assert.Equal(1, org.MigratedContentVectors);
            Assert.Equal(1, org.MigratedFacePhotos);
            var renamedFile = Path.Combine(existingConflictDir, "IMG_DUP_2.jpg");
            Assert.True(File.Exists(renamedFile));
            Assert.True(File.Exists(Path.Combine(existingConflictDir, "IMG_DUP.jpg")));
            var newDupId = Assert.Single(org.Moved).Id;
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
}
