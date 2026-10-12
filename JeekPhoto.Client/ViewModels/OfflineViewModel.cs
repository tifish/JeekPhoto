namespace JeekPhoto.Client.ViewModels;

/// <summary>Folders, days and selections kept on this computer for browsing without the server.</summary>
public sealed class OfflineViewModel : PageViewModel
{
    public OfflineViewModel(BrowserViewModel browser) : base(browser)
    {
        Title = "离线";
        EmptyText = "还没有离线保存的内容。";
    }

    public override Task LoadAsync(bool silent) => Task.CompletedTask;
}
