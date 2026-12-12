using CommunityToolkit.Mvvm.ComponentModel;
using JeekPhoto.Client.Controls;
using JeekPhoto.Client.Models;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.ViewModels;

/// <summary>Named people first, then unnamed groups of faces, each as a round avatar.</summary>
public sealed partial class PeopleViewModel : PageViewModel
{
    public PeopleViewModel(BrowserViewModel browser) : base(browser)
    {
        Title = "人物";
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
            if (!overview.Available)
            {
                People = [];
                Groups = [];
                PeopleHeader = GroupsHeader = null;
                Progress = null;
                Subtitle = "";
                Error = null;
                EmptyText = "服务器上没有安装人脸模型。在电脑的管理窗口里点“安装模型”。";
                return;
            }

            People = overview.People.Select(p => Card(p, isGroup: false)).ToList();
            Groups = overview.Groups.Select(g => Card(g, isGroup: true)).ToList();
            PeopleHeader = People.Count > 0 ? $"人物  {People.Count}" : null;
            GroupsHeader = Groups.Count > 0 ? $"未命名  {Groups.Count}" : null;
            Progress = overview.Grouping ? "正在重新给人脸分组…"
                : overview.Pending > 0 ? $"还有 {overview.Pending:N0} 张照片没有识别人脸" : null;
            Subtitle = Progress ?? "";
            EmptyText = People.Count + Groups.Count == 0 ? "还没有识别出人脸。" : null;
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

    private static Card Card(PersonSummary person, bool isGroup) =>
        new((person, isGroup), ImageRequest.Face(person.CoverFaceId, person.CoverVersion),
            isGroup ? "未命名" : person.Name, $"{person.Count:N0} 张", Round: true);

    public override void OnShown()
    {
        // Names may have changed on a person page.
        if (People.Count + Groups.Count > 0)
            _ = LoadAsync(silent: true);
    }
}
