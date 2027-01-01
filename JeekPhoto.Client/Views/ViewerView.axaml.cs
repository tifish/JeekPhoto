using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client.Controls;
using JeekPhoto.Client.ViewModels;

namespace JeekPhoto.Client.Views;

/// <summary>
/// The viewer: the photo or video with a non-overlapping top toolbar (toggled by clicking the
/// photo or pressing Space, remembered across runs) and a persistent top-left back button when
/// the toolbar is hidden. Keys: ←/→ or A/D (PageUp/PageDown or Q/E) move, Home/End (Shift+Q/E),
/// Esc closes, F11/T full screen, I/V info, F favorite, R / Shift+R rotate, 0/C fit, +/- or X/Z
/// zoom, arrows/WASD pan when zoomed, O/G original, F2 rename, Del/Ctrl+X delete, Ctrl+C copy image,
/// Ctrl+Shift+C copy file path, Ctrl+E Explorer, Space toggles toolbar on photos; Enter/Space plays
/// a video, then Space pauses, ←/→ or A/D seek, ↑/↓ or W/S volume, M/B mutes. ShortcutsWindow lists
/// them for the user.
/// </summary>
public partial class ViewerView : UserControl
{
    private ContextMenu? _contextMenu;
    private Point? _rightPressAt;

    public ViewerView()
    {
        InitializeComponent();
        Image.PropertyChanged += (_, e) =>
        {
            if (e.Property == ZoomImage.PixelZoomProperty)
                Vm?.OnPixelZoomChanged(Image.PixelZoom);
        };
        Stage.PointerPressed += OnStagePointerPressed;
        Stage.PointerReleased += OnStagePointerReleased;
        AddHandler(PointerPressedEvent, OnViewerPointerPressedTunnel, RoutingStrategies.Tunnel);
        Image.SingleClicked += OnImageSingleClicked;
        if (MoreButton.Flyout is { } flyout)
        {
            flyout.Opened += (_, _) => Image.CancelPendingSingleClick();
            flyout.Closed += (_, _) => Image.CancelPendingSingleClick();
        }
    }

    private TopLevel? _window;

    private WindowState _stateBeforeFullScreen = WindowState.Normal;

    private ViewerViewModel? Vm => DataContext as ViewerViewModel;

