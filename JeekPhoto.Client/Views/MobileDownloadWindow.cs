using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using JeekTools.Update;

namespace JeekPhoto.Client.Views;

/// <summary>
/// Companion Android QR download dialog: probes Tencent CNB and GitHub in parallel with live
/// progress updates, picks the faster mirror automatically, displays its QR code, and supports
/// switching mirrors, re-probing, copying the link, or opening it in a browser.
/// </summary>
public sealed class MobileDownloadWindow : Window
{
    private static MobileDownloadWindow? _open;

    private readonly CompanionDownloadResolver _resolver;
    private readonly Action? _openLocalDownloadPage;
    private readonly TextBlock _headline;
    private readonly TextBlock _versionBadge;
    private readonly ProgressBar _progressBar;
    private readonly StackPanel _probeRows;
    private readonly StackPanel _qrSection;
    private readonly Image _qrImage;
    private readonly TextBlock _sourceSummary;
    private readonly TextBox _urlBox;
    private readonly Button _switchSourceButton;
    private readonly Button _reprobeButton;
    private readonly Button _copyButton;
    private readonly Button _openBrowserButton;
    private readonly Button _localPageButton;
    private readonly Button _closeButton;

    private CancellationTokenSource? _probeCts;
    private Bitmap? _qrBitmap;
    private CompanionDownloadResolution? _resolution;
    private UpdateSource? _activeSource;
    private string _phase = "probing";

    public static MobileDownloadWindow? Current => _open;

    public static MobileDownloadWindow ShowFor(
        Window? owner,
        WindowIcon? icon,
        CompanionDownloadResolver resolver,
        Action? openLocalDownloadPage = null)
    {
        if (_open is not null)
        {
            if (_open.WindowState == WindowState.Minimized)
                _open.WindowState = WindowState.Normal;
            _open.Activate();
            return _open;
        }

        var window = new MobileDownloadWindow(resolver, owner, icon, openLocalDownloadPage);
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

    private MobileDownloadWindow(
        CompanionDownloadResolver resolver,
        Window? owner,
        WindowIcon? icon,
        Action? openLocalDownloadPage)
    {
        _resolver = resolver;
        _openLocalDownloadPage = openLocalDownloadPage;
        Title = "扫码下载手机端 (Android)";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = owner is { IsVisible: true } ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        RequestedThemeVariant = owner?.RequestedThemeVariant;
        Icon = icon ?? owner?.Icon;
        this.Bind(Window.BackgroundProperty, this.GetResourceObservable("SurfaceCanvasBrush"));

        _headline = new TextBlock
        {
            Name = "HeadlineText",
            Text = "正在测试腾讯 CNB 与 GitHub 下载速度，自动选择更快的扫码地址…",
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };

        _versionBadge = new TextBlock
        {
            Name = "VersionBadgeText",
            Opacity = 0.75,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
        };

        _progressBar = new ProgressBar
        {
            Name = "ProbeProgressBar",
            Minimum = 0,
            Maximum = 1,
            Height = 6,
            IsIndeterminate = true,
            Margin = new Thickness(0, 6, 0, 4),
        };

        _probeRows = new StackPanel { Name = "ProbeRows", Spacing = 5 };
        var probeCard = new Border { Child = _probeRows };
        probeCard.Classes.Add("card");

        _qrImage = new Image
        {
            Name = "QrImage",
            Width = 228,
            Height = 228,
            Stretch = Stretch.Uniform,
        };
        RenderOptions.SetBitmapInterpolationMode(_qrImage, BitmapInterpolationMode.None);

        var qrCard = new Border
        {
            Background = Brushes.White,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = _qrImage,
        };

        _sourceSummary = new TextBlock
        {
            Name = "SourceSummaryText",
            FontSize = 12,
            Opacity = 0.8,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };

        _urlBox = new TextBox
        {
            Name = "UrlBox",
            IsReadOnly = true,
            FontSize = 11.5,
            TextWrapping = TextWrapping.NoWrap,
        };

        _switchSourceButton = new Button { Name = "SwitchSourceButton", Content = "切换下载源" };
        _switchSourceButton.Click += (_, _) => SwitchSource();

        _reprobeButton = new Button { Name = "ReprobeButton", Content = "重新测速" };
        _reprobeButton.Click += (_, _) => StartProbe();

        _copyButton = new Button { Name = "CopyButton", Content = "复制链接" };
        _copyButton.Classes.Add("primary");
        _copyButton.Click += async (_, _) => await CopyActiveUrlAsync();

        _openBrowserButton = new Button { Name = "OpenBrowserButton", Content = "浏览器打开" };
        _openBrowserButton.Click += (_, _) => OpenActiveUrl();

        var qrActions = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            ItemSpacing = 8,
            LineSpacing = 8,
        };
        qrActions.Children.Add(_switchSourceButton);
        qrActions.Children.Add(_reprobeButton);
        qrActions.Children.Add(_copyButton);
        qrActions.Children.Add(_openBrowserButton);

        _qrSection = new StackPanel
        {
            Name = "QrSection",
            Spacing = 10,
            IsVisible = false,
            Margin = new Thickness(0, 6, 0, 0),
            Children =
            {
                qrCard,
                _sourceSummary,
                _urlBox,
                qrActions,
            },
        };

        _localPageButton = new Button
        {
            Name = "LocalDownloadPageButton",
            Content = "局域网/外网下载页…",
            IsVisible = _openLocalDownloadPage is not null,
        };
        _localPageButton.Click += (_, _) => _openLocalDownloadPage?.Invoke();

        _closeButton = new Button
        {
            Name = "CloseButton",
            Content = "取消",
        };
        _closeButton.Click += (_, _) => Close();

        var footer = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(_closeButton, Dock.Right);
        footer.Children.Add(_closeButton);
        footer.Children.Add(_localPageButton);

        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 8,
            Children =
            {
                _headline,
                _versionBadge,
                _progressBar,
                probeCard,
                _qrSection,
                footer,
            },
        };

