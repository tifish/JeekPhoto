using JeekPhoto.Core.Imaging;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.People;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;
using NetVips;

namespace JeekPhoto.Core.Api;

/// <summary>People: named people and unnamed groups of faces, naming and correcting them, and face avatars.</summary>
internal static class PeopleApi
{
    private const int FaceThumbSize = 192;

    public static void Map(IEndpointRouteBuilder app, PhotoServer server)
    {
        var people = app.MapGroup("/api/v1/people").WithTags("People");

        people.MapGet("", () => TypedResults.Ok(Overview(server)))
            .WithName("getPeople")
            .WithSummary("Named people (most photos first) and unnamed groups of at least five faces (largest first).");

        people.MapGet("/{id}/media", Results<Ok<MediaListResponse>, NotFound> (string id) =>
                server.People?.FindPerson(id) is { } person && server.Library is { } library
                    ? TypedResults.Ok(new MediaListResponse(Media(library, person))) : TypedResults.NotFound())
            .WithName("getPersonMedia")
            .WithSummary("A named person's photos and videos, newest first.");

        people.MapGet("/groups/{id:long}/media", Results<Ok<MediaListResponse>, NotFound> (long id) =>
                server.People?.FindGroup(id) is { } group && server.Library is { } library
                    ? TypedResults.Ok(new MediaListResponse(Media(library, group))) : TypedResults.NotFound())
            .WithName("getGroupMedia")
            .WithSummary("An unnamed group's photos and videos, newest first; 404 once a regrouping retired the group.");

        people.MapPost("/groups/{id:long}/name", Results<Ok<PersonSummary>, NotFound, BadRequest> (long id, NameRequest request) =>
            {
                if (string.IsNullOrWhiteSpace(request.Name))
                    return TypedResults.BadRequest();
                return server.People?.NameGroup(id, request.Name) is { } person && server.Library is { } library
                    ? TypedResults.Ok(Summaries(library, [person])[0]) : TypedResults.NotFound();
            })
            .WithName("nameGroup")
            .WithSummary("Names an unnamed group: all its faces become this person. An existing name adds them to that person. Returns the person.");

        people.MapPost("/{id}/rename", Results<Ok<PersonSummary>, NotFound, BadRequest> (string id, NameRequest request) =>
            {
                if (string.IsNullOrWhiteSpace(request.Name))
                    return TypedResults.BadRequest();
                return server.People?.Rename(id, request.Name) is { } person && server.Library is { } library
                    ? TypedResults.Ok(Summaries(library, [person])[0]) : TypedResults.NotFound();
            })
            .WithName("renamePerson")
            .WithSummary("Renames a person; another person's name merges the two. Returns the resulting person.");

        people.MapPost("/{id}/remove", Results<Ok<PersonSummary>, NotFound> (string id, RemoveFacesRequest request) =>
                server.People?.Remove(id, request.MediaIds) is { } person && server.Library is { } library
                    ? TypedResults.Ok(Summaries(library, [person])[0]) : TypedResults.NotFound())
            .WithName("removeFromPerson")
            .WithSummary("The person's faces in these photos are not them; they are never given to this person again. Returns the person.");

        people.MapDelete("/{id}", Results<NoContent, NotFound> (string id) =>
                server.People?.Forget(id) == true ? TypedResults.NoContent() : TypedResults.NotFound())
            .WithName("forgetPerson")
            .WithSummary("Forgets a person's name; their faces go back to unnamed groups.");

        app.MapGet("/api/v1/faces/{id:long}/thumb", (long id, long? v, HttpContext context, CancellationToken cancellationToken) =>
                FaceThumbAsync(server, id, v, context, cancellationToken))
            .WithTags("People")
            .WithName("getFaceThumb")
            .WithSummary("A face cut out of its photo's preview, square WebP. Cached forever when v is the photo's version.")
            .Produces(StatusCodes.Status200OK, contentType: "image/webp")
            .Produces(StatusCodes.Status404NotFound);
    }

    private static PeopleOverview Overview(PhotoServer server)
    {
        if (server.People is not { Available: true } people || server.Library is not { } library)
            return new PeopleOverview(false, 0, false, [], []);
        return new PeopleOverview(true, people.CountPending(), people.Grouping, Summaries(library, people.People), Summaries(library, people.Groups));
    }

    public static IReadOnlyList<PersonSummary> Summaries(PhotoLibrary library, IReadOnlyList<PeopleEntry> entries)
    {
        var versions = library.GetMediaItems(entries.Select(e => e.CoverMediaId).ToList()).ToDictionary(i => i.Id, i => i.Version);
        return entries.Select(e => new PersonSummary(e.Id, e.Name, e.MediaIds.Count, e.CoverFaceId, versions.GetValueOrDefault(e.CoverMediaId))).ToList();
    }

    private static IReadOnlyList<MediaItem> Media(PhotoLibrary library, PeopleEntry entry) =>
        library.GetMediaItems(entry.MediaIds.ToList()).OrderByDescending(i => i.TakenAt, StringComparer.Ordinal).ThenByDescending(i => i.Id).ToList();

    private static async Task<IResult> FaceThumbAsync(PhotoServer server, long id, long? version, HttpContext context, CancellationToken cancellationToken)
    {
        if (server.People?.FindFace(id) is not { } face || server.Library?.GetMediaRecord(face.MediaId) is not { Width: > 0 } media
            || server.Images is not { } images)
            return TypedResults.NotFound();
        var path = await images.GetImageAsync(media, ImageVariant.Preview, cancellationToken);
        if (path is null)
            return TypedResults.NotFound();

        var bytes = await Task.Run(() =>
        {
            using var preview = Image.NewFromFile(path);
            int width = preview.Width, height = preview.Height;
            // The box with some room around it, as a square inside the picture.
            var side = Math.Min(Math.Max(face.W * width, face.H * height) * 1.5f, Math.Min(width, height));
            var left = (int)Math.Clamp((face.X + face.W / 2) * width - side / 2, 0, width - side);
            var top = (int)Math.Clamp((face.Y + face.H / 2) * height - side / 2, 0, height - side);
            using var crop = preview.Crop(left, top, Math.Max(1, (int)side), Math.Max(1, (int)side));
            using var thumb = crop.ThumbnailImage(FaceThumbSize, height: FaceThumbSize, size: Enums.Size.Force);
            return thumb.WebpsaveBuffer(q: 82, effort: 2);
        }, cancellationToken);

        context.Response.Headers.CacheControl = version == media.Version ? "private, max-age=31536000, immutable" : "private, max-age=86400";
        return TypedResults.File(bytes, "image/webp", entityTag: new EntityTagHeaderValue($"\"f{id}-{media.Version}\""));
    }
}
