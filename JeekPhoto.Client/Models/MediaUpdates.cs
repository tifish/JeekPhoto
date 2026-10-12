using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.Models;

/// <summary>
/// Items changed in this run (rotated, marked as favorite). Grids and the viewer show these
/// instead of the copies in lists loaded earlier, without loading the lists again.
/// </summary>
public sealed class MediaUpdates
{
    private readonly Dictionary<long, MediaItem> _items = [];

    /// <summary>Raised on the UI thread after <see cref="Put"/>.</summary>
    public event Action? Changed;

    /// <summary>Bumped by every favorite change; a favorites-only list loaded before a change reloads.</summary>
    public int FavoriteChanges { get; private set; }

    public void Put(MediaItem item, bool favoriteChanged = false)
    {
        if (favoriteChanged)
            FavoriteChanges++;
        _items[item.Id] = item;
        Changed?.Invoke();
    }

    /// <summary>The newer of the given item and the one changed in this run.</summary>
    public MediaItem Latest(MediaItem item) =>
        _items.TryGetValue(item.Id, out var newer) && newer.Version >= item.Version ? newer : item;

    public FolderSummary LatestCover(FolderSummary folder)
    {
        if (folder.CoverId is not { } id || !_items.TryGetValue(id, out var newer) || newer.Version <= folder.CoverVersion
            && newer.ImageRev == folder.CoverImageRev)
        {
            return folder;
        }

        return new FolderSummary
        {
            Id = folder.Id,
            Name = folder.Name,
            Title = folder.Title,
            Date = folder.Date,
            MediaCount = folder.MediaCount,
            TotalCount = folder.TotalCount,
            CoverId = folder.CoverId,
            CoverVersion = newer.Version,
            CoverHdr = newer.Hdr,
            CoverImageRev = newer.ImageRev,
            FirstTaken = folder.FirstTaken,
            LastTaken = folder.LastTaken,
        };
    }
}