        Closed += (_, _) => Cleanup();
        Opened += (_, _) => StartProbe();
    }

    public string Phase => _phase;
    public string Headline => _headline.Text ?? "";
    public string VersionBadge => _versionBadge.Text ?? "";
    public string? ActiveSourceName => _activeSource?.Name;
    public string? ActiveUrl => _activeSource?.PackageUrl;
    public bool QrVisible => _qrSection.IsVisible;
    public CompanionDownloadResolution? Resolution => _resolution;

    public void StartProbe()
    {
        CancelProbe();
        _phase = "probing";
        _resolution = null;
        _activeSource = null;
        ClearQr();

        _qrSection.IsVisible = false;
        _progressBar.IsVisible = true;
        _progressBar.IsIndeterminate = true;
        _versionBadge.IsVisible = false;
        _closeButton.Content = "取消";
        _headline.Text = "正在测试腾讯 CNB 与 GitHub 下载速度，自动选择更快的扫码地址…";

        var cts = new CancellationTokenSource();
        _probeCts = cts;
        var progress = new Progress<CompanionDownloadProbeProgress>(p =>
        {
            if (ReferenceEquals(_probeCts, cts) && !cts.IsCancellationRequested)
                UpdateProbeProgress(p);
        });
        _ = RunProbeAsync(progress, cts);
    }

    private async Task RunProbeAsync(IProgress<CompanionDownloadProbeProgress> progress, CancellationTokenSource cts)
    {
        try
        {
            var result = await _resolver.ResolveAsync(progress, probe: true, cts.Token);
            if (cts.IsCancellationRequested)
                return;

            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_probeCts, cts) && !cts.IsCancellationRequested)
                    ApplyResolution(result);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested)
                return;

            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_probeCts, cts) || cts.IsCancellationRequested)
                    return;
                var fallback = new CompanionDownloadResolution(
                    _resolver.Sources[0],
                    _resolver.Sources,
                    _resolver.Sources.Select(s => new CompanionSourceProbeStatus(s.Name, "failed", false, 0, 0, false, ex.Message)).ToArray(),
                    Manifest: null,
                    AnyReachable: false);
                ApplyResolution(fallback);
            });
        }
    }

    private void UpdateProbeProgress(CompanionDownloadProbeProgress p)
    {
        _phase = p.Phase;
        RenderProbeRows(p.Sources, selectedSourceName: null);
        if (p.CompletedSources > 0 && p.TotalSources > 0)
        {
            _progressBar.IsIndeterminate = false;
            _progressBar.Value = (double)p.CompletedSources / p.TotalSources;
            _headline.Text = $"正在测试下载源速度（已完成 {p.CompletedSources}/{p.TotalSources}）…";
        }

        UpdateVersionBadge(p.Manifest);
    }

    private void ApplyResolution(CompanionDownloadResolution result)
    {
        _phase = "ready";
        _resolution = result;
        _progressBar.IsVisible = false;
        _closeButton.Content = "关闭";
        UpdateVersionBadge(result.Manifest);
        SelectSource(result.Recommended);
        _qrSection.IsVisible = true;
    }

    private void SelectSource(UpdateSource source)
    {
        _activeSource = source;
        if (_resolution is not null)
            RenderProbeRows(_resolution.Probes, selectedSourceName: source.Name);

        var sourceLabel = CompanionDownloadResolver.SourceDisplayName(source.Name);
        var probe = _resolution?.Probes.FirstOrDefault(p => string.Equals(p.SourceName, source.Name, StringComparison.OrdinalIgnoreCase));

        if (_resolution is { AnyReachable: false })
        {
            _headline.Text = $"两个下载源当前均测速失败，已默认展示 {sourceLabel} 二维码";
        }
        else if (probe is { Ok: true })
        {
            _headline.Text = $"已选择更快的下载源：{sourceLabel}（{FormatSpeed(probe.BytesPerSecond)}）";
        }
        else
        {
            _headline.Text = $"当前下载源：{sourceLabel}";
        }

        _sourceSummary.Text = "请使用手机浏览器或扫码工具扫描二维码下载 Android 安装包（APK），装好后再扫配对二维码。";
        _urlBox.Text = source.PackageUrl;

        var other = _resolution?.Sources.FirstOrDefault(s => !string.Equals(s.Name, source.Name, StringComparison.OrdinalIgnoreCase));
        if (other is not null)
        {
            _switchSourceButton.IsVisible = true;
            _switchSourceButton.Content = $"切换到 {CompanionDownloadResolver.SourceDisplayName(other.Name)}";
        }
        else
        {
            _switchSourceButton.IsVisible = false;
        }

        ClearQr();
        using var ms = new MemoryStream(CompanionDownloadResolver.EncodeQrPng(source.PackageUrl));
        _qrBitmap = new Bitmap(ms);
        _qrImage.Source = _qrBitmap;
    }

    public void SwitchSource()
    {
        if (_resolution is null || _activeSource is null)
            return;
        var next = _resolution.Sources.FirstOrDefault(s => !string.Equals(s.Name, _activeSource.Name, StringComparison.OrdinalIgnoreCase));
        if (next is not null)
            SelectSource(next);
    }

    private async Task CopyActiveUrlAsync()
    {
        if (_activeSource is null)
            return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
            return;
        await clipboard.SetTextAsync(_activeSource.PackageUrl);
        _copyButton.Content = "已复制";
        DispatcherTimer.RunOnce(() => _copyButton.Content = "复制链接", TimeSpan.FromSeconds(1.5));
    }

    private void OpenActiveUrl()
    {
        if (_activeSource is null)
            return;
        Process.Start(new ProcessStartInfo(_activeSource.PackageUrl) { UseShellExecute = true });
    }

    private void UpdateVersionBadge(ReleaseManifest? manifest)
    {
        if (manifest is null)
            return;
        var sizeText = manifest.Size > 0 ? $" · {manifest.Size / (1024.0 * 1024.0):0.0} MB" : "";
        _versionBadge.Text = $"Android 最新版本：{manifest.DisplayVersion}{sizeText}";
        _versionBadge.IsVisible = true;
    }

    private void RenderProbeRows(IReadOnlyList<CompanionSourceProbeStatus> rows, string? selectedSourceName)
    {
        _probeRows.Children.Clear();
        foreach (var row in rows)
        {
            var isSelected = selectedSourceName is not null && string.Equals(row.SourceName, selectedSourceName, StringComparison.OrdinalIgnoreCase);
            var name = CompanionDownloadResolver.SourceDisplayName(row.SourceName);
            var statusText = row.State switch
            {
                "probing" => "正在测速…",
                "done" => FormatSpeed(row.BytesPerSecond),
                "failed" when row.TimedOut => "连接超时",
                "failed" when !string.IsNullOrWhiteSpace(row.Error) => $"不可用（{row.Error}）",
                _ => "不可用",
            };

            _probeRows.Children.Add(new TextBlock
            {
                Text = isSelected ? $"● {name}：{statusText}（当前）" : $"○ {name}：{statusText}",
                FontSize = 12.5,
                FontWeight = isSelected ? FontWeight.SemiBold : FontWeight.Normal,
                Opacity = isSelected || row.State == "probing" ? 1.0 : 0.72,
            });
        }
    }

    private static string FormatSpeed(double bytesPerSecond) => bytesPerSecond >= 1024 * 1024
        ? $"{bytesPerSecond / (1024 * 1024):0.0} MB/s"
        : $"{bytesPerSecond / 1024:0} KB/s";

    private void CancelProbe()
    {
        if (_probeCts is null)
            return;
        try { _probeCts.Cancel(); } catch { }
        _probeCts.Dispose();
        _probeCts = null;
    }

    private void ClearQr()
    {
        _qrImage.Source = null;
        _qrBitmap?.Dispose();
        _qrBitmap = null;
    }

    private void Cleanup()
    {
        CancelProbe();
        ClearQr();
    }
}
