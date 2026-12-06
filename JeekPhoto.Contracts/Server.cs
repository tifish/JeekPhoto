using System.Text.Json;
using System.Text.Json.Serialization;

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
    public sealed record PairRequest(string Code, string DeviceName);

    public sealed record PairResponse(
        string DeviceId,
        string Token,
        string ServerName,
        IReadOnlyList<string>? LanHosts = null,
        string? PublicHost = null);

    /// <summary>JSON as the API writes it: camelCase names, enums as their names.</summary>
    public static class ApiJson
    {
        public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() },
        };
    }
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
        bool ServerEnabled = true);
}
