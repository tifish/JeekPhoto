using Jeek.Avalonia.Localization;
using JeekPhoto.Client.Remote;

namespace JeekPhoto.Client.ViewModels;

/// <summary>The browser's settings page; what it shows depends on the source (see <see cref="IBrowserSettingsProvider"/>).</summary>
public sealed class SettingsViewModel : PageViewModel
{
    public SettingsViewModel(BrowserViewModel browser) : base(browser)
    {
        Title = Localizer.Get(LocKeys.Nav_Settings);
        Content = (browser.Session.Source as IBrowserSettingsProvider)?.CreateSettings(browser);
    }

    /// <summary>The source's own settings view model, shown through its data template.</summary>
    public object? Content { get; }

    public override Task LoadAsync(bool silent) => Task.CompletedTask;

    public override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        Title = Localizer.Get(LocKeys.Nav_Settings);
        if (Content is RemoteSettingsViewModel remote)
            remote.OnLanguageChanged();
    }
}

/// <summary>A source with settings of its own (the remote source: server addresses, cache size, pairing).</summary>
public interface IBrowserSettingsProvider
{
    object CreateSettings(BrowserViewModel browser);
}
