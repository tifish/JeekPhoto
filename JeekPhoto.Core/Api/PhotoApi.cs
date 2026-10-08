using JeekPhoto.Core.Library;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace JeekPhoto.Core.Api;

/// <summary>Browse endpoints: folders, timeline, media details and search.</summary>
internal static class PhotoApi
{
    public static void Map(IEndpointRouteBuilder app, PhotoServer server)
    {
        var api = app.MapGroup("/api/v1");

        api.MapGet("/status", () => TypedResults.Ok(server.GetStatus()))
            .WithName("getStatus").WithTags("Server");

        var folders = api.MapGroup("/folders").WithTags("Folders");
        folders.MapGet("/{id:long}", Results<Ok<FolderDetail>, NotFound> (long id) =>
                Library(server)?.GetFolder(id) is { } folder ? TypedResults.Ok(folder) : TypedResults.NotFound())
            .WithName("getFolder")
            .WithSummary("A folder with its non-empty subfolders and breadcrumb; id 0 is the library root.");
        folders.MapGet("/{id:long}/media", Results<Ok<MediaListResponse>, NotFound> (long id, bool? recursive) =>
                Library(server)?.GetFolderMedia(id, recursive ?? false) is { } items ? TypedResults.Ok(new MediaListResponse(items)) : TypedResults.NotFound())
            .WithName("getFolderMedia")
            .WithSummary("Items in a folder, in shooting order; recursive=true includes all subfolders.");

        var timeline = api.MapGroup("/timeline").WithTags("Timeline");
        timeline.MapGet("/months", () => TypedResults.Ok(new MonthListResponse(Library(server)?.GetMonths() ?? [])))
            .WithName("getMonths")
            .WithSummary("Item count per month, newest first.");
        timeline.MapGet("/days", () => TypedResults.Ok(new DayListResponse(Library(server)?.GetDays() ?? [])))
            .WithName("getDays")
            .WithSummary("Item count per day, newest first; the timeline is laid out from it and filled month by month.");
        timeline.MapGet("/months/{month}", Results<Ok<MediaListResponse>, BadRequest> (string month) =>
                IsMonth(month)
                    ? TypedResults.Ok(new MediaListResponse(Library(server)?.GetMonthMedia(month) ?? []))
                    : TypedResults.BadRequest())
            .WithName("getMonthMedia")
            .WithSummary("Items of one month (yyyy-MM), newest first.");

        api.MapGet("/media/{id:long}", Results<Ok<MediaDetail>, NotFound> (long id) =>
                Library(server)?.GetMediaDetail(id) is { } detail ? TypedResults.Ok(detail) : TypedResults.NotFound())
            .WithName("getMedia").WithTags("Media")
            .WithSummary("Details and camera data of one item.");

        api.MapPost("/media/lookup", (MediaLookupRequest request) =>
                TypedResults.Ok(new MediaListResponse(Library(server)?.GetMediaItems(request.Ids) ?? [])))
            .WithName("lookupMedia").WithTags("Media")
            .WithSummary("Current state (version, render count) of the given items, so phones can refresh downloaded copies; " +
                         "items that no longer exist are left out.");

        api.MapGet("/search", (string q) => TypedResults.Ok(Library(server)?.Search(q) ?? new SearchResult([], [], 0)))
            .WithName("search").WithTags("Search")
            .WithSummary("Text search over folder titles and paths, file names, dates and cameras.");
    }

    private static PhotoLibrary? Library(PhotoServer server) => server.Library;

    private static bool IsMonth(string month) =>
        month.Length == 7 && month[4] == '-' && int.TryParse(month[..4], out _) && int.TryParse(month[5..], out var m) && m is >= 1 and <= 12;
}
