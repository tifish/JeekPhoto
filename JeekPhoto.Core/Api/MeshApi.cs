using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Sync;
using JeekTools.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace JeekPhoto.Core.Api;

/// <summary>
/// Decentralized peer-to-peer mesh endpoints:
/// - POST /api/v1/mesh/challenge + POST /api/v1/mesh/auth: zero-re-pair transitive auto-authorization via HMAC-SHA256.
/// - POST /api/v1/mesh/gossip: peer directory & revocation tombstone gossip.
/// - POST /api/v1/mesh/sync: bidirectional Favorites & People LWW metadata merge.
/// </summary>
internal static class MeshApi
{
    public const string ChallengePath = "/api/v1/mesh/challenge";
    public const string AuthPath = "/api/v1/mesh/auth";

    public static bool IsPublicMeshPath(PathString path) =>
        path.Equals(ChallengePath, StringComparison.OrdinalIgnoreCase) || path.Equals(AuthPath, StringComparison.OrdinalIgnoreCase);

    public static void Map(IEndpointRouteBuilder app, PhotoServer server)
    {
        var group = app.MapGroup("/api/v1/mesh").WithTags("Mesh");

        group.MapPost("/challenge", Results<Ok<MeshChallengeResponse>, StatusCodeHttpResult> (
                MeshChallengeRequest request,
                HttpContext context) =>
            {
                var address = Address(context);
                if (!server.Guard.TryAllowMeshChallenge(address))
                    return TypedResults.StatusCode(StatusCodes.Status429TooManyRequests);

                var deviceId = request.DeviceId?.Trim() ?? "";
                if (!MeshTrust.IsValidDeviceId(deviceId) || server.Mesh.IsRevoked(deviceId))
                {
                    server.Guard.PairingFailed(address);
                    return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
                }

                var nonce = server.MeshSync.Challenges.Issue(deviceId);
                return TypedResults.Ok(new MeshChallengeResponse(Nonce: nonce));
            })
            .WithName("meshChallenge")
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status429TooManyRequests)
            .WithSummary("Issues a short-lived single-use challenge nonce for decentralized mesh authentication.");

