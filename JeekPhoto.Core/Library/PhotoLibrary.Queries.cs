using Dapper;

namespace JeekPhoto.Core.Library;

public readonly record struct LibraryCounts(int Photos, int Videos, int Folders);

public sealed partial class PhotoLibrary
{
    public LibraryCounts GetCounts()
    {
        using var connection = Database.Open();
        return connection.QuerySingle<LibraryCounts>("""
            SELECT (SELECT COUNT(*) FROM media WHERE kind = 0 AND width > 0) AS Photos,
                   (SELECT COUNT(*) FROM media WHERE kind = 1 AND width > 0) AS Videos,
                   (SELECT COUNT(*) FROM folders) AS Folders
            """);
    }
}