    private ViewerViewModel? _subscribed;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_subscribed is { } old)
            old.PropertyChanged -= OnVmPropertyChanged;
        _subscribed = Vm;
        if (_subscribed is { } vm)
            vm.PropertyChanged += OnVmPropertyChanged;
        Image.CancelPendingSingleClick();
        UpdateChromeLayout();
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewerViewModel.Item))
            CloseContextMenu();
        if (e.PropertyName is nameof(ViewerViewModel.Playing) or nameof(ViewerViewModel.Item)
            or nameof(ViewerViewModel.CanPrevious) or nameof(ViewerViewModel.CanNext)
            or nameof(ViewerViewModel.ToolbarVisible))
        {
            if (e.PropertyName is nameof(ViewerViewModel.Playing) or nameof(ViewerViewModel.Item))
                Image.CancelPendingSingleClick();
            UpdateChromeLayout();
            if (e.PropertyName == nameof(ViewerViewModel.Playing) && Vm?.Playing == true)
                Dispatcher.UIThread.Post(() => Focus(), DispatcherPriority.Input);
        }
    }

    /// <summary>
    /// Updates top toolbar visibility, hidden-state back button, and native-surface navigation
    /// controls. The toolbar occupies its own Grid row above Stage so it never overlaps the image;
    /// when hidden, Stage expands to fill the space and a top-left back button remains visible.
    /// </summary>
    private void UpdateChromeLayout()
    {
        var vm = Vm;
        var display = vm is { Playing: false, Item: { Hdr: true, Kind: Core.Library.MediaKind.Photo } } && TopLevel.GetTopLevel(this) is { } top
            && top.TryGetPlatformHandle() is { } handle
            ? Imaging.HdrDisplay.For(handle.Handle)
            : null;
        HdrView.IsVisible = display is not null;
        HdrView.Display = display;
        Image.SuppressDraw = display is not null && HdrView.IsVisible;

        var layout = ViewerChromeLayout.Compute(
            preferredToolbarVisible: vm?.ToolbarVisible ?? true,
            playingVideo: vm?.Playing == true,
            hdrActive: HdrView.IsVisible,
            canPrevious: vm?.CanPrevious == true,
            canNext: vm?.CanNext == true);

        Toolbar.IsVisible = layout.ShowToolbar;
        FloatingBackButton.IsVisible = layout.ShowStageBackButton;
        var showHdrBackPopup = layout.ShowHdrBackPopup
            && IsVisible
            && _window is not Window { WindowState: WindowState.Minimized };
        HdrBackPopup.IsOpen = showHdrBackPopup;

        PreviousButton.IsVisible = layout.ShowPreviousSideButton;
        NextButton.IsVisible = layout.ShowNextSideButton;
        ToolbarNavSeparator.IsVisible = layout.ShowToolbarNavButtons;
        ToolbarPreviousButton.IsVisible = layout.ShowToolbarNavButtons;
        ToolbarNextButton.IsVisible = layout.ShowToolbarNavButtons;

        if (!layout.ShowToolbar && _window?.FocusManager?.GetFocusedElement() is Visual focused
            && Toolbar.IsVisualAncestorOf(focused))
        {
            Focus();
        }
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
        if (_window is Window win)
        {
            _stateBeforeFullScreen = win.WindowState == WindowState.FullScreen
                ? WindowMaximizedTracker.GetRestoreState(win)
                : (win.WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal);
            win.PositionChanged += OnWindowPositionChanged;
            win.PropertyChanged += OnWindowPropertyChanged;
        }
        UpdateChromeLayout();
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
        if (attachedWindow is Window attachedWin)
        {
            attachedWin.PositionChanged -= OnWindowPositionChanged;
            attachedWin.PropertyChanged -= OnWindowPropertyChanged;
        }
        _window = null;
        CloseContextMenu();
        Image.CancelPendingSingleClick();
        HdrBackPopup.IsOpen = false;
        // Leaving full screen with the viewer.
        if ((attachedWindow ?? e.RootVisual as TopLevel) is Window { WindowState: WindowState.FullScreen } window)
            ExitFullScreen(window);
    }

    private void OnWindowPositionChanged(object? sender, PixelPointEventArgs e)
    {
        if (HdrBackPopup.IsOpen)
        {
            HdrBackPopup.IsOpen = false;
            HdrBackPopup.IsOpen = true;
        }
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty)
        {
            if (e.NewValue is WindowState.FullScreen
                && e.OldValue is WindowState oldState and (WindowState.Normal or WindowState.Maximized))
            {
                _stateBeforeFullScreen = oldState;
            }
            UpdateChromeLayout();
        }
    }

    private void OnImageSingleClicked()
    {
        if (Vm is not { } vm || vm.Playing || HasOpenPopupOrDialog(null))
            return;
        vm.ToggleToolbarCommand.Execute(null);
    }

    private bool HasOpenPopupOrDialog(object? eventSource)
    {
        if (MoreButton.Flyout?.IsOpen == true || _contextMenu?.IsOpen == true)
            return true;
        if (_window is Window owner)
        {
            foreach (var owned in owner.OwnedWindows)
            {
                if (owned.IsVisible)
                    return true;
            }
        }
        if (eventSource is Visual sourceVisual)
        {
            if (TopLevel.GetTopLevel(sourceVisual) is { } root && _window is not null && !ReferenceEquals(root, _window))
                return true;
            if (HasAncestorOfType<Popup>(sourceVisual) || HasAncestorOfType<MenuBase>(sourceVisual))
                return true;
        }
        return false;
    }

    private bool IsInteractiveControlFocused(object? eventSource)
    {
        var candidate = eventSource as Visual ?? _window?.FocusManager?.GetFocusedElement() as Visual;
        if (candidate is null || !this.IsVisualAncestorOf(candidate))
            return false;

        for (Visual? current = candidate; current is not null && !ReferenceEquals(current, this); current = current.GetVisualParent())
        {
            if (current is Button or TextBox or MenuItem or MenuBase or ComboBox or Slider
                or NumericUpDown or ListBoxItem or TreeViewItem or TabItem or ScrollBar or Popup)
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasAncestorOfType<T>(Visual visual) where T : Visual
    {
        for (Visual? current = visual; current is not null; current = current.GetVisualParent())
        {
            if (current is T)
                return true;
        }
        return false;
    }

    private void OnKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        // Ignore a TextBox only if it actually lives inside the viewer; a hidden search box behind
        // the viewer must not block viewer shortcuts. Also let SelectableTextBlock handle Ctrl+A/C.
        var isTextInputFocused = e.Source is TextBox textBox && this.IsVisualAncestorOf(textBox);
        if (isTextInputFocused)
            return;
        if (e.KeyModifiers == KeyModifiers.Control && e.Key is Key.A or Key.C
            && e.Source is SelectableTextBlock selectable && this.IsVisualAncestorOf(selectable))
            return;

        if (e.Key == Key.Space)
        {
            var action = ViewerSpaceKeyPolicy.Decide(
                modifiers: e.KeyModifiers,
                hasOpenPopupOrDialog: HasOpenPopupOrDialog(e.Source),
                isTextInputFocused: isTextInputFocused,
                isInteractiveControlFocused: IsInteractiveControlFocused(e.Source),
                isVideo: vm.IsVideo,
                showPlayButton: vm.ShowPlayButton,
                playing: vm.Playing);
            switch (action)
            {
                case ViewerSpaceAction.ToggleToolbar:
                    Image.CancelPendingSingleClick();
                    vm.ToggleToolbarCommand.Execute(null);
                    e.Handled = true;
                    return;
                case ViewerSpaceAction.PlayVideo:
                    Image.CancelPendingSingleClick();
                    vm.PlayCommand.Execute(null);
                    e.Handled = true;
                    return;
                case ViewerSpaceAction.ToggleVideoPause:
                    Player.TogglePause();
                    e.Handled = true;
                    return;
                default:
                    return;
            }
        }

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
                    ExitFullScreen(window);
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
            case Key.Enter when vm.ShowPlayButton && e.KeyModifiers == KeyModifiers.None:
                vm.PlayCommand.Execute(null);
                break;
            case Key.Enter when vm.Playing && e.KeyModifiers == KeyModifiers.None:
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
            Image.CancelPendingSingleClick();
            e.Handled = true;
        }
    }

    private void OnViewerPointerPressedTunnel(object? sender, PointerPressedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, Image))
            Image.CancelPendingSingleClick();
    }

    internal bool IsContextMenuOpen => _contextMenu?.IsOpen == true;

    private void OnStagePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(Stage).Properties.IsRightButtonPressed && IsStageContent(e.Source))
        {
            Image.CancelPendingSingleClick();
            _rightPressAt = e.GetPosition(Stage);
        }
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
            && !IsWithin(visual, FloatingBackButton)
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
        Image.CancelPendingSingleClick();
        CloseContextMenu();
        if (BuildContextMenu() is not { } menu)
            return false;
        menu.Opened += (_, _) => Image.CancelPendingSingleClick();
        menu.Closed += (_, _) => Image.CancelPendingSingleClick();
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
        if (TopLevel.GetTopLevel(this) is not Window window)
            return;
        if (window.WindowState == WindowState.FullScreen)
        {
            ExitFullScreen(window);
        }
        else
        {
            _stateBeforeFullScreen = window.WindowState == WindowState.Maximized
                ? WindowState.Maximized
                : WindowState.Normal;
            window.WindowState = WindowState.FullScreen;
        }
    }

    private void ExitFullScreen(Window window)
    {
        var target = _stateBeforeFullScreen == WindowState.Maximized
            ? WindowState.Maximized
            : WindowState.Normal;
        _stateBeforeFullScreen = WindowState.Normal;
        window.WindowState = target;
    }
}
