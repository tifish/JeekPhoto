using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace JeekPhoto.Core.Api;

/// <summary>Browse endpoints: folders, timeline, media details and search; and rotating a photo.</summary>
internal static class PhotoApi
{
    public static void Map(IEndpointRouteBuilder app, PhotoServer server)
    {
        var api = app.MapGroup("/api/v1");
        var service = server.Api;

        api.MapGet("/status", () => TypedResults.Ok(server.GetStatus()))
            .WithName("getStatus").WithTags("Server");

        var folders = api.MapGroup("/folders").WithTags("Folders");
        folders.MapGet("/all", () => TypedResults.Ok(new FolderListResponse(service.GetAllFolders())))
            .WithName("listAllFolders")
            .WithSummary("Lists every folder in the library for choosing a destination when moving items or folders.");
        folders.MapGet("/{id:long}", Results<Ok<FolderDetail>, NotFound> (long id, bool? favorites) =>
                service.GetFolder(id, favorites ?? false) is { } folder ? TypedResults.Ok(folder) : TypedResults.NotFound())
            .WithName("getFolder")
            .WithSummary("A folder with its non-empty subfolders and breadcrumb; id 0 is the library root. " +
                         "favorites=true counts only favorites and leaves out subfolders without any.");
        folders.MapGet("/{id:long}/media", Results<Ok<MediaListResponse>, NotFound> (long id, bool? recursive, bool? favorites) =>
                service.GetFolderMedia(id, recursive ?? false, favorites ?? false) is { } items ? TypedResults.Ok(new MediaListResponse(items)) : TypedResults.NotFound())
            .WithName("getFolderMedia")
            .WithSummary("Items in a folder, in shooting order; recursive=true includes all subfolders, favorites=true only favorites.");
        folders.MapPost("/{id:long}/rename", (long id, RenameFolderRequest request, CancellationToken ct) =>
                RenameFolderAsync(service, id, request, ct))
            .WithName("renameFolder")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Renames a folder on disk and updates the index, favorites and people paths in place.");
        folders.MapPost("/{id:long}/move", (long id, MoveFolderRequest request, CancellationToken ct) =>
                MoveFolderAsync(service, id, request, ct))
            .WithName("moveFolder")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Moves a folder under another parent folder (existing id or relative path) and updates the index in place.");
        folders.MapDelete("/{id:long}", (long id, CancellationToken ct) =>
                DeleteFolderAsync(service, id, ct))
            .WithName("deleteFolder")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Moves a folder and its contents to the Windows Recycle Bin and removes them from the index.");

        var timeline = api.MapGroup("/timeline").WithTags("Timeline");
        timeline.MapGet("/months", (bool? favorites) => TypedResults.Ok(new MonthListResponse(service.GetMonths(favorites ?? false))))
            .WithName("getMonths")
            .WithSummary("Item count per month, newest first; favorites=true counts only favorites.");
        timeline.MapGet("/days", (bool? favorites) => TypedResults.Ok(new DayListResponse(service.GetDays(favorites ?? false))))
            .WithName("getDays")
            .WithSummary("Item count per day, newest first; the timeline is laid out from it and filled month by month. " +
                         "favorites=true counts only favorites.");
        timeline.MapGet("/months/{month}", Results<Ok<MediaListResponse>, BadRequest> (string month, bool? favorites) =>
                IsMonth(month)
                    ? TypedResults.Ok(new MediaListResponse(service.GetMonthMedia(month, favorites ?? false)))
                    : TypedResults.BadRequest())
            .WithName("getMonthMedia")
            .WithSummary("Items of one month (yyyy-MM), newest first; favorites=true only favorites.");

        api.MapGet("/media/{id:long}", Results<Ok<MediaDetail>, NotFound> (long id) =>
                service.GetMediaDetail(id) is { } detail ? TypedResults.Ok(detail) : TypedResults.NotFound())
            .WithName("getMedia").WithTags("Media")
            .WithSummary("Details and camera data of one item.");

        api.MapPost("/media/lookup", (MediaLookupRequest request) =>
                TypedResults.Ok(new MediaListResponse(service.LookupMedia(request.Ids))))
            .WithName("lookupMedia").WithTags("Media")
            .WithSummary("Current state (version, render count) of the given items, so phones can refresh downloaded copies; " +
                         "items that no longer exist are left out.");

        api.MapPost("/media/{id:long}/rotate", (long id, RotateRequest request, CancellationToken ct) => RotateAsync(service, id, request, ct))
            .WithName("rotateMedia").WithTags("Media")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithSummary("Rotates a photo losslessly (JPEG, RAW and HEIC: the orientation is rewritten, the file keeps its time). " +
                         "Returns the item with its new version and size; 422 when the format cannot be rotated, " +
                         "409 when the file could not be changed.");

        api.MapPost("/media/{id:long}/favorite", Results<Ok<MediaItem>, NotFound> (long id, FavoriteRequest request) =>
                service.SetFavorite(id, request.Favorite) is { } item ? TypedResults.Ok(item) : TypedResults.NotFound())
            .WithName("setFavorite").WithTags("Media")
            .WithSummary("Marks or unmarks an item as a favorite, for every phone. Returns the item.");

        api.MapPost("/media/{id:long}/rename", (long id, RenameMediaRequest request, CancellationToken ct) =>
                RenameMediaAsync(service, id, request, ct))
            .WithName("renameMedia").WithTags("Media")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Renames a photo or video (preserving its format and paired RAW/THM sidecars) and updates the index in place.");

        api.MapPost("/media/move", (MoveMediaRequest request, CancellationToken ct) =>
                MoveMediaAsync(service, request, ct))
            .WithName("moveMedia").WithTags("Media")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Moves one or more photos or videos into another folder (by folder id or relative path) and updates the index in place.");

        api.MapPost("/media/delete", (DeleteMediaRequest request, CancellationToken ct) =>
                DeleteMediaAsync(service, request, ct))
            .WithName("deleteMedia").WithTags("Media")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Moves one or more photos or videos (and paired RAW/THM sidecars) to the Windows Recycle Bin.");

        api.MapGet("/search", (string q) => TypedResults.Ok(service.Search(q)))
            .WithName("search").WithTags("Search")
            .WithSummary("Text search over folder titles and paths, file names, dates and cameras; and content search: " +
                         "items whose picture matches the words (date terms narrow it down by shooting date).");
    }

