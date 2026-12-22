using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Core.Library;

public readonly record struct LibraryCounts(int Photos, int Videos, int Folders);

/// <summary>Read side of the index. Hidden (unreadable) files have width 0 and never appear.</summary>
public sealed partial class PhotoLibrary
{
    private const string FolderColumns = """
        id AS Id, name AS Name, title AS Title, date AS Date, media_count AS MediaCount,
        total_count AS TotalCount, cover_media_id AS CoverId, first_taken AS FirstTaken, last_taken AS LastTaken,
        COALESCE((SELECT mtime / 10000000 + edit_count FROM media WHERE media.id = folders.cover_media_id), 0) AS CoverVersion,
        COALESCE((SELECT hdr FROM media WHERE media.id = folders.cover_media_id), 0) AS CoverHdr,
        COALESCE((SELECT image_rev FROM media WHERE media.id = folders.cover_media_id), 0) AS CoverImageRev
        """;

    /// <summary>
    /// An item's version is its file time in seconds plus how often it was rotated in place (which
    /// keeps the file time): every change to the file gives its URLs a new ?v=.
    /// </summary>
    private const string ItemColumns = "id AS Id, kind AS Kind, width AS Width, height AS Height, taken_at AS TakenAt, duration_ms AS DurationMs, mtime / 10000000 + edit_count AS Version, hdr AS Hdr, size AS Size, image_rev AS ImageRev, " +
                                       "EXISTS(SELECT 1 FROM favorites WHERE favorites.rel_path = media.rel_path) AS Favorite";

    /// <summary>Folders with a date first, newest first; undated folders after them by name.</summary>
    private const string FolderOrder = "CASE WHEN date = '' THEN 1 ELSE 0 END, date DESC, name COLLATE NOCASE";

    public LibraryCounts GetCounts(bool allowRefresh = true) =>
        Database.Reads.Read("Library.Counts", connection => connection.QuerySingle<LibraryCounts>("""
            SELECT (SELECT COUNT(*) FROM media WHERE kind = 0 AND width > 0) AS Photos,
                   (SELECT COUNT(*) FROM media WHERE kind = 1 AND width > 0) AS Videos,
                   (SELECT COUNT(*) FROM folders) AS Folders
            """), allowRefresh);

    public long? FindFolderId(string relPath)
    {
        var normalized = relPath.Replace('/', '\\').Trim('\\');
        using var connection = Database.Open();
        return connection.ExecuteScalar<long?>("SELECT id FROM folders WHERE rel_path = @normalized COLLATE NOCASE", new { normalized });
    }

    /// <summary>Every folder in the library, for choosing a move destination.</summary>
    public IReadOnlyList<FolderOption> GetAllFolders()
    {
        using var connection = Database.Open();
        return connection.Query<FolderOption>(
            $"SELECT id AS Id, parent_id AS ParentId, rel_path AS RelPath, name AS Name, title AS Title FROM folders ORDER BY CASE WHEN rel_path = '' THEN 0 ELSE 1 END, {FolderOrder}, rel_path COLLATE NOCASE")
            .Select(f => f with { RelPath = f.RelPath.Replace('\\', '/') })
            .ToList();
    }

    /// <summary>
    /// A folder with its non-empty subfolders and breadcrumb; id 0 is the root. With
    /// <paramref name="favoritesOnly"/>, counts, dates and covers cover only favorites, and
    /// subfolders without any are left out.
    /// </summary>
    public FolderDetail? GetFolder(long id, bool favoritesOnly = false)
    {
        using var connection = Database.Open();
        if (id == 0)
            id = connection.ExecuteScalar<long?>("SELECT id FROM folders WHERE rel_path = ''") ?? -1;
        var folder = connection.QuerySingleOrDefault<FolderSummary>($"SELECT {FolderColumns} FROM folders WHERE id = @id", new { id });
        if (folder is null)
            return null;

        var children = connection.Query<FolderSummary>(
            $"SELECT {FolderColumns} FROM folders WHERE parent_id = @id AND total_count > 0 ORDER BY {FolderOrder}", new { id }).AsList();

        var path = new List<FolderCrumb>();
        long? current = connection.ExecuteScalar<long?>("SELECT parent_id FROM folders WHERE id = @id", new { id });
        while (current is { } parentId)
        {
            var crumb = connection.QuerySingleOrDefault<CrumbRow>(
                "SELECT id AS Id, title AS Title, parent_id AS ParentId FROM folders WHERE id = @parentId", new { parentId });
            if (crumb is null)
                break;
            path.Insert(0, new FolderCrumb(crumb.Id, crumb.Title));
            current = crumb.ParentId;
        }

        if (favoritesOnly)
        {
            var combined = new List<FolderSummary>(children.Count + 1) { folder };
            combined.AddRange(children);
            var filtered = WithFavoritesOnly(connection, combined);
            var empty = new FolderSummary { Id = folder.Id, Name = folder.Name, Title = folder.Title, Date = folder.Date };
            if (filtered.Count > 0 && filtered[0].Id == folder.Id)
            {
                folder = filtered[0];
                children = filtered.GetRange(1, filtered.Count - 1);
            }
            else
            {
                folder = empty;
                children = filtered;
            }
        }

        return new FolderDetail(folder, children, path);
    }

