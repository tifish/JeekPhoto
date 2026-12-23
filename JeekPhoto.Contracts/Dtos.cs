using JeekPhoto.Core.Library;

namespace JeekPhoto.Core.Api;

// Wire types of the HTTPS API. Built from explicit columns, never by serializing a model, so a
// column added later cannot leak. api/openapi.json is generated from these.

public sealed class FolderSummary
{
    public long Id { get; init; }

    /// <summary>Folder name on disk.</summary>
    public string Name { get; init; } = "";

    /// <summary>Display title: the name without its date prefix.</summary>
    public string Title { get; init; } = "";

    /// <summary>"2005", "2005-10" or "2005-10-02" parsed from the name; empty when none.</summary>
    public string Date { get; init; } = "";

    /// <summary>Items directly in this folder.</summary>
    public int MediaCount { get; init; }

    /// <summary>Items in this folder and all subfolders.</summary>
    public int TotalCount { get; init; }

    public long? CoverId { get; init; }

    /// <summary>Version of the cover image, passed as ?v= so the thumbnail can be cached forever.</summary>
    public long CoverVersion { get; init; }

    /// <summary>Whether the cover is an Ultra HDR photo, which has an HDR thumbnail.</summary>
    public bool CoverHdr { get; init; }

    /// <summary>Render count of the cover's images, passed as &amp;r= when not 0 (see <see cref="MediaItem.ImageRev"/>).</summary>
    public int CoverImageRev { get; init; }

    public string? FirstTaken { get; init; }

    public string? LastTaken { get; init; }
}

public sealed record FolderCrumb(long Id, string Title);

public sealed record FolderDetail(FolderSummary Folder, IReadOnlyList<FolderSummary> Children, IReadOnlyList<FolderCrumb> Path);

/// <summary>Grid item: just enough to lay out a cell before the thumbnail arrives.</summary>
public sealed class MediaItem
{
    public long Id { get; init; }

    public MediaKind Kind { get; init; }

    /// <summary>Displayed width (already rotated by the EXIF orientation).</summary>
    public int Width { get; init; }

    public int Height { get; init; }

    /// <summary>Local shooting time, "yyyy-MM-ddTHH:mm:ss".</summary>
    public string TakenAt { get; init; } = "";

    public long DurationMs { get; init; }

    /// <summary>
    /// File version, passed as ?v= on image URLs so they can be cached forever: the file time in
    /// seconds plus how often the photo was rotated (rotation keeps the file time).
    /// </summary>
    public long Version { get; init; }

    /// <summary>Ultra HDR photo: its preview and original carry a gain map for HDR screens.</summary>
    public bool Hdr { get; init; }

    /// <summary>Size of the original file in bytes, for download size estimates.</summary>
    public long Size { get; init; }

    /// <summary>
    /// How often the thumbnail and preview were rendered again without the file changing (new
    /// rendering, rebuilt cache). Passed as &amp;r= on their URLs when not 0, so cached copies of
    /// earlier renders are not used.
    /// </summary>
    public int ImageRev { get; init; }

    /// <summary>Marked as a favorite (shared by all phones).</summary>
    public bool Favorite { get; init; }
}

public sealed record MediaLookupRequest(IReadOnlyList<long> Ids);

/// <summary>Clockwise, a multiple of 90; negative turns counterclockwise.</summary>
public sealed record RotateRequest(int Degrees);

public sealed record FavoriteRequest(bool Favorite);

public sealed record MediaListResponse(IReadOnlyList<MediaItem> Items);

public sealed class DayBucket
{
    /// <summary>"yyyy-MM-dd".</summary>
    public string Day { get; init; } = "";

    public int Count { get; init; }
}

public sealed record DayListResponse(IReadOnlyList<DayBucket> Days);

public sealed record MediaDetail(
    long Id,
    long Version,
    MediaKind Kind,
    string Format,
    string FileName,
    long FolderId,
    string FolderTitle,
    string Path,
    long Size,
    int Width,
    int Height,
    string TakenAt,
    string TakenSource,
    long DurationMs,
    string? Make,
    string? Model,
    string? Lens,
    double? FNumber,
    string? ExposureTime,
    int? Iso,
    double? FocalLength,
    double? Latitude,
    double? Longitude,
    string? RawFile,
    bool Hdr);

