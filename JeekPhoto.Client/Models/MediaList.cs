using Jeek.Avalonia.Localization;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.Models;

/// <summary>
/// A list the viewer pages through and grids draw from. Items may still be loading (null); the
/// list raises <see cref="ItemsChanged"/> on the UI thread when they arrive.
/// </summary>
public interface IMediaList
{
    int Count { get; }

    /// <summary>The item, or null while it is being loaded (asking starts the load).</summary>
    MediaItem? ItemAt(int index);

    event Action? ItemsChanged;
}

/// <summary>A list that is loaded in one piece.</summary>
public sealed class FixedMediaList(IReadOnlyList<MediaItem> items) : IMediaList
{
    public static FixedMediaList Empty { get; } = new([]);

    public IReadOnlyList<MediaItem> Items { get; } = items;

    public int Count => Items.Count;

    public MediaItem? ItemAt(int index) => (uint)index < (uint)Items.Count ? Items[index] : null;

    public int IndexOf(long id)
    {
        for (var i = 0; i < Items.Count; i++)
        {
            if (Items[i].Id == id)
                return i;
        }

        return -1;
    }

    public event Action? ItemsChanged
    {
        add { }
        remove { }
    }
}

/// <summary>
/// A run of grid cells under an optional header: <see cref="Count"/> items of <see cref="List"/>
/// starting at <see cref="Offset"/>. Opening one shows the whole list in the viewer.
/// </summary>
public sealed record MediaSection(string? Header, IMediaList List, int Offset, int Count)
{
    /// <summary>Lets a view tell its sections apart (the day of a timeline section, for example).</summary>
    public object? Tag { get; init; }

    /// <summary>Shown at the edge while scrolling past this section (the month or day).</summary>
    public string? ScrollLabel { get; init; }

    /// <summary>Optional pill button drawn on the right of the section header (e.g. "整理到照片库" or "全选当天").</summary>
    public string? ActionLabel { get; init; }

    public MediaItem? ItemAt(int index) => List.ItemAt(Offset + index);
}

/// <summary>Splits a list sorted by shooting time into one section per day, with "8月12日 周三  12 项" headers.</summary>
public static class DaySections
{
    public static IReadOnlyList<MediaSection> Of(FixedMediaList list)
    {
        var sections = new List<MediaSection>();
        var start = 0;
        for (var i = 1; i <= list.Count; i++)
        {
            if (i < list.Count && Day(list.Items[i]) == Day(list.Items[start]))
                continue;
            var day = Day(list.Items[start]);
            sections.Add(new MediaSection(Localizer.Get(LocKeys.Timeline_DayHeader, Format.Day(day), i - start), list, start, i - start) { Tag = day, ScrollLabel = Format.Day(day) });
            start = i;
        }

        return sections;
    }

    private static string Day(MediaItem item) => item.TakenAt.Length >= 10 ? item.TakenAt[..10] : item.TakenAt;
}
