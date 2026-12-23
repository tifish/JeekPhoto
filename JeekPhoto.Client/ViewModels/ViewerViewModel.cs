using System.Diagnostics;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client.Controls;
using JeekPhoto.Client.Imaging;
using JeekPhoto.Client.Models;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Library;

namespace JeekPhoto.Client.ViewModels;

public sealed record InfoRow(string Label, string Value);

/// <summary>
/// The full-window viewer over the list a grid was opened from. Shows the thumbnail at once,
/// then the preview, and the original when zoomed in beyond the preview (or asked for).
/// Rotating turns the photo on screen first; the net turn goes to the server when the photo
/// is left, the viewer closes, or the clicks have stopped for three seconds.
/// </summary>
public sealed partial class ViewerViewModel : ObservableObject, IDisposable
{
    /// <summary>Long side of the server's preview image.</summary>
    public const int PreviewSize = 1920;

    /// <summary>Originals larger than this many pixels on the long side are decoded smaller.</summary>
    private const int MaxDecodeSide = 12000;

    private readonly BrowserViewModel _browser;
    private readonly LinkedList<(string Key, Bitmap Bitmap)> _previews = new();

    /// <summary>The gain maps of decoded Ultra HDR previews and originals, by their SDR bitmap.</summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Bitmap, HdrPicture> _hdrPictures = new();
    private Bitmap? _ownedOriginal;
    private CancellationTokenSource _itemCancellation = new();
    private readonly DispatcherTimer _settleTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private MediaItem? _turnItem;
    private MediaDetail? _lastDetail;
    private bool _disposed;

    public ViewerViewModel(BrowserViewModel browser, IMediaList list, int index)
    {
        _browser = browser;
        List = list;
        _toolbarVisible = browser.Session.Settings.ViewerToolbarVisible;
        _settleTimer.Tick += (_, _) => _ = SendTurnAsync();
        list.ItemsChanged += OnItemsChanged;
        browser.Session.Updates.Changed += OnUpdatesChanged;
        _index = Math.Clamp(index, 0, Math.Max(0, list.Count - 1));
        Show();
    }

    public IMediaList List { get; }

    private BrowserSession Session => _browser.Session;

    public bool IsLocal => Session.Source.IsLocal;

