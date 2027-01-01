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
    public const string LanPairStartPath = "/api/v1/pair/lan/request";
    public const string LanPairStatusPath = "/api/v1/pair/lan/status";
    public const string LanPairCancelPath = "/api/v1/pair/lan/cancel";
    private const string DeviceContextKey = "JeekPhoto.AuthenticatedDevice";

    public static bool IsPublicLanPairPath(PathString path) =>
        path.Equals(LanPairStartPath, StringComparison.OrdinalIgnoreCase)
        || path.Equals(LanPairStatusPath, StringComparison.OrdinalIgnoreCase)
        || path.Equals(LanPairCancelPath, StringComparison.OrdinalIgnoreCase);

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

                if (!paired.Device.IsEphemeral)
                {
                    // Clear any prior revocation tombstone since the user just explicitly re-paired this device.
                    var priorRevokedAt = server.Mesh.ClearRevocation(paired.Device.Id);

                    // If another server pairs inbound carrying its own mesh key, accept it so its existing peers stay authorized.
                    if (role == "server" && !string.IsNullOrEmpty(request.MeshKey))
                        server.Mesh.MergeMeshKey(request.MeshId, request.MeshKey, adoptAsPrimary: false);

                    var nowMs = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), priorRevokedAt + 1);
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
                        server.Mesh.UpsertDirectPeer(peerDto, token: null);
                    }
                    else
                    {
                        server.Mesh.UpsertDirectoryEntry(new MeshPeerDto(
                            DeviceId: paired.Device.Id,
                            Name: paired.Device.Name,
                            Platform: request.Platform ?? (role == "phone" ? "android" : "windows"),
                            Role: role,
                            Fingerprint: "",
                            LanHosts: [],
                            PublicHost: null,
                            UpdatedAtMs: nowMs,
                            IntroducedBy: server.Settings.ServerName));
                    }

                    if (role == "server" && (request.MeshDirectory is not null || request.MeshRevoked is not null))
                    {
                        var (_, trustedClients, newlyRevoked, _) = server.Mesh.MergeGossip(request.MeshDirectory, request.MeshRevoked, paired.Device.Name);
                        server.MeshSync.ApplyMergedDirectoryResult(trustedClients, newlyRevoked, propagateIfChanged: true);
                    }
                    else
                    {
                        server.MeshSync.ScheduleBackgroundGossip();
                    }
                }

                return TypedResults.Ok(BuildPairResponse(server, paired.Device, paired.Token));
            })
            .WithName("pair").WithTags("Pairing")
            .Produces(StatusCodes.Status403Forbidden)
            .WithSummary("Exchanges the one-time code from the pairing QR code for this device's token and shared mesh credentials.");

        app.MapPost(LanPairStartPath, Results<Ok<LanPairStartResponse>, StatusCodeHttpResult> (LanPairStartRequest request, HttpContext context) =>
            {
                if (!IsLocalRequest(context))
                {
                    server.Guard.Unauthorized(Address(context));
                    return TypedResults.StatusCode(StatusCodes.Status404NotFound);
                }

                var outcome = server.LanPairing.StartSession(
                    request.DeviceName ?? "",
                    request.DeviceId,
                    request.Platform,
                    request.Role,
                    Address(context));
                if (outcome.Session is null || outcome.PollSecret is null)
                {
                    var code = outcome.ErrorStatusCode > 0 ? outcome.ErrorStatusCode : StatusCodes.Status429TooManyRequests;
                    return TypedResults.StatusCode(code);
                }

                return TypedResults.Ok(new LanPairStartResponse(
                    outcome.Session.SessionId,
                    outcome.PollSecret,
                    outcome.Session.Code,
                    server.Settings.ServerName,
                    outcome.Session.ExpiresAt));
            })
            .WithName("startLanPair").WithTags("Pairing")
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status429TooManyRequests)
            .WithSummary("Starts a LAN 2-digit confirmation pairing request and displays a 3-choice prompt on the desktop.");

        app.MapPost(LanPairStatusPath, async Task<Results<Ok<LanPairStatusResponse>, StatusCodeHttpResult>> (LanPairStatusRequest request, HttpContext context, CancellationToken ct) =>
            {
                if (!IsLocalRequest(context))
                {
                    server.Guard.Unauthorized(Address(context));
                    return TypedResults.StatusCode(StatusCodes.Status404NotFound);
                }

                var poll = await server.LanPairing.WaitStatusAsync(
                    request.SessionId ?? "",
                    request.PollSecret ?? "",
                    TimeSpan.FromSeconds(3),
                    ct);
                if (poll is null)
                    return TypedResults.StatusCode(StatusCodes.Status404NotFound);

                return TypedResults.Ok(new LanPairStatusResponse(
                    poll.Status,
                    poll.Reason,
                    poll.ExpiresAt,
                    poll.Pairing));
            })
            .WithName("pollLanPair").WithTags("Pairing")
            .Produces(StatusCodes.Status404NotFound)
            .WithSummary("Long-polls the status of a LAN 2-digit confirmation pairing session and returns the device token once approved.");

        app.MapPost(LanPairCancelPath, Results<NoContent, StatusCodeHttpResult> (LanPairCancelRequest request, HttpContext context) =>
            {
                if (!IsLocalRequest(context))
                {
                    server.Guard.Unauthorized(Address(context));
                    return TypedResults.StatusCode(StatusCodes.Status404NotFound);
                }

                server.LanPairing.Cancel(request.SessionId ?? "", request.PollSecret ?? "");
                return TypedResults.NoContent();
            })
            .WithName("cancelLanPair").WithTags("Pairing")
            .Produces(StatusCodes.Status404NotFound)
            .WithSummary("Cancels an active LAN 2-digit confirmation pairing session.");
    }

    internal static (PairedDevice Device, PairResponse Response) AuthorizeLanDevice(
        PhotoServer server,
        LanPairingSessionSnapshot session)
    {
        var (device, token) = server.Devices.AddOrAuthorize(
            session.RequestedDeviceId,
            session.DeviceName,
            source: "direct",
            role: session.Role);

        var priorRevokedAt = server.Mesh.ClearRevocation(device.Id);
        var nowMs = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), priorRevokedAt + 1);
        server.Mesh.UpsertDirectoryEntry(new MeshPeerDto(
            DeviceId: device.Id,
            Name: device.Name,
            Platform: session.Platform,
            Role: session.Role,
            Fingerprint: "",
            LanHosts: [],
            PublicHost: null,
            UpdatedAtMs: nowMs,
            IntroducedBy: server.Settings.ServerName));
        server.MeshSync.ScheduleBackgroundGossip();

        return (device, BuildPairResponse(server, device, token));
    }

    private static PairResponse BuildPairResponse(PhotoServer server, PairedDevice device, string token)
    {
        server.MeshSync.SyncLocalDevicesIntoDirectory();
        var addresses = server.GetAddresses();
        var (serverDeviceId, meshId, meshKey, _) = server.Mesh.GetIdentity();
        var self = server.MeshSync.BuildSelfEntry();
        var isServerCaller = string.Equals(device.Role, "server", StringComparison.OrdinalIgnoreCase);
        return new PairResponse(
            device.Id,
            token,
            server.Settings.ServerName,
            addresses.LanHosts,
            addresses.PublicHost,
            ServerDeviceId: serverDeviceId,
            MeshId: meshId,
            MeshKey: meshKey,
            MeshDirectory: server.Mesh.GetDirectorySnapshot(self, serversOnly: !isServerCaller),
            MeshRevoked: server.Mesh.GetRevokedSnapshot());
    }

    private static bool IsLocalRequest(HttpContext context) =>
        !ProxyProtocolV2.IsProxied(context) && DownloadLinks.IsLocal(context.Connection.RemoteIpAddress);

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
                || IsPublicLanPairPath(path)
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
                    var trackRequest = !IsLongLivedEventStream(path);
                    if (trackRequest)
                        server.BeginApiRequest();
                    try
                    {
                        await next(context);
                    }
                    finally
                    {
                        if (trackRequest)
                            server.EndApiRequest();
                    }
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

    private static bool IsLongLivedEventStream(PathString path) =>
        path.Value is { Length: > 0 } value
        && value.EndsWith("/events", StringComparison.OrdinalIgnoreCase);

    private static string Address(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address is { IsIPv4MappedToIPv6: true })
            address = address.MapToIPv4();
        return address?.ToString() ?? "";
    }
}
