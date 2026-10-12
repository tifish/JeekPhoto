using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using JeekPhoto.Client.Controls;
using JeekPhoto.Client.ViewModels;

namespace JeekPhoto.Client.Views;

/// <summary>
/// The viewer: the photo or video over the whole window, side arrows, and a bottom bar that
/// hides after the mouse has rested for a while. Keys: ←/→ (PageUp/PageDown) move, Home/End,
/// Esc closes, F11 full screen, I info, F favorite, R / Shift+R rotate, 0 fit, +/- zoom,
/// Enter plays a video.
/// </summary>
public partial class ViewerView : UserControl
{
    private readonly DispatcherTimer _hideTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };

    public ViewerView()
    {
        InitializeComponent();
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (!Toolbar.IsPointerOver && !_docked)
                Toolbar.Opacity = 0;
        };
        Toolbar.SizeChanged += (_, _) => UpdateDocking();
        Image.PropertyChanged += (_, e) =>
        {
            if (e.Property == ZoomImage.PixelZoomProperty)
                Vm?.OnPixelZoomChanged(Image.PixelZoom);
        };
        AddHandler(KeyDownEvent, OnKeyDownTunnel, RoutingStrategies.Tunnel);
    }

    private ViewerViewModel? Vm => DataContext as ViewerViewModel;

    private ViewerViewModel? _subscribed;
    private bool _docked;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_subscribed is { } old)
            old.PropertyChanged -= OnVmPropertyChanged;
        _subscribed = Vm;
        if (_subscribed is { } vm)
            vm.PropertyChanged += OnVmPropertyChanged;
        UpdateDocking();
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ViewerViewModel.Playing) or nameof(ViewerViewModel.Item))
            UpdateDocking();
    }

    /// <summary>
    /// Native surfaces (the video's, the HDR photo's) cover anything drawn over them, so while
    /// one shows, the toolbar stays below it instead of floating over the picture, and the side
    /// arrows go. Ultra HDR photos get the HDR view when the window's screen is in HDR mode.
    /// </summary>
    private void UpdateDocking()
    {
        var vm = Vm;
        var display = vm is { Playing: false, Item: { Hdr: true, Kind: Core.Library.MediaKind.Photo } } && TopLevel.GetTopLevel(this) is { } top
            && top.TryGetPlatformHandle() is { } handle
            ? Imaging.HdrDisplay.For(handle.Handle)
            : null;
        HdrView.Display = display;
        HdrView.IsVisible = display is not null;
        _docked = vm?.Playing == true || display is not null;
        var bottom = _docked ? Toolbar.Bounds.Height : 0;
        Player.Margin = Image.Margin = HdrView.Margin = new Thickness(0, 0, 0, bottom);
        PreviousButton.IsVisible = NextButton.IsVisible = !_docked;
        if (_docked)
            Toolbar.Opacity = 1;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ShowToolbar();
        Dispatcher.UIThread.Post(() => Focus(), DispatcherPriority.Loaded);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _hideTimer.Stop();
        // Leaving full screen with the viewer.
        if (TopLevel.GetTopLevel(this) is Window { WindowState: WindowState.FullScreen } window)
            window.WindowState = WindowState.Normal;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        ShowToolbar();
    }

    private void ShowToolbar()
    {
        Toolbar.Opacity = 1;
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void OnKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm || e.Source is TextBox)
            return;
        var handled = true;
        switch (e.Key)
        {
            case Key.Left or Key.PageUp when !Image.IsZoomed || e.Key == Key.PageUp:
                vm.Previous();
                break;
            case Key.Right or Key.PageDown when !Image.IsZoomed || e.Key == Key.PageDown:
                vm.Next();
                break;
            case Key.Home:
                vm.First();
                break;
            case Key.End:
                vm.Last();
                break;
            case Key.Escape:
                if (TopLevel.GetTopLevel(this) is Window { WindowState: WindowState.FullScreen } window)
                    window.WindowState = WindowState.Normal;
                else
                    vm.CloseCommand.Execute(null);
                break;
            case Key.F11:
                ToggleFullScreen();
                break;
            case Key.I:
                vm.ToggleInfoCommand.Execute(null);
                break;
            case Key.F:
                vm.ToggleFavoriteCommand.Execute(null);
                break;
            case Key.R:
                (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? vm.RotateLeftCommand : vm.RotateRightCommand).Execute(null);
                break;
            case Key.D0 or Key.NumPad0:
                Image.Fit();
                break;
            case Key.OemPlus or Key.Add:
                Image.ZoomBy(1.25);
                break;
            case Key.OemMinus or Key.Subtract:
                Image.ZoomBy(0.8);
                break;
            case Key.Enter when vm.ShowPlayButton:
                vm.PlayCommand.Execute(null);
                break;
            case Key.Space when vm.Playing:
                Player.TogglePause();
                break;
            default:
                handled = false;
                break;
        }

        if (handled)
        {
            e.Handled = true;
            ShowToolbar();
        }
    }

    private void OnFullScreenClicked(object? sender, RoutedEventArgs e) => ToggleFullScreen();

    private void ToggleFullScreen()
    {
        if (TopLevel.GetTopLevel(this) is Window window)
            window.WindowState = window.WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
    }
}
