using JeekPhoto.Client.Models;

namespace JeekPhoto.Tests;

public class DragSelectionTests
{
    private static readonly long[] Ids = [10, 20, 30, 40, 50, 60, 70, 80];

    private static bool Lookup(int index, out long id)
    {
        if (index >= 0 && index < Ids.Length)
        {
            id = Ids[index];
            return true;
        }

        id = 0;
        return false;
    }

    [Fact]
    public void ForwardDragSelectsContiguousRangeAndPreservesExisting()
    {
        var tracker = new DragSelectionTracker<long>();
        tracker.Start(anchorIndex: 2, currentSelection: [10L], anchorWasSelected: false);

        Assert.True(tracker.IsActive);
        Assert.True(tracker.SelectMode);

        var updated = tracker.Update(5, Lookup);
        Assert.Equal([10L, 30L, 40L, 50L, 60L], updated.Order().ToArray());
    }

    [Fact]
    public void PullBackAndReverseDragRestoresItemsOutsideRange()
    {
        var tracker = new DragSelectionTracker<long>();
        tracker.Start(anchorIndex: 3, currentSelection: [10L, 80L], anchorWasSelected: false);

        var expanded = tracker.Update(6, Lookup);
        Assert.Equal([10L, 40L, 50L, 60L, 70L, 80L], expanded.Order().ToArray());

        var shrunk = tracker.Update(4, Lookup);
        Assert.Equal([10L, 40L, 50L, 80L], shrunk.Order().ToArray());

        var reversed = tracker.Update(1, Lookup);
        Assert.Equal([10L, 20L, 30L, 40L, 80L], reversed.Order().ToArray());
    }

    [Fact]
    public void DragStartingOnSelectedItemDeselectsRangeAndCanPullBack()
    {
        var tracker = new DragSelectionTracker<long>();
        tracker.Start(anchorIndex: 2, currentSelection: [10L, 20L, 30L, 40L, 50L, 60L], anchorWasSelected: true);

        Assert.False(tracker.SelectMode);

        var deselected = tracker.Update(4, Lookup);
        Assert.Equal([10L, 20L, 60L], deselected.Order().ToArray());

        var pulledBack = tracker.Update(3, Lookup);
        Assert.Equal([10L, 20L, 50L, 60L], pulledBack.Order().ToArray());
    }

    [Fact]
    public void CancelRestoresPreDragSelection()
    {
        var tracker = new DragSelectionTracker<long>();
        tracker.Start(anchorIndex: 1, currentSelection: [70L], anchorWasSelected: false);
        tracker.Update(4, Lookup);

        var restored = tracker.Cancel();
        Assert.False(tracker.IsActive);
        Assert.Equal([70L], restored.Order().ToArray());
    }

    [Fact]
    public void RecomputePicksUpItemsLoadedMidDrag()
    {
        var loaded = new long?[] { 10, null, null, 40 };
        bool SparseLookup(int index, out long id)
        {
            if (index >= 0 && index < loaded.Length && loaded[index] is { } value)
            {
                id = value;
                return true;
            }

            id = 0;
            return false;
        }

        var tracker = new DragSelectionTracker<long>();
        tracker.Start(anchorIndex: 0, currentSelection: [], anchorWasSelected: false);
        Assert.Equal([10L, 40L], tracker.Update(3, SparseLookup).Order().ToArray());

        loaded[1] = 20;
        loaded[2] = 30;
        Assert.Equal([10L, 20L, 30L, 40L], tracker.Recompute(SparseLookup).Order().ToArray());
    }
}
