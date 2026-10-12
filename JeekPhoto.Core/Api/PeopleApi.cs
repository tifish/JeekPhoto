using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;

namespace JeekPhoto.Core.Api;

/// <summary>People: named people and unnamed groups of faces, naming and correcting them, and face avatars.</summary>
internal static class PeopleApi
{
    public static void Map(IEndpointRouteBuilder app, PhotoServer server)
    {
        var people = app.MapGroup("/api/v1/people").WithTags("People");
        var service = server.Api;

        people.MapGet("", () => TypedResults.Ok(service.GetPeople()))
            .WithName("getPeople")
            .WithSummary("Named people (most photos first) and unnamed groups of at least five faces (largest first).");

        people.MapGet("/{id}/media", Results<Ok<MediaListResponse>, NotFound> (string id) =>
                service.GetPersonMedia(id) is { } items ? TypedResults.Ok(new MediaListResponse(items)) : TypedResults.NotFound())
            .WithName("getPersonMedia")
            .WithSummary("A named person's photos and videos, newest first.");

        people.MapGet("/groups/{id:long}/media", Results<Ok<MediaListResponse>, NotFound> (long id) =>
                service.GetGroupMedia(id) is { } items ? TypedResults.Ok(new MediaListResponse(items)) : TypedResults.NotFound())
            .WithName("getGroupMedia")
            .WithSummary("An unnamed group's photos and videos, newest first; 404 once a regrouping retired the group.");

        people.MapPost("/groups/{id:long}/name", Results<Ok<PersonSummary>, NotFound, BadRequest> (long id, NameRequest request) =>
            {
                if (string.IsNullOrWhiteSpace(request.Name))
                    return TypedResults.BadRequest();
                return service.NameGroup(id, request.Name) is { } person ? TypedResults.Ok(person) : TypedResults.NotFound();
            })
            .WithName("nameGroup")
            .WithSummary("Names an unnamed group: all its faces become this person. An existing name adds them to that person. Returns the person.");

        people.MapPost("/{id}/rename", Results<Ok<PersonSummary>, NotFound, BadRequest> (string id, NameRequest request) =>
            {
                if (string.IsNullOrWhiteSpace(request.Name))
                    return TypedResults.BadRequest();
                return service.RenamePerson(id, request.Name) is { } person ? TypedResults.Ok(person) : TypedResults.NotFound();
            })
            .WithName("renamePerson")
            .WithSummary("Renames a person; another person's name merges the two. Returns the resulting person.");

        people.MapPost("/{id}/remove", Results<Ok<PersonSummary>, NotFound> (string id, RemoveFacesRequest request) =>
                service.RemoveFromPerson(id, request.MediaIds) is { } person ? TypedResults.Ok(person) : TypedResults.NotFound())
            .WithName("removeFromPerson")
            .WithSummary("The person's faces in these photos are not them; they are never given to this person again. Returns the person.");

        people.MapDelete("/{id}", Results<NoContent, NotFound> (string id) =>
                service.ForgetPerson(id) ? TypedResults.NoContent() : TypedResults.NotFound())
            .WithName("forgetPerson")
            .WithSummary("Forgets a person's name; their faces go back to unnamed groups.");

        app.MapGet("/api/v1/faces/{id:long}/thumb", (long id, long? v, HttpContext context, CancellationToken cancellationToken) =>
                FaceThumbAsync(service, id, v, context, cancellationToken))
            .WithTags("People")
            .WithName("getFaceThumb")
            .WithSummary("A face cut out of its photo's preview, square WebP. Cached forever when v is the photo's version.")
            .Produces(StatusCodes.Status200OK, contentType: "image/webp")
            .Produces(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> FaceThumbAsync(PhotoService service, long id, long? version, HttpContext context, CancellationToken cancellationToken)
    {
        if (await service.RenderFaceThumbAsync(id, cancellationToken) is not var (bytes, media))
            return TypedResults.NotFound();
        context.Response.Headers.CacheControl = version == media.Version ? "private, max-age=31536000, immutable" : "private, max-age=86400";
        return TypedResults.File(bytes, "image/webp", entityTag: new EntityTagHeaderValue($"\"f{id}-{media.Version}\""));
    }
}