/// <param name="Folders">Folders whose title or path matches.</param>
/// <param name="Media">Items whose file name, camera or date matches, newest first.</param>
/// <param name="MediaTotal">All text matches, of which Media holds the newest.</param>
public sealed record SearchResult(IReadOnlyList<FolderSummary> Folders, IReadOnlyList<MediaItem> Media, int MediaTotal)
{
    /// <summary>
    /// Items whose picture matches the description, best first (content search). Optional only
    /// for answers phones saved offline before content search existed; the server always sends it.
    /// </summary>
    public IReadOnlyList<MediaItem>? Similar { get; init; } = [];

    /// <summary>Named people whose name matches. Optional for the same reason as Similar.</summary>
    public IReadOnlyList<PersonSummary>? People { get; init; } = [];
}

/// <summary>A named person, or an unnamed group of faces (empty name).</summary>
/// <param name="Id">Person id; for a group its id as text, which a regrouping may retire (then 404).</param>
/// <param name="Count">Photos and videos the person or group is in.</param>
/// <param name="CoverFaceId">Face for the avatar: /api/v1/faces/{id}/thumb?v={coverVersion}.</param>
/// <param name="CoverVersion">Version of the photo the cover face is in.</param>
public sealed record PersonSummary(string Id, string Name, int Count, long CoverFaceId, long CoverVersion);

/// <param name="Available">False when the face models are not installed on the server.</param>
/// <param name="Pending">Photos not yet scanned for faces.</param>
/// <param name="Grouping">True while all faces are being grouped again (a minute or two).</param>
/// <param name="People">Named people, most photos first.</param>
/// <param name="Groups">Unnamed groups of at least five faces, largest first.</param>
public sealed record PeopleOverview(bool Available, int Pending, bool Grouping, IReadOnlyList<PersonSummary> People, IReadOnlyList<PersonSummary> Groups);

public sealed record NameRequest(string Name);

public sealed record RemoveFacesRequest(IReadOnlyList<long> MediaIds);

public enum ImportPhotoStatus
{
    Saved,
    Duplicate,
    Renamed,
}

/// <summary>Existing folders under one year directory, for matching an existing day folder when moving from a phone.</summary>
public sealed record ImportFoldersResponse(string Year, IReadOnlyList<string> ExistingFolders);

/// <summary>Result of storing one photo uploaded from a phone into Year/FolderName.</summary>
public sealed record ImportPhotoResponse(
    string RelativePath,
    string Year,
    string FolderName,
    string FileName,
    ImportPhotoStatus Status,
    long Size,
    string Sha256);

public sealed record ImportFinishRequest(string Year, string FolderName);

/// <summary>Confirmed library folder after reconciling an imported batch.</summary>
public sealed record ImportFinishResponse(string RelativePath, long? FolderId);

/// <summary>One folder entry for choosing a destination when moving media or folders.</summary>
public sealed record FolderOption(long Id, long? ParentId, string RelPath, string Name, string Title);

public sealed record FolderListResponse(IReadOnlyList<FolderOption> Folders);

public sealed record RenameMediaRequest(string NewName);

public sealed record RenameMediaResponse(MediaItem Item, MediaDetail Detail);

public sealed record MoveMediaRequest(IReadOnlyList<long> Ids, long? TargetFolderId = null, string? TargetRelativePath = null);

public sealed record MoveMediaResponse(long TargetFolderId, string TargetPath, IReadOnlyList<MediaItem> Moved);

public sealed record DeleteMediaRequest(IReadOnlyList<long> Ids);

public sealed record DeleteMediaResponse(IReadOnlyList<long> DeletedIds);

public sealed record RenameFolderRequest(string NewName);

public sealed record MoveFolderRequest(long? TargetParentFolderId = null, string? TargetParentPath = null);

public sealed record DeleteFolderResponse(long DeletedFolderId, int DeletedMediaCount);

public enum SyncCategory
{
    Photos,
    Screenshots,
}

public sealed record SyncCategoryConfig(
    SyncCategory Category,
    bool Configured,
    string DirectoryKey,
    bool DirectoryExists,
    long Revision = 0,
    bool MarkerValid = true);

public sealed record SyncConfigResponse(
    string DeviceId,
    string DeviceName,
    IReadOnlyList<SyncCategoryConfig> Categories,
    bool PhoneSyncEnabled = true);

public sealed record SyncFileEntry(
    string FileName,
    long Size,
    long LastModifiedMs);

public sealed record SyncManifestResponse(
    SyncCategory Category,
    string DirectoryKey,
    IReadOnlyList<SyncFileEntry> Files,
    long Revision = 0,
    bool Unchanged = false,
    bool IsDelta = false,
    IReadOnlyList<string>? DeletedFiles = null);

