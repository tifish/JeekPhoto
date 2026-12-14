using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace JeekPhoto.Core.Api;

/// <summary>Browse endpoints for phone photos and screenshots synced to this PC.</summary>
internal static class PhonePhotosApi
{
    public static void Map(IEndpointRouteBuilder app, PhotoServer server)
    {
        var group = app.MapGroup("/api/v1/phone-photos").WithTags("PhonePhotos");
        var service = server.Api;

        group.MapGet("", () => TypedResults.Ok(service.GetPhonePhotoSources()))
            .WithName("getPhonePhotoSources")
            .WithSummary("Lists phones whose synced photos/screenshots directories are configured on this PC, with counts and status.");

        group.MapGet("/{deviceId}/days", Results<Ok<PhonePhotoDaysResponse>, NotFound> (string deviceId, SyncCategory category) =>
                service.GetPhonePhotoDays(deviceId, category) is { } result ? TypedResults.Ok(result) : TypedResults.NotFound())
            .WithName("getPhonePhotoDays")
            .WithSummary("Item count per day (newest first) for one synced phone category.");

        group.MapGet("/{deviceId}/media", Results<Ok<MediaListResponse>, BadRequest, NotFound> (string deviceId, SyncCategory category, string? month) =>
            {
                if (month is not null)
                {
                    if (!IsMonth(month))
                        return TypedResults.BadRequest();
                    return service.GetPhonePhotoMonthMedia(deviceId, category, month) is { } items
                        ? TypedResults.Ok(new MediaListResponse(items))
                        : TypedResults.NotFound();
                }

                return service.GetPhonePhotoAllMedia(deviceId, category) is { } all
                    ? TypedResults.Ok(new MediaListResponse(all))
                    : TypedResults.NotFound();
            })
            .WithName("getPhonePhotoMedia")
            .WithSummary("Items of one synced phone category, optionally limited to one month (yyyy-MM), newest first.");

        group.MapPost("/refresh", async (CancellationToken ct) =>
            {
                await service.RefreshPhonePhotosAsync(ct);
                return TypedResults.Ok(service.GetPhonePhotoSources());
            })
            .WithName("refreshPhonePhotos")
            .WithSummary("Reconciles all configured synced phone directories and returns updated sources.");
    }

    private static bool IsMonth(string value) =>
        value.Length == 7 && DateOnly.TryParseExact(value + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
}
