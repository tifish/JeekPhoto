using Dapper;
using JeekPhoto.Core.Imaging;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Media;
using JeekPhoto.Core.People;
using JeekPhoto.Core.Sync;
using JeekTools;
using Microsoft.Extensions.Logging;
using NetVips;
using ZLogger;

namespace JeekPhoto.Core.Api;

/// <summary>A generated image, original or video file on this computer, ready to be sent or read.</summary>
public sealed record MediaFile(string Path, string ContentType, MediaRecord Media);

/// <summary>A video to play: its file, or while it is still being converted, where that stands.</summary>
public sealed record VideoFile(MediaFile? File, VideoState? Pending);

/// <summary>Diagnostic snapshot of AI recognition state for one media item (positive library ID or negative synced phone ID).</summary>
public sealed record MediaAiInspection(
    long MediaId,
    bool HasContentVectorInDb,
    bool HasContentVectorInMemory,
    bool ContentPending,
    int FaceCountInDb,
    IReadOnlyList<long> FaceIdsInMemory,
    bool HasFaceScanInDb,
    bool FacesPending,
    string? FacePath,
    IReadOnlyList<string> MatchedPeople);

/// <summary>
/// What the API answers, callable in process: the HTTPS endpoints and the PC browser of the tray
/// app both read through here, so the two give the same results.
/// </summary>
public sealed class PhotoService(PhotoServer server)
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(PhotoService));
    private const int FaceThumbSize = 192;

    private PhotoLibrary? Library => server.Library;

    private SyncedPhoneLibrary SyncedPhones => server.SyncedPhones;

    public FolderDetail? GetFolder(long id, bool favorites) => Library?.GetFolder(id, favorites);

    public IReadOnlyList<FolderOption> GetAllFolders() => Library?.GetAllFolders() ?? [];

    public IReadOnlyList<MediaItem>? GetFolderMedia(long id, bool recursive, bool favorites) => Library?.GetFolderMedia(id, recursive, favorites);

    public IReadOnlyList<DayBucket> GetDays(bool favorites) => Library?.GetDays(favorites) ?? [];

    public IReadOnlyList<MediaItem> GetMonthMedia(string month, bool favorites) => Library?.GetMonthMedia(month, favorites) ?? [];

    public PhonePhotoSourcesResponse GetPhonePhotoSources() => SyncedPhones.GetSources();

    public PhonePhotoDaysResponse? GetPhonePhotoDays(string deviceId, SyncCategory category) => SyncedPhones.GetDays(deviceId, category);

    public IReadOnlyList<MediaItem>? GetPhonePhotoMonthMedia(string deviceId, SyncCategory category, string month) =>
        SyncedPhones.GetMonthMedia(deviceId, category, month);

    public IReadOnlyList<MediaItem>? GetPhonePhotoAllMedia(string deviceId, SyncCategory category) =>
        SyncedPhones.GetAllMedia(deviceId, category);

    public Task RefreshPhonePhotosAsync(CancellationToken cancellationToken = default) =>
        SyncedPhones.RefreshAsync(cancellationToken);

    public ServerStatus GetStatus() => server.GetStatus();

    public ImportFoldersResponse GetImportFolders(string year, string? prefix)
    {
        var root = server.ResolveImportRoot();
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            throw new DirectoryNotFoundException(PhotoOrganizeRules.PhotoRootNotConfiguredMessage);
        return PhotoImporter.ListExistingFolders(root, year, prefix);
    }

    public async Task<OrganizePhonePhotosResponse?> OrganizePhonePhotosAsync(
        IReadOnlyList<long> ids,
        string? year = null,
        string? folderName = null,
        CancellationToken cancellationToken = default)
    {
        if (!server.IsPhotoRootConfigured || Library is not { HasValidRoot: true } library)
            throw new InvalidOperationException(PhotoOrganizeRules.PhotoRootNotConfiguredMessage);
        return await SyncedPhones.OrganizeToLibraryAsync(
            ids,
            library,
            year,
            folderName,
            server.Images,
            server.Content,
            server.People,
            server.PeopleStore,
            server.Manager,
            cancellationToken);
    }

    public MediaAiInspection? InspectMediaAi(long mediaId)
    {
        if (Library is not { } library)
            return null;

        using var conn = library.Database.Open();
        var hasVectorDb = conn.ExecuteScalar<long>("SELECT COUNT(*) FROM content_vectors WHERE media_id = @mediaId", new { mediaId }) > 0;
        var faceCountDb = conn.ExecuteScalar<int>("SELECT COUNT(*) FROM faces WHERE media_id = @mediaId", new { mediaId });
        var hasFaceScanDb = conn.ExecuteScalar<long>("SELECT COUNT(*) FROM face_scans WHERE media_id = @mediaId", new { mediaId }) > 0;

        string? facePath = SyncedPhoneLibrary.IsSyncedId(mediaId)
            ? SyncedPhones.GetFacePaths([mediaId]).GetValueOrDefault(mediaId)
            : library.GetMediaRecord(mediaId)?.RelPath;

        var matchedPeople = server.People?.People
            .Where(p => p.MediaIds.Contains(mediaId))
            .Select(p => p.Name)
            .ToList() ?? [];

        return new MediaAiInspection(
            MediaId: mediaId,
            HasContentVectorInDb: hasVectorDb,
            HasContentVectorInMemory: server.Content?.HasVector(mediaId) == true,
            ContentPending: server.Content?.IsPending(mediaId) == true,
            FaceCountInDb: faceCountDb,
            FaceIdsInMemory: server.People?.GetFaceIdsForMedia(mediaId) ?? [],
            HasFaceScanInDb: hasFaceScanDb,
            FacesPending: server.People?.IsPending(mediaId) == true,
            FacePath: facePath,
            MatchedPeople: matchedPeople);
    }

    public MediaDetail? GetMediaDetail(long id) =>
        SyncedPhoneLibrary.IsSyncedId(id) ? SyncedPhones.GetMediaDetail(id) : Library?.GetMediaDetail(id);

    public IReadOnlyList<MediaItem> LookupMedia(IReadOnlyList<long> ids)
    {
        var libIds = ids.Where(id => id > 0).ToList();
        var syncedIds = ids.Where(SyncedPhoneLibrary.IsSyncedId).ToList();
        if (syncedIds.Count == 0)
            return Library?.GetMediaItems(libIds) ?? [];
        if (libIds.Count == 0)
            return SyncedPhones.GetMediaItems(syncedIds);
        var combined = new List<MediaItem>(ids.Count);
        if (Library is { } library)
            combined.AddRange(library.GetMediaItems(libIds));
        combined.AddRange(SyncedPhones.GetMediaItems(syncedIds));
        return combined;
    }

    public MediaItem? SetFavorite(long id, bool favorite) =>
        SyncedPhoneLibrary.IsSyncedId(id) ? null : Library?.SetFavorite(id, favorite);

    public Task<RenameMediaResponse?> RenameMediaAsync(long id, string newName, CancellationToken cancellationToken = default) =>
        SyncedPhoneLibrary.IsSyncedId(id)
            ? SyncedPhones.RenameMediaAsync(id, newName, cancellationToken)
            : server.Manager is { } manager ? manager.RenameMediaAsync(id, newName, cancellationToken) : Task.FromResult<RenameMediaResponse?>(null);

    public async Task<MoveMediaResponse?> MoveMediaAsync(IReadOnlyList<long> ids, long? targetFolderId, string? targetRelativePath, CancellationToken cancellationToken = default)
    {
        var libIds = ids.Where(id => id > 0).ToList();
        var syncedIds = ids.Where(SyncedPhoneLibrary.IsSyncedId).ToList();
        if (syncedIds.Count == 0)
            return server.Manager is { } manager ? await manager.MoveMediaAsync(libIds, targetFolderId, targetRelativePath, cancellationToken) : null;
        if (Library is not { } library)
            return null;
        if (libIds.Count == 0)
            return await SyncedPhones.MoveToLibraryAsync(
                syncedIds,
                library,
                targetFolderId,
                targetRelativePath,
                cancellationToken,
                server.Images,
                server.Content,
                server.People,
                server.PeopleStore,
                server.Manager);

        var libMoved = server.Manager is { } m ? await m.MoveMediaAsync(libIds, targetFolderId, targetRelativePath, cancellationToken) : null;
        var syncedMoved = await SyncedPhones.MoveToLibraryAsync(
            syncedIds,
            library,
            libMoved?.TargetFolderId ?? targetFolderId,
            libMoved is null ? targetRelativePath : null,
            cancellationToken,
            server.Images,
            server.Content,
            server.People,
            server.PeopleStore,
            server.Manager);
        if (libMoved is null)
            return syncedMoved;
        if (syncedMoved is null)
            return libMoved;
        return new MoveMediaResponse(libMoved.TargetFolderId, libMoved.TargetPath, [.. libMoved.Moved, .. syncedMoved.Moved]);
    }

    public async Task<DeleteMediaResponse> DeleteMediaAsync(IReadOnlyList<long> ids, CancellationToken cancellationToken = default)
    {
        var libIds = ids.Where(id => id > 0).ToList();
        var syncedIds = ids.Where(SyncedPhoneLibrary.IsSyncedId).ToList();
        var deleted = new List<long>(ids.Count);
        if (libIds.Count > 0 && server.Manager is { } manager)
            deleted.AddRange((await manager.DeleteMediaAsync(libIds, cancellationToken)).DeletedIds);
        if (syncedIds.Count > 0)
            deleted.AddRange((await SyncedPhones.DeleteMediaAsync(syncedIds, cancellationToken)).DeletedIds);
        return new DeleteMediaResponse(deleted);
    }

    public Task<FolderSummary?> RenameFolderAsync(long id, string newName, CancellationToken cancellationToken = default) =>
        server.Manager is { } manager ? manager.RenameFolderAsync(id, newName, cancellationToken) : Task.FromResult<FolderSummary?>(null);

    public Task<FolderSummary?> MoveFolderAsync(long id, long? targetParentFolderId, string? targetParentPath, CancellationToken cancellationToken = default) =>
        server.Manager is { } manager ? manager.MoveFolderAsync(id, targetParentFolderId, targetParentPath, cancellationToken) : Task.FromResult<FolderSummary?>(null);

    public Task<DeleteFolderResponse?> DeleteFolderAsync(long id, CancellationToken cancellationToken = default) =>
        server.Manager is { } manager ? manager.DeleteFolderAsync(id, cancellationToken) : Task.FromResult<DeleteFolderResponse?>(null);

    /// <summary>
    /// Rotates a photo losslessly. Throws <see cref="ArgumentException"/> for a turn that is not a
    /// multiple of 90, <see cref="NotSupportedException"/> for a format that cannot be rotated, and
    /// IO errors when the file could not be changed. Null when there is no such photo.
    /// </summary>
    public async Task<MediaItem?> RotateAsync(long id, int degrees, CancellationToken cancellationToken = default)
    {
        if (degrees % 90 != 0)
            throw new ArgumentException("Degrees must be a multiple of 90.", nameof(degrees));
        try
        {
            if (SyncedPhoneLibrary.IsSyncedId(id))
                return await SyncedPhones.RotateAsync(id, degrees, cancellationToken);
            if (server.Rotator is not { } rotator)
                return null;
            return await rotator.RotateAsync(id, degrees, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Log.ZLogWarning($"Could not rotate media {id}: {ex.Message}");
            throw;
        }
    }

    /// <summary>Text search, people whose name matches, and content search limited to them ("妈妈 海边").</summary>
    public SearchResult Search(string query)
    {
        if (Library is not { } library)
            return new SearchResult([], [], 0);
        var result = library.Search(query);
        // A word that is someone's name limits the content search to their photos ("妈妈 海边").
        var (people, rest, within) = server.People?.MatchQuery(query) ?? ([], query, null);
        if (people.Count > 0)
            result = result with { People = Summaries(people) };
        var matches = server.Content?.Search(rest, within) ?? [];
        if (matches.Count == 0)
            return result;
        var items = LookupMedia(matches.Select(m => m.Id).ToList()).ToDictionary(i => i.Id);
        return result with { Similar = matches.Where(m => items.ContainsKey(m.Id)).Select(m => items[m.Id]).ToList() };
    }

    public PeopleOverview GetPeople()
    {
        if (server.People is not { Available: true } people || Library is null)
            return new PeopleOverview(false, 0, false, [], []);
        return new PeopleOverview(true, people.CountPending(), people.Grouping, Summaries(people.People), Summaries(people.Groups));
    }

    public IReadOnlyList<MediaItem>? GetPersonMedia(string id) =>
        server.People?.FindPerson(id) is { } person && Library is not null ? Media(person) : null;

    public IReadOnlyList<MediaItem>? GetGroupMedia(long id) =>
        server.People?.FindGroup(id) is { } group && Library is not null ? Media(group) : null;

    public PersonSummary? NameGroup(long id, string name) =>
        server.People?.NameGroup(id, name) is { } person && Library is not null ? Summaries([person])[0] : null;

    public PersonSummary? RenamePerson(string id, string name) =>
        server.People?.Rename(id, name) is { } person && Library is not null ? Summaries([person])[0] : null;

    public PersonSummary? RemoveFromPerson(string id, IReadOnlyList<long> mediaIds) =>
        server.People?.Remove(id, mediaIds) is { } person && Library is not null ? Summaries([person])[0] : null;

    public bool ForgetPerson(string id) => server.People?.Forget(id) == true;

    private IReadOnlyList<PersonSummary> Summaries(IReadOnlyList<PeopleEntry> entries)
    {
        var versions = LookupMedia(entries.Select(e => e.CoverMediaId).Where(id => id != 0).ToList())
            .ToDictionary(i => i.Id, i => i.Version);
        return entries.Select(e => new PersonSummary(e.Id, e.Name, e.MediaIds.Count, e.CoverFaceId, versions.GetValueOrDefault(e.CoverMediaId))).ToList();
    }

    private IReadOnlyList<MediaItem> Media(PeopleEntry entry) =>
        LookupMedia(entry.MediaIds.ToList()).OrderByDescending(i => i.TakenAt, StringComparer.Ordinal).ThenByDescending(i => i.Id).ToList();

    /// <summary>A face cut out of its photo's preview as a square WebP, and the photo it is in.</summary>
    public async Task<(byte[] Bytes, MediaRecord Media)?> RenderFaceThumbAsync(long faceId, CancellationToken cancellationToken)
    {
        if (server.People?.FindFace(faceId) is not { } face)
            return null;

        MediaRecord media;
        string? previewPath;
        if (SyncedPhoneLibrary.IsSyncedId(face.MediaId))
        {
            if (SyncedPhones.GetMediaRecord(face.MediaId) is not { Width: > 0 } syncedMedia)
                return null;
            media = syncedMedia;
            var cachePathSynced = FaceThumbCachePath(faceId, media.Version, media.ImageRev);
            if (File.Exists(cachePathSynced))
            {
                try
                {
                    return (await File.ReadAllBytesAsync(cachePathSynced, cancellationToken), media);
                }
                catch (IOException)
                {
                }
            }
            var file = await SyncedPhones.GetImageAsync(face.MediaId, ImageVariant.Preview, cancellationToken);
            if (file is null)
                return null;
            media = file.Media;
            previewPath = file.Path;
        }
        else
        {
            if (Library?.GetMediaRecord(face.MediaId) is not { Width: > 0 } libMedia || server.Images is not { } images)
                return null;
            media = libMedia;
            var cachePathLib = FaceThumbCachePath(faceId, media.Version, media.ImageRev);
            if (File.Exists(cachePathLib))
            {
                try
                {
                    return (await File.ReadAllBytesAsync(cachePathLib, cancellationToken), media);
                }
                catch (IOException)
                {
                }
            }
            previewPath = await images.GetImageAsync(media, ImageVariant.Preview, cancellationToken);
        }

        if (previewPath is null)
            return null;

        var cachePath = FaceThumbCachePath(faceId, media.Version, media.ImageRev);
        var bytes = await Task.Run(() =>
        {
            using var preview = Image.NewFromFile(previewPath);
            int width = preview.Width, height = preview.Height;
            // The box with some room around it, as a square inside the picture.
            var side = Math.Min(Math.Max(face.W * width, face.H * height) * 1.5f, Math.Min(width, height));
            var cropSide = Math.Clamp((int)side, 1, Math.Min(width, height));
            var left = Math.Clamp((int)((face.X + face.W / 2) * width - cropSide / 2f), 0, width - cropSide);
            var top = Math.Clamp((int)((face.Y + face.H / 2) * height - cropSide / 2f), 0, height - cropSide);
            using var crop = preview.Crop(left, top, cropSide, cropSide);
            using var thumb = crop.ThumbnailImage(FaceThumbSize, height: FaceThumbSize, size: Enums.Size.Force);
            return thumb.WebpsaveBuffer(q: 82, effort: 2);
        }, cancellationToken);

        TryWriteFaceThumbCache(cachePath, bytes);
        return (bytes, media);
    }

    private string FaceThumbCachePath(long faceId, long version, int imageRev)
    {
        var bucket = ((faceId % 1000) + 1000) % 1000;
        return Path.Combine(server.CacheDirectory, "Faces", bucket.ToString("D3"), $"{faceId}_{version}_{imageRev}.webp");
    }

    private static void TryWriteFaceThumbCache(string cachePath, byte[] bytes)
    {
        try
        {
            var dir = Path.GetDirectoryName(cachePath)!;
            Directory.CreateDirectory(dir);
            var temp = Path.Combine(dir, $".{Path.GetFileName(cachePath)}.{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, cachePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
        }
        catch (IOException)
        {
            // Best-effort cache write; concurrent requests can still serve the rendered bytes.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>A thumbnail or preview, generated first when needed. HDR thumbnails fall back to the plain one for SDR photos.</summary>
    public async Task<MediaFile?> GetImageAsync(long id, ImageVariant variant, CancellationToken cancellationToken)
    {
        if (SyncedPhoneLibrary.IsSyncedId(id))
            return await SyncedPhones.GetImageAsync(id, variant, cancellationToken);
        if (Library?.GetMediaRecord(id) is not { Width: > 0 } media || server.Images is not { } images)
            return null;
        if (variant == ImageVariant.HdrThumb && !media.Hdr)
            variant = ImageVariant.Thumb;
        var path = await images.GetImageAsync(media, variant, cancellationToken);
        if (path is null)
            return null;
        return new MediaFile(path, path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ? "image/jpeg" : "image/webp", media);
    }

    /// <summary>
    /// The original file. RAW is always its full-size embedded JPEG; with <paramref name="jpeg"/>
    /// HEIC is converted too, for clients that cannot decode it.
    /// </summary>
    public async Task<MediaFile?> GetOriginalAsync(long id, bool jpeg, CancellationToken cancellationToken = default)
    {
        if (SyncedPhoneLibrary.IsSyncedId(id))
            return await SyncedPhones.GetOriginalAsync(id, jpeg, cancellationToken);
        if (Library is not { } library || library.GetMediaRecord(id) is not { Width: > 0 } media || server.Images is not { } images)
            return null;
        var fullPath = library.ToFullPath(media.RelPath);
        if (!File.Exists(fullPath))
            return null;

        if (MediaTypes.NeedsConvertedOriginal(media.MediaFormat) || jpeg && media.MediaFormat == MediaFormat.Heic)
        {
            try
            {
                return new MediaFile(await images.GetConvertedOriginalAsync(media, fullPath, cancellationToken), "image/jpeg", media);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.ZLogWarning($"Could not convert the original of {media.RelPath}: {ex.Message}");
                return null;
            }
        }

        return new MediaFile(fullPath, SniffImageType(fullPath) ?? ContentType(media.MediaFormat), media);
    }

    /// <summary>
    /// The stream phones play: the file itself when they can, otherwise the converted copy, or
    /// the conversion's progress (putting it first in the queue) until that exists.
    /// </summary>
    public VideoFile? GetVideo(long id)
    {
        if (SyncedPhoneLibrary.IsSyncedId(id))
            return SyncedPhones.GetVideo(id);
        if (Library is not { } library || library.GetMediaRecord(id) is not { Kind: (int)MediaKind.Video, Width: > 0 } media
            || server.Videos is not { } videos)
        {
            return null;
        }

        if (VideoService.PlanFor(media) == VideoPlan.Direct)
        {
            var fullPath = library.ToFullPath(media.RelPath);
            return File.Exists(fullPath) ? new VideoFile(new MediaFile(fullPath, ContentType(media.MediaFormat), media), null) : null;
        }

        return videos.IsReady(media)
            ? new VideoFile(new MediaFile(videos.PathOf(media.Id), "video/mp4", media), null)
            : new VideoFile(null, videos.Request(media));
    }

    /// <summary>The file in the photo library or synced phone folder, for opening it on this computer.</summary>
    public string? GetFullPath(long id) =>
        SyncedPhoneLibrary.IsSyncedId(id)
            ? SyncedPhones.GetFullPath(id)
            : Library is { } library && library.GetMediaRecord(id) is { } media ? library.ToFullPath(media.RelPath) : null;

    internal static string ContentType(MediaFormat format) => MediaTypes.ContentTypeOf(format);

    /// <summary>The real type of an image whose extension lies (WeChat saves PNG as ".jpg").</summary>
    private static string? SniffImageType(string path)
    {
        Span<byte> header = stackalloc byte[12];
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length)
                return null;
        }
        catch (IOException)
        {
            return null;
        }

        if (header[0] == 0xFF && header[1] == 0xD8)
            return "image/jpeg";
        if (header[0] == 0x89 && header[1..4].SequenceEqual("PNG"u8))
            return "image/png";
        if (header[..3].SequenceEqual("GIF"u8))
            return "image/gif";
        if (header[..4].SequenceEqual("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8))
            return "image/webp";
        return null;
    }
}
