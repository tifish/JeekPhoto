using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Jeek.Avalonia.Localization;
using JeekTools.Update;

namespace JeekPhoto.Client.Views;

/// <summary>Result returned by an app's manual update check callback for <see cref="AboutWindow"/>.</summary>
public sealed record AboutUpdateInfo(
    bool HasUpdate,
    string Summary,
    string? Notes,
    Func<IProgress<UpdateDownloadProgress>, CancellationToken, Task>? ApplyAsync);

/// <summary>
/// About &amp; Update dialog shared by JeekPhoto and JeekPhotoViewer.
/// Shows the version string (including local build timestamp for dev builds),
/// checks CNB + GitHub updates, and opens the mobile QR download dialog.
/// </summary>
public sealed class AboutWindow : Window
{
    private static AboutWindow? _open;

    private readonly Func<CancellationToken, Task<AboutUpdateInfo>> _checkUpdateAsync;
    private readonly Action? _openMobileDownload;
    private readonly TextBlock _versionText;
    private readonly TextBlock _buildTimeText;
    private readonly TextBlock _statusText;
    private readonly TextBlock _notesText;
    private readonly ProgressBar _progressBar;
    private readonly Button _checkButton;
    private readonly Button _applyButton;
    private readonly Button _cancelButton;
    private readonly Button _mobileDownloadButton;

    private CancellationTokenSource? _cts;
    private Func<IProgress<UpdateDownloadProgress>, CancellationToken, Task>? _pendingApply;

    public static AboutWindow? Current => _open;

