using JeekPhoto.Core.Imaging;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Media;
using JeekPhoto.Core.People;
using JeekTools;
using Microsoft.Extensions.Logging;
using NetVips;
using ZLogger;

namespace JeekPhoto.Core.Api;

/// <summary>A generated image, original or video file on this computer, ready to be sent or read.</summary>
public sealed record MediaFile(string Path, string ContentType, MediaRecord Media);

/// <summary>A video to play: its file, or while it is still being converted, where that stands.</summary>
public sealed record VideoFile(MediaFile? File, VideoState? Pending);

/// <summary>
/// What the API answers, callable in process: the HTTPS endpoints and the PC browser of the tray
/// app both read through here, so the two give the same results.
/// </summary>
public sealed class PhotoService(PhotoServer server)
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(PhotoService));
    private const int FaceThumbSize = 192;

    private PhotoLibrary? Library => server.Library;

    public FolderDetail? GetFolder(long id, bool favorites) => Library?.GetFolder(id, favorites);

    public IReadOnlyList<FolderOption> GetAllFolders() => Library?.GetAllFolders() ?? [];

    public IReadOnlyList<MediaItem>? GetFolderMedia(long id, bool recursive, bool favorites) => Library?.GetFolderMedia(id, recursive, favorites);

    public IReadOnlyList<DayBucket> GetDays(bool favorites) => Library?.GetDays(favorites) ?? [];

    public IReadOnlyList<MediaItem> GetMonthMedia(string month, bool favorites) => Library?.GetMonthMedia(month, favorites) ?? [];

    public MediaDetail? GetMediaDetail(long id) => Library?.GetMediaDetail(id);

    public IReadOnlyList<MediaItem> LookupMedia(IReadOnlyList<long> ids) => Library?.GetMediaItems(ids) ?? [];

    public MediaItem? SetFavorite(long id, bool favorite) => Library?.SetFavorite(id, favorite);

    public Task<RenameMediaResponse?> RenameMediaAsync(long id, string newName, CancellationToken cancellationToken = default) =>
        server.Manager is { } manager ? manager.RenameMediaAsync(id, newName, cancellationToken) : Task.FromResult<RenameMediaResponse?>(null);

    public Task<MoveMediaResponse?> MoveMediaAsync(IReadOnlyList<long> ids, long? targetFolderId, string? targetRelativePath, CancellationToken cancellationToken = default) =>
        server.Manager is { } manager ? manager.MoveMediaAsync(ids, targetFolderId, targetRelativePath, cancellationToken) : Task.FromResult<MoveMediaResponse?>(null);

    public Task<DeleteMediaResponse> DeleteMediaAsync(IReadOnlyList<long> ids, CancellationToken cancellationToken = default) =>
        server.Manager is { } manager ? manager.DeleteMediaAsync(ids, cancellationToken) : Task.FromResult(new DeleteMediaResponse([]));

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
        if (server.Rotator is not { } rotator)
            return null;
        try
        {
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
            result = result with { People = Summaries(library, people) };
        var matches = server.Content?.Search(rest, within) ?? [];
        if (matches.Count == 0)
            return result;
        var items = library.GetMediaItems(matches.Select(m => m.Id).ToList()).ToDictionary(i => i.Id);
        return result with { Similar = matches.Where(m => items.ContainsKey(m.Id)).Select(m => items[m.Id]).ToList() };
    }

    public PeopleOverview GetPeople()
    {
        if (server.People is not { Available: true } people || Library is not { } library)
            return new PeopleOverview(false, 0, false, [], []);
        return new PeopleOverview(true, people.CountPending(), people.Grouping, Summaries(library, people.People), Summaries(library, people.Groups));
    }

    public IReadOnlyList<MediaItem>? GetPersonMedia(string id) =>
        server.People?.FindPerson(id) is { } person && Library is { } library ? Media(library, person) : null;

    public IReadOnlyList<MediaItem>? GetGroupMedia(long id) =>
        server.People?.FindGroup(id) is { } group && Library is { } library ? Media(library, group) : null;

    public PersonSummary? NameGroup(long id, string name) =>
        server.People?.NameGroup(id, name) is { } person && Library is { } library ? Summaries(library, [person])[0] : null;

    public PersonSummary? RenamePerson(string id, string name) =>
        server.People?.Rename(id, name) is { } person && Library is { } library ? Summaries(library, [person])[0] : null;

    public PersonSummary? RemoveFromPerson(string id, IReadOnlyList<long> mediaIds) =>
        server.People?.Remove(id, mediaIds) is { } person && Library is { } library ? Summaries(library, [person])[0] : null;

    public bool ForgetPerson(string id) => server.People?.Forget(id) == true;

    private static IReadOnlyList<PersonSummary> Summaries(PhotoLibrary library, IReadOnlyList<PeopleEntry> entries)
    {
        var versions = library.GetMediaItems(entries.Select(e => e.CoverMediaId).ToList()).ToDictionary(i => i.Id, i => i.Version);
        return entries.Select(e => new PersonSummary(e.Id, e.Name, e.MediaIds.Count, e.CoverFaceId, versions.GetValueOrDefault(e.CoverMediaId))).ToList();
    }

    private static IReadOnlyList<MediaItem> Media(PhotoLibrary library, PeopleEntry entry) =>
        library.GetMediaItems(entry.MediaIds.ToList()).OrderByDescending(i => i.TakenAt, StringComparer.Ordinal).ThenByDescending(i => i.Id).ToList();

    /// <summary>A face cut out of its photo's preview as a square WebP, and the photo it is in.</summary>
    public async Task<(byte[] Bytes, MediaRecord Media)?> RenderFaceThumbAsync(long faceId, CancellationToken cancellationToken)
    {
        if (server.People?.FindFace(faceId) is not { } face || Library?.GetMediaRecord(face.MediaId) is not { Width: > 0 } media
            || server.Images is not { } images)
            return null;

        var cachePath = FaceThumbCachePath(faceId, media.Version, media.ImageRev);
        if (File.Exists(cachePath))
        {
            try
            {
                return (await File.ReadAllBytesAsync(cachePath, cancellationToken), media);
            }
            catch (IOException)
            {
                // Fall through to re-render if another request raced or the cached file was removed.
            }
        }

        var path = await images.GetImageAsync(media, ImageVariant.Preview, cancellationToken);
        if (path is null)
            return null;

        var bytes = await Task.Run(() =>
        {
            using var preview = Image.NewFromFile(path);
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

    /// <summary>The file in the photo library, for opening it on this computer.</summary>
    public string? GetFullPath(long id) =>
        Library is { } library && library.GetMediaRecord(id) is { } media ? library.ToFullPath(media.RelPath) : null;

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
