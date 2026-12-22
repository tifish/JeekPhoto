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
        if (_favorites is not { } favs)
            return;
        _writeLock.Wait();
        try
        {
            LoadFavorites(favs);
        }
        finally
        {
            _writeLock.Release();
        }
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
        _writeLock.Wait();
        try
        {
            using var connection = Database.Open();
            var relPath = connection.ExecuteScalar<string?>("SELECT rel_path FROM media WHERE id = @id AND width > 0", new { id });
            if (relPath is null)
                return null;
            _favorites?.Set(relPath, favorite);
            connection.Execute(favorite
                ? "INSERT OR IGNORE INTO favorites(rel_path) VALUES (@relPath)"
                : "DELETE FROM favorites WHERE rel_path = @relPath", new { relPath });
            return connection.QuerySingleOrDefault<MediaItemRow>($"SELECT {ItemColumns} FROM media WHERE id = @id", new { id })?.ToMediaItem();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Folders as they look with only favorites: those without any are left out, counts and dates
    /// cover just the favorites, and the cover is the newest favorite photo (or video).
    /// </summary>
    private List<FolderSummary> WithFavoritesOnly(Microsoft.Data.Sqlite.SqliteConnection connection, IReadOnlyList<FolderSummary> folders)
    {
        if (folders.Count == 0)
            return [];
        var favorites = connection.Query<FavoriteRow>(
            "SELECT media.id AS Id, folder_id AS FolderId, media.rel_path AS RelPath, kind AS Kind, taken_at AS TakenAt, " +
            "mtime / 10000000 + edit_count AS Version, hdr AS Hdr, image_rev AS ImageRev " +
            "FROM favorites JOIN media ON media.rel_path = favorites.rel_path WHERE width > 0").AsList();
        var relPaths = new Dictionary<long, string>(folders.Count);
        foreach (var chunk in folders.Select(f => f.Id).Distinct().Chunk(500))
        {
            foreach (var row in connection.Query<FolderRelPathRow>($"SELECT id AS Id, rel_path AS RelPath FROM folders WHERE id IN ({string.Join(',', chunk)})"))
                relPaths[row.Id] = row.RelPath;
        }

        var result = new List<FolderSummary>();
        foreach (var folder in folders)
        {
            if (!relPaths.TryGetValue(folder.Id, out var relPath))
                continue;
            var prefix = relPath.Length == 0 ? null : relPath + @"\";
            FavoriteRow? cover = null;
            string? firstTaken = null;
            string? lastTaken = null;
            var mediaCount = 0;
            var totalCount = 0;
            foreach (var f in favorites)
            {
                if (prefix is not null && !f.RelPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                totalCount++;
                if (f.FolderId == folder.Id)
                    mediaCount++;
                if (firstTaken is null || string.CompareOrdinal(f.TakenAt, firstTaken) < 0)
                    firstTaken = f.TakenAt;
                if (lastTaken is null || string.CompareOrdinal(f.TakenAt, lastTaken) > 0)
                    lastTaken = f.TakenAt;
                if (cover is null || f.Kind < cover.Kind
                    || (f.Kind == cover.Kind && string.CompareOrdinal(f.TakenAt, cover.TakenAt) > 0))
                {
                    cover = f;
                }
            }

            if (cover is null)
                continue;
            result.Add(new FolderSummary
            {
                Id = folder.Id,
                Name = folder.Name,
                Title = folder.Title,
                Date = folder.Date,
                MediaCount = mediaCount,
                TotalCount = totalCount,
                CoverId = cover.Id,
                CoverVersion = cover.Version,
                CoverHdr = cover.Hdr,
                CoverImageRev = cover.ImageRev,
                FirstTaken = firstTaken,
                LastTaken = lastTaken,
            });
        }

        return result;
    }

    internal sealed record FolderRelPathRow(long Id, string RelPath);

    internal sealed class FavoriteRow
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
