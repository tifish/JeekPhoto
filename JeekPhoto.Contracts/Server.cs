namespace JeekPhoto.Core.Library
{
    public enum MediaKind
    {
        Photo = 0,
        Video = 1,
    }
}

namespace JeekPhoto.Core.Media
{
    /// <summary>Conversion of a video phones cannot play: "converting" or "failed: &lt;why&gt;", and 0-1 done.</summary>
    public sealed record VideoState(string Status, double Progress);
}

namespace JeekPhoto.Core.Api
{
    public sealed record MeshPeerDto(
        string DeviceId,
        string Name,
        string Platform,
        string Role,
        string Fingerprint,
        IReadOnlyList<string> LanHosts,
        string? PublicHost = null,
        long UpdatedAtMs = 0,
        string? IntroducedBy = null);

    public sealed record MeshRevocationDto(string DeviceId, long RevokedAtMs);

    public sealed record PairRequest(
        string Code,
        string DeviceName,
        string? DeviceId = null,
        string? Platform = null,
        string? Role = null,
        string? Fingerprint = null,
        IReadOnlyList<string>? LanHosts = null,
        string? PublicHost = null,
        string? MeshId = null,
        string? MeshKey = null,
        IReadOnlyList<MeshPeerDto>? MeshDirectory = null,
        IReadOnlyList<MeshRevocationDto>? MeshRevoked = null);

    public sealed record PairResponse(
        string DeviceId,
        string Token,
        string ServerName,
        IReadOnlyList<string>? LanHosts = null,
        string? PublicHost = null,
        string? ServerDeviceId = null,
        string? MeshId = null,
        string? MeshKey = null,
        IReadOnlyList<MeshPeerDto>? MeshDirectory = null,
        IReadOnlyList<MeshRevocationDto>? MeshRevoked = null);

    public sealed record LanPairStartRequest(
        string DeviceName,
        string? DeviceId = null,
        string? Platform = null,
        string? Role = null);

    public sealed record LanPairStartResponse(
        string SessionId,
        string PollSecret,
        string Code,
        string ServerName,
        DateTimeOffset ExpiresAt);

    public sealed record LanPairStatusRequest(
        string SessionId,
        string PollSecret);

    public sealed record LanPairStatusResponse(
        string Status,
        string? Reason = null,
        DateTimeOffset? ExpiresAt = null,
        PairResponse? Pairing = null);

    public sealed record LanPairCancelRequest(
        string SessionId,
        string PollSecret);

    public sealed record MeshChallengeRequest(string DeviceId);

    public sealed record MeshChallengeResponse(string Nonce);

    public sealed record MeshAuthRequest(
        string DeviceId,
        string DeviceName,
        string Nonce,
        string Proof,
        string? Platform = null,
        string? Role = null,
        string? Fingerprint = null,
        IReadOnlyList<string>? LanHosts = null,
        string? PublicHost = null);

    public sealed record MeshAuthResponse(
        string DeviceId,
        string Token,
        string ServerDeviceId,
        string ServerName,
        IReadOnlyList<string> LanHosts,
        string? PublicHost,
        string MeshId,
        IReadOnlyList<MeshPeerDto> MeshDirectory,
        IReadOnlyList<MeshRevocationDto> MeshRevoked,
        string? MeshKey = null);

    public sealed record MeshGossipRequest(
        string MeshId,
        IReadOnlyList<MeshPeerDto> Directory,
        IReadOnlyList<MeshRevocationDto> Revoked,
        string? SenderDeviceId = null,
        string? SenderName = null);

    public sealed record MeshGossipResponse(
        string MeshId,
        string ServerDeviceId,
        string ServerName,
        IReadOnlyList<MeshPeerDto> Directory,
        IReadOnlyList<MeshRevocationDto> Revoked,
        string? MeshKey = null);

    public sealed record MeshFavoriteRecord(string Path, bool Favorite, long UpdatedAtMs);

    public sealed record MeshFaceRefDto(string Path, float X, float Y, float W, float H);

    public sealed record MeshPersonRecord(
        string Id,
        string Name,
        IReadOnlyList<MeshFaceRefDto> Faces,
        IReadOnlyList<MeshFaceRefDto> NotFaces,
        bool Deleted,
        long UpdatedAtMs);

    public sealed record MeshFaceBoxDto(
        float X,
        float Y,
        float W,
        float H,
        float Score,
        float Size,
        string EmbeddingBase64,
        string ClusterKey);

    public sealed record MeshMediaFaceRecord(
        string MediaKey,
        long Size,
        long Mtime,
        int FaceCount,
        IReadOnlyList<MeshFaceBoxDto> Faces,
        bool Deleted,
        long UpdatedAtMs);

    public sealed record MeshContentVectorRecord(
        string MediaKey,
        long Size,
        long Mtime,
        string VectorBase64,
        bool Deleted,
        long UpdatedAtMs);

    public sealed record MeshMediaMetaRecord(
        string MediaKey,
        string? TakenAt,
        double? Latitude,
        double? Longitude,
        string? Make,
        string? Model,
        bool Deleted,
        long UpdatedAtMs);

