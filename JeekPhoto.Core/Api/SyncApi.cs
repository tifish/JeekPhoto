using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Security;
using JeekPhoto.Core.Sync;
using JeekTools.Sync;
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
            .WithSummary("Returns whether PC sync directories are configured, accessible, and have a valid .stfolder marker.");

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
                catch (Exception ex) when (ex is PhoneSyncDisabledException or DirectoryNotFoundException or SyncFolderMarkerMissingException or IOException or UnauthorizedAccessException)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
                }
            })
            .WithName("getSyncManifest")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Lists files (name, size, modification time) from the persistent FileSystemWatcher cache; supports unchanged short-circuit and incremental deltas.");

        group.MapGet("/events", (HttpContext context, CancellationToken cancellationToken) =>
                StreamEventsAsync(server, context, cancellationToken))
            .ExcludeFromDescription();

        group.MapGet("/fingerprint", Results<Ok<SyncFingerprintResponse>, ProblemHttpResult, StatusCodeHttpResult> (
                SyncCategory category,
                string fileName,
                HttpContext context) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);
                try
                {
                    var fp = server.Sync.GetFingerprint(device, category, fileName);
                    if (fp is null)
                        return TypedResults.Problem("文件不存在。", statusCode: StatusCodes.Status404NotFound);
                    return TypedResults.Ok(fp);
                }
                catch (ArgumentException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
                }
                catch (NotSupportedException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
                }
                catch (Exception ex) when (ex is PhoneSyncDisabledException or DirectoryNotFoundException or SyncFolderMarkerMissingException or IOException or UnauthorizedAccessException)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
                }
            })
            .WithName("getSyncFingerprint")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithSummary("Returns a lightweight head+tail content fingerprint for fast rename detection.");

        group.MapPost("/rename", async Task<Results<Ok<SyncRenameResponse>, ProblemHttpResult, StatusCodeHttpResult>> (
                SyncRenameRequest request,
                HttpContext context,
                CancellationToken cancellationToken) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);
                try
                {
                    var result = await server.Sync.RenameFileAsync(
                        device,
                        request.Category,
                        request.FromFileName,
                        request.ToFileName,
                        request.ExpectedSize,
                        request.ExpectedLastModifiedMs,
                        request.ExpectedFingerprint,
                        cancellationToken);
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
                catch (Exception ex) when (ex is PhoneSyncDisabledException or SyncConflictException or DirectoryNotFoundException or SyncFolderMarkerMissingException or IOException or UnauthorizedAccessException)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
                }
            })
            .WithName("renameSyncFile")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithSummary("Renames a synced PC file in-place after verifying size, modification time, and optional fingerprint.");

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

        group.MapGet("/upload/status", Results<Ok<SyncUploadOffsetResponse>, ProblemHttpResult, StatusCodeHttpResult> (
                SyncCategory category,
                string fileName,
                long totalSize,
                long? lastModifiedMs,
                HttpContext context) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);
                try
                {
                    return TypedResults.Ok(server.Sync.GetUploadOffset(device, category, fileName, totalSize, lastModifiedMs));
                }
                catch (ArgumentException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
                }
                catch (NotSupportedException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
                }
                catch (Exception ex) when (ex is PhoneSyncDisabledException or DirectoryNotFoundException or SyncFolderMarkerMissingException or IOException or UnauthorizedAccessException)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
                }
            })
            .WithName("getSyncUploadStatus")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithSummary("Queries how many contiguous bytes have already been received for a resumable large-file upload.");

        group.MapPut("/upload/chunk", (
                SyncCategory category,
                string fileName,
                long offset,
                long totalSize,
                long? lastModifiedMs,
                bool? overwrite,
                HttpContext context,
                CancellationToken cancellationToken) =>
                UploadChunkAsync(server, category, fileName, offset, totalSize, lastModifiedMs, overwrite ?? false, context, cancellationToken))
            .WithName("uploadSyncChunk")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithSummary("Appends one chunk to a resumable large-file upload and atomically commits when complete.");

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
                catch (Exception ex) when (ex is PhoneSyncDisabledException or DirectoryNotFoundException or SyncFolderMarkerMissingException or IOException or UnauthorizedAccessException)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
                }
            })
            .WithName("deleteSyncFile")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithSummary("Moves a synced PC file to the Recycle Bin (or .stversions fallback) when its size and time still match the phone's baseline.");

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
                catch (Exception ex) when (ex is PhoneSyncDisabledException or DirectoryNotFoundException or SyncFolderMarkerMissingException or IOException or UnauthorizedAccessException)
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
            using var transferScope = server.Sync.BeginTransfer(device, SyncTransferDirection.Download, category, fileName);
            var result = await server.Sync.SaveUploadAsync(
                device, category, fileName, context.Request.Body, lastModifiedMs, overwrite, cancellationToken);
            return TypedResults.Ok(result);
        }
        catch (Exception ex) when (ex is PhotoImporter.PayloadTooLargeException or SyncPayloadTooLargeException)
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
        catch (Exception ex) when (ex is PhoneSyncDisabledException or SyncConflictException or DirectoryNotFoundException or SyncFolderMarkerMissingException or IOException or UnauthorizedAccessException)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<Results<Ok<SyncUploadChunkResponse>, ProblemHttpResult, StatusCodeHttpResult>> UploadChunkAsync(
        PhotoServer server,
        SyncCategory category,
        string fileName,
        long offset,
        long totalSize,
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
            using var transferScope = server.Sync.BeginTransfer(device, SyncTransferDirection.Download, category, fileName);
            var result = await server.Sync.AppendUploadChunkAsync(
                device, category, fileName, offset, totalSize, lastModifiedMs, overwrite, context.Request.Body, cancellationToken);
            return TypedResults.Ok(result);
        }
        catch (Exception ex) when (ex is PhotoImporter.PayloadTooLargeException or SyncPayloadTooLargeException)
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
        catch (Exception ex) when (ex is PhoneSyncDisabledException or SyncConflictException or DirectoryNotFoundException or SyncFolderMarkerMissingException or IOException or UnauthorizedAccessException)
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
            context.Response.RegisterForDispose(server.Sync.BeginTransfer(device, SyncTransferDirection.Upload, category, fileName));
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
        catch (Exception ex) when (ex is PhoneSyncDisabledException or DirectoryNotFoundException or SyncFolderMarkerMissingException or IOException or UnauthorizedAccessException)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    /// <summary>
    /// Server-Sent Events stream pushing PC FileSystemWatcher revisions (and inline deltas for small
    /// changes) for this paired phone's sync directories so the phone syncs immediately with minimal RTT.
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

        var channel = Channel.CreateBounded<SseItem>(new BoundedChannelOptions(32)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        using var deviceClosed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var currentDevice = device;
        var lastDeviceName = device.Name;

        void OnDirectoryChanged(SyncDirectoryChange change)
        {
            if (!server.Sync.IsPhoneSyncEnabled)
                return;
            // Skip echoing this device's own upload/delete/rename back to itself.
            if (string.Equals(change.OriginDeviceId, device.Id, StringComparison.Ordinal))
                return;

            var snapshot = Volatile.Read(ref currentDevice);
            foreach (var category in new[] { SyncCategory.Photos, SyncCategory.Screenshots })
            {
                var dir = server.Sync.ResolveDirectory(snapshot.Id, snapshot.Name, category, createFallbackIfRootExists: false);
                if (dir is not null && string.Equals(SyncPathGuard.NormalizeDirectory(dir), change.NormalizedDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    channel.Writer.TryWrite(new SseItem(category, change, null));
                }
            }
        }

        void OnDevicesChanged()
        {
            if (string.Equals(device.Id, "ephemeral", StringComparison.Ordinal))
                return;
            var latest = server.Devices.List().FirstOrDefault(d => string.Equals(d.Id, device.Id, StringComparison.Ordinal));
            if (latest is null)
            {
                deviceClosed.Cancel();
                return;
            }

            Volatile.Write(ref currentDevice, latest);
            if (!string.Equals(latest.Name, lastDeviceName, StringComparison.Ordinal))
            {
                lastDeviceName = latest.Name;
                channel.Writer.TryWrite(new SseItem(null, null, server.Sync.GetConfig(latest)));
            }
        }

        void OnSettingsChanged()
        {
            var snapshot = Volatile.Read(ref currentDevice);
            channel.Writer.TryWrite(new SseItem(null, null, server.Sync.GetConfig(snapshot)));
        }

        server.Sync.DirectoryChanged += OnDirectoryChanged;
        server.Devices.Changed += OnDevicesChanged;
        server.SettingsChanged += OnSettingsChanged;
        try
        {
            var initial = server.Sync.GetConfig(currentDevice);
            await context.Response.WriteAsync($"event: init\ndata: {SerializeSyncConfigEvent(initial, server.IsPhotoRootConfigured)}\n\n", deviceClosed.Token);
            await context.Response.Body.FlushAsync(deviceClosed.Token);

            while (!deviceClosed.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(deviceClosed.Token);
                heartbeat.CancelAfter(TimeSpan.FromSeconds(60));
                try
                {
                    var item = await channel.Reader.ReadAsync(heartbeat.Token);
                    if (item.Config is { } config)
                    {
                        await context.Response.WriteAsync($"event: config\ndata: {SerializeSyncConfigEvent(config, server.IsPhotoRootConfigured)}\n\n", deviceClosed.Token);
                        await context.Response.Body.FlushAsync(deviceClosed.Token);
                        continue;
                    }

                    if (item is not { Category: { } category, Change: { } change })
                        continue;

                    System.Text.Json.Nodes.JsonArray? upserted = null;
                    System.Text.Json.Nodes.JsonArray? deleted = null;
                    if (change.HasInlineDelta)
                    {
                        upserted = new System.Text.Json.Nodes.JsonArray();
                        foreach (var f in change.UpsertedFiles)
                        {
                            upserted.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
                            {
                                ["fileName"] = f.RelativePath,
                                ["size"] = f.Size,
                                ["lastModifiedMs"] = f.LastModifiedMs,
                            });
                        }
                        deleted = new System.Text.Json.Nodes.JsonArray();
                        foreach (var d in change.DeletedPaths)
                            deleted.Add((System.Text.Json.Nodes.JsonNode)System.Text.Json.Nodes.JsonValue.Create(d)!);
                    }
                    var payload = new System.Text.Json.Nodes.JsonObject
                    {
                        ["category"] = category.ToString(),
                        ["revision"] = change.Revision,
                        ["baseRevision"] = change.BaseRevision,
                        ["hasInlineDelta"] = change.HasInlineDelta,
                        ["upserted"] = upserted,
                        ["deleted"] = deleted,
                    }.ToJsonString();
                    await context.Response.WriteAsync($"event: change\ndata: {payload}\n\n", deviceClosed.Token);
                    await context.Response.Body.FlushAsync(deviceClosed.Token);
                }
                catch (OperationCanceledException) when (!deviceClosed.IsCancellationRequested)
                {
                    await context.Response.WriteAsync(": keepalive\n\n", deviceClosed.Token);
                    await context.Response.Body.FlushAsync(deviceClosed.Token);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal client disconnect or device revocation.
        }
        finally
        {
            server.Sync.DirectoryChanged -= OnDirectoryChanged;
            server.Devices.Changed -= OnDevicesChanged;
            server.SettingsChanged -= OnSettingsChanged;
        }
    }

    private sealed record SseItem(SyncCategory? Category, SyncDirectoryChange? Change, SyncConfigResponse? Config);

    private static string SerializeSyncConfigEvent(SyncConfigResponse config, bool photoRootConfigured)
    {
        var categories = new System.Text.Json.Nodes.JsonArray();
        foreach (var c in config.Categories)
        {
            categories.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            {
                ["category"] = c.Category.ToString(),
                ["directoryKey"] = c.DirectoryKey,
                ["revision"] = c.Revision,
                ["configured"] = c.Configured,
                ["directoryExists"] = c.DirectoryExists,
                ["markerValid"] = c.MarkerValid,
            });
        }

        return new System.Text.Json.Nodes.JsonObject
        {
            ["phoneSyncEnabled"] = config.PhoneSyncEnabled,
            ["photoRootConfigured"] = photoRootConfigured,
            ["categories"] = categories,
        }.ToJsonString();
    }
}
