using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Security;
using JeekPhoto.Core.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace JeekPhoto.Core.Api;

/// <summary>Bidirectional photo and screenshot sync between paired phones and PC directories.</summary>
internal static class SyncApi
{
    public static void Map(IEndpointRouteBuilder app, PhotoServer server)
    {
        var group = app.MapGroup("/api/v1/sync").WithTags("Sync");

        group.MapGet("/config", Results<Ok<SyncConfigResponse>, StatusCodeHttpResult> (HttpContext context) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);
                return TypedResults.Ok(server.Sync.GetConfig(device));
            })
            .WithName("getSyncConfig")
            .WithSummary("Returns whether PC sync directories are configured for this paired phone.");

        group.MapGet("/manifest", Results<Ok<SyncManifestResponse>, ProblemHttpResult, StatusCodeHttpResult> (
                SyncCategory category,
                long? sinceRevision,
                bool? refresh,
                HttpContext context) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);
                try
                {
                    return TypedResults.Ok(server.Sync.GetManifest(device, category, sinceRevision, refresh ?? false));
                }
                catch (DirectoryNotFoundException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
                }
            })
            .WithName("getSyncManifest")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Lists files (name, size, modification time) from the FileSystemWatcher-maintained cache; returns unchanged=true when sinceRevision matches.");

        group.MapGet("/events", (HttpContext context, CancellationToken cancellationToken) =>
                StreamEventsAsync(server, context, cancellationToken))
            .ExcludeFromDescription();

        group.MapPost("/upload", (
                SyncCategory category,
                string fileName,
                long? lastModifiedMs,
                bool? overwrite,
                HttpContext context,
                CancellationToken cancellationToken) =>
                UploadAsync(server, category, fileName, lastModifiedMs, overwrite ?? false, context, cancellationToken))
            .WithName("uploadSyncFile")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithSummary("Streams a file from the phone into its PC sync directory, preserving modification time.");

        group.MapGet("/download", (
                SyncCategory category,
                string fileName,
                HttpContext context) =>
                Download(server, category, fileName, context))
            .WithName("downloadSyncFile")
            .Produces(StatusCodes.Status200OK, contentType: "application/octet-stream")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Downloads a file from this phone's PC sync directory with Range support.");

        group.MapPost("/delete", async Task<Results<Ok<SyncDeleteResponse>, ProblemHttpResult, StatusCodeHttpResult>> (
                SyncDeleteRequest request,
                HttpContext context,
                CancellationToken cancellationToken) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);
                try
                {
                    var result = await server.Sync.DeleteFileAsync(
                        device, request.Category, request.FileName, request.ExpectedSize, request.ExpectedLastModifiedMs, cancellationToken);
                    return TypedResults.Ok(result);
                }
                catch (ArgumentException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
                }
                catch (NotSupportedException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
                }
            })
            .WithName("deleteSyncFile")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithSummary("Moves a synced PC file to the Recycle Bin when its size and time still match the phone's baseline.");

        group.MapPost("/conflict-rename", async Task<Results<Ok<SyncConflictRenameResponse>, ProblemHttpResult, StatusCodeHttpResult>> (
                SyncConflictRenameRequest request,
                HttpContext context,
                CancellationToken cancellationToken) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);
                try
                {
                    var result = await server.Sync.RenameConflictAsync(device, request.Category, request.FileName, cancellationToken);
                    return TypedResults.Ok(result);
                }
                catch (FileNotFoundException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status404NotFound);
                }
                catch (ArgumentException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
                }
                catch (NotSupportedException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
                }
            })
            .WithName("renameSyncConflict")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Preserves a conflicting PC file under a _conflict_N name so neither side loses data.");

        group.MapPost("/progress", Results<NoContent, StatusCodeHttpResult> (
                SyncProgressReport report,
                HttpContext context) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);
                server.Sync.ReportProgress(device, report);
                return TypedResults.NoContent();
            })
            .WithName("reportSyncProgress")
            .WithSummary("Reports active sync progress or completion summary to display on the PC management window.");
    }

    private static async Task<Results<Ok<SyncUploadResponse>, ProblemHttpResult, StatusCodeHttpResult>> UploadAsync(
        PhotoServer server,
        SyncCategory category,
        string fileName,
        long? lastModifiedMs,
        bool overwrite,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
            return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);

        var sizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false })
            sizeFeature.MaxRequestBodySize = PhotoImporter.MaxUploadBytes;

        try
        {
            var result = await server.Sync.SaveUploadAsync(
                device, category, fileName, context.Request.Body, lastModifiedMs, overwrite, cancellationToken);
            return TypedResults.Ok(result);
        }
        catch (PhotoImporter.PayloadTooLargeException ex)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status413PayloadTooLarge);
        }
        catch (ArgumentException ex)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (NotSupportedException ex)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
        }
        catch (Exception ex) when (ex is PhotoSyncService.ConflictException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static IResult Download(PhotoServer server, SyncCategory category, string fileName, HttpContext context)
    {
        if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
            return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);

        try
        {
            if (!server.Sync.TryResolveDownload(device, category, fileName, out var fullPath, out _, out var lastModifiedMs))
                return TypedResults.Problem("文件不存在。", statusCode: StatusCodes.Status404NotFound);

            context.Response.Headers["X-JeekPhoto-LastModifiedMs"] = lastModifiedMs.ToString(CultureInfo.InvariantCulture);
            return TypedResults.PhysicalFile(fullPath, MediaTypes.ContentTypeOf(fullPath), enableRangeProcessing: true);
        }
        catch (ArgumentException ex)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (NotSupportedException ex)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    /// <summary>
    /// Server-Sent Events stream pushing PC FileSystemWatcher revisions for this paired phone's
    /// sync directories so the phone syncs immediately on PC changes without periodic polling.
    /// </summary>
    private static async Task StreamEventsAsync(PhotoServer server, HttpContext context, CancellationToken cancellationToken)
    {
        if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        context.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers["X-Accel-Buffering"] = "no";

        var channel = Channel.CreateBounded<(SyncCategory Category, long Revision)>(new BoundedChannelOptions(16)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

        void OnDirectoryChanged(SyncDirectoryChange change)
        {
            // Skip echoing this device's own upload/delete back to itself.
            if (string.Equals(change.OriginDeviceId, device.Id, StringComparison.Ordinal))
                return;

            foreach (var category in new[] { SyncCategory.Photos, SyncCategory.Screenshots })
            {
                var dir = server.Sync.ResolveDirectory(device.Id, device.Name, category, createFallbackIfRootExists: false);
                if (dir is not null && string.Equals(SyncDirectoryCache.NormalizePath(dir), change.NormalizedDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    channel.Writer.TryWrite((category, change.Revision));
                }
            }
        }

        server.Sync.DirectoryChanged += OnDirectoryChanged;
        try
        {
            // Ensure watchers are active and emit current revisions right away.
            var initial = server.Sync.GetConfig(device);
            var initialPayload = JsonSerializer.Serialize(new
            {
                categories = initial.Categories.Select(c => new
                {
                    category = c.Category.ToString(),
                    directoryKey = c.DirectoryKey,
                    revision = c.Revision,
                    configured = c.Configured,
                    directoryExists = c.DirectoryExists,
                }),
            });
            await context.Response.WriteAsync($"event: init\ndata: {initialPayload}\n\n", cancellationToken);
            await context.Response.Body.FlushAsync(cancellationToken);

            while (!cancellationToken.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                heartbeat.CancelAfter(TimeSpan.FromSeconds(60));
                try
                {
                    var (category, revision) = await channel.Reader.ReadAsync(heartbeat.Token);
                    var payload = JsonSerializer.Serialize(new { category = category.ToString(), revision });
                    await context.Response.WriteAsync($"event: change\ndata: {payload}\n\n", cancellationToken);
                    await context.Response.Body.FlushAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    await context.Response.WriteAsync(": keepalive\n\n", cancellationToken);
                    await context.Response.Body.FlushAsync(cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Client closed the SSE stream.
        }
        finally
        {
            server.Sync.DirectoryChanged -= OnDirectoryChanged;
            channel.Writer.TryComplete();
        }
    }
}
