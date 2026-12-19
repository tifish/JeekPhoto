using CommunityToolkit.Mvvm.ComponentModel;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client.Models;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.ViewModels;

/// <summary>
/// A named person's or an unnamed group's photos by day. Groups can be named (an existing name
/// merges them into that person); people renamed (another person's name merges), forgotten, or
/// told that selected photos are not them.
/// </summary>
public sealed partial class PersonPageViewModel : PageViewModel
{
    public PersonPageViewModel(BrowserViewModel browser, PersonSummary person, bool isGroup) : base(browser)
    {
        Person = person;
        IsGroup = isGroup;
        Title = isGroup ? Localizer.Get(LocKeys.People_Unnamed) : person.Name;
    }

    [ObservableProperty]
    private PersonSummary _person;

    [ObservableProperty]
    private bool _isGroup;

    public bool IsNamed => !IsGroup;

    [ObservableProperty]
    private IReadOnlyList<MediaSection> _sections = [];

    [ObservableProperty]
    private FixedMediaList _items = FixedMediaList.Empty;

    public override bool CanSelect => IsNamed;

    public override bool CanSelectAll => IsNamed && Items.Count > 0;

    public override void SelectAll()
    {
        if (!CanSelectAll)
            return;
        if (Selection.Count >= Items.Count)
        {
            ClearSelection();
            return;
        }
        SetSelection(Enumerable.Range(0, Items.Count).Select(i => Items.ItemAt(i)?.Id).Where(id => id.HasValue).Select(id => id!.Value));
    }

    public override IReadOnlyList<PageAction> SelectionActions =>
    [
        new(Localizer.Get(LocKeys.Person_NotThisPerson, Person.Name), async () =>
        {
            if (await RemoveSelectedAsync() is { } error)
                Browser.ShowToast(error);
        }),
    ];

    private int _loadVersion;

    public override async Task LoadAsync(bool silent)
    {
        var version = ++_loadVersion;
        Loading = !silent || Items.Count == 0;
        try
        {
            var items = IsGroup ? await Source.GetGroupMediaAsync(long.Parse(Person.Id)) : await Source.GetPersonMediaAsync(Person.Id);
            if (version != _loadVersion)
                return;
            if (items is null)
            {
                Error = IsGroup ? Localizer.Get(LocKeys.Person_GroupChanged) : Localizer.Get(LocKeys.Person_NotFound);
                return;
            }

            Items = new FixedMediaList(items);
            OnPropertyChanged(nameof(CanSelectAll));
            Sections = DaySections.Of(Items);
            Subtitle = Localizer.Get(LocKeys.People_PhotoCount, items.Count);
            EmptyText = items.Count == 0 ? Localizer.Get(LocKeys.Person_Empty) : null;
            Error = null;
        }
        catch (Exception ex)
        {
            if (version == _loadVersion && Items.Count == 0)
                Error = Describe(ex);
        }
        finally
        {
            if (version == _loadVersion)
                Loading = false;
        }
    }

    /// <summary>Names the group, or renames the person; an existing name merges. Returns an error message or null.</summary>
    public async Task<string?> NameAsync(string name)
    {
        name = name.Trim();
        if (name.Length == 0)
            return Localizer.Get(LocKeys.Person_NameEmpty);
        try
        {
            var person = IsGroup ? await Source.NameGroupAsync(long.Parse(Person.Id), name) : await Source.RenamePersonAsync(Person.Id, name);
            if (person is null)
                return IsGroup ? Localizer.Get(LocKeys.Person_GroupChangedShort) : Localizer.Get(LocKeys.Person_NotFound);
            Person = person;
            IsGroup = false;
            OnPropertyChanged(nameof(IsNamed));
            OnPropertyChanged(nameof(CanSelect));
            OnPropertyChanged(nameof(CanSelectAll));
            OnPropertyChanged(nameof(SelectionActions));
            Title = person.Name;
            await LoadAsync(silent: true);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Forgets the person's name; their faces go back to unnamed groups.</summary>
    public async Task<string?> ForgetAsync()
    {
        try
        {
            if (!await Source.ForgetPersonAsync(Person.Id))
                return Localizer.Get(LocKeys.Person_NotFound);
            Browser.GoBack();
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>The selected photos are not this person.</summary>
    public async Task<string?> RemoveSelectedAsync()
    {
        if (Selection.Count == 0)
            return null;
        try
        {
            var person = await Source.RemoveFromPersonAsync(Person.Id, Selection.ToList());
            if (person is null)
                return Localizer.Get(LocKeys.Person_NotFound);
            Person = person;
            ClearSelection();
            await LoadAsync(silent: true);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        if (IsGroup)
            Title = Localizer.Get(LocKeys.People_Unnamed);
        if (Items.Count > 0)
        {
            Sections = DaySections.Of(Items);
            Subtitle = Localizer.Get(LocKeys.People_PhotoCount, Items.Count);
        }
        else if (EmptyText is not null)
        {
            EmptyText = Localizer.Get(LocKeys.Person_Empty);
        }
    }
}
