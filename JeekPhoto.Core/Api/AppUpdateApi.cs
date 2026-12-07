using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;

namespace JeekPhoto.Core.Api;

/// <summary>Self-update of the Android app and the PC client from the paired server.</summary>
internal static class AppUpdateApi
{
    public static void Map(IEndpointRouteBuilder app, PhotoServer server)
    {
        var group = app.MapGroup("/api/v1/app").WithTags("App");

        group.MapGet("", async Task<Results<Ok<AppRelease>, NotFound>> (CancellationToken ct) =>
            {
                if (server.UsesDefaultAppUpdatesDirectory && server.RefreshAppUpdateAsync is { } refresh)
                {
                    try { await refresh(ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch { /* Return cached APK release if online refresh fails or times out. */ }
                }
                return server.AppUpdates.Current() is { } current ? TypedResults.Ok(current.Release) : TypedResults.NotFound();
            })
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

        group.MapGet("/windows", Results<Ok<AppRelease>, NotFound> () =>
                server.WindowsClient.Current() is { } current ? TypedResults.Ok(current.Release) : TypedResults.NotFound())
            .WithName("getWindowsRelease")
            .WithSummary("The PC client (JeekPhotoViewer) version this server offers; 404 when none is deployed.");

        group.MapGet("/windows/zip", IResult () =>
            {
                if (server.WindowsClient.Current() is not { } current)
                    return TypedResults.NotFound();
                return TypedResults.PhysicalFile(
                    current.ZipPath,
                    "application/zip",
                    fileDownloadName: $"JeekPhotoViewer-{current.Release.VersionCode}.zip",
                    entityTag: new EntityTagHeaderValue($"\"{current.Release.Sha256}\""),
                    enableRangeProcessing: true);
            })
            .WithName("getWindowsZip")
            .WithSummary("Downloads the offered PC client as a zip of the self-contained app (supports Range).")
            .Produces(StatusCodes.Status200OK, contentType: "application/zip")
            .Produces(StatusCodes.Status404NotFound);
    }
}
