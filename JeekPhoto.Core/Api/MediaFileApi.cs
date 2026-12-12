using JeekPhoto.Core.Imaging;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Media;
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
    public static void Map(IEndpointRouteBuilder app, PhotoServer server)
    {
        var media = app.MapGroup("/api/v1/media").WithTags("Media");
        var service = server.Api;

        media.MapGet("/{id:long}/thumb", (long id, long? v, bool? hdr, HttpContext context, CancellationToken cancellationToken) =>
                ServeGeneratedAsync(service, id, v, hdr == true ? ImageVariant.HdrThumb : ImageVariant.Thumb, context, cancellationToken))
            .WithName("getThumb")
            .WithSummary("Grid thumbnail (WebP, short side 360). With hdr=true, HDR photos get an Ultra HDR JPEG instead.")
            .Produces(StatusCodes.Status200OK, contentType: "image/webp", additionalContentTypes: "image/jpeg")
            .Produces(StatusCodes.Status404NotFound);

        media.MapGet("/{id:long}/preview", (long id, long? v, HttpContext context, CancellationToken cancellationToken) =>
                ServeGeneratedAsync(service, id, v, ImageVariant.Preview, context, cancellationToken))
            .WithName("getPreview")
            .WithSummary("Preview image, long side 1920: WebP, or an Ultra HDR JPEG for HDR photos.")
            .Produces(StatusCodes.Status200OK, contentType: "image/webp", additionalContentTypes: "image/jpeg")
            .Produces(StatusCodes.Status404NotFound);

        media.MapGet("/{id:long}/video", (long id, long? v, HttpContext context) => ServeVideo(service, id, v, context))
            .WithName("getVideo")
            .WithSummary("A playable MP4 stream with Range support. Videos phones cannot play are converted first: " +
                         "until then this returns 202 with the conversion progress; poll again.")
            .Produces(StatusCodes.Status200OK, contentType: "video/mp4")
            .Produces<VideoState>(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status404NotFound);

        media.MapGet("/{id:long}/original", (long id, long? v, bool? jpeg, HttpContext context, CancellationToken cancellationToken) =>
                ServeOriginalAsync(service, id, v, jpeg == true, context, cancellationToken))
            .WithName("getOriginal")
            .WithSummary("The original file; RAW files are sent as their full-size embedded JPEG. With jpeg=true HEIC files are too " +
                         "(converted and turned upright), for clients that cannot decode HEIC. Supports Range.")
            .Produces(StatusCodes.Status200OK, contentType: "application/octet-stream")
            .Produces(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> ServeGeneratedAsync(
        PhotoService service, long id, long? version, ImageVariant variant, HttpContext context, CancellationToken cancellationToken)
    {
        if (await service.GetImageAsync(id, variant, cancellationToken) is not { } file)
            return TypedResults.NotFound();
        SetCaching(context, file.Media, version);
        return TypedResults.PhysicalFile(file.Path, file.ContentType, entityTag: ETag(file.Media, variant.ToString()));
    }

    private static async Task<IResult> ServeOriginalAsync(PhotoService service, long id, long? version, bool jpeg, HttpContext context, CancellationToken cancellationToken)
    {
        if (await service.GetOriginalAsync(id, jpeg, cancellationToken) is not { } file)
            return TypedResults.NotFound();
        SetCaching(context, file.Media, version);
        // The converted HEIC is another representation than the file itself.
        var variant = jpeg && file.Media.MediaFormat == MediaFormat.Heic ? "original-jpeg" : "original";
        return TypedResults.PhysicalFile(file.Path, file.ContentType, entityTag: ETag(file.Media, variant), enableRangeProcessing: true);
    }

    private static IResult ServeVideo(PhotoService service, long id, long? version, HttpContext context)
    {
        if (service.GetVideo(id) is not { } video)
            return TypedResults.NotFound();
        if (video.File is not { } file)
        {
            context.Response.Headers.CacheControl = "no-store";
            return TypedResults.Json(video.Pending!, ApiJsonContext.Default.VideoState, statusCode: StatusCodes.Status202Accepted);
        }

        SetCaching(context, file.Media, version);
        return TypedResults.PhysicalFile(file.Path, file.ContentType, entityTag: ETag(file.Media, "video"), enableRangeProcessing: true);
    }

    private static EntityTagHeaderValue ETag(MediaRecord media, string variant) =>
        new($"\"{media.Id}-{media.Version}-{media.ImageRev}-{variant}\"");

    private static void SetCaching(HttpContext context, MediaRecord media, long? version)
    {
        // Versioned URLs never change content; unversioned ones are revalidated daily.
        context.Response.Headers.CacheControl = version == media.Version
            ? "private, max-age=31536000, immutable"
            : "private, max-age=86400";
    }
}
