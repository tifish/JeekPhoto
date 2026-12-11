using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using JeekPhoto.Client.Controls;
using JeekPhoto.Client.ViewModels;

namespace JeekPhoto.Client.Views;

/// <summary>
/// The viewer: the photo or video over the whole window, side arrows, and a top bar that
/// hides after the mouse has rested for a while. Keys: ←/→ (PageUp/PageDown) move, Home/End,
/// Esc closes, F11 full screen, I info, F favorite, R / Shift+R rotate, 0 fit, +/- zoom, arrows
/// pan when zoomed, O original, Ctrl+E Explorer; Enter/Space plays a video, then Space pauses,
/// ←/→ seek, ↑/↓ volume, M mutes. ShortcutsWindow lists them for the user.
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
            if (!Toolbar.IsPointerOver && !_docked && MoreButton.Flyout?.IsOpen != true)
                Toolbar.Opacity = 0;
        };
        Toolbar.SizeChanged += (_, _) => UpdateDocking();
        Image.PropertyChanged += (_, e) =>
        {
            if (e.Property == ZoomImage.PixelZoomProperty)
                Vm?.OnPixelZoomChanged(Image.PixelZoom);
        };
    }

    private TopLevel? _window;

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
        if (e.PropertyName is nameof(ViewerViewModel.Playing) or nameof(ViewerViewModel.Item)
            or nameof(ViewerViewModel.CanPrevious) or nameof(ViewerViewModel.CanNext))
        {
            UpdateDocking();
            if (e.PropertyName == nameof(ViewerViewModel.Playing) && Vm?.Playing == true)
                Dispatcher.UIThread.Post(() => Focus(), DispatcherPriority.Input);
        }
    }

    /// <summary>
    /// Native surfaces (the video's, the HDR photo's) cover anything drawn over them, so while
    /// one shows, the top toolbar stays above it instead of floating over the picture, and the
    /// side arrows move into the top toolbar. Ultra HDR photos get the HDR view when the window's
    /// screen is in HDR mode.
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
        var topMargin = _docked ? Toolbar.Bounds.Height : 0;
        Player.Margin = Image.Margin = HdrView.Margin = new Thickness(0, topMargin, 0, 0);
        PreviousButton.IsVisible = !_docked && vm?.CanPrevious == true;
        NextButton.IsVisible = !_docked && vm?.CanNext == true;
        var showToolbarNav = _docked && vm is not null && (vm.CanPrevious || vm.CanNext);
        ToolbarNavSeparator.IsVisible = showToolbarNav;
        ToolbarPreviousButton.IsVisible = showToolbarNav;
        ToolbarNextButton.IsVisible = showToolbarNav;
        if (_docked)
            Toolbar.Opacity = 1;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // The viewer's keys work wherever the focus is while it is open: they are taken at the window, first.
        _window = TopLevel.GetTopLevel(this);
        _window?.AddHandler(KeyDownEvent, OnKeyDownTunnel, RoutingStrategies.Tunnel);
        ShowToolbar();
        Focus();
        Dispatcher.UIThread.Post(() => Focus(), DispatcherPriority.Loaded);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _window?.RemoveHandler(KeyDownEvent, OnKeyDownTunnel);
        _window = null;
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
        if (Vm is not { } vm)
            return;
        // Ignore a TextBox only if it actually lives inside the viewer; a hidden search box behind
        // the viewer must not block viewer shortcuts.
        if (e.Source is TextBox textBox && this.IsVisualAncestorOf(textBox))
            return;
        var handled = true;
        // While a video plays, ←/→ seek and ↑/↓ change the volume (Ctrl+←/→ or PageUp/PageDown
        // still switch items); zoomed in, the arrows move the photo.
        var seek = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 30_000 : 5_000;
        const double PanStep = 120;
        switch (e.Key)
        {
            case Key.Left when e.KeyModifiers == KeyModifiers.Control:
                vm.Previous();
                break;
            case Key.Right when e.KeyModifiers == KeyModifiers.Control:
                vm.Next();
                break;
            case Key.Left when e.KeyModifiers == KeyModifiers.Alt:
                handled = false;
                break;
            case Key.Left when vm.Playing && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift:
                Player.SeekBy(-seek);
                break;
            case Key.Right when vm.Playing && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift:
                Player.SeekBy(seek);
                break;
            case Key.Up when vm.Playing && e.KeyModifiers == KeyModifiers.None:
                Player.ChangeVolume(10);
                break;
            case Key.Down when vm.Playing && e.KeyModifiers == KeyModifiers.None:
                Player.ChangeVolume(-10);
                break;
            case Key.M when vm.Playing && e.KeyModifiers == KeyModifiers.None:
                Player.ToggleMute();
                break;
            case Key.Left when Image.IsZoomed && e.KeyModifiers == KeyModifiers.None:
                Image.PanBy(PanStep, 0);
                break;
            case Key.Right when Image.IsZoomed && e.KeyModifiers == KeyModifiers.None:
                Image.PanBy(-PanStep, 0);
                break;
            case Key.Up when Image.IsZoomed && e.KeyModifiers == KeyModifiers.None:
                Image.PanBy(0, PanStep);
                break;
            case Key.Down when Image.IsZoomed && e.KeyModifiers == KeyModifiers.None:
                Image.PanBy(0, -PanStep);
                break;
            case Key.PageUp:
            case Key.Left when e.KeyModifiers == KeyModifiers.None:
                vm.Previous();
                break;
            case Key.PageDown:
            case Key.Right when e.KeyModifiers == KeyModifiers.None:
                vm.Next();
                break;
            case Key.O when vm.CanLoadOriginal:
                vm.LoadOriginalCommand.Execute(null);
                break;
            case Key.E when e.KeyModifiers == KeyModifiers.Control && vm.IsLocal:
                vm.ShowInExplorerCommand.Execute(null);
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
            case Key.Space when vm.ShowPlayButton:
                vm.PlayCommand.Execute(null);
                break;
            case Key.Space when vm.Playing:
                Player.TogglePause();
                break;
            case Key.Delete when e.KeyModifiers == KeyModifiers.None:
                vm.DeleteCommand.Execute(null);
                break;
            case Key.F2 when e.KeyModifiers == KeyModifiers.None:
                vm.RenameCommand.Execute(null);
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

    private void OnZoomChipClicked(object? sender, RoutedEventArgs e) => Image.ToggleActualSize();

    private void OnFullScreenClicked(object? sender, RoutedEventArgs e) => ToggleFullScreen();

    private void ToggleFullScreen()
    {
        if (TopLevel.GetTopLevel(this) is Window window)
            window.WindowState = window.WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
    }
}
