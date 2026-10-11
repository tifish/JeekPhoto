using JeekPhoto.Core.Library;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace JeekPhoto.Core.Api;

/// <summary>Browse endpoints: folders, timeline, media details and search; and rotating a photo.</summary>
internal static class PhotoApi
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(PhotoApi));

    public static void Map(IEndpointRouteBuilder app, PhotoServer server)
    {
        var api = app.MapGroup("/api/v1");

        api.MapGet("/status", () => TypedResults.Ok(server.GetStatus()))
            .WithName("getStatus").WithTags("Server");

        var folders = api.MapGroup("/folders").WithTags("Folders");
        folders.MapGet("/{id:long}", Results<Ok<FolderDetail>, NotFound> (long id, bool? favorites) =>
                Library(server)?.GetFolder(id, favorites ?? false) is { } folder ? TypedResults.Ok(folder) : TypedResults.NotFound())
            .WithName("getFolder")
            .WithSummary("A folder with its non-empty subfolders and breadcrumb; id 0 is the library root. " +
                         "favorites=true counts only favorites and leaves out subfolders without any.");
        folders.MapGet("/{id:long}/media", Results<Ok<MediaListResponse>, NotFound> (long id, bool? recursive, bool? favorites) =>
                Library(server)?.GetFolderMedia(id, recursive ?? false, favorites ?? false) is { } items ? TypedResults.Ok(new MediaListResponse(items)) : TypedResults.NotFound())
            .WithName("getFolderMedia")
            .WithSummary("Items in a folder, in shooting order; recursive=true includes all subfolders, favorites=true only favorites.");

        var timeline = api.MapGroup("/timeline").WithTags("Timeline");
        timeline.MapGet("/months", (bool? favorites) => TypedResults.Ok(new MonthListResponse(Library(server)?.GetMonths(favorites ?? false) ?? [])))
            .WithName("getMonths")
            .WithSummary("Item count per month, newest first; favorites=true counts only favorites.");
        timeline.MapGet("/days", (bool? favorites) => TypedResults.Ok(new DayListResponse(Library(server)?.GetDays(favorites ?? false) ?? [])))
            .WithName("getDays")
            .WithSummary("Item count per day, newest first; the timeline is laid out from it and filled month by month. " +
                         "favorites=true counts only favorites.");
        timeline.MapGet("/months/{month}", Results<Ok<MediaListResponse>, BadRequest> (string month, bool? favorites) =>
                IsMonth(month)
                    ? TypedResults.Ok(new MediaListResponse(Library(server)?.GetMonthMedia(month, favorites ?? false) ?? []))
                    : TypedResults.BadRequest())
            .WithName("getMonthMedia")
            .WithSummary("Items of one month (yyyy-MM), newest first; favorites=true only favorites.");

        api.MapGet("/media/{id:long}", Results<Ok<MediaDetail>, NotFound> (long id) =>
                Library(server)?.GetMediaDetail(id) is { } detail ? TypedResults.Ok(detail) : TypedResults.NotFound())
            .WithName("getMedia").WithTags("Media")
            .WithSummary("Details and camera data of one item.");

        api.MapPost("/media/lookup", (MediaLookupRequest request) =>
                TypedResults.Ok(new MediaListResponse(Library(server)?.GetMediaItems(request.Ids) ?? [])))
            .WithName("lookupMedia").WithTags("Media")
            .WithSummary("Current state (version, render count) of the given items, so phones can refresh downloaded copies; " +
                         "items that no longer exist are left out.");

        api.MapPost("/media/{id:long}/rotate", (long id, RotateRequest request) => RotateAsync(server, id, request))
            .WithName("rotateMedia").WithTags("Media")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithSummary("Rotates a photo losslessly (JPEG, RAW and HEIC: the orientation is rewritten, the file keeps its time). " +
                         "Returns the item with its new version and size; 422 when the format cannot be rotated, " +
                         "409 when the file could not be changed.");

        api.MapPost("/media/{id:long}/favorite", Results<Ok<MediaItem>, NotFound> (long id, FavoriteRequest request) =>
                Library(server)?.SetFavorite(id, request.Favorite) is { } item ? TypedResults.Ok(item) : TypedResults.NotFound())
            .WithName("setFavorite").WithTags("Media")
            .WithSummary("Marks or unmarks an item as a favorite, for every phone. Returns the item.");

        api.MapGet("/search", (string q) => TypedResults.Ok(Search(server, q)))
            .WithName("search").WithTags("Search")
            .WithSummary("Text search over folder titles and paths, file names, dates and cameras; and content search: " +
                         "items whose picture matches the words (date terms narrow it down by shooting date).");
    }

    private static SearchResult Search(PhotoServer server, string query)
    {
        if (server.Library is not { } library)
            return new SearchResult([], [], 0);
        var result = library.Search(query);
        // A word that is someone's name limits the content search to their photos ("妈妈 海边").
        var (people, rest, within) = server.People?.MatchQuery(query) ?? ([], query, null);
        if (people.Count > 0)
            result = result with { People = PeopleApi.Summaries(library, people) };
        var matches = server.Content?.Search(rest, within) ?? [];
        if (matches.Count == 0)
            return result;
        var items = library.GetMediaItems(matches.Select(m => m.Id).ToList()).ToDictionary(i => i.Id);
        return result with { Similar = matches.Where(m => items.ContainsKey(m.Id)).Select(m => items[m.Id]).ToList() };
    }

    private static async Task<Results<Ok<MediaItem>, NotFound, ProblemHttpResult>> RotateAsync(PhotoServer server, long id, RotateRequest request)
    {
        if (server.Rotator is not { } rotator)
            return TypedResults.NotFound();
        if (request.Degrees % 90 != 0)
            return TypedResults.Problem("Degrees must be a multiple of 90.", statusCode: StatusCodes.Status400BadRequest);
        try
        {
            return await rotator.RotateAsync(id, request.Degrees) is { } item ? TypedResults.Ok(item) : TypedResults.NotFound();
        }
        catch (NotSupportedException ex)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Log.ZLogWarning($"Could not rotate media {id}: {ex.Message}");
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static PhotoLibrary? Library(PhotoServer server) => server.Library;

    private static bool IsMonth(string month) =>
        month.Length == 7 && month[4] == '-' && int.TryParse(month[..4], out _) && int.TryParse(month[5..], out var m) && m is >= 1 and <= 12;
}