        group.MapPost("/auth", Results<Ok<MeshAuthResponse>, StatusCodeHttpResult> (
                MeshAuthRequest request,
                HttpContext context) =>
            {
                var address = Address(context);
                var deviceId = request.DeviceId?.Trim() ?? "";
                if (!MeshTrust.IsValidDeviceId(deviceId)
                    || server.Mesh.IsRevoked(deviceId)
                    || !server.MeshSync.Challenges.TryConsume(deviceId, request.Nonce ?? ""))
                {
                    server.Guard.PairingFailed(address);
                    return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
                }

                var (_, meshId, primaryMeshKey, acceptedKeys) = server.Mesh.GetIdentity();
                if (!MeshTrust.VerifyAuthProof(
                        acceptedKeys,
                        request.Nonce ?? "",
                        deviceId,
                        server.CertificateFingerprint,
                        request.Proof ?? "",
                        service: MeshSyncService.ServiceName))
                {
                    server.Guard.PairingFailed(address);
                    return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
                }

                var role = request.Role is "server" or "phone" or "viewer" ? request.Role : "phone";
                var (device, token) = server.Devices.AddOrAuthorize(
                    requestedDeviceId: deviceId,
                    name: request.DeviceName ?? "",
                    source: "mesh",
                    role: role,
                    introducedBy: "mesh");

                var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (role == "server" && MeshTrust.IsValidHex64(request.Fingerprint))
                {
                    var peerDto = new MeshPeerDto(
                        DeviceId: deviceId,
                        Name: device.Name,
                        Platform: request.Platform ?? "windows",
                        Role: "server",
                        Fingerprint: request.Fingerprint!.ToUpperInvariant(),
                        LanHosts: request.LanHosts ?? [],
                        PublicHost: request.PublicHost,
                        UpdatedAtMs: nowMs,
                        IntroducedBy: "mesh");
                    var (_, trustedClients, newlyRevoked, storeChanged) = server.Mesh.MergeGossip([peerDto], null, "mesh");
                    server.MeshSync.ApplyMergedDirectoryResult(trustedClients, newlyRevoked, propagateIfChanged: storeChanged);
                }
                else
                {
                    if (server.Mesh.UpsertDirectoryEntry(new MeshPeerDto(
                        DeviceId: deviceId,
                        Name: device.Name,
                        Platform: request.Platform ?? (role == "phone" ? "android" : "windows"),
                        Role: role,
                        Fingerprint: "",
                        LanHosts: [],
                        PublicHost: null,
                        UpdatedAtMs: nowMs,
                        IntroducedBy: string.IsNullOrEmpty(device.IntroducedBy) ? "mesh" : device.IntroducedBy)))
                    {
                        server.MeshSync.ScheduleBackgroundGossip();
                    }
                }

                server.MeshSync.SyncLocalDevicesIntoDirectory();
                var self = server.MeshSync.BuildSelfEntry();
                var addresses = server.GetAddresses();
                return TypedResults.Ok(new MeshAuthResponse(
                    DeviceId: device.Id,
                    Token: token,
                    ServerDeviceId: server.Mesh.DeviceId,
                    ServerName: server.Settings.ServerName,
                    LanHosts: addresses.LanHosts,
                    PublicHost: addresses.PublicHost,
                    MeshId: meshId,
                    MeshDirectory: server.Mesh.GetDirectorySnapshot(self, serversOnly: role != "server"),
                    MeshRevoked: server.Mesh.GetRevokedSnapshot(),
                    MeshKey: primaryMeshKey));
            })
            .WithName("meshAuth")
            .Produces(StatusCodes.Status403Forbidden)
            .WithSummary("Verifies a mesh HMAC proof and automatically issues a durable device token without re-pairing.");

        group.MapPost("/gossip", Results<Ok<MeshGossipResponse>, StatusCodeHttpResult> (
                MeshGossipRequest request,
                HttpContext context) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);

                if (!device.IsEphemeral && server.Mesh.IsRevoked(device.Id))
                    return TypedResults.StatusCode(StatusCodes.Status403Forbidden);

                var isServerCaller = string.Equals(device.Role, "server", StringComparison.OrdinalIgnoreCase);
                var requestedMeshId = request.MeshId?.Trim() ?? "";
                var isLegacyBootstrap = !isServerCaller && requestedMeshId.Length == 0;
                if (!isLegacyBootstrap && !server.Mesh.IsAcceptedMeshId(requestedMeshId))
                    return TypedResults.StatusCode(StatusCodes.Status403Forbidden);

                if (isServerCaller)
                {
                    var introducer = string.IsNullOrWhiteSpace(request.SenderName) ? device.Name : request.SenderName.Trim();
                    var (_, trustedClients, newlyRevoked, storeChanged) = server.Mesh.MergeGossip(request.Directory, request.Revoked, introducer);
                    server.MeshSync.ApplyMergedDirectoryResult(trustedClients, newlyRevoked, propagateIfChanged: storeChanged);
                }

