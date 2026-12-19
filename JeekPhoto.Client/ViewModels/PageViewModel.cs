using CommunityToolkit.Mvvm.ComponentModel;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client.Models;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.ViewModels;

/// <summary>A button of the selection bar.</summary>
public sealed record PageAction(string Label, Func<Task> Run, bool IsDanger = false);

/// <summary>A page of the browser: a tab's root, or a folder or person opened on top of it.</summary>
public abstract partial class PageViewModel(BrowserViewModel browser) : ObservableObject
{
    public BrowserViewModel Browser { get; } = browser;

    public BrowserSession Session => Browser.Session;

    public IPhotoSource Source => Browser.Session.Source;

    [ObservableProperty]
    private string _title = "";

    [ObservableProperty]
    private string _subtitle = "";

    /// <summary>Loading with nothing to show yet.</summary>
    [ObservableProperty]
    private bool _loading;

    /// <summary>Why the page could not load, or null.</summary>
    [ObservableProperty]
    private string? _error;

    /// <summary>Shown in place of an empty page, or null when there is something to show.</summary>
    [ObservableProperty]
    private string? _emptyText;

    /// <summary>Items picked with Ctrl+click.</summary>
    public HashSet<long> Selection { get; } = [];

    /// <summary>Bumped when <see cref="Selection"/> changes, to redraw the grid.</summary>
    [ObservableProperty]
    private int _selectionVersion;

    public bool HasSelection => Selection.Count > 0;

    public string SelectionText => Localizer.Get(LocKeys.Page_SelectionCount, Selection.Count);

    /// <summary>Whether Ctrl+click selects on this page (and what the selection is for).</summary>
    public virtual bool CanSelect => false;

    /// <summary>Whether Ctrl+A / Select All is supported on this page.</summary>
    public virtual bool CanSelectAll => false;

    /// <summary>Selects all items on the page (or clears if all are already selected).</summary>
    public virtual void SelectAll()
    {
    }

    /// <summary>What can be done with the selected items, next to "取消选择".</summary>
    public virtual IReadOnlyList<PageAction> SelectionActions => [];

    /// <summary>An item to scroll to and outline once the page shows it ("show in folder").</summary>
    [ObservableProperty]
    private MediaItem? _pendingJump;

    /// <summary>An item to put the keyboard cursor on: the one shown last when the viewer closed.</summary>
    [ObservableProperty]
    private MediaItem? _pendingFocus;

    /// <summary>Where the page was scrolled to, put back when it is shown again.</summary>
    public Avalonia.Vector ScrollOffset { get; set; }

    private bool _dirty;

    /// <summary>Marks an inactive cached page for lazy silent reload the next time it is shown.</summary>
    public void MarkDirty() => _dirty = true;

    public bool ConsumeDirty()
    {
        if (!_dirty)
            return false;
        _dirty = false;
        return true;
    }

    public void ToggleSelection(MediaItem item)
    {
        if (!Selection.Remove(item.Id))
            Selection.Add(item.Id);
        SelectionChanged();
    }

    public void SetSelection(IEnumerable<long> ids)
    {
        var next = ids as HashSet<long> ?? [.. ids];
        if (Selection.SetEquals(next))
            return;
        Selection.Clear();
        foreach (var id in next)
            Selection.Add(id);
        SelectionChanged();
    }

    public void ClearSelection()
    {
        Selection.Clear();
        SelectionChanged();
    }

    protected virtual void SelectionChanged()
    {
        SelectionVersion++;
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectionText));
    }

    /// <summary>Loads the page; <paramref name="silent"/> keeps what is shown until the answer is there.</summary>
    public abstract Task LoadAsync(bool silent);

    /// <summary>Called when the page is shown again (back navigation, tab switch).</summary>
    public virtual void OnShown()
    {
    }

    /// <summary>Called when the active UI language changes so pages can refresh dynamic titles/labels.</summary>
    public virtual void OnLanguageChanged()
    {
        OnPropertyChanged(nameof(SelectionText));
        OnPropertyChanged(nameof(SelectionActions));
    }

    protected static string Describe(Exception ex) => ex is PhotoSourceException ? ex.Message : Localizer.Get(LocKeys.Page_LoadFailed, ex.Message);
}
