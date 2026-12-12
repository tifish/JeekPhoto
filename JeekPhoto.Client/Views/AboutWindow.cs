using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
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

        Title = $"关于 {appName}";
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
            Text = $"版本：{versionDisplay}",
            FontSize = 14,
            FontWeight = FontWeight.Medium,
        };

        _buildTimeText = new TextBlock
        {
            Name = "BuildTimeText",
            Text = isDev && !string.IsNullOrEmpty(buildTimeText)
                ? $"开发版编译时间：{buildTimeText}"
                : "",
            Opacity = 0.78,
            FontSize = 12.5,
            IsVisible = isDev && !string.IsNullOrEmpty(buildTimeText),
        };

        var channelText = new TextBlock
        {
            Text = "更新源：腾讯 CNB 镜像 + GitHub（固定 latest 通道）",
            Opacity = 0.7,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };

        _statusText = new TextBlock
        {
            Name = "UpdateStatusText",
            Text = isDev ? "开发版默认跳过自动更新，可点击下方按钮手动检查线上最新版。" : "点击“检查更新”检测是否有新版本。",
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

        _checkButton = new Button { Name = "CheckUpdateButton", Content = "检查更新" };
        _checkButton.Classes.Add("primary");
        _checkButton.Click += async (_, _) => await CheckAsync();

        _applyButton = new Button { Name = "ApplyUpdateButton", Content = "下载并更新", IsVisible = false };
        _applyButton.Classes.Add("primary");
        _applyButton.Click += async (_, _) => await ApplyAsync();

        _mobileDownloadButton = new Button
        {
            Name = "AboutMobileDownloadButton",
            Content = "扫码下载手机端…",
            IsVisible = _openMobileDownload is not null,
        };
        _mobileDownloadButton.Click += (_, _) => _openMobileDownload?.Invoke();

        var closeButton = new Button { Name = "CloseButton", Content = "关闭" };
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
        };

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
        _notesText.IsVisible = false;
        _checkButton.IsEnabled = false;
        _progressBar.IsVisible = true;
        _progressBar.IsIndeterminate = true;
        _statusText.Text = "正在并行检查腾讯 CNB 与 GitHub 更新…";

        try
        {
            var result = await _checkUpdateAsync(token);
            if (token.IsCancellationRequested)
                return;

            _progressBar.IsVisible = false;
            _statusText.Text = result.Summary;
            if (!string.IsNullOrWhiteSpace(result.Notes))
            {
                _notesText.Text = result.Notes;
                _notesText.IsVisible = true;
            }

            if (result.HasUpdate && result.ApplyAsync is not null)
            {
                _pendingApply = result.ApplyAsync;
                _applyButton.IsVisible = true;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _progressBar.IsVisible = false;
            _statusText.Text = $"检查更新失败：{ex.Message}";
        }
        finally
        {
            _checkButton.IsEnabled = true;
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
        _progressBar.IsVisible = true;
        _progressBar.IsIndeterminate = true;
        _statusText.Text = "正在选择更快的下载源并下载更新包…";

        var progress = new Progress<UpdateDownloadProgress>(p => Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested)
                return;
            var sourceLabel = CompanionDownloadResolver.SourceDisplayName(p.SourceName);
            if (p.TotalBytes is > 0)
            {
                _progressBar.IsIndeterminate = false;
                _progressBar.Value = Math.Clamp((double)p.ReceivedBytes / p.TotalBytes.Value, 0, 1);
                var pct = (int)Math.Round(_progressBar.Value * 100);
                _statusText.Text = $"正在从 {sourceLabel} 下载… {pct}%（{p.ReceivedBytes / (1024.0 * 1024.0):0.0} / {p.TotalBytes.Value / (1024.0 * 1024.0):0.0} MB）";
            }
            else
            {
                _statusText.Text = $"正在从 {sourceLabel} 下载… {p.ReceivedBytes / (1024.0 * 1024.0):0.0} MB";
            }
        }));

        try
        {
            await apply(progress, token);
        }
        catch (OperationCanceledException)
        {
            _statusText.Text = "已取消更新。";
        }
        catch (Exception ex)
        {
            _statusText.Text = $"更新失败：{ex.Message}";
        }
        finally
        {
            _progressBar.IsVisible = false;
            _checkButton.IsEnabled = true;
            _applyButton.IsEnabled = _pendingApply is not null;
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