                server.MeshSync.SyncLocalDevicesIntoDirectory();
                var (_, currentMeshId, primaryMeshKey, _) = server.Mesh.GetIdentity();
                var meshMigrated = !string.Equals(requestedMeshId, currentMeshId, StringComparison.OrdinalIgnoreCase);
                var self = server.MeshSync.BuildSelfEntry();
                return TypedResults.Ok(new MeshGossipResponse(
                    MeshId: currentMeshId,
                    ServerDeviceId: server.Mesh.DeviceId,
                    ServerName: server.Settings.ServerName,
                    Directory: server.Mesh.GetDirectorySnapshot(self, serversOnly: !isServerCaller),
                    Revoked: server.Mesh.GetRevokedSnapshot(),
                    MeshKey: (!isServerCaller || meshMigrated) ? primaryMeshKey : null));
            })
            .WithName("meshGossip")
            .Produces(StatusCodes.Status403Forbidden)
            .WithSummary("Exchanges peer directory entries and revocation tombstones across the mesh.");

        group.MapGet("/events", (HttpContext context, CancellationToken cancellationToken) =>
                StreamMeshEventsAsync(server, context, cancellationToken))
            .ExcludeFromDescription();

        group.MapPost("/sync", async Task<Results<Ok<MeshMetadataState>, StatusCodeHttpResult>> (
                HttpContext context,
                CancellationToken cancellationToken) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);

                var sizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (sizeFeature is { IsReadOnly: false })
                    sizeFeature.MaxRequestBodySize = 64L * 1024 * 1024;

                using var syncScope = server.MeshSync.BeginPassiveSync(device, SyncTransferDirection.None, "database", "database");
                var request = await ReadJsonBodyAsync(context, ApiJsonContext.Default.MeshMetadataState, cancellationToken);
                if (request is null)
                    return TypedResults.StatusCode(StatusCodes.Status400BadRequest);

                server.MeshSync.MergeRemoteMetadataState(request);
                return TypedResults.Ok(server.MeshSync.BuildLocalMetadataState());
            })
            .WithName("meshSync")
            .Accepts<MeshMetadataState>("application/json")
            .WithSummary("Bidirectionally merges Favorites, People, Face detections, Content vectors, and Media metadata across peer servers in the mesh.");

        var syncGroup = group.MapGroup("/sync").ExcludeFromDescription();

        syncGroup.MapPost("/journal", async Task (HttpContext context, CancellationToken cancellationToken) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                if (!string.Equals(device.Role, "server", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                var sizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (sizeFeature is { IsReadOnly: false })
                    sizeFeature.MaxRequestBodySize = 32L * 1024 * 1024;

                using var syncScope = server.MeshSync.BeginPassiveSync(device, SyncTransferDirection.None, "database", "comparing");
                var request = await ReadJsonBodyAsync(context, ApiJsonContext.Default.MeshJournalSyncRequest, cancellationToken);
                if (request is null)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                var response = server.MeshSync.MergeAndBuildJournalSync(request);
                server.MeshSync.RefreshLocalMeshDbTables(force: true);
                await WriteJsonResponseAsync(context, response, ApiJsonContext.Default.MeshJournalSyncResponse, cancellationToken);
            });

        syncGroup.MapPost("/db/push", async Task (HttpContext context, CancellationToken cancellationToken) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                if (!string.Equals(device.Role, "server", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                var sizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (sizeFeature is { IsReadOnly: false })
                    sizeFeature.MaxRequestBodySize = 32L * 1024 * 1024;

                using var syncScope = server.MeshSync.BeginPassiveSync(device, SyncTransferDirection.Download, "database", "database");
                var request = await ReadJsonBodyAsync(context, ApiJsonContext.Default.MeshDbSyncBatchRequest, cancellationToken);
                if (request is null)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                var applied = server.MeshSync.MergeRemoteDbBatch(request);
                await WriteJsonResponseAsync(context, new MeshDbSyncBatchResponse(applied), ApiJsonContext.Default.MeshDbSyncBatchResponse, cancellationToken);
            });

        syncGroup.MapPost("/db/pull", async Task (HttpContext context, CancellationToken cancellationToken) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                if (!string.Equals(device.Role, "server", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                using var syncScope = server.MeshSync.BeginPassiveSync(device, SyncTransferDirection.Upload, "database", "database");
                var request = await ReadJsonBodyAsync(context, ApiJsonContext.Default.MeshDbSyncPullRequest, cancellationToken);
                if (request is null)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                server.MeshSync.RefreshLocalMeshDbTables(force: false);
                var response = server.MeshSync.BuildLocalDbPullPage(request);
                await WriteJsonResponseAsync(context, response, ApiJsonContext.Default.MeshDbSyncPullResponse, cancellationToken);
            });

        syncGroup.MapPost("/db/seeds", async Task (HttpContext context, CancellationToken cancellationToken) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                if (!string.Equals(device.Role, "server", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                using var syncScope = server.MeshSync.BeginPassiveSync(device, SyncTransferDirection.Upload, "database", "database");
                var request = await ReadJsonBodyAsync(context, ApiJsonContext.Default.MeshSeedFacesPullRequest, cancellationToken);
                if (request is null)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                server.MeshSync.RefreshLocalMeshDbTables(force: false);
                var response = server.MeshSync.BuildLocalSeedFacesResponse(request);
                await WriteJsonResponseAsync(context, response, ApiJsonContext.Default.MeshSeedFacesPullResponse, cancellationToken);
            });

        var rootGroup = group.MapGroup("/root").ExcludeFromDescription();

        rootGroup.MapGet("/config", Results<Ok<MeshRootSyncConfigResponse>, StatusCodeHttpResult> (HttpContext context) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);
                if (!string.Equals(device.Role, "server", StringComparison.OrdinalIgnoreCase))
                    return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
                return TypedResults.Ok(server.RootSync.GetConfig());
            });

        rootGroup.MapGet("/manifest", Results<Ok<MeshRootSyncManifestResponse>, ProblemHttpResult, StatusCodeHttpResult> (
                long? sinceRevision,
                bool? refresh,
                HttpContext context) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);
                if (!string.Equals(device.Role, "server", StringComparison.OrdinalIgnoreCase))
                    return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
                try
                {
                    using var syncScope = server.MeshSync.BeginPassiveSync(device, SyncTransferDirection.None, "root", "comparing");
                    return TypedResults.Ok(server.RootSync.GetManifest(sinceRevision, refresh ?? false));
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or SyncFolderMarkerMissingException or IOException or UnauthorizedAccessException)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
                }
            });

        rootGroup.MapPost("/upload", async Task<Results<Ok<SyncUploadResponse>, ProblemHttpResult, StatusCodeHttpResult>> (
                string path,
                long? lastModifiedMs,
                bool? overwrite,
                HttpContext context,
                CancellationToken cancellationToken) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);
                if (!string.Equals(device.Role, "server", StringComparison.OrdinalIgnoreCase))
                    return TypedResults.StatusCode(StatusCodes.Status403Forbidden);

                var sizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (sizeFeature is { IsReadOnly: false })
                    sizeFeature.MaxRequestBodySize = PhotoImporter.MaxUploadBytes;

                try
                {
                    using var syncScope = server.MeshSync.BeginPassiveSync(device, SyncTransferDirection.Download, "root", "root", path);
                    var result = await server.RootSync.SaveUploadAsync(path, context.Request.Body, lastModifiedMs, overwrite ?? false, device.Id, cancellationToken);
                    if (server.Library is { HasValidRoot: true } library)
                    {
                        var norm = result.FileName.Replace('/', '\\').Trim('\\');
                        var slash = norm.LastIndexOf('\\');
                        var relDir = slash > 0 ? norm[..slash] : "";
                        _ = library.ReconcileAsync([relDir], CancellationToken.None, honorPause: false);
                    }
                    return TypedResults.Ok(result);
                }
                catch (ExcludedPhoneDirectoryException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status403Forbidden);
                }
                catch (ArgumentException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
                }
                catch (NotSupportedException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
                }
                catch (Exception ex) when (ex is SyncConflictException or DirectoryNotFoundException or SyncFolderMarkerMissingException or IOException or UnauthorizedAccessException)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
                }
            });

        rootGroup.MapGet("/download", IResult (string path, HttpContext context) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);
                if (!string.Equals(device.Role, "server", StringComparison.OrdinalIgnoreCase))
                    return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
                try
                {
                    if (!server.RootSync.TryResolveDownload(path, out var fullPath, out _, out var lastModifiedMs))
                        return TypedResults.Problem("文件不存在。", statusCode: StatusCodes.Status404NotFound);
                    context.Response.Headers["X-JeekPhoto-LastModifiedMs"] = lastModifiedMs.ToString(CultureInfo.InvariantCulture);
                    context.Response.RegisterForDispose(server.MeshSync.BeginPassiveSync(device, SyncTransferDirection.Upload, "root", "root", path));
                    return TypedResults.PhysicalFile(fullPath, MediaTypes.ContentTypeOf(fullPath), enableRangeProcessing: true);
                }
                catch (ExcludedPhoneDirectoryException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status403Forbidden);
                }
                catch (ArgumentException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or SyncFolderMarkerMissingException or IOException or UnauthorizedAccessException)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
                }
            });

        rootGroup.MapPost("/delete", async Task<Results<Ok<SyncDeleteResponse>, ProblemHttpResult, StatusCodeHttpResult>> (
                MeshRootSyncDeleteRequest request,
                HttpContext context,
                CancellationToken cancellationToken) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);
                if (!string.Equals(device.Role, "server", StringComparison.OrdinalIgnoreCase))
                    return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
                try
                {
                    var result = await server.RootSync.DeleteFileAsync(request.Path, request.ExpectedSize, request.ExpectedLastModifiedMs, device.Id, cancellationToken);
                    if (result.Deleted && server.Library is { HasValidRoot: true } library)
                    {
                        var norm = request.Path.Replace('/', '\\').Trim('\\');
                        var slash = norm.LastIndexOf('\\');
                        var relDir = slash > 0 ? norm[..slash] : "";
                        _ = library.ReconcileAsync([relDir], CancellationToken.None, honorPause: false);
                    }
                    return TypedResults.Ok(result);
                }
                catch (ExcludedPhoneDirectoryException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status403Forbidden);
                }
                catch (ArgumentException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or SyncFolderMarkerMissingException or IOException or UnauthorizedAccessException)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
                }
            });

        rootGroup.MapPost("/conflict-rename", async Task<Results<Ok<SyncConflictRenameResponse>, ProblemHttpResult, StatusCodeHttpResult>> (
                MeshRootSyncConflictRenameRequest request,
                HttpContext context,
                CancellationToken cancellationToken) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);
                if (!string.Equals(device.Role, "server", StringComparison.OrdinalIgnoreCase))
                    return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
                try
                {
                    var result = await server.RootSync.RenameConflictAsync(request.Path, device.Id, cancellationToken);
                    return TypedResults.Ok(result);
                }
                catch (ExcludedPhoneDirectoryException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status403Forbidden);
                }
                catch (FileNotFoundException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status404NotFound);
                }
                catch (ArgumentException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or SyncFolderMarkerMissingException or IOException or UnauthorizedAccessException)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
                }
            });

        var phoneGroup = group.MapGroup("/phone").ExcludeFromDescription();

        phoneGroup.MapGet("/config", Results<Ok<MeshPhoneSyncConfigResponse>, StatusCodeHttpResult> (HttpContext context) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);
                if (!string.Equals(device.Role, "server", StringComparison.OrdinalIgnoreCase))
                    return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
                return TypedResults.Ok(server.MeshSync.GetLocalPhoneSyncConfig());
            });

        phoneGroup.MapGet("/manifest", Results<Ok<MeshPhoneSyncManifestResponse>, ProblemHttpResult, StatusCodeHttpResult> (
                string phoneDeviceId,
                SyncCategory category,
                long? sinceRevision,
                bool? refresh,
                HttpContext context) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);
                if (!string.Equals(device.Role, "server", StringComparison.OrdinalIgnoreCase))
                    return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
                if (!server.MeshSync.IsTrustedSyncPhone(phoneDeviceId))
                    return TypedResults.Problem("目标手机未授权或已被吊销。", statusCode: StatusCodes.Status403Forbidden);
                try
                {
                    using var syncScope = server.MeshSync.BeginPassiveSync(device, SyncTransferDirection.None, "phone", "comparing");
                    return TypedResults.Ok(server.Sync.GetManifestForDevice(phoneDeviceId, category, sinceRevision, refresh ?? false));
                }
                catch (ArgumentException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
                }
                catch (Exception ex) when (ex is PhoneSyncDisabledException or DirectoryNotFoundException or SyncFolderMarkerMissingException or IOException or UnauthorizedAccessException)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
                }
            });

        phoneGroup.MapPost("/upload", async Task<Results<Ok<SyncUploadResponse>, ProblemHttpResult, StatusCodeHttpResult>> (
                string phoneDeviceId,
                SyncCategory category,
                string fileName,
                long? lastModifiedMs,
                bool? overwrite,
                HttpContext context,
                CancellationToken cancellationToken) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);
                if (!string.Equals(device.Role, "server", StringComparison.OrdinalIgnoreCase))
                    return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
                if (!server.MeshSync.IsTrustedSyncPhone(phoneDeviceId))
                    return TypedResults.Problem("目标手机未授权或已被吊销。", statusCode: StatusCodes.Status403Forbidden);

                var sizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (sizeFeature is { IsReadOnly: false })
                    sizeFeature.MaxRequestBodySize = PhotoImporter.MaxUploadBytes;

                try
                {
                    using var syncScope = server.MeshSync.BeginPassiveSync(device, SyncTransferDirection.Download, "phone", "phone", fileName);
                    var result = await server.Sync.SaveUploadForDeviceAsync(
                        phoneDeviceId, category, fileName, context.Request.Body, lastModifiedMs, overwrite ?? false, device.Id, cancellationToken);
                    TriggerPhoneReconcileAndApply(server, phoneDeviceId, category);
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
            });

        phoneGroup.MapGet("/download", IResult (
                string phoneDeviceId,
                SyncCategory category,
                string fileName,
                HttpContext context) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);
                if (!string.Equals(device.Role, "server", StringComparison.OrdinalIgnoreCase))
                    return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
                if (!server.MeshSync.IsTrustedSyncPhone(phoneDeviceId))
                    return TypedResults.Problem("目标手机未授权或已被吊销。", statusCode: StatusCodes.Status403Forbidden);
                try
                {
                    if (!server.Sync.TryResolveDownloadForDevice(phoneDeviceId, category, fileName, out var fullPath, out _, out var lastModifiedMs))
                        return TypedResults.Problem("文件不存在。", statusCode: StatusCodes.Status404NotFound);
                    context.Response.Headers["X-JeekPhoto-LastModifiedMs"] = lastModifiedMs.ToString(CultureInfo.InvariantCulture);
                    context.Response.RegisterForDispose(server.MeshSync.BeginPassiveSync(device, SyncTransferDirection.Upload, "phone", "phone", fileName));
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
            });

        phoneGroup.MapPost("/delete", async Task<Results<Ok<SyncDeleteResponse>, ProblemHttpResult, StatusCodeHttpResult>> (
                MeshPhoneSyncDeleteRequest request,
                HttpContext context,
                CancellationToken cancellationToken) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);
                if (!string.Equals(device.Role, "server", StringComparison.OrdinalIgnoreCase))
                    return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
                if (!server.MeshSync.IsTrustedSyncPhone(request.PhoneDeviceId))
                    return TypedResults.Problem("目标手机未授权或已被吊销。", statusCode: StatusCodes.Status403Forbidden);
                try
                {
                    var result = await server.Sync.DeleteFileForDeviceAsync(
                        request.PhoneDeviceId, request.Category, request.FileName, request.ExpectedSize, request.ExpectedLastModifiedMs, device.Id, cancellationToken);
                    if (result.Deleted)
                        TriggerPhoneReconcileAndApply(server, request.PhoneDeviceId, request.Category);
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
            });

        phoneGroup.MapPost("/conflict-rename", async Task<Results<Ok<SyncConflictRenameResponse>, ProblemHttpResult, StatusCodeHttpResult>> (
                MeshPhoneSyncConflictRenameRequest request,
                HttpContext context,
                CancellationToken cancellationToken) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);
                if (!string.Equals(device.Role, "server", StringComparison.OrdinalIgnoreCase))
                    return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
                if (!server.MeshSync.IsTrustedSyncPhone(request.PhoneDeviceId))
                    return TypedResults.Problem("目标手机未授权或已被吊销。", statusCode: StatusCodes.Status403Forbidden);
                try
                {
                    var result = await server.Sync.RenameConflictForDeviceAsync(
                        request.PhoneDeviceId, request.Category, request.FileName, device.Id, cancellationToken);
                    TriggerPhoneReconcileAndApply(server, request.PhoneDeviceId, request.Category);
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
            });
    }

    private static void TriggerPhoneReconcileAndApply(PhotoServer server, string phoneDeviceId, SyncCategory category)
    {
        if (server.Sync.ResolveDirectory(phoneDeviceId, phoneDeviceId, category) is not { } dir)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await server.SyncedPhones.ReconcileDirectoryAsync(dir, CancellationToken.None);
                server.People?.ApplySyncedFaceRecords();
                server.Content?.ApplySyncedContentVectors();
            }
            catch
            {
                // Best effort; SyncedPhoneLibrary watcher also reconciles on change.
            }
        });
    }

    private static async Task<T?> ReadJsonBodyAsync<T>(
        HttpContext context,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
    {
        var encoding = context.Request.Headers.ContentEncoding.ToString();
        if (encoding.Contains("gzip", StringComparison.OrdinalIgnoreCase))
        {
            await using var gzip = new GZipStream(context.Request.Body, CompressionMode.Decompress, leaveOpen: true);
            return await JsonSerializer.DeserializeAsync(gzip, typeInfo, cancellationToken);
        }
        return await JsonSerializer.DeserializeAsync(context.Request.Body, typeInfo, cancellationToken);
    }

    private static async Task WriteJsonResponseAsync<T>(
        HttpContext context,
        T value,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json; charset=utf-8";
        var acceptEncoding = context.Request.Headers.AcceptEncoding.ToString();
        if (acceptEncoding.Contains("gzip", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Headers.ContentEncoding = "gzip";
            context.Response.Headers.Append("Vary", "Accept-Encoding");
            await using var gzip = new GZipStream(context.Response.Body, CompressionLevel.Fastest, leaveOpen: true);
            await JsonSerializer.SerializeAsync(gzip, value, typeInfo, cancellationToken);
            await gzip.FlushAsync(cancellationToken);
            return;
        }
        await JsonSerializer.SerializeAsync(context.Response.Body, value, typeInfo, cancellationToken);
    }

    private static async Task StreamMeshEventsAsync(PhotoServer server, HttpContext context, CancellationToken cancellationToken)
    {
        if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        context.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers["X-Accel-Buffering"] = "no";

        var channel = Channel.CreateBounded<bool>(new BoundedChannelOptions(8)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        using var deviceClosed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var isRevoked = 0;

        void NotifyUpdate() => channel.Writer.TryWrite(true);

        void OnDevicesChanged()
        {
            if (string.Equals(device.Id, "ephemeral", StringComparison.Ordinal))
                return;
            var exists = server.Devices.List().Any(d => string.Equals(d.Id, device.Id, StringComparison.Ordinal));
            if (!exists || server.Mesh.IsRevoked(device.Id))
            {
                Interlocked.Exchange(ref isRevoked, 1);
                channel.Writer.TryWrite(false);
            }
        }

        server.Mesh.Changed += NotifyUpdate;
        server.SettingsChanged += NotifyUpdate;
        server.Devices.Changed += OnDevicesChanged;
        try
        {
            var lastPayload = SerializeMeshSnapshot(server);
            await context.Response.WriteAsync($"event: mesh\ndata: {lastPayload}\n\n", deviceClosed.Token);
            await context.Response.Body.FlushAsync(deviceClosed.Token);

            while (!deviceClosed.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(deviceClosed.Token);
                heartbeat.CancelAfter(TimeSpan.FromSeconds(60));
                try
                {
                    var keepAlive = await channel.Reader.ReadAsync(heartbeat.Token);
                    if (!keepAlive || Volatile.Read(ref isRevoked) != 0)
                    {
                        var revokedPayload = new JsonObject
                        {
                            ["deviceId"] = device.Id,
                            ["revoked"] = SerializeRevokedArray(server.Mesh.GetRevokedSnapshot()),
                        }.ToJsonString();
                        await context.Response.WriteAsync($"event: revoked\ndata: {revokedPayload}\n\n", deviceClosed.Token);
                        await context.Response.Body.FlushAsync(deviceClosed.Token);
                        return;
                    }

                    var nextPayload = SerializeMeshSnapshot(server);
                    if (!string.Equals(nextPayload, lastPayload, StringComparison.Ordinal))
                    {
                        lastPayload = nextPayload;
                        await context.Response.WriteAsync($"event: mesh\ndata: {nextPayload}\n\n", deviceClosed.Token);
                        await context.Response.Body.FlushAsync(deviceClosed.Token);
                    }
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
            // Normal client disconnect or server shutdown.
        }
        finally
        {
            server.Mesh.Changed -= NotifyUpdate;
            server.SettingsChanged -= NotifyUpdate;
            server.Devices.Changed -= OnDevicesChanged;
        }
    }

    private static string SerializeMeshSnapshot(PhotoServer server)
    {
        var self = server.MeshSync.BuildSelfEntry();
        var directory = server.Mesh.GetDirectorySnapshot(self, serversOnly: true);
        var dirArray = new JsonArray();
        foreach (var peer in directory)
        {
            var lanArray = new JsonArray();
            foreach (var h in peer.LanHosts)
                lanArray.Add((JsonNode)JsonValue.Create(h)!);
            dirArray.Add((JsonNode)new JsonObject
            {
                ["deviceId"] = peer.DeviceId,
                ["name"] = peer.Name,
                ["platform"] = peer.Platform,
                ["role"] = peer.Role,
                ["fingerprint"] = peer.Fingerprint,
                ["lanHosts"] = lanArray,
                ["publicHost"] = peer.PublicHost,
                ["updatedAtMs"] = peer.UpdatedAtMs,
                ["introducedBy"] = peer.IntroducedBy,
            });
        }

        return new JsonObject
        {
            ["meshId"] = server.Mesh.MeshId,
            ["serverDeviceId"] = server.Mesh.DeviceId,
            ["serverName"] = server.Settings.ServerName,
            ["directory"] = dirArray,
            ["revoked"] = SerializeRevokedArray(server.Mesh.GetRevokedSnapshot()),
        }.ToJsonString();
    }

    private static JsonArray SerializeRevokedArray(IReadOnlyList<MeshRevocationDto> revoked)
    {
        var arr = new JsonArray();
        foreach (var r in revoked)
        {
            arr.Add((JsonNode)new JsonObject
            {
                ["deviceId"] = r.DeviceId,
                ["revokedAtMs"] = r.RevokedAtMs,
            });
        }
        return arr;
    }

    private static string Address(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address is { IsIPv4MappedToIPv6: true })
            address = address.MapToIPv4();
        return address?.ToString() ?? "";
    }
}
