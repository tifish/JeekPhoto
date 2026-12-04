using JeekPhoto.Core.Security;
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
                if (server.Pairing.Redeem(request.Code ?? "", request.DeviceName ?? "") is not { } paired)
                {
                    server.Guard.PairingFailed(Address(context));
                    return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
                }

                var addresses = server.GetAddresses();
                return TypedResults.Ok(new PairResponse(
                    paired.Device.Id,
                    paired.Token,
                    server.Settings.ServerName,
                    addresses.LanHosts,
                    addresses.PublicHost));
            })
            .WithName("pair").WithTags("Pairing")
            .Produces(StatusCodes.Status403Forbidden)
            .WithSummary("Exchanges the one-time code from the pairing QR code for this phone's own token.");
    }

    /// <summary>
    /// Everything except pairing and the download page needs "Authorization: Bearer &lt;token&gt;". Failures get a bare
    /// 401 and count towards a temporary ban of the address.
    /// </summary>
    public static void UseTokenCheck(WebApplication web, PhotoServer server)
    {
        web.Use(async (context, next) =>
        {
            var address = Address(context);
            if (server.Guard.IsBanned(address))
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                return;
            }

            var path = context.Request.Path;
            // The download page checks its own access (home network or a temporary link).
            if (path.StartsWithSegments(PairPath) || path.StartsWithSegments("/openapi") || DownloadPageApi.IsPagePath(path))
            {
                await next(context);
                return;
            }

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
