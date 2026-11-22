namespace JeekPhoto.Client.Models;

/// <summary>Looks up the selection key at a flattened grid index; returns false if not yet loaded.</summary>
public delegate bool DragKeyLookup<TKey>(int index, out TKey key);

/// <summary>
/// Tracks a range drag-selection session: starting on an unselected item adds the dragged range
/// on top of the pre-drag selection; starting on an already-selected item removes the range.
/// Pulling back shrinks the range back to the pre-drag snapshot.
/// </summary>
public sealed class DragSelectionTracker<TKey> where TKey : notnull
{
    private readonly HashSet<TKey> _baseSelection = [];
    private int _anchor = -1;
    private int _current = -1;
    private bool _selectMode;

    public bool IsActive => _anchor >= 0;

    public bool SelectMode => _selectMode;

    public int AnchorIndex => _anchor;

    public int CurrentIndex => _current;

    public IReadOnlySet<TKey> BaseSelection => _baseSelection;

    public void Start(int anchorIndex, IEnumerable<TKey> currentSelection, bool anchorWasSelected)
    {
        if (anchorIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(anchorIndex));
        _baseSelection.Clear();
        foreach (var item in currentSelection)
            _baseSelection.Add(item);
        _anchor = anchorIndex;
        _current = anchorIndex;
        _selectMode = !anchorWasSelected;
    }

    public HashSet<TKey> Update(int currentIndex, DragKeyLookup<TKey> tryGetKey)
    {
        if (!IsActive)
            throw new InvalidOperationException("Drag selection has not started.");
        if (currentIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(currentIndex));
        _current = currentIndex;
        return ComputeSelection(tryGetKey);
    }

    public HashSet<TKey> Recompute(DragKeyLookup<TKey> tryGetKey)
    {
        if (!IsActive)
            throw new InvalidOperationException("Drag selection has not started.");
        return ComputeSelection(tryGetKey);
    }

    public HashSet<TKey> Cancel()
    {
        var restored = new HashSet<TKey>(_baseSelection);
        End();
        return restored;
    }

    public void End()
    {
        _anchor = -1;
        _current = -1;
        _baseSelection.Clear();
    }

    private HashSet<TKey> ComputeSelection(DragKeyLookup<TKey> tryGetKey)
    {
        var result = new HashSet<TKey>(_baseSelection);
        var from = Math.Min(_anchor, _current);
        var to = Math.Max(_anchor, _current);
        for (var i = from; i <= to; i++)
        {
            if (tryGetKey(i, out var key))
            {
                if (_selectMode)
                    result.Add(key);
                else
                    result.Remove(key);
            }
        }

        return result;
    }
}