    public sealed record MeshMetadataState(
        IReadOnlyList<MeshFavoriteRecord> Favorites,
        IReadOnlyList<MeshPersonRecord> People,
        IReadOnlyList<MeshMediaFaceRecord>? FaceRecords = null,
        IReadOnlyList<MeshContentVectorRecord>? ContentVectors = null,
        IReadOnlyList<MeshMediaMetaRecord>? MediaMeta = null);

    public sealed record MeshJournalSyncRequest(
        IReadOnlyList<MeshFavoriteRecord> Favorites,
        IReadOnlyList<MeshPersonRecord> People,
        long PullFavoritesSinceMs = 0,
        long PullPeopleSinceMs = 0);

    public sealed record MeshJournalSyncResponse(
        IReadOnlyList<MeshFavoriteRecord> Favorites,
        IReadOnlyList<MeshPersonRecord> People,
        long MaxFavoriteUpdatedAtMs,
        long MaxPersonUpdatedAtMs,
        bool PhotoRootConfigured);

    public sealed record MeshDbSyncBatchRequest(
        IReadOnlyList<MeshMediaFaceRecord>? FaceRecords = null,
        IReadOnlyList<MeshContentVectorRecord>? ContentVectors = null,
        IReadOnlyList<MeshMediaMetaRecord>? MediaMeta = null,
        bool FinalizeApply = true);

    public sealed record MeshDbSyncBatchResponse(int Applied);

    public sealed record MeshDbSyncPullRequest(
        string Kind,
        long AfterUpdatedAtMs = 0,
        string AfterMediaKey = "",
        int Limit = 250,
        bool PhoneOnly = false);

    public sealed record MeshDbSyncPullResponse(
        IReadOnlyList<MeshMediaFaceRecord>? FaceRecords = null,
        IReadOnlyList<MeshContentVectorRecord>? ContentVectors = null,
        IReadOnlyList<MeshMediaMetaRecord>? MediaMeta = null,
        long LastUpdatedAtMs = 0,
        string LastMediaKey = "",
        bool HasMore = false);

    public sealed record MeshSeedFacesPullRequest(
        IReadOnlyList<string> MediaKeys,
        long AfterUpdatedAtMs = 0);

    public sealed record MeshSeedFacesPullResponse(
        IReadOnlyList<MeshMediaFaceRecord> FaceRecords,
        long MaxUpdatedAtMs);

    public sealed record MeshRootSyncConfigResponse(
        bool Configured,
        string DirectoryKey,
        bool DirectoryExists,
        long Revision = 0,
        bool MarkerValid = true);

    public sealed record MeshRootSyncManifestResponse(
        string DirectoryKey,
        IReadOnlyList<SyncFileEntry> Files,
        long Revision = 0,
        bool Unchanged = false,
        bool IsDelta = false,
        IReadOnlyList<string>? DeletedFiles = null);

    public sealed record MeshRootSyncDeleteRequest(
        string Path,
        long ExpectedSize,
        long ExpectedLastModifiedMs);

    public sealed record MeshRootSyncConflictRenameRequest(string Path);

    public sealed record MeshPhoneSyncFolderConfig(
        string PhoneDeviceId,
        SyncCategory Category,
        string DirectoryKey,
        bool DirectoryExists,
        long Revision = 0,
        bool MarkerValid = true);

    public sealed record MeshPhoneSyncConfigResponse(
        bool PhoneSyncEnabled,
        IReadOnlyList<MeshPhoneSyncFolderConfig> Folders);

    public sealed record MeshPhoneSyncManifestResponse(
        string PhoneDeviceId,
        SyncCategory Category,
        string DirectoryKey,
        IReadOnlyList<SyncFileEntry> Files,
        long Revision = 0,
        bool Unchanged = false,
        bool IsDelta = false,
        IReadOnlyList<string>? DeletedFiles = null);

    public sealed record MeshPhoneSyncDeleteRequest(
        string PhoneDeviceId,
        SyncCategory Category,
        string FileName,
        long ExpectedSize,
        long ExpectedLastModifiedMs);

    public sealed record MeshPhoneSyncConflictRenameRequest(
        string PhoneDeviceId,
        SyncCategory Category,
        string FileName);
}

namespace JeekPhoto.Core
{
    /// <summary>The Android app the server offers to its phones.</summary>
    public sealed record AppRelease(string ApplicationId, long VersionCode, string VersionName, long Size, string Sha256);

    public sealed record ServerStatus(
        string ServerName,
        string Version,
        bool Listening,
        int Port,
        string ListenError,
        DateTimeOffset StartedAt,
        int PhotoCount,
        int VideoCount,
        int FolderCount,
        bool Scanning,
        int ScanInspected,
        int ScanToInspect,
        DateTimeOffset? LastScanFinished,
        string? LastScanError,
        int ImagesPending,
        long ImagesGenerated,
        long ImagesFailed,
        int ImageWorkers,
        bool GenerationPaused,
        int VideosPending,
        bool ContentAvailable,
        int ContentPending,
        int ContentIndexed,
        string ContentDevice,
        bool PeopleAvailable,
        int FacesPending,
        int FaceCount,
        int PeopleCount,
        int FaceGroupCount,
        bool FacesGrouping,
        string FaceDevice,
        string? OfferedAppVersion,
        IReadOnlyList<string>? LanHosts = null,
        string? PublicHost = null,
        bool ServerEnabled = true,
        bool PhotoRootConfigured = true,
        bool PhoneSyncEnabled = true);
}
