using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Jeek.Avalonia.Localization;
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

    public static readonly StyledProperty<Bitmap?> CoverProperty =
        AvaloniaProperty.Register<VideoPlayer, Bitmap?>(nameof(Cover));

    private static readonly Lock LibVlcLock = new();
    private static Task<LibVLC>? _libVlcTask;

    /// <summary>Playbacks being stopped: their windows must outlive them, and closing the app waits for them.</summary>
    private static readonly List<Task> Stopping = [];
    private static readonly Lock ActivePlaybackLock = new();
    private static int _activePlaybacks;

    /// <summary>Raised when in-app video playback transitions between active and idle.</summary>
    public static event Action<bool>? ActivePlaybackChanged;

    /// <summary>True while at least one embedded video player is actively playing.</summary>
    public static bool HasActivePlayback => Volatile.Read(ref _activePlaybacks) > 0;

    private static void TrackActivePlayback(bool active)
    {
        bool? notify = null;
        lock (ActivePlaybackLock)
        {
            if (active)
            {
                if (++_activePlaybacks == 1)
                    notify = true;
            }
            else if (_activePlaybacks > 0 && --_activePlaybacks == 0)
            {
                notify = false;
            }
        }

        if (notify is { } value)
            ActivePlaybackChanged?.Invoke(value);
    }

    private readonly NativeSurface _surface = new() { Name = "VideoSurface", InitiallyHidden = true };
    private readonly Image _coverImage = new() { Name = "VideoCover", Stretch = Stretch.Uniform, IsHitTestVisible = false };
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
    private bool _videoRevealed;
    private bool _muted;
    private long? _pendingSeekMs;
    private long _pendingSeekTick;
    private long _lastKnownLengthMs;

    public VideoPlayer()
    {
        Focusable = true;
        _playButton.Content = _playIcon;
        ToolTip.SetTip(_playButton, Localizer.Get(LocKeys.Video_PlayPauseTip));
        _playButton.Click += (_, _) => TogglePause();
        _muteButton.Content = _volumeIcon;
        ToolTip.SetTip(_muteButton, Localizer.Get(LocKeys.Video_MuteTip));
        _muteButton.Click += (_, _) => ToggleMute();
        _volume.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty)
            {
                if (_volume.Value > 0 && _muted)
                    _muted = false;
                if (_session is { } session)
                {
                    session.Player.Volume = (int)_volume.Value;
                    session.Player.Mute = _muted;
                    UpdateVolumeIcon(session.Player);
                }
            }
        };
        _position.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty && !_updatingPosition && _session is { } session)
            {
                var pos = (float)Math.Clamp(_position.Value, 0, 1);
                var length = session.Player.Length > 0 ? session.Player.Length : _lastKnownLengthMs;
                if (session.Player.State == VLCState.Ended)
                {
                    if (length > 0)
                        Restart((long)(pos * length));
                    return;
                }

                if (session.Player.IsSeekable)
                {
                    session.Player.Position = pos;
                    if (length > 0)
                    {
                        var targetMs = (long)(pos * length);
                        _pendingSeekMs = targetMs;
                        _pendingSeekTick = Environment.TickCount64;
                        _time.Text = $"{Format.Duration(targetMs)} / {Format.Duration(length)}";
                    }
                }
            }
        };
        _position.AddHandler(PointerPressedEvent, (_, _) => _seeking = true, RoutingStrategies.Tunnel);
        _position.AddHandler(PointerReleasedEvent, (_, _) => _seeking = false, RoutingStrategies.Tunnel);
        _position.AddHandler(PointerCaptureLostEvent, (_, _) => _seeking = false, RoutingStrategies.Tunnel);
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
        var clickArea = new Border { Background = new SolidColorBrush(Color.FromRgb(0x09, 0x0A, 0x0D)) };
        clickArea.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(clickArea).Properties.IsLeftButtonPressed)
                TogglePause();
        };
        Content = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Children = { clickArea, _coverImage, _surface, bar },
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

    public Bitmap? Cover
    {
        get => GetValue(CoverProperty);
        set => SetValue(CoverProperty, value);
    }

    /// <summary>Starts initializing LibVLC in the background so clicking Play does not stall the UI.</summary>
    public static void WarmUp() => _ = GetLibVlcAsync();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SourceProperty)
            Restart();
        else if (change.Property == CoverProperty)
            _coverImage.Source = Cover;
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
        if (_session?.Player is not { } player)
            return;
        var length = player.Length > 0 ? player.Length : _lastKnownLengthMs;
        if (length <= 0)
            return;
        // On short clips (< 10s), cap the default 5s step so one press does not overshoot the whole video.
        var step = milliseconds;
        if (Math.Abs(milliseconds) == 5_000 && length < 10_000)
            step = Math.Sign(milliseconds) * Math.Max(1_000, length / 5);
        var maxTime = Math.Max(0, length - 200);
        if (player.State == VLCState.Ended)
        {
            if (step < 0)
                Restart(Math.Clamp(length + step, 0, maxTime));
            return;
        }

        if (!player.IsSeekable)
            return;
        var now = Environment.TickCount64;
        var baseTime = _pendingSeekMs is { } pending && now - _pendingSeekTick < 500
            ? pending
            : Math.Max(0, player.Time);
        var target = Math.Clamp(baseTime + step, 0, maxTime);
        _pendingSeekMs = target;
        _pendingSeekTick = now;
        player.Time = target;
        // Reflect the new timestamp immediately (LibVLC does not emit TimeChanged while paused).
        _time.Text = $"{Format.Duration(target)} / {Format.Duration(length)}";
        if (!_seeking)
        {
            _updatingPosition = true;
            _position.Value = Math.Clamp((double)target / length, 0, 1);
            _updatingPosition = false;
        }
    }

    /// <summary>Volume up or down, in percent.</summary>
    public void ChangeVolume(int delta) => _volume.Value = Math.Clamp(_volume.Value + delta, 0, 100);

    public void ToggleMute()
    {
        _muted = !_muted;
        if (_session?.Player is { } player)
        {
            player.Mute = _muted;
            UpdateVolumeIcon(player);
        }
        else
        {
            var icon = _muted || _volume.Value <= 0 ? Views.Icons.VolumeMuted : Views.Icons.Volume;
            if (!ReferenceEquals(_volumeIcon.Data, icon))
                _volumeIcon.Data = icon;
        }
    }

    private void UpdateVolumeIcon(MediaPlayer player)
    {
        var icon = player.Mute || _volume.Value <= 0 ? Views.Icons.VolumeMuted : Views.Icons.Volume;
        if (!ReferenceEquals(_volumeIcon.Data, icon))
            _volumeIcon.Data = icon;
    }

    private static readonly Lock VlcLogLock = new();
    private static readonly Queue<string> VlcLogs = new();

    public readonly record struct PlaybackSnapshot(
        string State,
        bool IsPlaying,
        bool IsSeekable,
        long TimeMs,
        long LengthMs,
        double Position,
        bool HasSession,
        bool HasSurfaceHandle,
        bool SurfaceVisible,
        string TimeText,
        int DecodedVideo,
        int DisplayedPictures,
        int LostPictures,
        int LostAbuffers,
        float Fps,
        string? VideoTrack,
        string[] RecentVlcLogs,
        double Volume = 0,
        bool Muted = false);

    public PlaybackSnapshot GetPlaybackSnapshot()
    {
        var session = _session;
        var player = session?.Player;
        var stats = session?.GetStatistics() ?? default;
        string[] logs;
        lock (VlcLogLock)
            logs = [.. VlcLogs];
        return new PlaybackSnapshot(
            State: player?.State.ToString() ?? "None",
            IsPlaying: player?.IsPlaying ?? false,
            IsSeekable: player?.IsSeekable ?? false,
            TimeMs: player?.Time ?? -1,
            LengthMs: player?.Length ?? -1,
            Position: _position.Value,
            HasSession: session is not null,
            HasSurfaceHandle: _surface.Handle != IntPtr.Zero,
            SurfaceVisible: _surface.IsNativeVisible,
            TimeText: _time.Text ?? "",
            DecodedVideo: stats.DecodedVideo,
            DisplayedPictures: stats.DisplayedPictures,
            LostPictures: stats.LostPictures,
            LostAbuffers: stats.LostAudioBuffers,
            Fps: player?.Fps ?? 0,
            VideoTrack: session?.GetVideoTrackInfo(),
            RecentVlcLogs: logs,
            Volume: _volume.Value,
            Muted: player?.Mute ?? false);
    }

    /// <summary>Waits for every playback being stopped, e.g. before the window closes.</summary>
    public static Task StopAllAsync()
    {
        lock (Stopping)
            return Task.WhenAll(Stopping.ToList());
    }

    private static Task<LibVLC> GetLibVlcAsync()
    {
        lock (LibVlcLock)
        {
            if (_libVlcTask is null || _libVlcTask.IsFaulted || _libVlcTask.IsCanceled)
                _libVlcTask = Task.Run(CreateLibVlc);
            return _libVlcTask;
        }
    }

    private void ResetPlaybackUi()
    {
        _pendingSeekMs = null;
        _lastKnownLengthMs = 0;
        _seeking = false;
        _videoRevealed = false;
        _coverImage.IsVisible = true;
        _surface.SetNativeVisible(false);
        _playIcon.Data = Views.Icons.Pause;
        _time.Text = "";
        _updatingPosition = true;
        _position.Value = 0;
        _updatingPosition = false;
    }

    private void RevealVideo(Session session)
    {
        if (session != _session || _videoRevealed)
            return;
        _videoRevealed = true;
        _surface.DisableChildWindows();
        _surface.SetNativeVisible(true);
        _coverImage.IsVisible = false;
    }

    private async void Restart(long? startAtMs = null)
    {
        Stop();
        ResetPlaybackUi();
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
            var libVlc = await GetLibVlcAsync();
            if (generation != _generation || VisualRoot is null || _surface.Handle == IntPtr.Zero
                || !ReferenceEquals(Source, source))
            {
                return;
            }

            var session = new Session(this, libVlc, source, _surface.Handle, startAtMs);
            _session = session;
            // Fallback reveal for audio-only or unusual streams that never emit Vout + TimeChanged.
            DispatcherTimer.RunOnce(() => RevealVideo(session), TimeSpan.FromMilliseconds(800));
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Could not start the video player");
            _time.Text = Localizer.Get(LocKeys.Video_StartFailed, ex.Message);
        }
    }

    private static LibVLC CreateLibVlc()
    {
        LibVLCSharp.Shared.Core.Initialize();
        // Direct3D 11 output: HDR passthrough on HDR screens, tone mapping on SDR ones.
        var libVlc = new LibVLC("--no-video-title-show", "--no-osd", "--quiet", "--vout=direct3d11,any", "--d3d11-hdr-mode=auto");
#if DEBUG
        libVlc.Log += (_, e) =>
        {
            if (e.Level is LibVLCSharp.Shared.LogLevel.Warning or LibVLCSharp.Shared.LogLevel.Error
                || e.Module is "avcodec" or "d3d11va" or "direct3d11" or "dxva2" or "main"
                && (e.Message.Contains("hardware", StringComparison.OrdinalIgnoreCase)
                    || e.Message.Contains("d3d11", StringComparison.OrdinalIgnoreCase)
                    || e.Message.Contains("decoder", StringComparison.OrdinalIgnoreCase)
                    || e.Message.Contains("late", StringComparison.OrdinalIgnoreCase)
                    || e.Message.Contains("drop", StringComparison.OrdinalIgnoreCase)
                    || e.Message.Contains("vout", StringComparison.OrdinalIgnoreCase)
                    || e.Message.Contains("HDR", StringComparison.OrdinalIgnoreCase)
                    || e.Message.Contains("swap", StringComparison.OrdinalIgnoreCase)
                    || e.Message.Contains("chroma", StringComparison.OrdinalIgnoreCase)))
            {
                lock (VlcLogLock)
                {
                    VlcLogs.Enqueue($"[{e.Level}] {e.Module}: {e.Message}");
                    while (VlcLogs.Count > 60)
                        VlcLogs.Dequeue();
                }
            }
        };
#endif
        return libVlc;
    }

    private void Stop()
    {
        if (_session is not { } session)
            return;
        _session = null;
        _surface.SetNativeVisible(false);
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

    private void OnStateChanged(Session session, bool fromTimeChanged = false)
    {
        if (session != _session)
            return;
        var player = session.Player;
        if (session.StartAtMs is { } startAt && player.IsSeekable && player.Length > 0)
        {
            session.StartAtMs = null;
            var target = Math.Clamp(startAt, 0, Math.Max(0, player.Length - 200));
            _pendingSeekMs = target;
            _pendingSeekTick = Environment.TickCount64;
            player.Time = target;
        }

        if (fromTimeChanged && session.HasVout && !_videoRevealed)
            RevealVideo(session);

        var playIcon = player.IsPlaying ? Views.Icons.Pause : Views.Icons.Play;
        if (!ReferenceEquals(_playIcon.Data, playIcon))
            _playIcon.Data = playIcon;
        UpdateVolumeIcon(player);
        var length = player.Length;
        if (length > 0)
            _lastKnownLengthMs = length;
        else
            length = _lastKnownLengthMs;

        var time = Math.Max(0, player.Time);
        if (_pendingSeekMs is { } pending)
        {
            var elapsed = Environment.TickCount64 - _pendingSeekTick;
            if (Math.Abs(time - pending) <= 1500 || elapsed >= 450)
                _pendingSeekMs = null;
            else
                time = pending;
        }

        if (player.State == VLCState.Ended && length > 0)
            time = length;

        var timeText = length > 0 ? $"{Format.Duration(time)} / {Format.Duration(length)}" : "";
        if (!string.Equals(_time.Text, timeText, StringComparison.Ordinal))
            _time.Text = timeText;
        if (!_seeking)
        {
            _updatingPosition = true;
            _position.Value = length > 0 ? Math.Clamp((double)time / length, 0, 1) : Math.Clamp(player.Position, 0, 1);
            _updatingPosition = false;
        }
    }

    /// <summary>One playback: the player and its media, drawn by LibVLC into the surface's window.</summary>
    private sealed class Session : IDisposable
    {
        private readonly Media _media;
        private readonly StreamMediaInput? _mediaInput;
        private readonly Stream? _stream;
        private int _markedActive;

        public Session(VideoPlayer owner, LibVLC libVlc, VideoSource source, IntPtr window, long? startAtMs)
        {
            StartAtMs = startAtMs;
            try
            {
                if (source is StreamedVideo streamed)
                {
                    _stream = streamed.Open();
                    _mediaInput = new StreamMediaInput(_stream);
                    _media = new Media(libVlc, _mediaInput);
                }
                else
                {
                    var path = ((LocalVideo)source).Path;
                    _media = new Media(libVlc, path, FromType.FromPath);
                    // LibVLC 3.0's built-in mp4 demuxer mis-paces B-frame/VFR phone videos (bursty timestamps
                    // and constant late-frame stutter); FFmpeg's avformat demuxer gives exact cadence while
                    // keeping D3D11VA hardware decoding, portrait rotation, and 10-bit HDR passthrough.
                    // (imem_access for StreamMediaInput hardcodes 300ms buffering and deadlocks with avformat.)
                    if (!path.EndsWith(".avi", StringComparison.OrdinalIgnoreCase))
                        _media.AddOption(":demux=avformat,any");
                }

                Player = new MediaPlayer(_media)
                {
                    Volume = (int)owner._volume.Value,
                    Mute = owner._muted,
                    Hwnd = window,
                    // The viewer handles the mouse and keys; LibVLC's window passes them on.
                    EnableMouseInput = false,
                    EnableKeyInput = false,
                };
                void Post(bool timeChanged = false) => Dispatcher.UIThread.Post(() => owner.OnStateChanged(this, timeChanged));
                // LibVLC's window exists once the video is out: disabled, its clicks go to the viewer.
                Player.Vout += (_, _) => Dispatcher.UIThread.Post(() =>
                {
                    if (this != owner._session)
                        return;
                    HasVout = true;
                    owner._surface.DisableChildWindows();
                    if (Player.Time > 0)
                        owner.RevealVideo(this);
                });
                Player.Playing += (_, _) =>
                {
                    SetActive(true);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (this == owner._session)
                            owner._surface.DisableChildWindows();
                    });
                    Post();
                };
                Player.Paused += (_, _) =>
                {
                    SetActive(false);
                    Post();
                };
                Player.EndReached += (_, _) =>
                {
                    SetActive(false);
                    Post();
                };
                Player.TimeChanged += (_, _) => Post(timeChanged: true);
                Player.LengthChanged += (_, _) => Post();
                Player.EncounteredError += (_, _) =>
                {
                    SetActive(false);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (this == owner._session)
                            owner._time.Text = Localizer.Get(LocKeys.Video_CannotPlay);
                    });
                };
                SetActive(true);
                Player.Play();
            }
            catch
            {
                SetActive(false);
                Player?.Dispose();
                _media?.Dispose();
                _mediaInput?.Dispose();
                _stream?.Dispose();
                throw;
            }
        }

        private void SetActive(bool active)
        {
            var desired = active ? 1 : 0;
            if (Interlocked.Exchange(ref _markedActive, desired) != desired)
                TrackActivePlayback(active);
        }

        public MediaPlayer Player { get; }

        public bool HasVout { get; set; }

        public long? StartAtMs { get; set; }

        public MediaStats GetStatistics() => _media.Statistics;

        public string? GetVideoTrackInfo()
        {
            var tracks = _media.Tracks;
            if (tracks is null)
                return null;
            foreach (var t in tracks)
            {
                if (t.TrackType == TrackType.Video)
                {
                    var v = t.Data.Video;
                    var fps = v.FrameRateDen > 0 ? (double)v.FrameRateNum / v.FrameRateDen : 0;
                    var codec = System.Text.Encoding.ASCII.GetString(BitConverter.GetBytes(t.Codec));
                    return $"{codec} {v.Width}x{v.Height} @{fps:F2}fps bitrate={t.Bitrate}";
                }
            }
            return null;
        }

        public void Dispose()
        {
            SetActive(false);
            try
            {
                Player.Stop();
                Player.Dispose();
                _media.Dispose();
                _mediaInput?.Dispose();
                _stream?.Dispose();
            }
            catch (Exception ex)
            {
                Log.ZLogDebug($"Stopping the video: {ex.Message}");
            }
        }
    }
}
