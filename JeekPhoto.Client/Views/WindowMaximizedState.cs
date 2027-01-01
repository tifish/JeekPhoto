using System.Runtime.CompilerServices;
using Avalonia.Controls;

namespace JeekPhoto.Client.Views;

/// <summary>
/// Tracks a window's effective Normal/Maximized state across Minimized, FullScreen, and teardown
/// transitions so closing while minimized or fullscreen never loses the underlying maximized state.
/// </summary>
public sealed class WindowMaximizedState
{
    private readonly Action<bool> _persist;
    private bool _isMaximized;
    private bool _lastPersisted;
    private bool _frozen;

    public WindowMaximizedState(bool initiallyMaximized, Action<bool> persist)
    {
        _isMaximized = initiallyMaximized;
        _lastPersisted = initiallyMaximized;
        _persist = persist;
    }

    public bool IsMaximized => _isMaximized;

    public WindowState RestoreState => _isMaximized ? WindowState.Maximized : WindowState.Normal;

    public void OnWindowStateChanged(WindowState newState)
    {
        if (_frozen)
            return;

        switch (newState)
        {
            case WindowState.Maximized:
                _isMaximized = true;
                PersistIfChanged();
                break;
            case WindowState.Normal:
                _isMaximized = false;
                PersistIfChanged();
                break;
            // Minimized and FullScreen must not erase the underlying Normal/Maximized state.
        }
    }

    public void FreezeAndFlush()
    {
        if (_frozen)
            return;
        _frozen = true;
        PersistIfChanged();
    }

    private void PersistIfChanged()
    {
        if (_isMaximized == _lastPersisted)
            return;
        _lastPersisted = _isMaximized;
        _persist(_isMaximized);
    }
}

/// <summary>
/// Attaches persistent maximized-state tracking and restoration to top-level desktop windows.
/// Cooperates with <see cref="WindowPlacement"/> by applying <see cref="WindowState.Maximized"/>
/// before <see cref="Window.Show"/> and restoring back to <see cref="WindowState.Maximized"/>
/// when un-minimizing.
/// </summary>
public static class WindowMaximizedTracker
{
    private sealed class Attachment(WindowMaximizedState state, bool opened)
    {
        public WindowMaximizedState State { get; } = state;
        public bool Opened { get; set; } = opened;
        public bool SuppressChanges { get; set; }
    }

    private static readonly ConditionalWeakTable<Window, Attachment> Attachments = new();

    public static void Attach(Window window, bool initiallyMaximized, Action<bool> persist)
    {
        if (Attachments.TryGetValue(window, out _))
            return;

        var state = new WindowMaximizedState(initiallyMaximized, persist);
        var attachment = new Attachment(state, opened: window.IsVisible);
        Attachments.Add(window, attachment);

        if (initiallyMaximized && window.WindowState == WindowState.Normal)
            SetWindowStateSuppressed(window, attachment, WindowState.Maximized);

        window.Opened += (_, _) =>
        {
            if (state.IsMaximized && window.WindowState == WindowState.Normal)
                SetWindowStateSuppressed(window, attachment, WindowState.Maximized);
            attachment.Opened = true;
        };

        window.PropertyChanged += (_, e) =>
        {
            if (e.Property != Window.WindowStateProperty || attachment.SuppressChanges || !attachment.Opened)
                return;
            if (e.NewValue is WindowState newState)
                state.OnWindowStateChanged(newState);
        };

        window.Closing += (_, _) => state.FreezeAndFlush();
    }

    public static WindowState GetRestoreState(Window window)
    {
        if (Attachments.TryGetValue(window, out var attachment))
            return attachment.State.RestoreState;
        return window.WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
    }

    public static void ShowAndRestore(Window window)
    {
        var restoreState = GetRestoreState(window);
        if (!window.IsVisible)
        {
            if (window.WindowState == WindowState.Minimized
                || (restoreState == WindowState.Maximized && window.WindowState == WindowState.Normal))
            {
                if (Attachments.TryGetValue(window, out var attachment))
                    SetWindowStateSuppressed(window, attachment, restoreState);
                else
                    window.WindowState = restoreState;
            }
            window.Show();
        }

        if (window.WindowState == WindowState.Minimized)
            window.WindowState = restoreState;
        WindowPlacement.Clamp(window);
        window.Activate();
    }

    public static void RestoreIfMinimized(Window window)
    {
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = GetRestoreState(window);
    }

    public static void FreezeAndFlush(Window window)
    {
        if (Attachments.TryGetValue(window, out var attachment))
            attachment.State.FreezeAndFlush();
    }

    private static void SetWindowStateSuppressed(Window window, Attachment attachment, WindowState target)
    {
        var previous = attachment.SuppressChanges;
        attachment.SuppressChanges = true;
        try
        {
            window.WindowState = target;
        }
        finally
        {
            attachment.SuppressChanges = previous;
        }
    }
}