    private static async Task<Results<Ok<MediaItem>, NotFound, ProblemHttpResult>> RotateAsync(PhotoService service, long id, RotateRequest request, CancellationToken ct)
    {
        try
        {
            return await service.RotateAsync(id, request.Degrees, ct) is { } item ? TypedResults.Ok(item) : TypedResults.NotFound();
        }
        catch (ArgumentException ex)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (NotSupportedException ex)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<Results<Ok<RenameMediaResponse>, NotFound, ProblemHttpResult>> RenameMediaAsync(
        PhotoService service, long id, RenameMediaRequest request, CancellationToken ct)
    {
        try
        {
            return await service.RenameMediaAsync(id, request.NewName, ct) is { } result ? TypedResults.Ok(result) : TypedResults.NotFound();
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

    private static async Task<Results<Ok<MoveMediaResponse>, NotFound, ProblemHttpResult>> MoveMediaAsync(
        PhotoService service, MoveMediaRequest request, CancellationToken ct)
    {
        try
        {
            return await service.MoveMediaAsync(request.Ids, request.TargetFolderId, request.TargetRelativePath, ct) is { } result
                ? TypedResults.Ok(result)
                : TypedResults.NotFound();
        }
        catch (ArgumentException ex)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (KeyNotFoundException)
        {
            return TypedResults.NotFound();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<Results<Ok<DeleteMediaResponse>, ProblemHttpResult>> DeleteMediaAsync(
        PhotoService service, DeleteMediaRequest request, CancellationToken ct)
    {
        try
        {
            return TypedResults.Ok(await service.DeleteMediaAsync(request.Ids, ct));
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

    private static async Task<Results<Ok<FolderSummary>, NotFound, ProblemHttpResult>> RenameFolderAsync(
        PhotoService service, long id, RenameFolderRequest request, CancellationToken ct)
    {
        try
        {
            return await service.RenameFolderAsync(id, request.NewName, ct) is { } folder ? TypedResults.Ok(folder) : TypedResults.NotFound();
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

    private static async Task<Results<Ok<FolderSummary>, NotFound, ProblemHttpResult>> MoveFolderAsync(
        PhotoService service, long id, MoveFolderRequest request, CancellationToken ct)
    {
        try
        {
            return await service.MoveFolderAsync(id, request.TargetParentFolderId, request.TargetParentPath, ct) is { } folder
                ? TypedResults.Ok(folder)
                : TypedResults.NotFound();
        }
        catch (ArgumentException ex)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (KeyNotFoundException)
        {
            return TypedResults.NotFound();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<Results<Ok<DeleteFolderResponse>, NotFound, ProblemHttpResult>> DeleteFolderAsync(
        PhotoService service, long id, CancellationToken ct)
    {
        try
        {
            return await service.DeleteFolderAsync(id, ct) is { } result ? TypedResults.Ok(result) : TypedResults.NotFound();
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

    private static bool IsMonth(string month) =>
        month.Length == 7 && month[4] == '-'
        && int.TryParse(month.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out _)
        && int.TryParse(month.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var m)
        && m is >= 1 and <= 12;
}
