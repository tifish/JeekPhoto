using JeekPhoto.Core;

// Regenerates api/openapi.json from the server's endpoint definitions:
//   dotnet run --project Tools/OpenApiExport -- api/openapi.json
// The Android client is generated from that file, so commit it with the API change.

var output = Path.GetFullPath(args.Length > 0 ? args[0] : Path.Combine("api", "openapi.json"));
var scratch = Directory.CreateTempSubdirectory("jeekphoto-openapi");
try
{
    await using var server = new PhotoServer(new AppPaths(scratch.FullName), new ServerSettings(), 0);
    await server.ExportOpenApiAsync(output);
    Console.WriteLine($"Wrote {output}");
}
finally
{
    scratch.Delete(recursive: true);
}
