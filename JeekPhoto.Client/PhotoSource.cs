using JeekPhoto.Client.Remote;
using JeekPhoto.Core;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Media;

namespace JeekPhoto.Client;

public enum ImageKind
{
    /// <summary>Grid thumbnail, short side 360.</summary>
    Thumb,

    /// <summary>Viewer image, long side 1920.</summary>
    Preview,

    /// <summary>The original file; RAW and HEIC as a full-size JPEG.</summary>
    Original,

    /// <summary>A face avatar (the id is the face's, the version its photo's).</summary>
    Face,
}

/// <summary>An image to load. The version and render count go into cache keys, so a changed file is a new key.</summary>
public readonly record struct ImageRequest(ImageKind Kind, long Id, long Version, int ImageRev = 0)
{
    public string Key => $"{(int)Kind}/{Id}/{Version}/{ImageRev}";

    public static ImageRequest Thumb(MediaItem item) => new(ImageKind.Thumb, item.Id, item.Version, item.ImageRev);

    public static ImageRequest Preview(MediaItem item) => new(ImageKind.Preview, item.Id, item.Version, item.ImageRev);

    /// <summary>The original only changes with the file, not with the server's renders.</summary>
    public static ImageRequest Original(MediaItem item) => new(ImageKind.Original, item.Id, item.Version);

    public static ImageRequest Face(long faceId, long version) => new(ImageKind.Face, faceId, version);

    public static ImageRequest? Cover(FolderSummary folder) =>
        folder.CoverId is { } id ? new ImageRequest(ImageKind.Thumb, id, folder.CoverVersion, folder.CoverImageRev) : null;
}

public enum ConnectionStatus
{
    Connecting,
    Connected,
    Offline,
}

/// <summary>A video to play: a file on this computer, a stream from the server, or a conversion still running there.</summary>
public abstract record VideoSource;

public sealed record LocalVideo(string Path) : VideoSource;

/// <summary>Opens a seekable stream of the video (HTTP Range requests underneath); <paramref name="Length"/> in bytes.</summary>
public sealed record StreamedVideo(Func<Stream> Open, long Length) : VideoSource;

public sealed record PendingVideo(VideoState State) : VideoSource;

/// <summary>A request the source could not answer, with a message for the user.</summary>
public sealed class PhotoSourceException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Where the browser gets everything from: in process on the server computer, or over HTTPS
/// like the phones. Lists come back null when the thing asked for does not exist (any more);
/// failures throw <see cref="PhotoSourceException"/>.
/// </summary>
public interface IPhotoSource : IDisposable
{
    /// <summary>Server name, shown as the title.</summary>
    string Name { get; }

    /// <summary>On the server computer: original files can be opened in place.</summary>
    bool IsLocal { get; }

    ConnectionStatus Status { get; }

    /// <summary>Raised on any thread when <see cref="Status"/> changes.</summary>
    event Action? StatusChanged;

    /// <summary>Raised on any thread when synced phone photo sources, status, or items change.</summary>
    event Action? PhonePhotosChanged
    {
        add { }
        remove { }
    }

    /// <summary>Tries the server's addresses again now.</summary>
    void Reconnect();

    Task<FolderDetail?> GetFolderAsync(long id, bool favorites, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FolderOption>> GetAllFoldersAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MediaItem>?> GetFolderMediaAsync(long id, bool recursive, bool favorites, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DayBucket>> GetDaysAsync(bool favorites, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MediaItem>> GetMonthMediaAsync(string month, bool favorites, CancellationToken cancellationToken = default);

    Task<PhonePhotoSourcesResponse> GetPhonePhotoSourcesAsync(CancellationToken cancellationToken = default);

    Task<PhonePhotoDaysResponse?> GetPhonePhotoDaysAsync(string deviceId, SyncCategory category, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MediaItem>> GetPhonePhotoMonthMediaAsync(string deviceId, SyncCategory category, string month, CancellationToken cancellationToken = default);

    Task RefreshPhonePhotosAsync(CancellationToken cancellationToken = default);

    Task<ServerStatus?> GetStatusAsync(CancellationToken cancellationToken = default);

    Task<ImportFoldersResponse> GetImportFoldersAsync(string year, string? prefix = null, CancellationToken cancellationToken = default);

    Task<OrganizePhonePhotosResponse?> OrganizePhonePhotosAsync(
        IReadOnlyList<long> ids,
        string? year = null,
        string? folderName = null,
        CancellationToken cancellationToken = default);

    Task<MediaDetail?> GetMediaDetailAsync(long id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MediaItem>> LookupMediaAsync(IReadOnlyList<long> ids, CancellationToken cancellationToken = default);

    Task<SearchResult> SearchAsync(string query, CancellationToken cancellationToken = default);

    Task<PeopleOverview> GetPeopleAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MediaItem>?> GetPersonMediaAsync(string id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MediaItem>?> GetGroupMediaAsync(long id, CancellationToken cancellationToken = default);

    Task<PersonSummary?> NameGroupAsync(long id, string name);

    Task<PersonSummary?> RenamePersonAsync(string id, string name);

    Task<PersonSummary?> RemoveFromPersonAsync(string id, IReadOnlyList<long> mediaIds);

    Task<bool> ForgetPersonAsync(string id);

    /// <summary>Rotates a photo losslessly; the message of the exception says why it could not.</summary>
    Task<MediaItem?> RotateAsync(long id, int clockwiseDegrees);

    Task<MediaItem?> SetFavoriteAsync(long id, bool favorite);

    Task<RenameMediaResponse?> RenameMediaAsync(long id, string newName);

    Task<MoveMediaResponse?> MoveMediaAsync(IReadOnlyList<long> ids, long? targetFolderId, string? targetRelativePath);

    Task<DeleteMediaResponse> DeleteMediaAsync(IReadOnlyList<long> ids);

    Task<FolderSummary?> RenameFolderAsync(long id, string newName);

    Task<FolderSummary?> MoveFolderAsync(long id, long? targetParentFolderId, string? targetParentPath);

    Task<DeleteFolderResponse?> DeleteFolderAsync(long id);

    /// <summary>The encoded image, or null when there is none (an item that cannot be rendered).</summary>
    Task<Stream?> OpenImageAsync(ImageRequest request, CancellationToken cancellationToken = default);

    Task<VideoSource?> GetVideoAsync(MediaItem item, CancellationToken cancellationToken = default);

    /// <summary>The file in the photo library, when it is on this computer.</summary>
    string? LocalPath(long id);

    /// <summary>Offline copies; only a remote source has them (on the server computer everything is local).</summary>
    OfflineStore? Offline => null;
}