    [ObservableProperty]
    private int _index;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCopyFilePath), nameof(CanCopyAny))]
    private MediaItem? _item;

    [ObservableProperty]
    private Bitmap? _image;

    [ObservableProperty]
    private int _orientation = 1;

    /// <summary>The gain map of the shown <see cref="Image"/> when it is an Ultra HDR picture (drawn in HDR on HDR screens).</summary>
    [ObservableProperty]
    private HdrPicture? _hdr;

    partial void OnImageChanged(Bitmap? value) =>
        Hdr = value is not null && _hdrPictures.TryGetValue(value, out var picture) ? picture : null;

    [ObservableProperty]
    private Size _contentSize;

    /// <summary>Clockwise turn shown on top of the current image, not yet sent.</summary>
    [ObservableProperty]
    private int _turn;

    [ObservableProperty]
    private bool _rotating;

    [ObservableProperty]
    private bool _showingOriginal;

    [ObservableProperty]
    private bool _loadingOriginal;

    [ObservableProperty]
    private string _title = "";

    [ObservableProperty]
    private bool _infoVisible;

    [ObservableProperty]
    private bool _toolbarVisible = true;

    [ObservableProperty]
    private IReadOnlyList<InfoRow> _info = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPlayButton))]
    private bool _isVideo;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPlayButton), nameof(Playing))]
    private VideoSource? _video;

    /// <summary>Conversion progress or why the video cannot play.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPlayButton))]
    private string? _videoMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPlayButton))]
    private bool _openingVideo;

    /// <summary>A video not started yet: its preview with a play button over it.</summary>
    public bool ShowPlayButton => IsVideo && Video is null && VideoMessage is null && !OpeningVideo;

    public bool Playing => Video is LocalVideo or StreamedVideo;

    [ObservableProperty]
    private bool _isFavorite;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMoveItem))]
    private bool _isLibraryItem = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOrganizePhonePhoto))]
    private bool _isPhonePhoto;

    public bool CanOrganizePhonePhoto => IsPhonePhoto && _browser.CanOrganizePhonePhotos;

    public bool CanMoveItem => IsLibraryItem || _browser.CanOrganizePhonePhotos;

    internal void RefreshOrganizeAvailability()
    {
        OnPropertyChanged(nameof(CanOrganizePhonePhoto));
        OnPropertyChanged(nameof(CanMoveItem));
    }

    [ObservableProperty]
    private bool _canLoadOriginal;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCopyAny))]
    private bool _isPhoto;

    public bool CanCopyFilePath => IsLocal && Item is { } item && !string.IsNullOrEmpty(Session.Source.LocalPath(item.Id));

    public bool CanCopyAny => IsPhoto || CanCopyFilePath;

    [ObservableProperty]
    private bool _isHdrPhoto;

    [ObservableProperty]
    private bool _canPrevious;

    [ObservableProperty]
    private bool _canNext;

    [ObservableProperty]
    private bool _imageFailed;

    private bool WantsOriginal(MediaItem item) => item.Kind == MediaKind.Photo && Math.Max(item.Width, item.Height) > PreviewSize;

    private void OnItemsChanged()
    {
        if (Item is null && List.ItemAt(Index) is not null)
            Show();
    }

    private void OnUpdatesChanged()
    {
        if (Item is not { } item)
            return;
        var latest = Session.Updates.Latest(item);
        IsFavorite = latest.Favorite;
        if (!ReferenceEquals(latest, item) && latest.Version == item.Version && latest.ImageRev == item.ImageRev)
            Item = latest;
    }

    partial void OnIndexChanged(int value) => Show();

    /// <summary>Shows the item at <see cref="Index"/>: thumbnail at once, then the preview.</summary>
    private void Show()
    {
        _itemCancellation.Cancel();
        _itemCancellation.Dispose();
        _itemCancellation = new CancellationTokenSource();
        var token = _itemCancellation.Token;
        if (_ownedOriginal is { } prevOriginal)
        {
            _ownedOriginal = null;
            DisposeLater(prevOriginal);
        }
        Turn = 0;
        Video = null;
        VideoMessage = null;
        OpeningVideo = false;
        ShowingOriginal = false;
        LoadingOriginal = false;
        ImageFailed = false;
        Orientation = 1;
        var raw = List.ItemAt(Index);
        var item = raw is null ? null : Session.Updates.Latest(raw);
        Item = item;
        CanPrevious = Index > 0;
        CanNext = Index < List.Count - 1;
        Title = (item is null ? "" : Format.Taken(item.TakenAt) + "  ·  ") + $"{Index + 1:N0} / {List.Count:N0}";
        if (item is null)
        {
            IsHdrPhoto = false;
            Image = null;
            return;
        }

        IsVideo = item.Kind == MediaKind.Video;
        if (IsVideo)
            VideoPlayer.WarmUp();
        IsPhoto = !IsVideo;
        IsHdrPhoto = item.Hdr && !IsVideo;
        IsLibraryItem = item.Id > 0;
        IsPhonePhoto = item.Id < 0;
        IsFavorite = item.Favorite;
        CanLoadOriginal = WantsOriginal(item);
        ContentSize = new Size(Math.Max(1, item.Width), Math.Max(1, item.Height));
        Image = Session.Images.Get(ImageRequest.Thumb(item), 360) ?? CachedPreview(item);
        _ = LoadPreviewAsync(item, token);
        if (InfoVisible)
            _ = LoadInfoAsync(item);
    }

    private Bitmap? CachedPreview(MediaItem item)
    {
        var key = ImageRequest.Preview(item).Key;
        return _previews.FirstOrDefault(p => p.Key == key).Bitmap;
    }

    private async Task LoadPreviewAsync(MediaItem item, CancellationToken token)
    {
        var preview = await GetPreviewAsync(item, token);
        if (token.IsCancellationRequested)
            return;
        if (preview is not null)
            Image = preview;
        else if (Image is null)
            ImageFailed = true;
        Prefetch(Index + 1, token);
        Prefetch(Index - 1, token);
    }

    private void Prefetch(int index, CancellationToken token)
    {
        if (List.ItemAt(index) is { } next)
            _ = GetPreviewAsync(Session.Updates.Latest(next), token);
    }

    /// <summary>A decoded preview, from the small cache of recent ones or loaded.</summary>
    private async Task<Bitmap?> GetPreviewAsync(MediaItem item, CancellationToken token)
    {
        if (CachedPreview(item) is { } cached)
            return cached;
        var request = ImageRequest.Preview(item);
        try
        {
            await using var stream = await Session.Source.OpenImageAsync(request, token);
            if (stream is null)
                return null;
            var (bitmap, picture) = await Task.Run(() =>
            {
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                buffer.Position = 0;
                var decoded = new Bitmap(buffer);
                return (decoded, item.Hdr ? HdrPictureOf(buffer.ToArray(), decoded) : null);
            }, token);
            if (_disposed)
            {
                picture?.GainMap.Dispose();
                bitmap.Dispose();
                return null;
            }
            if (picture is not null)
                _hdrPictures.AddOrUpdate(bitmap, picture);
            _previews.AddFirst((request.Key, bitmap));
            while (_previews.Count > 6)
            {
                DisposeLater(_previews.Last!.Value.Bitmap);
                _previews.RemoveLast();
            }

            return bitmap;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Preview of {item.Id} failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>Bitmaps may still be on screen for a frame; let go of them a little later.</summary>
    private void DisposeLater(Bitmap bitmap)
    {
        if (ReferenceEquals(bitmap, Image))
            return;
        DispatcherTimer.RunOnce(() =>
        {
            if (!ReferenceEquals(bitmap, Image))
            {
                if (_hdrPictures.TryGetValue(bitmap, out var picture))
                {
                    _hdrPictures.Remove(bitmap);
                    picture.GainMap.Dispose();
                }

                bitmap.Dispose();
            }
        }, TimeSpan.FromSeconds(2));
    }

    /// <summary>The view reports how far it is zoomed in: past the preview's sharpness, the original is loaded.</summary>
    public void OnPixelZoomChanged(double devicePixelsPerPhotoPixel)
    {
        if (Item is not { } item || !WantsOriginal(item) || ShowingOriginal || LoadingOriginal || Turn != 0)
            return;
        var previewDensity = (double)PreviewSize / Math.Max(item.Width, item.Height);
        if (devicePixelsPerPhotoPixel > previewDensity * 1.1)
            _ = LoadOriginalAsync();
    }

    [RelayCommand]
    public async Task LoadOriginalAsync()
    {
        if (Item is not { } item || item.Kind != MediaKind.Photo || ShowingOriginal || LoadingOriginal)
            return;
        var token = _itemCancellation.Token;
        LoadingOriginal = true;
        try
        {
            await using var stream = await Session.Source.OpenImageAsync(ImageRequest.Original(item), token);
            if (stream is null)
                return;
            var (bitmap, orientation, picture) = await Task.Run(() => DecodeOriginal(stream, item.Hdr), token);
            if (token.IsCancellationRequested || _disposed)
            {
                picture?.GainMap.Dispose();
                bitmap.Dispose();
                return;
            }

            if (picture is not null)
                _hdrPictures.AddOrUpdate(bitmap, picture);

            var prevOriginal = _ownedOriginal;
            _ownedOriginal = bitmap;
            Orientation = orientation;
            Image = bitmap;
            ShowingOriginal = true;
            CanLoadOriginal = false;
            if (prevOriginal is not null && !ReferenceEquals(prevOriginal, bitmap))
                DisposeLater(prevOriginal);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _browser.ShowToast(Localizer.Get(LocKeys.Viewer_LoadOriginalFailed, ex.Message));
        }
        finally
        {
            if (!token.IsCancellationRequested)
                LoadingOriginal = false;
        }
    }

    /// <summary>The gain map of an Ultra HDR JPEG, decoded, for the bitmap decoded from the same bytes.</summary>
    private static HdrPicture? HdrPictureOf(byte[] jpeg, Bitmap decoded)
    {
        if (UltraHdr.Parse(jpeg) is not { } info)
            return null;
        try
        {
            using var gainStream = new MemoryStream(info.GainMapJpeg);
            return new HdrPicture(decoded, new Bitmap(gainStream), info.Params, info.DisplayP3);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Gain map not decodable: {ex.Message}");
            return null;
        }
    }

    private static (Bitmap Bitmap, int Orientation, HdrPicture? Picture) DecodeOriginal(Stream stream, bool hdr)
    {
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
        var orientation = ExifOrientation.Read(bytes);
        buffer.Position = 0;
        var bitmap = new Bitmap(buffer);
        if (Math.Max(bitmap.PixelSize.Width, bitmap.PixelSize.Height) > MaxDecodeSide)
        {
            var scale = (double)MaxDecodeSide / Math.Max(bitmap.PixelSize.Width, bitmap.PixelSize.Height);
            var smaller = bitmap.CreateScaledBitmap(new PixelSize((int)(bitmap.PixelSize.Width * scale), (int)(bitmap.PixelSize.Height * scale)));
            bitmap.Dispose();
            bitmap = smaller;
        }

        // The gain map scales with the picture, so a smaller decode keeps it too.
        return (bitmap, orientation, hdr ? HdrPictureOf(buffer.ToArray(), bitmap) : null);
    }

    [RelayCommand]
    public void Next() => Move(1);

    [RelayCommand]
    public void Previous() => Move(-1);

    public void Move(int delta)
    {
        if (List.Count == 0)
            return;
        var index = Math.Clamp(Index + delta, 0, List.Count - 1);
        if (index == Index)
            return;
        _ = SendTurnAsync();
        Index = index;
    }

    public void First() => Move(-Index);

    public void Last() => Move(List.Count - 1 - Index);

    [RelayCommand]
    private void Close() => _browser.CloseViewer();

    [RelayCommand]
    private async Task ToggleFavoriteAsync()
    {
        if (Item is { Id: > 0 } item)
            await _browser.SetFavoriteAsync(item, !IsFavorite);
    }

    [RelayCommand]
    private void RotateLeft() => TurnBy(-90);

    [RelayCommand]
    private void RotateRight() => TurnBy(90);

    private void TurnBy(int degrees)
    {
        if (Item is not { Kind: MediaKind.Photo } item || Rotating)
            return;
        // Zoomed originals are dropped while turning: the turn is shown on the preview.
        if (_turnItem?.Id != item.Id)
        {
            _turnItem = item;
            Turn = 0;
        }

        Turn += degrees;
        _settleTimer.Stop();
        _settleTimer.Start();
    }

    /// <summary>Sends the net turn of the photo being turned, if any; nothing when it came back to where it was.</summary>
    public async Task SendTurnAsync()
    {
        _settleTimer.Stop();
        if (_turnItem is not { } item || Rotating)
            return;
        var clockwise = (Turn % 360 + 360) % 360;
        if (clockwise == 0)
        {
            _turnItem = null;
            Turn = 0;
            return;
        }

        Rotating = true;
        MediaItem? updated = null;
        string? error = null;
        try
        {
            updated = await Session.Source.RotateAsync(item.Id, clockwise);
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        if (updated is null)
        {
            _browser.ShowToast(error is null ? Localizer.Get(LocKeys.Viewer_RotateFailed) : Localizer.Get(LocKeys.Viewer_RotateFailedReason, error));
            _turnItem = null;
            Rotating = false;
            if (!_disposed && Item?.Id == item.Id)
                Turn = 0;
            return;
        }

        // The rotated preview is loaded before it replaces the turned one, so nothing flashes.
        var preview = _disposed || Item?.Id != item.Id ? null : await GetPreviewAsync(updated, CancellationToken.None);
        Session.Updates.Put(updated);
        Session.Source.Offline?.Update(updated);
        _turnItem = null;
        Rotating = false;
        if (_disposed || Item?.Id != item.Id)
            return;
        Item = updated;
        ContentSize = new Size(Math.Max(1, updated.Width), Math.Max(1, updated.Height));
        Orientation = 1;
        ShowingOriginal = false;
        CanLoadOriginal = WantsOriginal(updated);
        Image = preview ?? Image;
        Turn = 0;
    }

    [RelayCommand]
    public void ToggleToolbar() => SetToolbarVisible(!ToolbarVisible);

    public void SetToolbarVisible(bool visible)
    {
        if (ToolbarVisible == visible && Session.Settings.ViewerToolbarVisible == visible)
            return;
        ToolbarVisible = visible;
        Session.Settings.ViewerToolbarVisible = visible;
        Session.SaveSettings();
    }

    [RelayCommand]
    private async Task ToggleInfoAsync()
    {
        InfoVisible = !InfoVisible;
        if (InfoVisible && Item is { } item)
            await LoadInfoAsync(item);
    }

    internal void OnLanguageChanged()
    {
        Title = (Item is null ? "" : Format.Taken(Item.TakenAt) + "  ·  ") + $"{Index + 1:N0} / {List.Count:N0}";
        if (InfoVisible && _lastDetail is { } detail && Item?.Id == detail.Id)
            Info = InfoRows(detail);
    }

    private async Task LoadInfoAsync(MediaItem item)
    {
        _lastDetail = null;
        Info = [new InfoRow(Localizer.Get(LocKeys.Viewer_InfoTaken), Format.Taken(item.TakenAt))];
        try
        {
            if (await Session.Source.GetMediaDetailAsync(item.Id) is { } detail && Item?.Id == item.Id)
            {
                _lastDetail = detail;
                Info = InfoRows(detail);
            }
        }
        catch (Exception ex)
        {
            if (Item?.Id == item.Id)
                Info = [.. Info, new InfoRow(Localizer.Get(LocKeys.Viewer_InfoError), ex.Message)];
        }
    }

    internal static IReadOnlyList<InfoRow> InfoRows(MediaDetail d)
    {
        var rows = new List<InfoRow>
        {
            new(Localizer.Get(LocKeys.Viewer_InfoTaken), Format.Taken(d.TakenAt)),
            new(Localizer.Get(LocKeys.Viewer_InfoFile), d.FileName),
            new(Localizer.Get(LocKeys.Viewer_InfoFolder), d.FolderTitle),
            new(Localizer.Get(LocKeys.Viewer_InfoPath), d.Path),
            new(Localizer.Get(LocKeys.Viewer_InfoSize), $"{Format.Bytes(d.Size)}  ·  {d.Width} × {d.Height}" + (d.Kind == MediaKind.Video ? $"  ·  {Format.Duration(d.DurationMs)}" : "")),
            new(Localizer.Get(LocKeys.Viewer_InfoFormat), FormatMediaType(d.Format) + (d.Hdr ? "  ·  Ultra HDR" : "")),
        };
        var camera = FormatCamera(d.Make, d.Model);
        if (camera.Length > 0)
            rows.Add(new(Localizer.Get(LocKeys.Viewer_InfoCamera), camera));
        if (!string.IsNullOrWhiteSpace(d.Lens))
            rows.Add(new(Localizer.Get(LocKeys.Viewer_InfoLens), d.Lens!));
        var exposure = string.Join("  ", new[]
        {
            d.FNumber is { } f ? $"f/{f:0.#}" : null,
            d.ExposureTime is { Length: > 0 } t ? FormatExposure(t) : null,
            d.Iso is { } iso ? $"ISO {iso}" : null,
            d.FocalLength is { } focal ? $"{focal:0.#} mm" : null,
        }.Where(s => s is not null));
        if (exposure.Length > 0)
            rows.Add(new(Localizer.Get(LocKeys.Viewer_InfoExposure), exposure));
        if (d.Latitude is { } lat && d.Longitude is { } lon)
            rows.Add(new(Localizer.Get(LocKeys.Viewer_InfoLocation), $"{lat:F5}, {lon:F5}"));
        if (!string.IsNullOrWhiteSpace(d.RawFile))
            rows.Add(new("RAW", d.RawFile!));
        rows.Add(new(Localizer.Get(LocKeys.Viewer_InfoTakenSource), FormatTakenSource(d.TakenSource)));
        return rows;
    }

    private static string FormatCamera(string? make, string? model)
    {
        var m = make?.Trim() ?? "";
        var mod = model?.Trim() ?? "";
        if (m.Length == 0) return mod;
        if (mod.Length == 0) return m;
        return mod.StartsWith(m, StringComparison.OrdinalIgnoreCase) ? mod : $"{m} {mod}";
    }

    private static string FormatExposure(string raw)
    {
        var trimmed = raw.Trim();
        return trimmed.EndsWith("s", StringComparison.OrdinalIgnoreCase) || trimmed.EndsWith("秒", StringComparison.Ordinal)
            ? trimmed
            : trimmed + " s";
    }

    private static string FormatMediaType(string format) => format.ToLowerInvariant() switch
    {
        "jpeg" or "jpg" => "JPEG",
        "heic" or "heif" => "HEIC",
        "png" => "PNG",
        "webp" => "WebP",
        "gif" => "GIF",
        "raw" => "RAW",
        "mp4" => "MP4",
        "mov" => "MOV",
        "mkv" => "MKV",
        _ => format,
    };

    private static string FormatTakenSource(string source) => source switch
    {
        "ExifOriginal" => Localizer.Get(LocKeys.Viewer_TakenExifOriginal),
        "ExifDigitized" => Localizer.Get(LocKeys.Viewer_TakenExifDigitized),
        "ExifDateTime" => Localizer.Get(LocKeys.Viewer_TakenExifDateTime),
        "VideoCreation" => Localizer.Get(LocKeys.Viewer_TakenVideoCreation),
        "FileName" => Localizer.Get(LocKeys.Viewer_TakenFileName),
        "FolderName" => Localizer.Get(LocKeys.Viewer_TakenFolderName),
        "FileModified" => Localizer.Get(LocKeys.Viewer_TakenFileModified),
        _ => source,
    };

    /// <summary>Starts the video; a conversion still running on the server is polled every two seconds.</summary>
    [RelayCommand]
    private async Task PlayAsync()
    {
        if (Item is not { Kind: MediaKind.Video } item || OpeningVideo || Playing)
            return;
        var token = _itemCancellation.Token;
        OpeningVideo = true;
        // Avoid flashing "正在打开…" for local/fast videos; only show it if opening takes a noticeable moment.
        using var slowOpen = CancellationTokenSource.CreateLinkedTokenSource(token);
        var slowToken = slowOpen.Token;
        _ = Task.Delay(250, slowToken).ContinueWith(t =>
        {
            if (!t.IsCanceled)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!slowToken.IsCancellationRequested && OpeningVideo && VideoMessage is null && Video is null)
                        VideoMessage = Localizer.Get(LocKeys.Viewer_VideoOpening);
                });
            }
        }, TaskScheduler.Default);
        try
        {
            while (!token.IsCancellationRequested)
            {
                var video = await Session.Source.GetVideoAsync(item, token);
                slowOpen.Cancel();
                if (video is PendingVideo pending)
                {
                    VideoMessage = pending.State.Status.StartsWith("failed", StringComparison.Ordinal)
                        ? Localizer.Get(LocKeys.Viewer_VideoConvertFailed)
                        : Localizer.Get(LocKeys.Viewer_VideoConverting, pending.State.Progress);
                    if (pending.State.Status.StartsWith("failed", StringComparison.Ordinal))
                        return;
                    await Task.Delay(2000, token);
                    continue;
                }

                VideoMessage = video is null ? Localizer.Get(LocKeys.Viewer_VideoNotFound) : null;
                Video = video;
                return;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            VideoMessage = Localizer.Get(LocKeys.Viewer_VideoOpenFailed, ex.Message);
        }
        finally
        {
            slowOpen.Cancel();
            if (!token.IsCancellationRequested)
                OpeningVideo = false;
        }
    }

    /// <summary>On the server computer: opens the file with its default program.</summary>
    [RelayCommand]
    private void OpenFile()
    {
        if (Item is { } item && Session.Source.LocalPath(item.Id) is { } path && File.Exists(path))
        {
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _browser.ShowToast(Localizer.Get(LocKeys.Viewer_OpenFileFailed, ex.Message));
            }
        }
    }

    /// <summary>Copies the current photo's upright image content to the Windows clipboard.</summary>
    [RelayCommand]
    public async Task CopyImageAsync()
    {
        if (Item is not { Kind: MediaKind.Photo } item)
            return;
        var pendingTurn = _turnItem?.Id == item.Id ? Turn : 0;
        await _browser.CopyImageAsync(item, pendingTurn);
    }

    /// <summary>On the server computer: copies the current item's full local file path to the clipboard.</summary>
    [RelayCommand]
    public void CopyFilePath()
    {
        if (Item is { } item)
            _browser.CopyFilePath(item);
    }

    /// <summary>On the server computer: shows the file in Explorer.</summary>
    [RelayCommand]
    private void ShowInExplorer()
    {
        if (Item is { } item)
            Shell.ShowInExplorer(Session.Source.LocalPath(item.Id));
    }

    [RelayCommand]
    private async Task ShowInFolderAsync()
    {
        if (Item is { } item)
            await _browser.ShowInFolderAsync(item);
    }

    [RelayCommand]
    private void ShowInTimeline()
    {
        if (Item is { } item)
            _browser.ShowInTimeline(item);
    }

    [RelayCommand]
    private async Task RenameAsync()
    {
        if (Item is not { } item)
            return;
        if (await _browser.RenameMediaAsync(item) is { } renamed && !_disposed && Item?.Id == item.Id)
        {
            Item = renamed.Item;
            if (InfoVisible)
                Info = InfoRows(renamed.Detail);
        }
    }

    [RelayCommand]
    private async Task OrganizeAsync()
    {
        if (Item is not { Id: < 0 } item || !CanOrganizePhonePhoto)
            return;
        if (await _browser.OrganizePhonePhotosAsync([item]) && !_disposed)
            _browser.CloseViewer();
    }

    [RelayCommand]
    private async Task MoveAsync()
    {
        if (Item is not { } item)
            return;
        if (await _browser.MoveMediaAsync([item]) && !_disposed)
        {
            if (item.Id < 0)
                _browser.CloseViewer();
            else if (Item?.Id == item.Id && InfoVisible)
                await LoadInfoAsync(item);
        }
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (Item is not { } item)
            return;
        if (await _browser.DeleteMediaAsync([item]) && !_disposed)
            _browser.CloseViewer();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        // A turn still waiting is sent anyway.
        _ = SendTurnAsync();
        _disposed = true;
        _settleTimer.Stop();
        _itemCancellation.Cancel();
        _itemCancellation.Dispose();
        List.ItemsChanged -= OnItemsChanged;
        Session.Updates.Changed -= OnUpdatesChanged;
        Image = null;
        if (_ownedOriginal is { } owned)
        {
            _ownedOriginal = null;
            if (_hdrPictures.TryGetValue(owned, out var picture))
            {
                _hdrPictures.Remove(owned);
                picture.GainMap.Dispose();
            }
            owned.Dispose();
        }
        foreach (var (_, preview) in _previews)
        {
            if (_hdrPictures.TryGetValue(preview, out var picture))
            {
                _hdrPictures.Remove(preview);
                picture.GainMap.Dispose();
            }
            preview.Dispose();
        }
        _previews.Clear();
    }
}
