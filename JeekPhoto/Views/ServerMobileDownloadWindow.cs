using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client;
using JeekPhoto.Client.Views;
using JeekPhoto.Core;
using JeekPhoto.Services;
using JeekTools.Update;

namespace JeekPhoto.Views;

/// <summary>
/// PC-hosted companion Android QR download dialog:
/// serves the APK directly from this PC's JeekPhoto server (/download or temporary /d/{token}),
/// automatically downloading/updating the local Android APK from CNB/GitHub when missing or outdated,
/// and offering a one-click start button if the PC service port was manually closed.
/// </summary>
public sealed class ServerMobileDownloadWindow : Window
{
    private static ServerMobileDownloadWindow? _open;

    private readonly AppHost _host;
    private readonly TextBlock _headline;
    private readonly TextBlock _versionBadge;
    private readonly ProgressBar _progressBar;
    private readonly TextBlock _statusNote;
    private readonly StackPanel _serviceBlockedSection;
    private readonly Button _startServiceButton;
    private readonly StackPanel _qrSection;
    private readonly ComboBox _urlSelector;
    private readonly Image _qrImage;
    private readonly TextBlock _sourceSummary;
    private readonly TextBox _urlBox;
    private readonly Button _refreshApkButton;
    private readonly Button _copyButton;
    private readonly Button _openBrowserButton;
    private readonly Button _closeButton;

    private CancellationTokenSource? _syncCts;
    private Bitmap? _qrBitmap;
    private IReadOnlyList<EndpointOption> _endpoints = [];
    private string? _activeUrl;
    private string _phase = "init";
    private bool _updatingSelector;

    private sealed record EndpointOption(string Label, string Url);

    public static ServerMobileDownloadWindow? Current => _open;

