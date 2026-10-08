using JeekPhoto.Core.Imaging;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Media;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;

namespace JeekPhoto.Core.Api;

/// <summary>
/// Binary endpoints. URLs carry the item's version (?v=), so a cached image can be kept forever:
/// a changed file has a new version and therefore a new URL.
/// </summary>
internal static class MediaFileApi
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(MediaFileApi));

    public static void Map(IEndpointRouteBuilder app, PhotoServer server)
    {
        var media = app.MapGroup("/api/v1/media").WithTags("Media");

        media.MapGet("/{id:long}/thumb", (long id, long? v, bool? hdr, HttpContext context, CancellationToken cancellationToken) =>
                ServeGeneratedAsync(server, id, v, hdr == true ? ImageVariant.HdrThumb : ImageVariant.Thumb, context, cancellationToken))
            .WithName("getThumb")
            .WithSummary("Grid thumbnail (WebP, short side 360). With hdr=true, HDR photos get an Ultra HDR JPEG instead.")
            .Produces(StatusCodes.Status200OK, contentType: "image/webp", additionalContentTypes: "image/jpeg")
            .Produces(StatusCodes.Status404NotFound);

        media.MapGet("/{id:long}/preview", (long id, long? v, HttpContext context, CancellationToken cancellationToken) =>
                ServeGeneratedAsync(server, id, v, ImageVariant.Preview, context, cancellationToken))
            .WithName("getPreview")
            .WithSummary("Preview image, long side 1920: WebP, or an Ultra HDR JPEG for HDR photos.")
            .Produces(StatusCodes.Status200OK, contentType: "image/webp", additionalContentTypes: "image/jpeg")
            .Produces(StatusCodes.Status404NotFound);

        media.MapGet("/{id:long}/video", (long id, long? v, HttpContext context) => ServeVideo(server, id, v, context))
            .WithName("getVideo")
            .WithSummary("A playable MP4 stream with Range support. Videos phones cannot play are converted first: " +
                         "until then this returns 202 with the conversion progress; poll again.")
            .Produces(StatusCodes.Status200OK, contentType: "video/mp4")
            .Produces<VideoState>(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status404NotFound);

        media.MapGet("/{id:long}/original", (long id, long? v, HttpContext context) => ServeOriginalAsync(server, id, v, context))
            .WithName("getOriginal")
            .WithSummary("The original file; RAW files are sent as their full-size embedded JPEG. Supports Range.")
            .Produces(StatusCodes.Status200OK, contentType: "application/octet-stream")
            .Produces(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> ServeGeneratedAsync(
        PhotoServer server, long id, long? version, ImageVariant variant, HttpContext context, CancellationToken cancellationToken)
    {
        if (server.Library?.GetMediaRecord(id) is not { Width: > 0 } media || server.Images is not { } images)
            return TypedResults.NotFound();
        if (variant == ImageVariant.HdrThumb && !media.Hdr)
            variant = ImageVariant.Thumb;
        var path = await images.GetImageAsync(media, variant, cancellationToken);
        if (path is null)
            return TypedResults.NotFound();
        SetCaching(context, media, version);
        var contentType = path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ? "image/jpeg" : "image/webp";
        return TypedResults.PhysicalFile(path, contentType, entityTag: ETag(media, variant.ToString()));
    }

    private static async Task<IResult> ServeOriginalAsync(PhotoServer server, long id, long? version, HttpContext context)
    {
        if (server.Library is not { } library || library.GetMediaRecord(id) is not { Width: > 0 } media || server.Images is not { } images)
            return TypedResults.NotFound();
        var fullPath = library.ToFullPath(media.RelPath);
        if (!File.Exists(fullPath))
            return TypedResults.NotFound();

        string path;
        string contentType;
        if (MediaTypes.NeedsConvertedOriginal(media.MediaFormat))
        {
            try
            {
                path = await images.GetConvertedOriginalAsync(media, fullPath);
            }
            catch (Exception ex)
            {
                Log.ZLogWarning($"Could not convert the original of {media.RelPath}: {ex.Message}");
                return TypedResults.NotFound();
            }

            contentType = "image/jpeg";
        }
        else
        {
            path = fullPath;
            contentType = SniffImageType(fullPath) ?? ContentType(media.MediaFormat);
        }

        SetCaching(context, media, version);
        return TypedResults.PhysicalFile(path, contentType, entityTag: ETag(media, "original"), enableRangeProcessing: true);
    }

    private static IResult ServeVideo(PhotoServer server, long id, long? version, HttpContext context)
    {
        if (server.Library is not { } library || library.GetMediaRecord(id) is not { Kind: (int)MediaKind.Video, Width: > 0 } media
            || server.Videos is not { } videos)
        {
            return TypedResults.NotFound();
        }

        if (VideoService.PlanFor(media) == VideoPlan.Direct)
        {
            var fullPath = library.ToFullPath(media.RelPath);
            if (!File.Exists(fullPath))
                return TypedResults.NotFound();
            SetCaching(context, media, version);
            return TypedResults.PhysicalFile(fullPath, ContentType(media.MediaFormat), entityTag: ETag(media, "video"), enableRangeProcessing: true);
        }

        if (!videos.IsReady(media))
        {
            context.Response.Headers.CacheControl = "no-store";
            return TypedResults.Json(videos.Request(media), statusCode: StatusCodes.Status202Accepted);
        }

        SetCaching(context, media, version);
        return TypedResults.PhysicalFile(videos.PathOf(media.Id), "video/mp4", entityTag: ETag(media, "video"), enableRangeProcessing: true);
    }

    internal static string ContentType(MediaFormat format) => format switch
    {
        MediaFormat.Jpeg => "image/jpeg",
        MediaFormat.Png => "image/png",
        MediaFormat.Gif => "image/gif",
        MediaFormat.Webp => "image/webp",
        MediaFormat.Bmp => "image/bmp",
        MediaFormat.Heic => "image/heic",
        MediaFormat.Mp4 => "video/mp4",
        MediaFormat.Mov => "video/quicktime",
        MediaFormat.Avi => "video/x-msvideo",
        MediaFormat.Mts => "video/mp2t",
        _ => "application/octet-stream",
    };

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

    internal static long VersionOf(MediaRecord media) => media.Mtime / TimeSpan.TicksPerSecond;

    private static EntityTagHeaderValue ETag(MediaRecord media, string variant) =>
        new($"\"{media.Id}-{VersionOf(media)}-{variant}\"");

    private static void SetCaching(HttpContext context, MediaRecord media, long? version)
    {
        // Versioned URLs never change content; unversioned ones are revalidated daily.
        context.Response.Headers.CacheControl = version == VersionOf(media)
            ? "private, max-age=31536000, immutable"
            : "private, max-age=86400";
    }
}