    internal sealed record CrumbRow(long Id, string Title, long? ParentId);

    /// <summary>Media in a folder (with <paramref name="recursive"/>, also in all subfolders), in shooting order.</summary>
    public IReadOnlyList<MediaItem>? GetFolderMedia(long id, bool recursive = false, bool favoritesOnly = false)
    {
        var filter = favoritesOnly ? FavoriteFilter : "";
        using var connection = Database.Open();
        if (id == 0)
            id = connection.ExecuteScalar<long?>("SELECT id FROM folders WHERE rel_path = ''") ?? -1;
        var relPath = connection.ExecuteScalar<string?>("SELECT rel_path FROM folders WHERE id = @id", new { id });
        if (relPath is null)
            return null;
        if (!recursive)
        {
            return connection.Query<MediaItemRow>(
                $"SELECT {ItemColumns} FROM media WHERE folder_id = @id AND width > 0{filter} ORDER BY taken_at, file_name", new { id })
                .Select(r => r.ToMediaItem()).ToList();
        }

        if (relPath.Length == 0)
        {
            return connection.Query<MediaItemRow>(
                $"SELECT {ItemColumns} FROM media WHERE width > 0{filter} ORDER BY taken_at, file_name")
                .Select(r => r.ToMediaItem()).ToList();
        }

        // Below "2026\0809.x": the escaped path, an escaped backslash separator, then anything.
        var prefix = EscapeLike(relPath) + @"\\%";
        return connection.Query<MediaItemRow>(
            $"SELECT {ItemColumns} FROM media WHERE (folder_id = @id OR rel_path LIKE @prefix ESCAPE '\\') AND width > 0{filter} ORDER BY taken_at, file_name",
            new { id, prefix }).Select(r => r.ToMediaItem()).ToList();
    }

    /// <summary>Number of items per day, newest day first.</summary>
    public IReadOnlyList<DayBucket> GetDays(bool favoritesOnly = false)
    {
        using var connection = Database.Open();
        return connection.Query<DayBucket>(
            $"SELECT substr(taken_at, 1, 10) AS Day, COUNT(*) AS Count FROM media WHERE width > 0{(favoritesOnly ? FavoriteFilter : "")} GROUP BY 1 ORDER BY 1 DESC").AsList();
    }

    /// <summary>Items of one month ("2026-08"), newest first.</summary>
    public IReadOnlyList<MediaItem> GetMonthMedia(string month, bool favoritesOnly = false)
    {
        using var connection = Database.Open();
        return connection.Query<MediaItemRow>(
            $"SELECT {ItemColumns} FROM media WHERE taken_at >= @from AND taken_at < @to AND width > 0{(favoritesOnly ? FavoriteFilter : "")} ORDER BY taken_at DESC, id DESC",
            new { from = month + "-01", to = month + "-32" }).Select(r => r.ToMediaItem()).ToList();
    }

    /// <summary>The current state of the given items; ids that no longer exist are left out.</summary>
    public IReadOnlyList<MediaItem> GetMediaItems(IReadOnlyList<long> ids)
    {
        using var connection = Database.Open();
        var items = new List<MediaItem>(ids.Count);
        // SQLite limits the number of parameters, so look them up in chunks.
        foreach (var chunk in ids.Distinct().Chunk(500))
            items.AddRange(connection.Query<MediaItemRow>($"SELECT {ItemColumns} FROM media WHERE id IN ({string.Join(',', chunk)}) AND width > 0").Select(r => r.ToMediaItem()));
        return items;
    }

