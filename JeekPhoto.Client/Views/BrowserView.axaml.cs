using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Interactivity;
using JeekPhoto.Client.Controls;
using JeekPhoto.Client.ViewModels;
using JeekPhoto.Core.Library;

namespace JeekPhoto.Client.Views;

/// <summary>The browser: navigation rail, top bar, the current page, and the viewer over everything.</summary>
public partial class BrowserView : UserControl
{
    public BrowserView()
    {
        InitializeComponent();
        // Ctrl+wheel resizes the cells before the scroll viewers scroll.
        AddHandler(PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnPointerPressedTunnel, RoutingStrategies.Tunnel);
    }

    private BrowserViewModel? Vm => DataContext as BrowserViewModel;

    private TopLevel? _window;

    // The shortcuts listen at the window: with nothing focused (a page still loading), keys go to the window itself.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this);
        _window?.AddHandler(KeyDownEvent, OnWindowKeyDown);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _window?.RemoveHandler(KeyDownEvent, OnWindowKeyDown);
        _window = null;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (Vm is { } vm)
        {
            vm.Confirm = (title, message, ok) => Dialogs.ConfirmAsync(this, title, message, ok);
            vm.Notify = (title, message, ok) => Dialogs.NotifyAsync(this, title, message, ok);
            vm.Prompt = (title, message, initial, ok) => Dialogs.PromptAsync(this, title, message, initial, ok);
            vm.PickFolder = (title, message, folders, initial, excludeId, ok) =>
                Dialogs.PickFolderAsync(this, title, message, folders, initial, excludeId, ok);
            vm.PickOrganizeTarget = (items, queryExisting) =>
                Dialogs.PickOrganizeTargetAsync(this, items, queryExisting);
        }
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (Vm is not { Viewer: null } vm || (e.KeyModifiers & KeyModifiers.Control) == 0 || e.Delta.Y == 0)
            return;
        vm.ChangeCellSize(e.Delta.Y > 0 ? 1 : -1);
        e.Handled = true;
    }

    /// <summary>The mouse's back button goes back, like a web browser.</summary>
    private void OnPointerPressedTunnel(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsXButton1Pressed && Vm is { } vm)
        {
            vm.GoBack();
            e.Handled = true;
        }
    }

    /// <summary>
    /// Shortcuts of the whole browser (the grids and the viewer handle their own keys first);
    /// F1 or ? lists them all. Keys that type text are left to a text box that has the focus.
    /// </summary>
    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || Vm is not { } vm)
            return;
        var typing = IsTextInputFocused(e.Source);
        var ctrl = e.KeyModifiers == KeyModifiers.Control;
        var browsing = vm.Viewer is null;

        if (e.Key == Key.C && browsing && (ctrl || e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift)))
        {
            var focused = _window?.FocusManager?.GetFocusedElement() as Visual;
            var action = GridActions.DecideBrowseCopyShortcut(
                key: e.Key,
                modifiers: e.KeyModifiers,
                isBrowsing: browsing,
                isTextInputFocused: typing,
                hasOpenPopupOrDialog: HasOpenPopupOrDialog(e.Source),
                focusedInCardGrid: focused is CardGrid,
                hasSelection: vm.Page is { HasSelection: true });
            if (action != BrowseCopyAction.None && ActivePageView(vm) is { } activePage
                && activePage.GetCopyTarget(focused) is { } target)
            {
                var latest = vm.Session.Updates.Latest(target);
                if (action == BrowseCopyAction.CopyImage && latest.Kind == MediaKind.Photo)
                {
                    _ = vm.CopyImageAsync(latest);
                    e.Handled = true;
                }
                else if (action == BrowseCopyAction.CopyFilePath && !string.IsNullOrEmpty(vm.Session.Source.LocalPath(latest.Id)))
                {
                    vm.CopyFilePath(latest);
                    e.Handled = true;
                }
            }

            return;
        }

        e.Handled = true;
        switch (e.Key)
        {
            case Key.F1:
            case Key.OemQuestion when e.KeyModifiers == KeyModifiers.Shift && !typing:
                ShortcutsWindow.Show(this);
                break;
            case Key.Left or Key.A when e.KeyModifiers == KeyModifiers.Alt:
            case Key.BrowserBack:
            case Key.Back when !typing && browsing:
                vm.GoBack();
                break;
            case Key.Escape when browsing && vm.Page is { HasSelection: true } page:
                page.ClearSelection();
                break;
            case Key.Escape when browsing:
                vm.GoBack();
                break;
            case Key.F5 when browsing:
            case Key.R when ctrl && browsing:
                vm.RefreshCommand.Execute(null);
                break;
            case Key.D1 or Key.NumPad1 when ctrl && browsing:
                vm.SelectTab(BrowserTab.Folders);
                break;
            case Key.D2 or Key.NumPad2 when ctrl && browsing:
                vm.SelectTab(BrowserTab.Timeline);
                break;
            case Key.D3 or Key.NumPad3 when ctrl && browsing:
                vm.SelectTab(BrowserTab.People);
                break;
            case Key.D4 or Key.NumPad4 when ctrl && browsing:
                ShowSearch(vm);
                break;
            case Key.D5 or Key.NumPad5 when ctrl && browsing:
                vm.SelectTab(BrowserTab.PhonePhotos);
                break;
            case Key.D6 or Key.NumPad6 when ctrl && browsing && vm.IsRemote:
                vm.SelectTab(BrowserTab.Offline);
                break;
            case Key.OemComma or Key.S when ctrl && browsing && (vm.IsRemote || vm.SettingsAction is not null):
                if (vm.IsRemote)
                    vm.SelectTab(BrowserTab.Settings);
                else
                    _ = vm.SettingsAction!.Run();
                break;
            case Key.A when ctrl && !typing && browsing && vm.Page is { CanSelectAll: true } selectablePage:
                selectablePage.SelectAll();
                break;
            case Key.F when ctrl && browsing:
            case Key.Oem2 when e.KeyModifiers == KeyModifiers.None && !typing && browsing:
                ShowSearch(vm);
                break;
            case Key.OemPlus or Key.Add when ctrl && browsing:
            case Key.X when e.KeyModifiers == KeyModifiers.None && !typing && browsing && vm.CanResizeGrid:
                vm.ChangeCellSize(1);
                break;
            case Key.OemMinus or Key.Subtract when ctrl && browsing:
            case Key.Z when e.KeyModifiers == KeyModifiers.None && !typing && browsing && vm.CanResizeGrid:
                vm.ChangeCellSize(-1);
                break;
            case Key.F when e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && browsing && vm.CanFilterFavorites:
                vm.ToggleFavoritesCommand.Execute(null);
                break;
            default:
                e.Handled = false;
                break;
        }
    }

    private PageView? ActivePageView(BrowserViewModel vm) =>
        this.GetVisualDescendants()
            .OfType<PageView>()
            .FirstOrDefault(p => p.IsEffectivelyVisible && ReferenceEquals(p.DataContext, vm.Page));

    private bool IsTextInputFocused(object? eventSource) =>
        HasAncestorOfType<TextBox>(eventSource as Visual)
        || HasAncestorOfType<SelectableTextBlock>(eventSource as Visual)
        || HasAncestorOfType<TextBox>(_window?.FocusManager?.GetFocusedElement() as Visual)
        || HasAncestorOfType<SelectableTextBlock>(_window?.FocusManager?.GetFocusedElement() as Visual);

    private bool HasOpenPopupOrDialog(object? eventSource)
    {
        if (GridActions.IsMenuOpen)
            return true;
        if (_window is Window owner)
        {
            foreach (var owned in owner.OwnedWindows)
            {
                if (owned.IsVisible)
                    return true;
            }
        }
        return IsInPopupOrMenu(eventSource as Visual)
            || IsInPopupOrMenu(_window?.FocusManager?.GetFocusedElement() as Visual);
    }

    private bool IsInPopupOrMenu(Visual? visual)
    {
        if (visual is null)
            return false;
        if (TopLevel.GetTopLevel(visual) is { } root && _window is not null && !ReferenceEquals(root, _window))
            return true;
        return HasAncestorOfType<Popup>(visual) || HasAncestorOfType<MenuBase>(visual);
    }

    private static bool HasAncestorOfType<T>(Visual? visual) where T : Visual
    {
        for (var current = visual; current is not null; current = current.GetVisualParent())
        {
            if (current is T)
                return true;
        }
        return false;
    }

    /// <summary>The search page with the keyboard in its box.</summary>
    private void ShowSearch(BrowserViewModel vm)
    {
        if (vm.Tab != BrowserTab.Search || vm.CanGoBack)
            vm.SelectTab(BrowserTab.Search);
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () => this.GetVisualDescendants().OfType<SearchView>().FirstOrDefault()?.FocusQuery(),
            Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void OnShortcutsClicked(object? sender, RoutedEventArgs e) => ShortcutsWindow.Show(this);

    private async void OnUpdateClicked(object? sender, RoutedEventArgs e)
    {
        if (Vm?.Update is { } update)
            await update.Run();
    }

    private async void OnSyncClicked(object? sender, RoutedEventArgs e)
    {
        if (Vm?.SyncAction is { } action)
            await action.Run();
    }

    private async void OnSettingsClicked(object? sender, RoutedEventArgs e)
    {
        if (Vm?.SettingsAction is { } action)
            await action.Run();
    }

    private async void OnMobileDownloadClicked(object? sender, RoutedEventArgs e)
    {
        if (Vm?.MobileDownloadAction is { } action)
            await action.Run();
    }

    private async void OnAboutClicked(object? sender, RoutedEventArgs e)
    {
        if (Vm?.AboutAction is { } action)
            await action.Run();
    }

    private void OnSmallerClicked(object? sender, RoutedEventArgs e) => Vm?.ChangeCellSize(-1);

    private void OnLargerClicked(object? sender, RoutedEventArgs e) => Vm?.ChangeCellSize(1);
}
