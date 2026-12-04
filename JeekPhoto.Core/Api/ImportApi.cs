using JeekPhoto.Core.Library;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace JeekPhoto.Core.Api;

/// <summary>Importing photos moved from paired phones into Year/DateFolder.</summary>
internal static class ImportApi
{
    public static void Map(IEndpointRouteBuilder app, PhotoServer server)
    {
        var group = app.MapGroup("/api/v1/imports").WithTags("Imports");

        group.MapGet("/folders", Results<Ok<ImportFoldersResponse>, ProblemHttpResult> (string year, string? prefix) =>
            {
                try
                {
                    var root = server.ResolveImportRoot();
                    return TypedResults.Ok(PhotoImporter.ListExistingFolders(root, year, prefix));
                }
                catch (ArgumentException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
                }
                catch (DirectoryNotFoundException ex)
                {
                    return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
                }
            })
            .WithName("getImportFolders")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Lists existing subfolders under the given year directory, optionally matching a date prefix.");

        group.MapPost("/photo", (
                string year,
                string folderName,
                string fileName,
                string? sha256,
                long? lastModifiedMs,
                HttpContext context,
                CancellationToken cancellationToken) =>
                ImportPhotoAsync(server, year, folderName, fileName, sha256, lastModifiedMs, context, cancellationToken))
            .WithName("importPhoto")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithSummary("Streams one original photo into Year/FolderName with SHA-256 verification and duplicate detection.");

        group.MapPost("/from-sync", (ImportFromSyncRequest request, HttpContext context, CancellationToken cancellationToken) =>
                ImportFromSyncAsync(server, request, context, cancellationToken))
            .WithName("importPhotoFromSync")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithSummary("Imports a phone photo locally from its PC sync directory without network transfer when size and time already match.");

        group.MapPost("/finish", (ImportFinishRequest request, CancellationToken cancellationToken) =>
                FinishImportAsync(server, request, cancellationToken))
            .WithName("finishImport")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .WithSummary("Reconciles the imported folder into the library index immediately after a batch finishes.");
    }

    private static async Task<Results<Ok<ImportFromSyncResponse>, ProblemHttpResult, StatusCodeHttpResult>> ImportFromSyncAsync(
        PhotoServer server,
        ImportFromSyncRequest request,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (PairingApi.GetAuthenticatedDevice(context) is not { } device)
            return TypedResults.StatusCode(StatusCodes.Status401Unauthorized);

        try
        {
            var syncDir = server.Sync.ResolveDirectory(device.Id, device.Name, request.Category);
            var importRoot = server.ResolveImportRoot();
            var result = await PhotoImporter.ImportFromSyncAsync(
                syncDir,
                importRoot,
                request.Year,
                request.FolderName,
                request.FileName,
                request.Size,
                request.LastModifiedMs,
                request.PhotoLastModifiedMs,
                cancellationToken);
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
        catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<Results<Ok<ImportPhotoResponse>, ProblemHttpResult>> ImportPhotoAsync(
        PhotoServer server,
        string year,
        string folderName,
        string fileName,
        string? sha256,
        long? lastModifiedMs,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var sizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false })
            sizeFeature.MaxRequestBodySize = PhotoImporter.MaxUploadBytes;

        try
        {
            var root = server.ResolveImportRoot();
            var result = await PhotoImporter.SavePhotoAsync(
                root, year, folderName, fileName, context.Request.Body, sha256, lastModifiedMs, cancellationToken);
            return TypedResults.Ok(result);
        }
        catch (PhotoImporter.PayloadTooLargeException ex)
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
        catch (InvalidDataException ex)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<Results<Ok<ImportFinishResponse>, ProblemHttpResult>> FinishImportAsync(
        PhotoServer server,
        ImportFinishRequest request,
        CancellationToken cancellationToken)
    {
        string validYear, validFolder;
        try
        {
            validYear = PhotoImporter.ValidateYear(request.Year);
            validFolder = PhotoImporter.ValidateFolderName(request.FolderName);
        }
        catch (ArgumentException ex)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }

        var relPath = $"{validYear}/{validFolder}";
        var relWindows = $"{validYear}\\{validFolder}";
        long? folderId = null;
        if (!server.IsImportRootOverridden && server.Library is { } library)
        {
            await library.ReconcileAsync([relWindows], cancellationToken, honorPause: false);
            folderId = library.FindFolderId(relWindows);
        }

        return TypedResults.Ok(new ImportFinishResponse(relPath, folderId));
    }
}
