using Avalonia;
using Avalonia.Input;

namespace JeekPhoto.Client.ViewModels;

/// <summary>Computed visibility of viewer chrome elements for the current media and toolbar preference.</summary>
internal readonly record struct ViewerChromeLayout(
    bool ShowToolbar,
    bool ShowStageBackButton,
    bool ShowHdrBackPopup,
    bool HasNativeSurface,
    bool ShowPreviousSideButton,
    bool ShowNextSideButton,
    bool ShowToolbarNavButtons)
{
    public static ViewerChromeLayout Compute(
        bool preferredToolbarVisible,
        bool playingVideo,
        bool hdrActive,
        bool canPrevious,
        bool canNext)
    {
        // Native surfaces (LibVLC video, D3D11 Ultra HDR) sit above Avalonia overlays.
        // While a video plays, click and Space control playback, so keep the top toolbar docked
        // above the native video surface without overwriting the user's persisted preference.
        var showToolbar = preferredToolbarVisible || playingVideo;
        var hasNativeSurface = playingVideo || hdrActive;
        var showStageBackButton = !showToolbar && !hdrActive;
        var showHdrBackPopup = !showToolbar && hdrActive;
        var showPreviousSideButton = !hasNativeSurface && canPrevious;
        var showNextSideButton = !hasNativeSurface && canNext;
        var showToolbarNavButtons = showToolbar && hasNativeSurface && (canPrevious || canNext);

        return new ViewerChromeLayout(
            ShowToolbar: showToolbar,
            ShowStageBackButton: showStageBackButton,
            ShowHdrBackPopup: showHdrBackPopup,
            HasNativeSurface: hasNativeSurface,
            ShowPreviousSideButton: showPreviousSideButton,
            ShowNextSideButton: showNextSideButton,
            ShowToolbarNavButtons: showToolbarNavButtons);
    }
}

internal enum ImageClickAction
{
    None,
    DoubleClick,
}

/// <summary>
/// Distinguishes a clean single click (toggle toolbar) from a drag/pan gesture and a double click
/// (1:1 zoom toggle) so dragging never toggles the toolbar and double-clicking cancels the pending
/// single click before it fires.
/// </summary>
internal sealed class ImageClickGestureTracker
{
    public const double DragThreshold = 5.0;

    public static readonly TimeSpan DefaultDoubleClickDelay = TimeSpan.FromMilliseconds(250);

    private Point? _pressOrigin;
    private bool _dragged;
    private bool _suppressedByMultiClick;
    private bool _pendingSingleClick;

    public bool HasPendingSingleClick => _pendingSingleClick;

    public bool IsDragging => _dragged;

    public ImageClickAction OnLeftPressed(Point position, int clickCount)
    {
        _pendingSingleClick = false;
        if (clickCount >= 2)
        {
            _pressOrigin = null;
            _dragged = false;
            _suppressedByMultiClick = true;
            return clickCount == 2 ? ImageClickAction.DoubleClick : ImageClickAction.None;
        }

        _pressOrigin = position;
        _dragged = false;
        _suppressedByMultiClick = false;
        return ImageClickAction.None;
    }

    public bool OnPointerMoved(Point position)
    {
        if (_pressOrigin is not { } origin)
            return false;
        if (!_dragged && ExceedsDragThreshold(origin, position))
            _dragged = true;
        return _dragged;
    }

    public bool OnLeftReleased(Point position, Rect bounds)
    {
        var origin = _pressOrigin;
        var dragged = _dragged;
        var suppressed = _suppressedByMultiClick;
        _pressOrigin = null;
        _dragged = false;
        _suppressedByMultiClick = false;

        if (origin is not { } start || dragged || suppressed)
            return false;
        if (!bounds.Contains(position) || ExceedsDragThreshold(start, position))
            return false;

        _pendingSingleClick = true;
        return true;
    }

    public bool OnSingleClickTimerElapsed()
    {
        if (!_pendingSingleClick)
            return false;
        _pendingSingleClick = false;
        return true;
    }

    /// <summary>
    /// Aborts an in-progress press/drag (for example when pointer capture is lost before release)
    /// without clearing an already-released pending single click.
    /// </summary>
    public void CancelActivePress()
    {
        _pressOrigin = null;
        _dragged = false;
        _suppressedByMultiClick = false;
    }

    public void Cancel()
    {
        CancelActivePress();
        _pendingSingleClick = false;
    }

    private static bool ExceedsDragThreshold(Point a, Point b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        return dx * dx + dy * dy > DragThreshold * DragThreshold;
    }
}

internal enum ViewerSpaceAction
{
    Ignore,
    ToggleToolbar,
    PlayVideo,
    ToggleVideoPause,
}

/// <summary>Resolves Space key priority between video playback, focused controls/popups, and toolbar toggle.</summary>
internal static class ViewerSpaceKeyPolicy
{
    public static ViewerSpaceAction Decide(
        KeyModifiers modifiers,
        bool hasOpenPopupOrDialog,
        bool isTextInputFocused,
        bool isInteractiveControlFocused,
        bool isVideo,
        bool showPlayButton,
        bool playing)
    {
        if (modifiers != KeyModifiers.None || hasOpenPopupOrDialog || isTextInputFocused)
            return ViewerSpaceAction.Ignore;

        if (isVideo)
        {
            if (showPlayButton)
                return ViewerSpaceAction.PlayVideo;
            if (playing)
                return ViewerSpaceAction.ToggleVideoPause;
            return ViewerSpaceAction.Ignore;
        }

        if (isInteractiveControlFocused)
            return ViewerSpaceAction.Ignore;

        return ViewerSpaceAction.ToggleToolbar;
    }
}