    public static AboutWindow ShowFor(
        Window? owner,
        WindowIcon? icon,
        string appName,
        string subtitle,
        string versionDisplay,
        bool isDev,
        string? buildTimeText,
        Func<CancellationToken, Task<AboutUpdateInfo>> checkUpdateAsync,
        Action? openMobileDownload = null)
    {
        if (_open is not null)
        {
            if (_open.WindowState == WindowState.Minimized)
                _open.WindowState = WindowState.Normal;
            WindowPlacement.Clamp(_open, owner);
            _open.Activate();
            return _open;
        }

        var window = new AboutWindow(owner, icon, appName, subtitle, versionDisplay, isDev, buildTimeText, checkUpdateAsync, openMobileDownload);
        _open = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_open, window))
                _open = null;
        };
        if (owner is { IsVisible: true })
            window.Show(owner);
        else
            window.Show();
        return window;
    }

    private AboutWindow(
        Window? owner,
        WindowIcon? icon,
        string appName,
        string subtitle,
        string versionDisplay,
        bool isDev,
        string? buildTimeText,
        Func<CancellationToken, Task<AboutUpdateInfo>> checkUpdateAsync,
        Action? openMobileDownload)
    {
        _checkUpdateAsync = checkUpdateAsync;
        _openMobileDownload = openMobileDownload;

        Title = Localizer.Get(LocKeys.About_Title, appName);
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = owner is { IsVisible: true } ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        RequestedThemeVariant = owner?.RequestedThemeVariant;
        Icon = icon ?? owner?.Icon;
        this.Bind(Window.BackgroundProperty, this.GetResourceObservable("SurfaceCanvasBrush"));

        var nameText = new TextBlock
        {
            Text = appName,
            FontSize = 20,
            FontWeight = FontWeight.SemiBold,
        };

        var subtitleText = new TextBlock
        {
            Text = subtitle,
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap,
        };

        _versionText = new TextBlock
        {
            Name = "VersionText",
            Text = Localizer.Get(LocKeys.About_Version, versionDisplay),
            FontSize = 14,
            FontWeight = FontWeight.Medium,
        };

        _buildTimeText = new TextBlock
        {
            Name = "BuildTimeText",
            Text = isDev && !string.IsNullOrEmpty(buildTimeText)
                ? Localizer.Get(LocKeys.About_DevBuildTime, buildTimeText)
                : "",
            Opacity = 0.78,
            FontSize = 12.5,
            IsVisible = isDev && !string.IsNullOrEmpty(buildTimeText),
        };

        var channelText = new TextBlock
        {
            Text = Localizer.Get(LocKeys.About_Channel),
            Opacity = 0.7,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };

        _statusText = new TextBlock
        {
            Name = "UpdateStatusText",
            Text = isDev ? Localizer.Get(LocKeys.About_DevHint) : Localizer.Get(LocKeys.About_ReleaseHint),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
        };

        _notesText = new TextBlock
        {
            Name = "UpdateNotesText",
            Opacity = 0.8,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 140,
            IsVisible = false,
        };

        _progressBar = new ProgressBar
        {
            Name = "UpdateProgressBar",
            Minimum = 0,
            Maximum = 1,
            Height = 6,
            IsVisible = false,
        };

        _checkButton = new Button { Name = "CheckUpdateButton", Content = Localizer.Get(LocKeys.About_CheckBtn) };
        _checkButton.Classes.Add("primary");
        _checkButton.Click += async (_, _) => await CheckAsync();

        _applyButton = new Button { Name = "ApplyUpdateButton", Content = Localizer.Get(LocKeys.About_ApplyBtn), IsVisible = false };
        _applyButton.Classes.Add("primary");
        _applyButton.Click += async (_, _) => await ApplyAsync();

        _cancelButton = new Button { Name = "CancelUpdateButton", Content = Localizer.Get(LocKeys.Common_Cancel), IsVisible = false };
        _cancelButton.Click += (_, _) => CancelPending();

        _mobileDownloadButton = new Button
        {
            Name = "AboutMobileDownloadButton",
            Content = Localizer.Get(LocKeys.Tray_MobileDownload),
            IsVisible = _openMobileDownload is not null,
        };
        _mobileDownloadButton.Click += (_, _) => _openMobileDownload?.Invoke();

        var closeButton = new Button { Name = "CloseButton", Content = Localizer.Get(LocKeys.Common_Close) };
        closeButton.Click += (_, _) => Close();

        var actionRow = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 8,
            LineSpacing = 8,
            Margin = new Thickness(0, 6, 0, 0),
        };
        actionRow.Children.Add(_checkButton);
        actionRow.Children.Add(_applyButton);
        actionRow.Children.Add(_cancelButton);
        actionRow.Children.Add(_mobileDownloadButton);

        var footer = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(closeButton, Dock.Right);
        footer.Children.Add(closeButton);

        var infoCard = new Border
        {
            Child = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    _versionText,
                    _buildTimeText,
                    channelText,
                },
            },
        };
        infoCard.Classes.Add("card");

        Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 10,
                Children =
                {
                    nameText,
                    subtitleText,
                    infoCard,
                    _statusText,
                    _progressBar,
                    _notesText,
                    actionRow,
                    footer,
                },
            },
        };

        WindowPlacement.Attach(this);
        Closed += (_, _) => CancelPending();
    }

    public string VersionText => _versionText.Text ?? "";
    public string BuildTimeText => _buildTimeText.Text ?? "";
    public string UpdateStatusText => _statusText.Text ?? "";

    public async Task CheckAsync()
    {
        CancelPending();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _pendingApply = null;
        _applyButton.IsVisible = false;
        _cancelButton.IsVisible = true;
        _notesText.IsVisible = false;
        _checkButton.IsEnabled = false;
        _progressBar.IsVisible = true;
        _progressBar.IsIndeterminate = true;
        _statusText.Text = Localizer.Get(LocKeys.About_Checking);

        try
        {
            var result = await _checkUpdateAsync(token);
            if (token.IsCancellationRequested)
                return;

            _statusText.Text = result.Summary;
            if (!string.IsNullOrWhiteSpace(result.Notes))
            {
                _notesText.Text = result.Notes;
                _notesText.IsVisible = true;
            }

            if (result.HasUpdate && result.ApplyAsync is not null)
            {
                _pendingApply = result.ApplyAsync;
                await RunApplyAsync(result.ApplyAsync, token);
                return;
            }

            _progressBar.IsVisible = false;
        }
        catch (OperationCanceledException)
        {
            _progressBar.IsVisible = false;
            _statusText.Text = Localizer.Get(LocKeys.About_Cancelled);
        }
        catch (Exception ex)
        {
            _progressBar.IsVisible = false;
            _statusText.Text = Localizer.Get(LocKeys.About_CheckFailed, ex.Message);
        }
        finally
        {
            _cancelButton.IsVisible = false;
            _checkButton.IsEnabled = true;
            _applyButton.IsEnabled = _pendingApply is not null;
        }
    }

    private async Task ApplyAsync()
    {
        if (_pendingApply is not { } apply)
            return;

        CancelPending();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _checkButton.IsEnabled = false;
        _applyButton.IsEnabled = false;
        _cancelButton.IsVisible = true;
        try
        {
            await RunApplyAsync(apply, token);
        }
        finally
        {
            _cancelButton.IsVisible = false;
            _checkButton.IsEnabled = true;
            _applyButton.IsEnabled = _pendingApply is not null;
        }
    }

    private async Task RunApplyAsync(
        Func<IProgress<UpdateDownloadProgress>, CancellationToken, Task> apply,
        CancellationToken token)
    {
        _applyButton.IsVisible = false;
        _progressBar.IsVisible = true;
        _progressBar.IsIndeterminate = true;
        _statusText.Text = Localizer.Get(LocKeys.About_DownloadingSelect);

        var progress = new Progress<UpdateDownloadProgress>(p => Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested)
                return;
            var sourceLabel = AppLocalization.SourceDisplayName(p.SourceName);
            if (p.TotalBytes is > 0)
            {
                _progressBar.IsIndeterminate = false;
                _progressBar.Value = Math.Clamp((double)p.ReceivedBytes / p.TotalBytes.Value, 0, 1);
                var pct = (int)Math.Round(_progressBar.Value * 100);
                _statusText.Text = Localizer.Get(LocKeys.About_DownloadingPct, sourceLabel, pct, p.ReceivedBytes / (1024.0 * 1024.0), p.TotalBytes.Value / (1024.0 * 1024.0));
            }
            else
            {
                _statusText.Text = Localizer.Get(LocKeys.About_DownloadingSize, sourceLabel, p.ReceivedBytes / (1024.0 * 1024.0));
            }
        }));

        try
        {
            await apply(progress, token);
        }
        catch (OperationCanceledException)
        {
            _statusText.Text = Localizer.Get(LocKeys.About_Cancelled);
            _applyButton.IsVisible = _pendingApply is not null;
        }
        catch (Exception ex)
        {
            _statusText.Text = Localizer.Get(LocKeys.About_UpdateFailed, ex.Message);
            _applyButton.IsVisible = _pendingApply is not null;
        }
        finally
        {
            _progressBar.IsVisible = false;
        }
    }

    private void CancelPending()
    {
        if (_cts is null)
            return;
        try { _cts.Cancel(); } catch { }
        _cts.Dispose();
        _cts = null;
    }
}
