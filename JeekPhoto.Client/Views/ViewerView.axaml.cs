using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client.Controls;
using JeekPhoto.Client.ViewModels;

namespace JeekPhoto.Client.Views;

/// <summary>
/// The viewer: the photo or video over the whole window, side arrows, and a top bar that
/// hides after the mouse has rested for a while. Keys: ←/→ or A/D (PageUp/PageDown or Q/E) move,
/// Home/End (Shift+Q/E), Esc closes, F11/T full screen, I/V info, F favorite, R / Shift+R rotate,
/// 0/C fit, +/- or X/Z zoom, arrows/WASD pan when zoomed, O/G original, F2 rename, Del/Ctrl+X delete,
/// Ctrl+E Explorer; Enter/Space plays a video, then Space pauses, ←/→ or A/D seek, ↑/↓ or W/S volume,
/// M/B mutes. ShortcutsWindow lists them for the user.
/// </summary>
public partial class ViewerView : UserControl
{
    private readonly DispatcherTimer _hideTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };
    private ContextMenu? _contextMenu;
    private Point? _rightPressAt;

    public ViewerView()
    {
        InitializeComponent();
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (!Toolbar.IsPointerOver && !_docked && MoreButton.Flyout?.IsOpen != true && _contextMenu?.IsOpen != true)
                Toolbar.Opacity = 0;
        };
        Toolbar.SizeChanged += (_, _) => UpdateDocking();
        Image.PropertyChanged += (_, e) =>
        {
            if (e.Property == ZoomImage.PixelZoomProperty)
                Vm?.OnPixelZoomChanged(Image.PixelZoom);
        };
        Stage.PointerPressed += OnStagePointerPressed;
        Stage.PointerReleased += OnStagePointerReleased;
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
        if (e.PropertyName == nameof(ViewerViewModel.Item))
            CloseContextMenu();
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
        HdrView.IsVisible = display is not null;
        HdrView.Display = display;
        Image.SuppressDraw = display is not null && HdrView.IsVisible;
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
        if (_subscribed is null && Vm is { } vm)
        {
            _subscribed = vm;
            vm.PropertyChanged += OnVmPropertyChanged;
        }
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
        if (_subscribed is { } old)
        {
            old.PropertyChanged -= OnVmPropertyChanged;
            _subscribed = null;
        }
        var attachedWindow = _window;
        attachedWindow?.RemoveHandler(KeyDownEvent, OnKeyDownTunnel);
        _window = null;
        _hideTimer.Stop();
        CloseContextMenu();
        // Leaving full screen with the viewer.
        if ((attachedWindow ?? e.RootVisual as TopLevel) is Window { WindowState: WindowState.FullScreen } window)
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
        // the viewer must not block viewer shortcuts. Also let SelectableTextBlock handle Ctrl+A/C.
        if (e.Source is TextBox textBox && this.IsVisualAncestorOf(textBox))
            return;
        if (e.KeyModifiers == KeyModifiers.Control && e.Key is Key.A or Key.C
            && e.Source is SelectableTextBlock selectable && this.IsVisualAncestorOf(selectable))
            return;
        var handled = true;
        // While a video plays, ←/→ (A/D) seek and ↑/↓ (W/S) change the volume (Ctrl+←/→, Ctrl+A/D,
        // PageUp/PageDown or Q/E still switch items); zoomed in, arrows/WASD move the photo.
        var seek = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 30_000 : 5_000;
        const double PanStep = 120;
        switch (e.Key)
        {
            case Key.Left or Key.A when e.KeyModifiers == KeyModifiers.Control:
                vm.Previous();
                break;
            case Key.Right or Key.D when e.KeyModifiers == KeyModifiers.Control:
                vm.Next();
                break;
            case Key.Left or Key.A when e.KeyModifiers == KeyModifiers.Alt:
                handled = false;
                break;
            case Key.Left or Key.A when vm.Playing && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift:
                Player.SeekBy(-seek);
                break;
            case Key.Right or Key.D when vm.Playing && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift:
                Player.SeekBy(seek);
                break;
            case Key.Up or Key.W when vm.Playing && e.KeyModifiers == KeyModifiers.None:
                Player.ChangeVolume(10);
                break;
            case Key.Down or Key.S when vm.Playing && e.KeyModifiers == KeyModifiers.None:
                Player.ChangeVolume(-10);
                break;
            case Key.M or Key.B when vm.Playing && e.KeyModifiers == KeyModifiers.None:
                Player.ToggleMute();
                break;
            case Key.Left or Key.A when Image.IsZoomed && e.KeyModifiers == KeyModifiers.None:
                Image.PanBy(PanStep, 0);
                break;
            case Key.Right or Key.D when Image.IsZoomed && e.KeyModifiers == KeyModifiers.None:
                Image.PanBy(-PanStep, 0);
                break;
            case Key.Up or Key.W when Image.IsZoomed && e.KeyModifiers == KeyModifiers.None:
                Image.PanBy(0, PanStep);
                break;
            case Key.Down or Key.S when Image.IsZoomed && e.KeyModifiers == KeyModifiers.None:
                Image.PanBy(0, -PanStep);
                break;
            case Key.PageUp or Key.Q when e.KeyModifiers == KeyModifiers.None:
            case Key.Left or Key.A when e.KeyModifiers == KeyModifiers.None:
                vm.Previous();
                break;
            case Key.PageDown or Key.E when e.KeyModifiers == KeyModifiers.None:
            case Key.Right or Key.D when e.KeyModifiers == KeyModifiers.None:
                vm.Next();
                break;
            case Key.O or Key.G when e.KeyModifiers == KeyModifiers.None && vm.CanLoadOriginal:
                vm.LoadOriginalCommand.Execute(null);
                break;
            case Key.C when e.KeyModifiers == KeyModifiers.Control && vm.IsPhoto:
                vm.CopyImageCommand.Execute(null);
                break;
            case Key.C when e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && vm.CanCopyFilePath:
                vm.CopyFilePathCommand.Execute(null);
                break;
            case Key.Apps when e.KeyModifiers == KeyModifiers.None:
            case Key.F10 when e.KeyModifiers == KeyModifiers.Shift:
                OpenContextMenu(new Point(Stage.Bounds.Width / 2, Stage.Bounds.Height / 2));
                break;
            case Key.E when e.KeyModifiers == KeyModifiers.Control && vm.IsLocal:
                vm.ShowInExplorerCommand.Execute(null);
                break;
            case Key.Home when e.KeyModifiers == KeyModifiers.None:
            case Key.Q when e.KeyModifiers == KeyModifiers.Shift:
                vm.First();
                break;
            case Key.End when e.KeyModifiers == KeyModifiers.None:
            case Key.E when e.KeyModifiers == KeyModifiers.Shift:
                vm.Last();
                break;
            case Key.Escape:
                if (TopLevel.GetTopLevel(this) is Window { WindowState: WindowState.FullScreen } window)
                    window.WindowState = WindowState.Normal;
                else
                    vm.CloseCommand.Execute(null);
                break;
            case Key.F11 or Key.T when e.KeyModifiers == KeyModifiers.None:
                ToggleFullScreen();
                break;
            case Key.I or Key.V when e.KeyModifiers == KeyModifiers.None:
                vm.ToggleInfoCommand.Execute(null);
                break;
            case Key.F when e.KeyModifiers == KeyModifiers.None:
                vm.ToggleFavoriteCommand.Execute(null);
                break;
            case Key.R when e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift:
                (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? vm.RotateLeftCommand : vm.RotateRightCommand).Execute(null);
                break;
            case Key.D0 or Key.NumPad0 or Key.C when vm.IsPhoto && e.KeyModifiers == KeyModifiers.None:
                Image.Fit();
                break;
            case Key.OemPlus or Key.Add when vm.IsPhoto && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift:
            case Key.X when vm.IsPhoto && e.KeyModifiers == KeyModifiers.None:
                Image.ZoomBy(1.25);
                break;
            case Key.OemMinus or Key.Subtract or Key.Z when vm.IsPhoto && e.KeyModifiers == KeyModifiers.None:
                Image.ZoomBy(0.8);
                break;
            case Key.Enter or Key.Space when vm.ShowPlayButton && e.KeyModifiers == KeyModifiers.None:
                vm.PlayCommand.Execute(null);
                break;
            case Key.Enter or Key.Space when vm.Playing && e.KeyModifiers == KeyModifiers.None:
                Player.TogglePause();
                break;
            case Key.Delete when e.KeyModifiers == KeyModifiers.None:
            case Key.X when e.KeyModifiers == KeyModifiers.Control:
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

    private void OnStagePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(Stage).Properties.IsRightButtonPressed && IsStageContent(e.Source))
            _rightPressAt = e.GetPosition(Stage);
        else
            _rightPressAt = null;
    }

    private void OnStagePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var start = _rightPressAt;
        _rightPressAt = null;
        if (e.InitialPressMouseButton != MouseButton.Right || start is not { } pressedAt || !IsStageContent(e.Source))
            return;
        if (Vector.Distance(pressedAt, e.GetPosition(Stage)) > 8)
            return;
        if (OpenContextMenu(at: null))
            e.Handled = true;
    }

    private bool IsStageContent(object? source)
    {
        if (source is not Visual visual)
            return true;
        return !IsWithin(visual, Toolbar)
            && !IsWithin(visual, PreviousButton)
            && !IsWithin(visual, NextButton);
    }

    private static bool IsWithin(Visual visual, Visual ancestor) =>
        ReferenceEquals(visual, ancestor) || ancestor.IsVisualAncestorOf(visual);

    internal ContextMenu? BuildContextMenu()
    {
        if (Vm is not { Item: not null } vm)
            return null;
        var items = new List<Control>();
        if (vm.IsPhoto)
            items.Add(new MenuItem { Name = "ViewerCtxCopyImageMenuItem", Header = Localizer.Get(LocKeys.Viewer_MenuCopyImage), Command = vm.CopyImageCommand });
        if (vm.CanCopyFilePath)
            items.Add(new MenuItem { Name = "ViewerCtxCopyFilePathMenuItem", Header = Localizer.Get(LocKeys.Viewer_MenuCopyFilePath), Command = vm.CopyFilePathCommand });
        if (items.Count > 0)
            items.Add(new Separator());

        if (vm.IsLibraryItem)
        {
            items.Add(new MenuItem { Header = Localizer.Get(LocKeys.Grid_ShowInFolder), Command = vm.ShowInFolderCommand });
            items.Add(new MenuItem { Header = Localizer.Get(LocKeys.Grid_ShowInTimeline), Command = vm.ShowInTimelineCommand });
            items.Add(new Separator());
        }

        if (vm.CanOrganizePhonePhoto)
            items.Add(new MenuItem { Header = Localizer.Get(LocKeys.Phone_OrganizeToLibraryEllipsis), Command = vm.OrganizeCommand });
        items.Add(new MenuItem { Header = Localizer.Get(LocKeys.Viewer_MenuRename), Command = vm.RenameCommand });
        if (vm.CanMoveItem)
            items.Add(new MenuItem { Header = Localizer.Get(LocKeys.Common_MoveToEllipsis), Command = vm.MoveCommand });
        items.Add(new MenuItem { Header = Localizer.Get(LocKeys.Viewer_MenuDelete), Command = vm.DeleteCommand });

        if (vm.IsLocal)
        {
            items.Add(new Separator());
            items.Add(new MenuItem { Header = Localizer.Get(LocKeys.Viewer_MenuOpenDefault), Command = vm.OpenFileCommand });
            items.Add(new MenuItem { Header = Localizer.Get(LocKeys.Viewer_MenuShowInExplorer), Command = vm.ShowInExplorerCommand });
        }

        return new ContextMenu { ItemsSource = items };
    }

    internal bool OpenContextMenu(Point? at)
    {
        CloseContextMenu();
        if (BuildContextMenu() is not { } menu)
            return false;
        _contextMenu = menu;
        GridActions.Open(menu, Stage, at);
        return true;
    }

    private void CloseContextMenu()
    {
        if (_contextMenu is { } menu)
        {
            _contextMenu = null;
            menu.Close();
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
