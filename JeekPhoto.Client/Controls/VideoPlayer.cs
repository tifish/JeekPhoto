using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using JeekPhoto.Client.Models;
using JeekTools;
using LibVLCSharp.Shared;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Client.Controls;

/// <summary>
/// Plays a video with LibVLC: files on this computer in any format directly, the server's
/// stream through a seekable HTTP Range stream (LibVLC cannot pin the server's certificate
/// itself). LibVLC draws with its own Direct3D 11 output into a <see cref="NativeSurface"/>:
/// HDR videos (HLG, PQ) come out in HDR on an HDR screen and properly tone-mapped on an SDR
/// one. The native window covers whatever Avalonia draws in its place, so the playback bar
/// sits below it. Click or Space pauses.
/// </summary>
public sealed class VideoPlayer : UserControl
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(VideoPlayer));

    public static readonly StyledProperty<VideoSource?> SourceProperty =
        AvaloniaProperty.Register<VideoPlayer, VideoSource?>(nameof(Source));

    private static LibVLC? _libVlc;

    /// <summary>Playbacks being stopped: their windows must outlive them, and closing the app waits for them.</summary>
    private static readonly List<Task> Stopping = [];

    private readonly NativeSurface _surface = new() { Name = "VideoSurface" };
    private readonly PathIcon _playIcon = new() { Data = Views.Icons.Pause, Width = 20, Height = 20 };
    private readonly PathIcon _volumeIcon = new() { Data = Views.Icons.Volume, Width = 19, Height = 19 };
    private readonly Button _playButton = new()
    {
        Width = 38, Height = 38, Padding = new Thickness(0), CornerRadius = new CornerRadius(8),
        Background = Brushes.Transparent, BorderBrush = Brushes.Transparent, Foreground = Brushes.White,
        Cursor = new Cursor(StandardCursorType.Hand),
        HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
    };
    private readonly Button _muteButton = new()
    {
        Width = 34, Height = 34, Padding = new Thickness(0), CornerRadius = new CornerRadius(8),
        Background = Brushes.Transparent, BorderBrush = Brushes.Transparent, Foreground = Brushes.White,
        Cursor = new Cursor(StandardCursorType.Hand),
        HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
    };
    private readonly TextBlock _time = new()
    {
        Foreground = new SolidColorBrush(Color.FromRgb(0xE5, 0xEA, 0xF3)),
        FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
        FontSize = 12.5,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(8, 0, 12, 0),
    };
    private readonly Slider _position = new() { Minimum = 0, Maximum = 1, VerticalAlignment = VerticalAlignment.Center, Name = "VideoPosition" };
    private readonly Slider _volume = new() { Minimum = 0, Maximum = 100, Value = 80, Width = 92, VerticalAlignment = VerticalAlignment.Center };
    private Session? _session;
    private Task _stopped = Task.CompletedTask;
    private int _generation;
    private bool _seeking;
    private bool _updatingPosition;

    public VideoPlayer()
    {
        Focusable = true;
        _playButton.Content = _playIcon;
        ToolTip.SetTip(_playButton, "播放 / 暂停（空格）");
        _playButton.Click += (_, _) => TogglePause();
        _muteButton.Content = _volumeIcon;
        ToolTip.SetTip(_muteButton, "静音（M）");
        _muteButton.Click += (_, _) => ToggleMute();
        _volume.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty && _session is { } session)
            {
                session.Player.Volume = (int)_volume.Value;
                if (_volume.Value > 0 && session.Player.Mute)
                    session.Player.Mute = false;
                UpdateVolumeIcon(session.Player);
            }
        };
        _position.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty && !_updatingPosition && _session is { } session && session.Player.IsSeekable)
                session.Player.Position = (float)_position.Value;
        };
        _position.AddHandler(PointerPressedEvent, (_, _) => _seeking = true, RoutingStrategies.Tunnel);
        _position.AddHandler(PointerReleasedEvent, (_, _) => _seeking = false, RoutingStrategies.Tunnel);
        _volume.Margin = new Thickness(4, 0, 4, 0);
        var bar = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x14, 0x17, 0x20)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x27, 0x2C, 0x3A)),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(10, 4),
            Child = new DockPanel
            {
                Children =
                {
                    Docked(_playButton, Dock.Left),
                    Docked(_time, Dock.Left),
                    Docked(_volume, Dock.Right),
                    Docked(_muteButton, Dock.Right),
                    _position,
                },
            },
        };
        Grid.SetRow(bar, 1);
        // The surface lets clicks through to this area beneath it.
        var clickArea = new Border { Background = Brushes.Black };
        clickArea.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(clickArea).Properties.IsLeftButtonPressed)
                TogglePause();
        };
        Content = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Children = { clickArea, _surface, bar },
        };
        _surface.HandleChanged += _ => Restart();
    }

    private static Control Docked(Control control, Dock dock)
    {
        DockPanel.SetDock(control, dock);
        return control;
    }

    public VideoSource? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SourceProperty)
            Restart();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _generation++;
        Stop();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Space)
        {
            TogglePause();
            e.Handled = true;
        }
    }

    public void TogglePause()
    {
        if (_session?.Player is not { } player)
            return;
        if (player.State == VLCState.Ended)
        {
            // Playing again needs the media loaded again; from the start it is quick.
            Restart();
            return;
        }

        player.Pause();
    }

    /// <summary>Jumps forward (or back, negative) by this many milliseconds.</summary>
    public void SeekBy(long milliseconds)
    {
        if (_session?.Player is not { IsSeekable: true } player || player.Length <= 0)
            return;
        player.Time = Math.Clamp(player.Time + milliseconds, 0, player.Length - 500);
    }

    /// <summary>Volume up or down, in percent.</summary>
    public void ChangeVolume(int delta) => _volume.Value = Math.Clamp(_volume.Value + delta, 0, 100);

    public void ToggleMute()
    {
        if (_session?.Player is { } player)
        {
            player.Mute = !player.Mute;
            UpdateVolumeIcon(player);
        }
    }

    private void UpdateVolumeIcon(MediaPlayer player) =>
        _volumeIcon.Data = player.Mute || _volume.Value <= 0 ? Views.Icons.VolumeMuted : Views.Icons.Volume;

    /// <summary>Waits for every playback being stopped, e.g. before the window closes.</summary>
    public static Task StopAllAsync()
    {
        lock (Stopping)
            return Task.WhenAll(Stopping.ToList());
    }

    private async void Restart()
    {
        Stop();
        var generation = ++_generation;
        // The window is reused: the previous playback lets go of it first.
        await _stopped;
        if (generation != _generation || VisualRoot is null || _surface.Handle == IntPtr.Zero
            || Source is not ({ } source and (LocalVideo or StreamedVideo)))
        {
            return;
        }

        try
        {
            _libVlc ??= CreateLibVlc();
            _session = new Session(this, _libVlc, source, _surface.Handle);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Could not start the video player");
            _time.Text = "播放器启动失败：" + ex.Message;
        }
    }

    private static LibVLC CreateLibVlc()
    {
        LibVLCSharp.Shared.Core.Initialize();
        // Direct3D 11 output: HDR passthrough on HDR screens, tone mapping on SDR ones.
        return new LibVLC("--no-video-title-show", "--no-osd", "--quiet", "--vout=direct3d11,any", "--d3d11-hdr-mode=auto");
    }

    private void Stop()
    {
        if (_session is not { } session)
            return;
        _session = null;
        // Stopping waits for LibVLC's threads, which talk to this thread's windows: never on this thread.
        // The surface's window stays until it is done.
        var task = Task.Run(session.Dispose);
        _stopped = task;
        lock (Stopping)
            Stopping.Add(task);
        _surface.KeepAlive(task);
        _ = task.ContinueWith(_ =>
        {
            lock (Stopping)
                Stopping.Remove(task);
        }, TaskScheduler.Default);
    }

    private void OnStateChanged(Session session)
    {
        if (session != _session)
            return;
        var player = session.Player;
        _playIcon.Data = player.IsPlaying ? Views.Icons.Pause : Views.Icons.Play;
        UpdateVolumeIcon(player);
        var length = player.Length;
        _time.Text = length > 0 ? $"{Format.Duration(Math.Max(0, player.Time))} / {Format.Duration(length)}" : "";
        if (!_seeking)
        {
            _updatingPosition = true;
            _position.Value = Math.Clamp(player.Position, 0, 1);
            _updatingPosition = false;
        }
    }

    /// <summary>One playback: the player and its media, drawn by LibVLC into the surface's window.</summary>
    private sealed class Session : IDisposable
    {
        private readonly Media _media;
        private readonly Stream? _stream;

        public Session(VideoPlayer owner, LibVLC libVlc, VideoSource source, IntPtr window)
        {
            if (source is StreamedVideo streamed)
            {
                _stream = streamed.Open();
                _media = new Media(libVlc, new StreamMediaInput(_stream));
            }
            else
            {
                _media = new Media(libVlc, ((LocalVideo)source).Path, FromType.FromPath);
            }

            Player = new MediaPlayer(_media)
            {
                Volume = (int)owner._volume.Value,
                Hwnd = window,
                // The viewer handles the mouse and keys; LibVLC's window passes them on.
                EnableMouseInput = false,
                EnableKeyInput = false,
            };
            void Post() => Dispatcher.UIThread.Post(() => owner.OnStateChanged(this));
            // LibVLC's window exists once the video is out: disabled, its clicks go to the viewer.
            Player.Vout += (_, _) => Dispatcher.UIThread.Post(owner._surface.DisableChildWindows);
            Player.Playing += (_, _) => Post();
            Player.Paused += (_, _) => Post();
            Player.EndReached += (_, _) => Post();
            Player.TimeChanged += (_, _) => Post();
            Player.LengthChanged += (_, _) => Post();
            Player.EncounteredError += (_, _) => Dispatcher.UIThread.Post(() => owner._time.Text = "无法播放这个视频");
            Player.Play();
        }

        public MediaPlayer Player { get; }

        public void Dispose()
        {
            try
            {
                Player.Stop();
                Player.Dispose();
                _media.Dispose();
                _stream?.Dispose();
            }
            catch (Exception ex)
            {
                Log.ZLogDebug($"Stopping the video: {ex.Message}");
            }
        }
    }
}
