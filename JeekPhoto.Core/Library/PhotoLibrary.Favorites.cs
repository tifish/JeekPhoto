using Dapper;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Core.Library;

/// <summary>Favorites: marked by path in <see cref="FavoriteStore"/>, mirrored in the index for filtering.</summary>
public sealed partial class PhotoLibrary
{
    /// <summary>Restricts a query on media to favorites.</summary>
    private const string FavoriteFilter = " AND EXISTS(SELECT 1 FROM favorites WHERE favorites.rel_path = media.rel_path)";

    private FavoriteStore? _favorites;

    /// <summary>Refreshes the index's favorites mirror from the underlying store (e.g. after mesh sync).</summary>
    public void ReloadFavorites()
    {
        if (_favorites is { } favs)
            LoadFavorites(favs);
    }

    /// <summary>Copies the stored favorites into the index, replacing what it had.</summary>
    private void LoadFavorites(FavoriteStore favorites)
    {
        _favorites = favorites;
        using var connection = Database.Open();
        using var transaction = connection.BeginTransaction();
        connection.Execute("DELETE FROM favorites", transaction: transaction);
        connection.Execute("INSERT OR IGNORE INTO favorites(rel_path) VALUES (@path)",
            favorites.Paths().Select(path => new { path }), transaction);
        transaction.Commit();
    }

    /// <summary>Marks or unmarks an item; returns its new state, or null when it does not exist.</summary>
    public MediaItem? SetFavorite(long id, bool favorite)
    {
        using var connection = Database.Open();
        var relPath = connection.ExecuteScalar<string?>("SELECT rel_path FROM media WHERE id = @id AND width > 0", new { id });
        if (relPath is null)
            return null;
        _favorites?.Set(relPath, favorite);
        connection.Execute(favorite
            ? "INSERT OR IGNORE INTO favorites(rel_path) VALUES (@relPath)"
            : "DELETE FROM favorites WHERE rel_path = @relPath", new { relPath });
        return connection.QuerySingle<MediaItemRow>($"SELECT {ItemColumns} FROM media WHERE id = @id", new { id }).ToMediaItem();
    }

    public int CountFavorites()
    {
        using var connection = Database.Open();
        return connection.ExecuteScalar<int>("SELECT COUNT(*) FROM media WHERE width > 0" + FavoriteFilter);
    }

    /// <summary>
    /// Folders as they look with only favorites: those without any are left out, counts and dates
    /// cover just the favorites, and the cover is the newest favorite photo (or video).
    /// </summary>
    private List<FolderSummary> WithFavoritesOnly(Microsoft.Data.Sqlite.SqliteConnection connection, IEnumerable<FolderSummary> folders)
    {
        var favorites = connection.Query<FavoriteRow>(
            "SELECT media.id AS Id, folder_id AS FolderId, media.rel_path AS RelPath, kind AS Kind, taken_at AS TakenAt, " +
            "mtime / 10000000 + edit_count AS Version, hdr AS Hdr, image_rev AS ImageRev " +
            "FROM favorites JOIN media ON media.rel_path = favorites.rel_path WHERE width > 0").ToList();
        var result = new List<FolderSummary>();
        foreach (var folder in folders)
        {
            if (connection.ExecuteScalar<string?>("SELECT rel_path FROM folders WHERE id = @Id", folder) is not { } relPath)
                continue;
            var inside = relPath.Length == 0
                ? favorites
                : favorites.Where(f => f.RelPath.StartsWith(relPath + @"\", StringComparison.OrdinalIgnoreCase)).ToList();
            if (inside.Count == 0)
                continue;
            var cover = inside.OrderBy(f => f.Kind).ThenByDescending(f => f.TakenAt, StringComparer.Ordinal).First();
            result.Add(new FolderSummary
            {
                Id = folder.Id,
                Name = folder.Name,
                Title = folder.Title,
                Date = folder.Date,
                MediaCount = inside.Count(f => f.FolderId == folder.Id),
                TotalCount = inside.Count,
                CoverId = cover.Id,
                CoverVersion = cover.Version,
                CoverHdr = cover.Hdr,
                CoverImageRev = cover.ImageRev,
                FirstTaken = inside.Select(f => f.TakenAt).Min(StringComparer.Ordinal),
                LastTaken = inside.Select(f => f.TakenAt).Max(StringComparer.Ordinal),
            });
        }

        return result;
    }

    private sealed class FavoriteRow
    {
        public long Id { get; init; }
        public long FolderId { get; init; }
        public string RelPath { get; init; } = "";
        public int Kind { get; init; }
        public string TakenAt { get; init; } = "";
        public long Version { get; init; }
        public bool Hdr { get; init; }
        public int ImageRev { get; init; }
    }
}