public sealed record SyncUploadResponse(
    string FileName,
    long Size,
    long LastModifiedMs,
    long Revision = 0);

public sealed record SyncUploadOffsetResponse(
    string UploadId,
    long ReceivedBytes,
    long TotalSize,
    bool Exists);

public sealed record SyncUploadChunkResponse(
    string UploadId,
    long ReceivedBytes,
    long TotalSize,
    bool Completed,
    SyncUploadResponse? Committed = null);

public sealed record SyncFingerprintResponse(
    string FileName,
    string Fingerprint,
    long Size,
    long LastModifiedMs);

public sealed record SyncRenameRequest(
    SyncCategory Category,
    string FromFileName,
    string ToFileName,
    long ExpectedSize,
    long ExpectedLastModifiedMs,
    string? ExpectedFingerprint = null);

public sealed record SyncRenameResponse(
    bool Renamed,
    bool SkippedMismatch,
    string FileName,
    long Size,
    long LastModifiedMs,
    long Revision = 0);

public sealed record SyncDeleteRequest(
    SyncCategory Category,
    string FileName,
    long ExpectedSize,
    long ExpectedLastModifiedMs);

public sealed record SyncDeleteResponse(
    bool Deleted,
    bool SkippedModified,
    long Revision = 0);

public sealed record SyncConflictRenameRequest(
    SyncCategory Category,
    string FileName);

public sealed record SyncConflictRenameResponse(
    string NewFileName,
    long Size,
    long LastModifiedMs,
    long Revision = 0);

/// <summary>
/// Transfer direction relative to the reporting/viewing endpoint:
/// Upload = sending data/files to peer; Download = receiving data/files from peer;
/// None = non-transfer phase (scanning, comparing, renaming, deleting).
/// In <see cref="SyncProgressReport"/>, this is reported from the phone client's perspective
/// (matching <c>Uploaded</c>/<c>Downloaded</c>), and converted by the PC server to the PC's perspective.
/// </summary>
public enum SyncTransferDirection
{
    None,
    Upload,
    Download,
}

public sealed record SyncProgressReport(
    bool Active,
    SyncCategory? Category,
    string Phase,
    int Done,
    int Total,
    string CurrentFile,
    int Uploaded,
    int Downloaded,
    int DeletedRemote,
    int DeletedLocal,
    string? Error = null,
    SyncTransferDirection? Direction = null);

public sealed record ImportFromSyncRequest(
    SyncCategory Category,
    string FileName,
    long Size,
    long LastModifiedMs,
    string Year,
    string FolderName,
    long? PhotoLastModifiedMs = null);

public sealed record ImportFromSyncResponse(
    bool Matched,
    ImportPhotoResponse? ImportResult = null);

/// <summary>One synced category (Photos or Screenshots) of a phone stored on this PC.</summary>
public sealed record PhonePhotoCategory(
    SyncCategory Category,
    string Label,
    int MediaCount,
    bool DirectoryExists,
    long Revision,
    long? CoverId = null,
    long CoverVersion = 0,
    bool CoverHdr = false,
    int CoverImageRev = 0);

/// <summary>One paired or configured phone whose synced photos are available on this PC.</summary>
public sealed record PhonePhotoSource(
    string DeviceId,
    string DeviceName,
    bool SyncActive,
    string StatusText,
    int TotalCount,
    IReadOnlyList<PhonePhotoCategory> Categories);

public sealed record PhonePhotoSourcesResponse(
    IReadOnlyList<PhonePhotoSource> Devices,
    bool CanOrganize = true);

public sealed record PhonePhotoDaysResponse(
    string DeviceId,
    string DeviceName,
    SyncCategory Category,
    int TotalCount,
    bool Indexing,
    IReadOnlyList<DayBucket> Days);

/// <summary>
/// Requests organizing one or more synced phone photos into the server's photo directory (Year/FolderName).
/// When Year and FolderName are omitted, each item is archived automatically into Year/existing-or-MMDD.
/// </summary>
public sealed record OrganizePhonePhotosRequest(
    IReadOnlyList<long> Ids,
    string? Year = null,
    string? FolderName = null);

/// <summary>Result of organizing one or more synced phone photos into the photo directory.</summary>
public sealed record OrganizePhonePhotosResponse(
    IReadOnlyList<string> TargetPaths,
    IReadOnlyList<MediaItem> Moved,
    int MigratedContentVectors,
    int MigratedFacePhotos);
