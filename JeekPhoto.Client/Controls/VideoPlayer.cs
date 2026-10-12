using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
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
/// itself). Frames come through LibVLC's video callbacks into a bitmap drawn like any other
/// control, so there is no native child window covering the viewer's buttons. Click or Space
/// pauses; the bar seeks.
/// </summary>
public sealed class VideoPlayer : UserControl
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(VideoPlayer));

    /// <summary>Frames larger than this are scaled down by LibVLC: the copy to the screen is by the CPU.</summary>
    private const uint MaxFrameWidth = 2560;
    private const uint MaxFrameHeight = 1440;

    public static readonly StyledProperty<VideoSource?> SourceProperty =
        AvaloniaProperty.Register<VideoPlayer, VideoSource?>(nameof(Source));

    private static LibVLC? _libVlc;

    private readonly FrameSurface _surface = new();
    private readonly Button _playButton = new() { Content = "⏸", Width = 40, Background = Brushes.Transparent, Foreground = Brushes.White };
    private readonly TextBlock _time = new() { Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0) };
    private readonly Slider _position = new() { Minimum = 0, Maximum = 1, VerticalAlignment = VerticalAlignment.Center, Name = "VideoPosition" };
    private readonly Slider _volume = new() { Minimum = 0, Maximum = 100, Value = 80, Width = 90, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _bar;
    private Session? _session;
    private bool _seeking;
    private bool _updatingPosition;

    public VideoPlayer()
    {
        Focusable = true;
        _playButton.Click += (_, _) => TogglePause();
        _volume.PropertyChanged += (_, e) =>
        {
            if (e.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty && _session is { } session)
                session.Player.Volume = (int)_volume.Value;
        };
        _position.PropertyChanged += (_, e) =>
        {
            if (e.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty && !_updatingPosition && _session is { } session && session.Player.IsSeekable)
                session.Player.Position = (float)_position.Value;
        };
        _position.AddHandler(PointerPressedEvent, (_, _) => _seeking = true, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _position.AddHandler(PointerReleasedEvent, (_, _) => _seeking = false, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _bar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0)),
            VerticalAlignment = VerticalAlignment.Bottom,
            Padding = new Thickness(8, 2),
            Margin = new Thickness(0, 0, 0, 56),
            Child = new DockPanel
            {
                Children =
                {
                    Dock(_playButton, Avalonia.Controls.Dock.Left),
                    Dock(_time, Avalonia.Controls.Dock.Left),
                    Dock(new TextBlock { Text = "🔊", Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center }, Avalonia.Controls.Dock.Right),
                    Dock(_volume, Avalonia.Controls.Dock.Right),
                    _position,
                },
            },
        };
        _volume.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(_volume, Avalonia.Controls.Dock.Right);
        Content = new Grid { Children = { _surface, _bar } };
        _surface.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(_surface).Properties.IsLeftButtonPressed)
                TogglePause();
        };
    }

    private static Control Dock(Control control, Dock dock)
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

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Restart();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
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
            player.Stop();
            player.Play();
        }
        else
        {
            player.Pause();
        }
    }

    private void Restart()
    {
        Stop();
        if (VisualRoot is null || Source is not ({ } source and (LocalVideo or StreamedVideo)))
            return;
        try
        {
            _libVlc ??= CreateLibVlc();
            _session = new Session(this, _libVlc, source);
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
        return new LibVLC("--no-video-title-show", "--no-osd", "--quiet");
    }

    private void Stop()
    {
        if (_session is not { } session)
            return;
        _session = null;
        // Stopping waits for LibVLC's threads, which may be posting frames to this thread.
        _ = Task.Run(session.Dispose);
        _surface.Frame = null;
    }

    private void OnStateChanged(Session session)
    {
        if (session != _session)
            return;
        var player = session.Player;
        _playButton.Content = player.IsPlaying ? "⏸" : "▶";
        var length = player.Length;
        _time.Text = length > 0 ? $"{Format.Duration(Math.Max(0, player.Time))} / {Format.Duration(length)}" : "";
        if (!_seeking)
        {
            _updatingPosition = true;
            _position.Value = Math.Clamp(player.Position, 0, 1);
            _updatingPosition = false;
        }
    }

    /// <summary>One playback: the player, its media and the frame buffer LibVLC draws into.</summary>
    private sealed class Session : IDisposable
    {
        private readonly VideoPlayer _owner;
        private readonly Media _media;
        private readonly Stream? _stream;
        private readonly Lock _gate = new();

        /// <summary>The frame buffer: LibVLC's lock and unlock callbacks may come from different threads, so not a monitor.</summary>
        private readonly SemaphoreSlim _bufferGate = new(1, 1);
        private readonly MediaPlayer.LibVLCVideoFormatCb _format;
        private readonly MediaPlayer.LibVLCVideoCleanupCb _cleanup;
        private readonly MediaPlayer.LibVLCVideoLockCb _lock;
        private readonly MediaPlayer.LibVLCVideoUnlockCb _unlock;
        private readonly MediaPlayer.LibVLCVideoDisplayCb _display;
        private IntPtr _buffer;
        private int _width;
        private int _height;
        private bool _framePosted;
        private bool _disposed;

        public Session(VideoPlayer owner, LibVLC libVlc, VideoSource source)
        {
            _owner = owner;
            if (source is StreamedVideo streamed)
            {
                _stream = streamed.Open();
                _media = new Media(libVlc, new StreamMediaInput(_stream));
            }
            else
            {
                _media = new Media(libVlc, ((LocalVideo)source).Path, FromType.FromPath);
            }

            Player = new MediaPlayer(_media) { Volume = (int)owner._volume.Value };
            // Delegates are kept in fields: LibVLC calls them long after this constructor.
            _format = Format;
            _cleanup = Cleanup;
            _lock = LockFrame;
            _unlock = UnlockFrame;
            _display = Display;
            Player.SetVideoFormatCallbacks(_format, _cleanup);
            Player.SetVideoCallbacks(_lock, _unlock, _display);
            Player.Playing += (_, _) => Post();
            Player.Paused += (_, _) => Post();
            Player.EndReached += (_, _) => Post();
            Player.TimeChanged += (_, _) => Post();
            Player.LengthChanged += (_, _) => Post();
            Player.EncounteredError += (_, _) => Dispatcher.UIThread.Post(() => owner._time.Text = "无法播放这个视频");
            Player.Play();
        }

        public MediaPlayer Player { get; }

        private void Post() => Dispatcher.UIThread.Post(() => _owner.OnStateChanged(this));

        private uint Format(ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height, ref uint pitches, ref uint lines)
        {
            // BGRA, the bitmap's own layout; scaled down to at most 2560x1440 keeping the shape.
            Marshal.Copy("RV32"u8.ToArray(), 0, chroma, 4);
            var scale = Math.Min(1.0, Math.Min((double)MaxFrameWidth / width, (double)MaxFrameHeight / height));
            width = (uint)Math.Max(2, Math.Round(width * scale));
            height = (uint)Math.Max(2, Math.Round(height * scale));
            pitches = width * 4;
            lines = height;
            _bufferGate.Wait();
            try
            {
                if (_buffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(_buffer);
                _buffer = Marshal.AllocHGlobal((int)(pitches * lines));
                _width = (int)width;
                _height = (int)height;
            }
            finally
            {
                _bufferGate.Release();
            }

            return 1;
        }

        private void Cleanup(ref IntPtr opaque)
        {
        }

        private IntPtr LockFrame(IntPtr opaque, IntPtr planes)
        {
            _bufferGate.Wait();
            Marshal.WriteIntPtr(planes, _buffer);
            return IntPtr.Zero;
        }

        private void UnlockFrame(IntPtr opaque, IntPtr picture, IntPtr planes) => _bufferGate.Release();

        private void Display(IntPtr opaque, IntPtr picture)
        {
            lock (_gate)
            {
                // One frame waiting for the UI thread is enough; newer ones replace it in the buffer.
                if (_framePosted || _disposed)
                    return;
                _framePosted = true;
            }

            Dispatcher.UIThread.Post(CopyFrame, DispatcherPriority.Render);
        }

        private void CopyFrame()
        {
            lock (_gate)
                _framePosted = false;
            _bufferGate.Wait();
            try
            {
                if (_disposed || _buffer == IntPtr.Zero || _owner._session != this)
                    return;
                var surface = _owner._surface;
                if (surface.Frame is not { } frame || frame.PixelSize.Width != _width || frame.PixelSize.Height != _height)
                    frame = new WriteableBitmap(new PixelSize(_width, _height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
                using (var target = frame.Lock())
                {
                    unsafe
                    {
                        Buffer.MemoryCopy((void*)_buffer, (void*)target.Address, (long)target.RowBytes * _height, (long)_width * 4 * _height);
                    }
                }

                surface.Frame = frame;
                surface.InvalidateVisual();
            }
            finally
            {
                _bufferGate.Release();
            }
        }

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

            lock (_gate)
                _disposed = true;
            _bufferGate.Wait();
            if (_buffer != IntPtr.Zero)
                Marshal.FreeHGlobal(_buffer);
            _buffer = IntPtr.Zero;
            _bufferGate.Release();
        }
    }

    /// <summary>Draws the latest frame, fitted and centered.</summary>
    private sealed class FrameSurface : Control
    {
        public WriteableBitmap? Frame { get; set; }

        public override void Render(DrawingContext context)
        {
            context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
            if (Frame is not { } frame)
                return;
            var size = frame.Size;
            var scale = Math.Min(Bounds.Width / size.Width, Bounds.Height / size.Height);
            var target = new Rect((Bounds.Width - size.Width * scale) / 2, (Bounds.Height - size.Height * scale) / 2, size.Width * scale, size.Height * scale);
            context.DrawImage(frame, new Rect(size), target);
        }
    }
}
