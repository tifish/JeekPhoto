using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Dapper;
using JeekPhoto.Core;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Media;
using Microsoft.Data.Sqlite;

namespace JeekPhoto.Tests;

public sealed class DapperAotTests
{
    private static readonly HashSet<string> AllowedSqlMapperMembers = new(StringComparer.Ordinal)
    {
        "AsList",
    };

    /// <summary>
    /// Ensures every Dapper query/execute call in JeekPhoto.Core is intercepted by Dapper.AOT.
    /// Any un-intercepted call falls back to Dapper.SqlMapper, which uses Reflection.Emit and
    /// throws PlatformNotSupportedException ("Dynamic code generation is not supported on this platform")
    /// in NativeAOT Release builds.
    /// </summary>
    [Fact]
    public void JeekPhotoCoreHasNoUninterceptedDapperCalls()
    {
        var assemblyPath = typeof(PhotoLibrary).Assembly.Location;
        Assert.False(string.IsNullOrEmpty(assemblyPath));

        using var stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream);
        var reader = peReader.GetMetadataReader();

        var forbidden = new List<string>();
        foreach (var handle in reader.MemberReferences)
        {
            var memberRef = reader.GetMemberReference(handle);
            if (memberRef.Parent.Kind != HandleKind.TypeReference)
                continue;

            var typeRef = reader.GetTypeReference((TypeReferenceHandle)memberRef.Parent);
            var ns = reader.GetString(typeRef.Namespace);
            var typeName = reader.GetString(typeRef.Name);
            var memberName = reader.GetString(memberRef.Name);

            if (ns == "Dapper" && typeName == "SqlMapper" && !AllowedSqlMapperMembers.Contains(memberName))
                forbidden.Add($"{ns}.{typeName}.{memberName}");
            else if (ns == "Dapper" && typeName == "DynamicParameters")
                forbidden.Add($"{ns}.{typeName}.{memberName}");
        }

        Assert.True(
            forbidden.Count == 0,
            "Un-intercepted Dapper calls found in JeekPhoto.Core (breaks NativeAOT):\n" + string.Join("\n", forbidden.Distinct().OrderBy(x => x)));
    }

    [Fact]
    public void PhotoLibrarySearchWorksWithAotParameters()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "JeekPhotoTests", "DapperAot_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var root = Path.Combine(tempDir, "root");
            Directory.CreateDirectory(root);
            using var db = new LibraryDatabase(Path.Combine(tempDir, "index.db"));
            using var library = new PhotoLibrary(root, db, new MediaInspector(new FfmpegTools(tempDir)));
            using (var conn = db.Open())
            {
                conn.Execute("""
                    INSERT INTO folders(id, parent_id, rel_path, name, title, date, media_count, total_count, cover_media_id, first_taken, last_taken)
                    VALUES (1, NULL, '2025\0501.Beach', '0501.Beach', 'Beach Trip', '2025-05-01', 1, 1, 10, '2025-05-01 10:00:00', '2025-05-01 10:00:00');
                    INSERT INTO media(id, folder_id, rel_path, file_name, format, kind, size, mtime, width, height, taken_at, taken_source, duration_ms, make, model, lens, hdr, image_rev, edit_count, thumb_stamp)
                    VALUES (10, 1, '2025\0501.Beach\IMG_001.jpg', 'IMG_001.jpg', 0, 0, 1234, 1000, 1920, 1080, '2025-05-01 10:00:00', 0, 0, 'Sony', 'A7M4', '35mm', 0, 0, 0, 1000);
                    """);
            }

            var byDateAndText = library.Search("2025.5 IMG_001");
            Assert.Equal(1, byDateAndText.MediaTotal);
            Assert.Single(byDateAndText.Media);
            Assert.Equal(10, byDateAndText.Media[0].Id);

            var byCamera = library.Search("Sony A7M4");
            Assert.Equal(1, byCamera.MediaTotal);
            Assert.Single(byCamera.Media);

            var byFolderTitle = library.Search("Beach 2025");
            Assert.Single(byFolderTitle.Folders);
            Assert.Equal(1, byFolderTitle.Folders[0].Id);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
