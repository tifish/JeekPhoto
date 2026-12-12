using JeekPhoto.Core.Sync;
using JeekTools.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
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

                var (_, meshId, _, acceptedKeys) = server.Mesh.GetIdentity();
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
                    introducedBy: "mesh",
                    defaultSyncEnabled: false);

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
                    server.Mesh.MergeGossip([peerDto], null, "mesh");
                }
                else
                {
                    server.Mesh.UpsertDirectoryEntry(new MeshPeerDto(
                        DeviceId: deviceId,
                        Name: device.Name,
                        Platform: request.Platform ?? (role == "phone" ? "android" : "windows"),
                        Role: role,
                        Fingerprint: request.Fingerprint ?? "",
                        LanHosts: request.LanHosts ?? [],
                        PublicHost: request.PublicHost,
                        UpdatedAtMs: nowMs,
                        IntroducedBy: "mesh"));
                }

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
                    MeshDirectory: server.Mesh.GetDirectorySnapshot(self),
                    MeshRevoked: server.Mesh.GetRevokedSnapshot()));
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

                if (!string.Equals(request.MeshId?.Trim(), server.Mesh.MeshId, StringComparison.OrdinalIgnoreCase))
                    return TypedResults.StatusCode(StatusCodes.Status403Forbidden);

                var introducer = string.IsNullOrWhiteSpace(request.SenderName) ? device.Name : request.SenderName.Trim();
                var (_, newlyRevoked) = server.Mesh.MergeGossip(request.Directory, request.Revoked, introducer);
                server.MeshSync.ApplyRemoteRevocations(newlyRevoked);

                var self = server.MeshSync.BuildSelfEntry();
                return TypedResults.Ok(new MeshGossipResponse(
                    MeshId: server.Mesh.MeshId,
                    ServerDeviceId: server.Mesh.DeviceId,
                    ServerName: server.Settings.ServerName,
                    Directory: server.Mesh.GetDirectorySnapshot(self),
                    Revoked: server.Mesh.GetRevokedSnapshot()));
            })
            .WithName("meshGossip")
            .Produces(StatusCodes.Status403Forbidden)
            .WithSummary("Exchanges peer directory entries and revocation tombstones across the mesh.");

        group.MapPost("/sync", Results<Ok<MeshMetadataState>, StatusCodeHttpResult> (
                MeshMetadataState request,
                HttpContext context) =>
            {
                if (PairingApi.GetAuthenticatedDevice(context) is not { } _)
                    return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);

                server.MeshSync.MergeRemoteMetadataState(request);
                return TypedResults.Ok(server.MeshSync.BuildLocalMetadataState());
            })
            .WithName("meshSync")
            .WithSummary("Bidirectionally merges Favorites and People LWW metadata across peer servers in the mesh.");
    }

    private static string Address(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address is { IsIPv4MappedToIPv6: true })
            address = address.MapToIPv4();
        return address?.ToString() ?? "";
    }
}
