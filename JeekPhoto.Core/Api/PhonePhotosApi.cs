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

        group.MapGet("/organize-config", () => TypedResults.Ok(service.GetPhoneOrganizeConfig()))
            .WithName("getPhoneOrganizeConfig")
            .WithSummary("Gets the default target directory inside the photo library used when organizing synced phone photos.");

        group.MapPut("/organize-config", Results<Ok<PhoneOrganizeConfigResponse>, ProblemHttpResult> (UpdatePhoneOrganizeConfigRequest request) =>
            {
                try
                {
                    return TypedResults.Ok(service.UpdatePhoneOrganizeConfig(request.DefaultDirectory));
                }
                catch (ArgumentException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
                }
            })
            .WithName("updatePhoneOrganizeConfig")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .WithSummary("Sets or clears the default target directory inside the photo library for organizing synced phone photos.");

        group.MapPost("/organize", (OrganizePhonePhotosRequest request, CancellationToken ct) =>
                OrganizeAsync(service, request, ct))
            .WithName("organizePhonePhotos")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Organizes synced phone photos into the configured default library directory while migrating cached images and AI recognition data in place.");
    }

    private static async Task<Results<Ok<OrganizePhonePhotosResponse>, NotFound, ProblemHttpResult>> OrganizeAsync(
        PhotoService service,
        OrganizePhonePhotosRequest request,
        CancellationToken ct)
    {
        if (request.Ids is null || request.Ids.Count == 0)
            return TypedResults.Problem("请选择要整理的手机照片。", statusCode: StatusCodes.Status400BadRequest);
        try
        {
            return await service.OrganizePhonePhotosAsync(request.Ids, ct) is { } result
                ? TypedResults.Ok(result)
                : TypedResults.NotFound();
        }
        catch (InvalidOperationException ex)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
        catch (ArgumentException ex)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static bool IsMonth(string value) =>
        value.Length == 7 && DateOnly.TryParseExact(value + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
}
