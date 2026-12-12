using JeekPhoto.Core.Security;
using JeekTools.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace JeekPhoto.Core.Api;

/// <summary>Pairing and the token check in front of every other endpoint.</summary>
internal static class PairingApi
{
    public const string PairPath = "/api/v1/pair";
    private const string DeviceContextKey = "JeekPhoto.AuthenticatedDevice";

    public static PairedDevice? GetAuthenticatedDevice(HttpContext context) =>
        context.Items.TryGetValue(DeviceContextKey, out var value) ? value as PairedDevice : null;

    public static void Map(IEndpointRouteBuilder app, PhotoServer server)
    {
        app.MapPost(PairPath, Results<Ok<PairResponse>, StatusCodeHttpResult> (PairRequest request, HttpContext context) =>
            {
                var role = request.Role is "server" or "phone" or "viewer" ? request.Role : "phone";
                if (server.Pairing.Redeem(request.Code ?? "", request.DeviceName ?? "", request.DeviceId, role) is not { } paired)
                {
                    server.Guard.PairingFailed(Address(context));
                    return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
                }

                // Clear any prior revocation tombstone since the user just explicitly re-paired this device.
                server.Mesh.ClearRevocation(paired.Device.Id);

                // If another server pairs inbound carrying its own mesh key, accept it so its existing peers stay authorized.
                if (!string.IsNullOrEmpty(request.MeshKey))
                    server.Mesh.MergeMeshKey(request.MeshId, request.MeshKey, adoptAsPrimary: false);

                var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (role == "server" && MeshTrust.IsValidHex64(request.Fingerprint))
                {
                    var peerDto = new MeshPeerDto(
                        DeviceId: paired.Device.Id,
                        Name: paired.Device.Name,
                        Platform: request.Platform ?? "windows",
                        Role: "server",
                        Fingerprint: request.Fingerprint!.ToUpperInvariant(),
                        LanHosts: request.LanHosts ?? [],
                        PublicHost: request.PublicHost,
                        UpdatedAtMs: nowMs);
                    server.Mesh.UpsertDirectPeer(peerDto, token: null, defaultSyncEnabled: true);
                }
                else
                {
                    server.Mesh.UpsertDirectoryEntry(new MeshPeerDto(
                        DeviceId: paired.Device.Id,
                        Name: paired.Device.Name,
                        Platform: request.Platform ?? (role == "phone" ? "android" : "windows"),
                        Role: role,
                        Fingerprint: request.Fingerprint ?? "",
                        LanHosts: request.LanHosts ?? [],
                        PublicHost: request.PublicHost,
                        UpdatedAtMs: nowMs));
                }

                if (request.MeshDirectory is not null || request.MeshRevoked is not null)
                {
                    var (_, newlyRevoked) = server.Mesh.MergeGossip(request.MeshDirectory, request.MeshRevoked, paired.Device.Name);
                    server.MeshSync.ApplyRemoteRevocations(newlyRevoked);
                }

                var addresses = server.GetAddresses();
                var (serverDeviceId, meshId, meshKey, _) = server.Mesh.GetIdentity();
                var self = server.MeshSync.BuildSelfEntry();
                return TypedResults.Ok(new PairResponse(
                    paired.Device.Id,
                    paired.Token,
                    server.Settings.ServerName,
                    addresses.LanHosts,
                    addresses.PublicHost,
                    ServerDeviceId: serverDeviceId,
                    MeshId: meshId,
                    MeshKey: meshKey,
                    MeshDirectory: server.Mesh.GetDirectorySnapshot(self),
                    MeshRevoked: server.Mesh.GetRevokedSnapshot()));
            })
            .WithName("pair").WithTags("Pairing")
            .Produces(StatusCodes.Status403Forbidden)
            .WithSummary("Exchanges the one-time code from the pairing QR code for this device's token and shared mesh credentials.");
    }

    /// <summary>
    /// Everything except pairing and the download page needs "Authorization: Bearer &lt;token&gt;". Failures get a bare
    /// 401 and count towards a temporary ban of the address.
    /// </summary>
    public static void UseTokenCheck(WebApplication web, PhotoServer server, bool exposeOpenApi = false)
    {
        web.Use(async (context, next) =>
        {
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";

            var address = Address(context);
            var path = context.Request.Path;
            var isPublicOrPage = path.Equals(PairPath, StringComparison.OrdinalIgnoreCase)
                || MeshApi.IsPublicMeshPath(path)
                || (exposeOpenApi && path.StartsWithSegments("/openapi"))
                || DownloadPageApi.IsPagePath(path);

            // Already-paired devices presenting a valid 256-bit Bearer token are never locked out
            // by unauthenticated scanner noise sharing a NAT/proxy IP.
            if (!isPublicOrPage)
            {
                var header = context.Request.Headers.Authorization.ToString();
                if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    && server.Devices.Authenticate(header[7..].Trim(), address) is { } device)
                {
                    context.Items[DeviceContextKey] = device;
                    if (device.Id != "ephemeral")
                        server.MarkPhoneRequest();
                    await next(context);
                    return;
                }
            }

            if (server.Guard.IsBanned(address))
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                return;
            }

            // The download page checks its own access (direct home network or a temporary link).
            if (isPublicOrPage)
            {
                await next(context);
                return;
            }

            server.Guard.Unauthorized(address);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        });
    }

    private static string Address(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address is { IsIPv4MappedToIPv6: true })
            address = address.MapToIPv4();
        return address?.ToString() ?? "";
    }
}
