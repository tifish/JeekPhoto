using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;

namespace JeekPhoto.Core.Api;

/// <summary>Self-update of the Android app from the paired server.</summary>
internal static class AppUpdateApi
{
    public static void Map(IEndpointRouteBuilder app, PhotoServer server)
    {
        var group = app.MapGroup("/api/v1/app").WithTags("App");

        group.MapGet("", Results<Ok<AppRelease>, NotFound> () =>
                server.AppUpdates.Current() is { } current ? TypedResults.Ok(current.Release) : TypedResults.NotFound())
            .WithName("getAppRelease")
            .WithSummary("The Android app version this server offers; 404 when none is deployed.");

        group.MapGet("/apk", IResult () =>
            {
                if (server.AppUpdates.Current() is not { } current)
                    return TypedResults.NotFound();
                return TypedResults.PhysicalFile(
                    current.ApkPath,
                    "application/vnd.android.package-archive",
                    fileDownloadName: $"JeekPhoto-{current.Release.VersionCode}.apk",
                    entityTag: new EntityTagHeaderValue($"\"{current.Release.Sha256}\""),
                    enableRangeProcessing: true);
            })
            .WithName("getAppApk")
            .WithSummary("Downloads the offered APK (supports Range).")
            .Produces(StatusCodes.Status200OK, contentType: "application/vnd.android.package-archive")
            .Produces(StatusCodes.Status404NotFound);
    }
}
