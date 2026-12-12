using CommunityToolkit.Mvvm.ComponentModel;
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
        Title = isGroup ? "未命名" : person.Name;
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
        new($"不是{Person.Name}", async () =>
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
                Error = IsGroup ? "这个组已经变了（人脸重新分过组），请回到人物页刷新。" : "这个人已经不存在了。";
                return;
            }

            Items = new FixedMediaList(items);
            OnPropertyChanged(nameof(CanSelectAll));
            Sections = DaySections.Of(Items);
            Subtitle = $"{items.Count:N0} 张";
            EmptyText = items.Count == 0 ? "没有照片。" : null;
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
            return "名字不能为空。";
        try
        {
            var person = IsGroup ? await Source.NameGroupAsync(long.Parse(Person.Id), name) : await Source.RenamePersonAsync(Person.Id, name);
            if (person is null)
                return IsGroup ? "这个组已经变了，请回到人物页刷新。" : "这个人已经不存在了。";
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
                return "这个人已经不存在了。";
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
                return "这个人已经不存在了。";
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
}