    public static ServerMobileDownloadWindow ShowFor(Window? owner, WindowIcon? icon, AppHost host)
    {
        if (_open is not null)
        {
            if (_open.WindowState == WindowState.Minimized)
                _open.WindowState = WindowState.Normal;
            WindowPlacement.Clamp(_open, owner);
            _open.Activate();
            return _open;
        }

        var window = new ServerMobileDownloadWindow(host, owner, icon);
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

    private ServerMobileDownloadWindow(AppHost host, Window? owner, WindowIcon? icon)
    {
        _host = host;
        Title = Localizer.Get(LocKeys.MobileDl_Title);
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
            Text = Localizer.Get(LocKeys.ServerDl_Preparing),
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
            Name = "SyncProgressBar",
            Minimum = 0,
            Maximum = 1,
            Height = 6,
            IsIndeterminate = true,
            IsVisible = false,
            Margin = new Thickness(0, 6, 0, 4),
        };

        _statusNote = new TextBlock
        {
            Name = "StatusNoteText",
            FontSize = 12.5,
            Opacity = 0.85,
            TextWrapping = TextWrapping.Wrap,
        };

        var statusCard = new Border { Child = _statusNote };
        statusCard.Classes.Add("card");

        _startServiceButton = new Button
        {
            Name = "StartServiceButton",
            Content = Localizer.Get(LocKeys.ServerDl_StartServiceBtn),
        };
        _startServiceButton.Classes.Add("primary");
        _startServiceButton.Click += async (_, _) => await OnActionButtonClickedAsync();

        _serviceBlockedSection = new StackPanel
        {
            Name = "ServiceBlockedSection",
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            IsVisible = false,
            Margin = new Thickness(0, 4, 0, 0),
            Children = { _startServiceButton },
        };

        _urlSelector = new ComboBox
        {
            Name = "EndpointSelector",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsVisible = false,
        };
        _urlSelector.SelectionChanged += (_, _) =>
        {
            if (_updatingSelector) return;
            if (_urlSelector.SelectedIndex >= 0 && _urlSelector.SelectedIndex < _endpoints.Count)
                SelectEndpoint(_endpoints[_urlSelector.SelectedIndex]);
        };

        _qrImage = new Image
        {
            Name = "QrImage",
            Width = 200,
            Height = 200,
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

        _refreshApkButton = new Button { Name = "RefreshApkButton", Content = Localizer.Get(LocKeys.ServerDl_RefreshApkBtn) };
        _refreshApkButton.Click += (_, _) => StartSync(forceShowProgress: true);

        _copyButton = new Button { Name = "CopyButton", Content = Localizer.Get(LocKeys.Common_CopyLink) };
        _copyButton.Classes.Add("primary");
        _copyButton.Click += async (_, _) => await CopyActiveUrlAsync();

        _openBrowserButton = new Button { Name = "OpenBrowserButton", Content = Localizer.Get(LocKeys.Common_OpenInBrowser) };
        _openBrowserButton.Click += (_, _) => OpenActiveUrl();

        var qrActions = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            ItemSpacing = 8,
            LineSpacing = 8,
        };
        qrActions.Children.Add(_refreshApkButton);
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
                _urlSelector,
                qrCard,
                _sourceSummary,
                _urlBox,
                qrActions,
            },
        };

        _closeButton = new Button
        {
            Name = "CloseButton",
            Content = Localizer.Get(LocKeys.Common_Close),
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0),
        };
        _closeButton.Click += (_, _) => Close();

        Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 8,
                Children =
                {
                    _headline,
                    _versionBadge,
                    _progressBar,
                    statusCard,
                    _serviceBlockedSection,
                    _qrSection,
                    _closeButton,
                },
            },
        };

        WindowPlacement.Attach(this);
        _host.Updater.CompanionApk.StateChanged += OnCompanionStateChanged;
        Closed += (_, _) => Cleanup();
        Opened += (_, _) => InitializeView();
    }

    public string Phase => _phase;
    public string Headline => _headline.Text ?? "";
    public string VersionBadge => _versionBadge.Text ?? "";
    public string ActiveSourceName => "PC";
    public string? ActiveUrl => _activeUrl;
    public bool QrVisible => _qrSection.IsVisible;

    private bool? _lastSyncing;

    private void OnCompanionStateChanged() => Dispatcher.UIThread.Post(() =>
    {
        var syncing = _host.Updater.CompanionApk.IsSyncing;
        // Avoid clobbering the per-chunk download progress text on every StateChanged tick.
        if (_lastSyncing == true && syncing)
            return;
        _lastSyncing = syncing;
        RefreshView(regenerateLinks: false);
    });

    private void InitializeView()
    {
        RefreshView(regenerateLinks: true);
        var current = _host.Server.AppUpdates.Current();
        StartSync(forceShowProgress: current is null);
    }

    private void RefreshView(bool regenerateLinks)
    {
        var server = _host.Server;
        var current = server.AppUpdates.Current()?.Release;
        var syncing = _host.Updater.CompanionApk.IsSyncing;
        UpdateVersionBadge(current);

        if (!server.Settings.ServerEnabled || !server.IsRunning)
        {
            _phase = "service_stopped";
            _qrSection.IsVisible = false;
            _serviceBlockedSection.IsVisible = true;
            _startServiceButton.IsEnabled = true;
            _startServiceButton.Content = Localizer.Get(LocKeys.ServerDl_StartServiceBtn);
            _headline.Text = server.Settings.ServerEnabled ? Localizer.Get(LocKeys.ServerDl_StartFailedHeadline) : Localizer.Get(LocKeys.ServerDl_StoppedHeadline);
            _statusNote.Text = server.Settings.ServerEnabled && !string.IsNullOrWhiteSpace(server.ListenError)
                ? Localizer.Get(LocKeys.ServerDl_PortNotRunning, server.Port, server.ListenError)
                : Localizer.Get(LocKeys.ServerDl_StoppedNote);
            ClearQr();
            return;
        }

        if (current is null)
        {
            _phase = syncing ? "syncing" : "missing_apk";
            _qrSection.IsVisible = false;
            _progressBar.IsVisible = syncing;
            if (syncing)
            {
                _serviceBlockedSection.IsVisible = false;
                _headline.Text = Localizer.Get(LocKeys.ServerDl_SyncingHeadline);
                _statusNote.Text = Localizer.Get(LocKeys.ServerDl_SyncingNote);
            }
            else
            {
                _serviceBlockedSection.IsVisible = true;
                _startServiceButton.IsEnabled = true;
                _startServiceButton.Content = Localizer.Get(LocKeys.ServerDl_RetryApkBtn);
                _headline.Text = Localizer.Get(LocKeys.ServerDl_MissingApkHeadline);
                _statusNote.Text = string.IsNullOrWhiteSpace(_host.Updater.CompanionApk.LastError)
                    ? Localizer.Get(LocKeys.ServerDl_MissingApkPrompt)
                    : Localizer.Get(LocKeys.ServerDl_MissingApkError, _host.Updater.CompanionApk.LastError);
            }
            ClearQr();
            return;
        }

        if (regenerateLinks || _endpoints.Count == 0)
        {
            var (link, publicUrl, lanUrls) = server.CreateDownloadLink();
            var options = new List<EndpointOption>();
            foreach (var lan in lanUrls)
                options.Add(new EndpointOption(Localizer.Get(LocKeys.ServerDl_LanEndpoint, lan), lan));
            if (publicUrl is { Length: > 0 })
                options.Add(new EndpointOption(Localizer.Get(LocKeys.ServerDl_PublicEndpoint, $"{link.ExpiresAt:MM-dd HH:mm}", publicUrl), publicUrl));
            _endpoints = options;
        }

        if (_endpoints.Count == 0)
        {
            _phase = "no_address";
            _qrSection.IsVisible = false;
            _serviceBlockedSection.IsVisible = false;
            _headline.Text = Localizer.Get(LocKeys.ServerDl_NoAddressHeadline);
            _statusNote.Text = Localizer.Get(LocKeys.ServerDl_NoAddressNote);
            ClearQr();
            return;
        }

        _serviceBlockedSection.IsVisible = false;
        _phase = "ready";
        _progressBar.IsVisible = syncing;
        _headline.Text = Localizer.Get(LocKeys.ServerDl_ReadyHeadline, server.Port);
        _statusNote.Text = syncing
            ? Localizer.Get(LocKeys.ServerDl_CheckingNote)
            : Localizer.Get(LocKeys.ServerDl_ReadyNote);

        var previousUrl = _activeUrl;
        _updatingSelector = true;
        try
        {
            _urlSelector.ItemsSource = _endpoints.Select(e => e.Label).ToArray();
            _urlSelector.IsVisible = _endpoints.Count > 1;
            var selectedIndex = previousUrl is not null
                ? _endpoints.ToList().FindIndex(e => string.Equals(e.Url, previousUrl, StringComparison.Ordinal))
                : 0;
            if (selectedIndex < 0) selectedIndex = 0;
            _urlSelector.SelectedIndex = selectedIndex;
        }
        finally
        {
            _updatingSelector = false;
        }

        SelectEndpoint(_endpoints[_urlSelector.SelectedIndex >= 0 ? _urlSelector.SelectedIndex : 0]);
        _qrSection.IsVisible = true;
    }

    private async Task OnActionButtonClickedAsync()
    {
        if (!_host.Server.Settings.ServerEnabled || !_host.Server.IsRunning)
        {
            _startServiceButton.IsEnabled = false;
            _startServiceButton.Content = Localizer.Get(LocKeys.ServerDl_StartingServiceBtn);
            try
            {
                await _host.SetServerEnabledAsync(true);
                RefreshView(regenerateLinks: true);
                if (_host.Server.IsRunning && _host.Server.AppUpdates.Current() is null)
                    StartSync(forceShowProgress: true);
            }
            catch (Exception ex)
            {
                _statusNote.Text = Localizer.Get(LocKeys.ServerDl_EnableFailed, ex.Message);
                _startServiceButton.IsEnabled = true;
                _startServiceButton.Content = Localizer.Get(LocKeys.ServerDl_StartServiceBtn);
            }
        }
        else
        {
            StartSync(forceShowProgress: true);
        }
    }

    private void StartSync(bool forceShowProgress)
    {
        CancelSync();
        var cts = new CancellationTokenSource();
        _syncCts = cts;
        _refreshApkButton.IsEnabled = false;
        if (forceShowProgress)
        {
            _progressBar.IsVisible = true;
            _progressBar.IsIndeterminate = true;
        }

        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            if (cts.IsCancellationRequested) return;
            _progressBar.IsVisible = true;
            if (p.TotalBytes is > 0)
            {
                _progressBar.IsIndeterminate = false;
                _progressBar.Value = Math.Clamp((double)p.ReceivedBytes / p.TotalBytes.Value, 0, 1);
                var pct = (double)p.ReceivedBytes / p.TotalBytes.Value;
                _statusNote.Text = Localizer.Get(LocKeys.ServerDl_SyncProgressPct, AppLocalization.SourceDisplayName(p.SourceName), pct, FormatSpeed(p.BytesPerSecond));
            }
            else
            {
                _progressBar.IsIndeterminate = true;
                _statusNote.Text = Localizer.Get(LocKeys.ServerDl_SyncProgressIndet, AppLocalization.SourceDisplayName(p.SourceName));
            }
        });

        _ = RunSyncAsync(progress, cts);
    }

    private async Task RunSyncAsync(IProgress<UpdateDownloadProgress> progress, CancellationTokenSource cts)
    {
        try
        {
            var result = await _host.Updater.SyncCompanionApkAsync(progress, cts.Token);
            if (cts.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                _refreshApkButton.IsEnabled = true;
                _progressBar.IsVisible = false;
                RefreshView(regenerateLinks: false);
                if (result.Downloaded)
                    _statusNote.Text = Localizer.Get(LocKeys.ServerDl_SyncUpdated, result.Release.VersionName);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                _refreshApkButton.IsEnabled = true;
                _progressBar.IsVisible = false;
                RefreshView(regenerateLinks: false);
                if (_host.Server.AppUpdates.Current() is not null)
                    _statusNote.Text = Localizer.Get(LocKeys.ServerDl_SyncFailedKeepCache, ex.Message);
            });
        }
    }

    private void SelectEndpoint(EndpointOption option)
    {
        if (string.Equals(_activeUrl, option.Url, StringComparison.Ordinal) && _qrBitmap is not null)
            return;

        _activeUrl = option.Url;
        _urlBox.Text = option.Url;
        _sourceSummary.Text = Localizer.Get(LocKeys.ServerDl_QrSummary);

        ClearQr();
        using var ms = new MemoryStream(CompanionDownloadResolver.EncodeQrPng(option.Url));
        _qrBitmap = new Bitmap(ms);
        _qrImage.Source = _qrBitmap;
    }

    private async Task CopyActiveUrlAsync()
    {
        if (string.IsNullOrEmpty(_activeUrl)) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        await clipboard.SetTextAsync(_activeUrl);
        _copyButton.Content = Localizer.Get(LocKeys.Common_Copied);
        DispatcherTimer.RunOnce(() => _copyButton.Content = Localizer.Get(LocKeys.Common_CopyLink), TimeSpan.FromSeconds(1.5));
    }

    private void OpenActiveUrl()
    {
        if (string.IsNullOrEmpty(_activeUrl)) return;
        Process.Start(new ProcessStartInfo(_activeUrl) { UseShellExecute = true });
    }

    private void UpdateVersionBadge(AppRelease? release)
    {
        if (release is null)
        {
            _versionBadge.IsVisible = false;
            return;
        }
        var label = string.IsNullOrWhiteSpace(release.VersionName) ? $"v{release.VersionCode}" : release.VersionName;
        var sizeText = release.Size > 0 ? $" · {release.Size / (1024.0 * 1024.0):0.0} MB" : "";
        _versionBadge.Text = Localizer.Get(LocKeys.ServerDl_VersionBadge, label, sizeText);
        _versionBadge.IsVisible = true;
    }

    private static string FormatSpeed(double bytesPerSecond) => bytesPerSecond >= 1024 * 1024
        ? $"{bytesPerSecond / (1024 * 1024):0.0} MB/s"
        : $"{bytesPerSecond / 1024:0} KB/s";

    private void CancelSync()
    {
        if (_syncCts is null) return;
        try { _syncCts.Cancel(); } catch { }
        _syncCts.Dispose();
        _syncCts = null;
    }

    private void ClearQr()
    {
        _qrImage.Source = null;
        _qrBitmap?.Dispose();
        _qrBitmap = null;
    }

    private void Cleanup()
    {
        _host.Updater.CompanionApk.StateChanged -= OnCompanionStateChanged;
        CancelSync();
        ClearQr();
    }
}