    public MediaDetail? GetMediaDetail(long id)
    {
        using var connection = Database.Open();
        var row = connection.QuerySingleOrDefault<MediaRecord>($"SELECT {MediaRecord.Columns} FROM media WHERE id = @id", new { id });
        if (row is null)
            return null;
        var folderTitle = connection.ExecuteScalar<string>("SELECT title FROM folders WHERE id = @FolderId", row);
        return new MediaDetail(
            row.Id,
            row.Version,
            (MediaKind)row.Kind,
            ((MediaFormat)row.Format).ToString(),
            row.FileName,
            row.FolderId,
            folderTitle ?? "",
            row.RelPath,
            row.Size,
            row.Width,
            row.Height,
            row.TakenAt,
            ((TakenSource)row.TakenSource).ToString(),
            row.DurationMs,
            row.Make,
            row.Model,
            row.Lens,
            row.FNumber,
            row.ExposureTime,
            row.Iso,
            row.FocalLength,
            row.Latitude,
            row.Longitude,
            row.Companion,
            row.Hdr);
    }

    /// <summary>Row with everything the image and video services need.</summary>
    public MediaRecord? GetMediaRecord(long id)
    {
        using var connection = Database.Open();
        return connection.QuerySingleOrDefault<MediaRecord>($"SELECT {MediaRecord.Columns} FROM media WHERE id = @id", new { id });
    }

    /// <summary>
    /// Every whitespace-separated term must match. Folders match by title or path; media by file
    /// name or camera; a date term ("2007", "2007.05", "2007-05-19") matches both by date.
    /// </summary>
    public SearchResult Search(string query, int folderLimit = 200, int mediaLimit = 500)
    {
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(8).ToList();
        if (terms.Count == 0)
            return new SearchResult([], [], 0);

        var folderWhere = new StringBuilder("total_count > 0");
        var mediaWhere = new StringBuilder("width > 0");
        var parameters = new SearchTermsParam();
        for (var i = 0; i < terms.Count; i++)
        {
            var like = "%" + EscapeLike(terms[i]) + "%";
            if (NormalizeDateTerm(terms[i]) is { } date)
            {
                parameters.SetTerm(i, like, date + "%");
                folderWhere.Append($" AND (title LIKE @t{i} ESCAPE '\\' OR rel_path LIKE @t{i} ESCAPE '\\' OR date LIKE @d{i})");
                mediaWhere.Append($" AND (file_name LIKE @t{i} ESCAPE '\\' OR taken_at LIKE @d{i})");
            }
            else
            {
                parameters.SetTerm(i, like, null);
                folderWhere.Append($" AND (title LIKE @t{i} ESCAPE '\\' OR rel_path LIKE @t{i} ESCAPE '\\')");
                mediaWhere.Append($" AND (file_name LIKE @t{i} ESCAPE '\\' OR make LIKE @t{i} ESCAPE '\\' OR model LIKE @t{i} ESCAPE '\\' OR lens LIKE @t{i} ESCAPE '\\')");
            }
        }

        using var connection = Database.Open();
        var folders = connection.Query<FolderSummary>(
            $"SELECT {FolderColumns} FROM folders WHERE {folderWhere} ORDER BY {FolderOrder} LIMIT {folderLimit}", parameters).AsList();
        var total = connection.ExecuteScalar<int>($"SELECT COUNT(*) FROM media WHERE {mediaWhere}", parameters);
        var media = connection.Query<MediaItemRow>(
            $"SELECT {ItemColumns} FROM media WHERE {mediaWhere} ORDER BY taken_at DESC, id DESC LIMIT {mediaLimit}", parameters)
            .Select(r => r.ToMediaItem()).ToList();
        return new SearchResult(folders, media, total);
    }

    internal sealed class SearchTermsParam
    {
        public string? t0 { get; set; }
        public string? d0 { get; set; }
        public string? t1 { get; set; }
        public string? d1 { get; set; }
        public string? t2 { get; set; }
        public string? d2 { get; set; }
        public string? t3 { get; set; }
        public string? d3 { get; set; }
        public string? t4 { get; set; }
        public string? d4 { get; set; }
        public string? t5 { get; set; }
        public string? d5 { get; set; }
        public string? t6 { get; set; }
        public string? d6 { get; set; }
        public string? t7 { get; set; }
        public string? d7 { get; set; }

