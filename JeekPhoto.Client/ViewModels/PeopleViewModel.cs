using CommunityToolkit.Mvvm.ComponentModel;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client.Controls;
using JeekPhoto.Client.Models;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.ViewModels;

/// <summary>Named people first, then unnamed groups of faces, each as a round avatar.</summary>
public sealed partial class PeopleViewModel : PageViewModel
{
    public PeopleViewModel(BrowserViewModel browser) : base(browser)
    {
        Title = Localizer.Get(LocKeys.Nav_People);
    }

    [ObservableProperty]
    private IReadOnlyList<Card> _people = [];

    [ObservableProperty]
    private IReadOnlyList<Card> _groups = [];

    [ObservableProperty]
    private string? _peopleHeader;

    [ObservableProperty]
    private string? _groupsHeader;

    /// <summary>Faces still being found or grouped on the server.</summary>
    [ObservableProperty]
    private string? _progress;

    private PeopleOverview? _lastOverview;
    private int _loadVersion;

    public override async Task LoadAsync(bool silent)
    {
        var version = ++_loadVersion;
        Loading = !silent || People.Count + Groups.Count == 0;
        try
        {
            var overview = await Source.GetPeopleAsync();
            if (version != _loadVersion)
                return;
            _lastOverview = overview;
            ApplyOverview(overview);
            Error = null;
        }
        catch (Exception ex)
        {
            if (version == _loadVersion && People.Count + Groups.Count == 0)
                Error = Describe(ex);
        }
        finally
        {
            if (version == _loadVersion)
                Loading = false;
        }
    }

    private void ApplyOverview(PeopleOverview overview)
    {
        if (!overview.Available)
        {
            People = [];
            Groups = [];
            PeopleHeader = GroupsHeader = null;
            Progress = null;
            Subtitle = "";
            EmptyText = Localizer.Get(LocKeys.People_NoModel);
            return;
        }

        People = overview.People.Select(p => Card(p, isGroup: false)).ToList();
        Groups = overview.Groups.Select(g => Card(g, isGroup: true)).ToList();
        PeopleHeader = People.Count > 0 ? Localizer.Get(LocKeys.People_Header, People.Count) : null;
        GroupsHeader = Groups.Count > 0 ? Localizer.Get(LocKeys.People_UnnamedHeader, Groups.Count) : null;
        Progress = overview.Grouping ? Localizer.Get(LocKeys.People_Grouping)
            : overview.Pending > 0 ? Localizer.Get(LocKeys.People_Pending, overview.Pending) : null;
        Subtitle = Progress ?? "";
        EmptyText = People.Count + Groups.Count == 0 ? Localizer.Get(LocKeys.People_Empty) : null;
    }

    public override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        Title = Localizer.Get(LocKeys.Nav_People);
        if (_lastOverview is { } overview)
            ApplyOverview(overview);
    }

    private static Card Card(PersonSummary person, bool isGroup) =>
        new((person, isGroup), ImageRequest.Face(person.CoverFaceId, person.CoverVersion),
            isGroup ? Localizer.Get(LocKeys.People_Unnamed) : person.Name, Localizer.Get(LocKeys.People_PhotoCount, person.Count), Round: true);

    public override void OnShown()
    {
        // Names may have changed on a person page.
        if (People.Count + Groups.Count > 0)
            _ = LoadAsync(silent: true);
    }
}