        public void SetTerm(int i, string like, string? date)
        {
            switch (i)
            {
                case 0: t0 = like; d0 = date; break;
                case 1: t1 = like; d1 = date; break;
                case 2: t2 = like; d2 = date; break;
                case 3: t3 = like; d3 = date; break;
                case 4: t4 = like; d4 = date; break;
                case 5: t5 = like; d5 = date; break;
                case 6: t6 = like; d6 = date; break;
                case 7: t7 = like; d7 = date; break;
            }
        }
    }

    /// <summary>SQLite-friendly row for Dapper.AOT (reads integer <c>kind</c> before casting to <see cref="MediaKind"/>).</summary>
    internal sealed class MediaItemRow
    {
        public long Id { get; init; }
        public int Kind { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public string TakenAt { get; init; } = "";
        public long DurationMs { get; init; }
        public long Version { get; init; }
        public bool Hdr { get; init; }
        public long Size { get; init; }
        public int ImageRev { get; init; }
        public bool Favorite { get; init; }

        public MediaItem ToMediaItem() => new()
        {
            Id = Id,
            Kind = (MediaKind)Kind,
            Width = Width,
            Height = Height,
            TakenAt = TakenAt,
            DurationMs = DurationMs,
            Version = Version,
            Hdr = Hdr,
            Size = Size,
            ImageRev = ImageRev,
            Favorite = Favorite,
        };
    }

    private static string EscapeLike(string term) =>
        term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    [GeneratedRegex(@"^(?<y>(?:19|20)\d{2})(?:[.\-/年](?<m>\d{1,2})月?(?:[.\-/](?<d>\d{1,2})日?)?)?$")]
    private static partial Regex DateTerm();

    /// <summary>"2007" → "2007", "2007.5" → "2007-05", "2007-05-19" → "2007-05-19"; null when not a date.</summary>
    internal static string? NormalizeDateTerm(string term)
    {
        var match = DateTerm().Match(term);
        if (!match.Success)
            return null;
        var result = match.Groups["y"].Value;
        if (match.Groups["m"].Success)
        {
            var month = int.Parse(match.Groups["m"].Value);
            if (month is < 1 or > 12)
                return null;
            result += $"-{month:D2}";
            if (match.Groups["d"].Success)
            {
                var day = int.Parse(match.Groups["d"].Value);
                if (day is < 1 or > 31)
                    return null;
                result += $"-{day:D2}";
            }
        }

        return result;
    }
}

/// <summary>Full media row for the image and video services.</summary>
public sealed class MediaRecord
{
    public const string Columns = """
        id AS Id, folder_id AS FolderId, rel_path AS RelPath, file_name AS FileName, format AS Format, kind AS Kind,
        size AS Size, mtime AS Mtime, width AS Width, height AS Height, orientation AS Orientation, taken_at AS TakenAt,
        taken_source AS TakenSource, duration_ms AS DurationMs, make AS Make, model AS Model, lens AS Lens,
        f_number AS FNumber, exposure_time AS ExposureTime, iso AS Iso, focal_length AS FocalLength,
        latitude AS Latitude, longitude AS Longitude, companion AS Companion, thumb_stamp AS ThumbStamp,
        video_codec AS VideoCodec, audio_codec AS AudioCodec, hdr AS Hdr, image_rev AS ImageRev, edit_count AS EditCount
        """;

    public long Id { get; init; }
    public long FolderId { get; init; }
    public string RelPath { get; init; } = "";
    public string FileName { get; init; } = "";
    public int Format { get; init; }
    public int Kind { get; init; }
    public long Size { get; init; }
    public long Mtime { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int Orientation { get; init; }
    public string TakenAt { get; init; } = "";
    public int TakenSource { get; init; }
    public long DurationMs { get; init; }
    public string? Make { get; init; }
    public string? Model { get; init; }
    public string? Lens { get; init; }
    public double? FNumber { get; init; }
    public string? ExposureTime { get; init; }
    public int? Iso { get; init; }
    public double? FocalLength { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public string? Companion { get; init; }
    public long ThumbStamp { get; init; }
    public string? VideoCodec { get; init; }
    public string? AudioCodec { get; init; }
    public bool Hdr { get; init; }
    public int ImageRev { get; init; }

    /// <summary>How often the file was rotated in place, keeping its time.</summary>
    public int EditCount { get; init; }

    public MediaFormat MediaFormat => (MediaFormat)Format;

    /// <summary>The ?v= of its URLs: changes whenever the file does (see ItemColumns).</summary>
    public long Version => Mtime / TimeSpan.TicksPerSecond + EditCount;
}
