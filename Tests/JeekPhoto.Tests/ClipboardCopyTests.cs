using System.Buffers.Binary;
using Avalonia.Controls;
using Avalonia.Input;
using JeekPhoto.Client;
using JeekPhoto.Client.Imaging;
using JeekPhoto.Client.Models;
using JeekPhoto.Client.ViewModels;
using JeekPhoto.Client.Views;
using JeekPhoto.Core;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Library;
using SkiaSharp;

namespace JeekPhoto.Tests;

public sealed class ClipboardCopyTests
{
    private static byte[] MakeGrid2x3()
    {
        // 2x3 image (width=2, height=3), each pixel has unique B,G,R,A = (x*10+y, x, y, 255):
        // (0,0)=P00, (1,0)=P10
        // (0,1)=P01, (1,1)=P11
        // (0,2)=P02, (1,2)=P12
        var buf = new byte[2 * 3 * 4];
        for (var y = 0; y < 3; y++)
        {
            for (var x = 0; x < 2; x++)
            {
                var i = (y * 2 + x) * 4;
                buf[i] = (byte)(x * 10 + y);
                buf[i + 1] = (byte)(x + 1);
                buf[i + 2] = (byte)(y + 1);
                buf[i + 3] = 255;
            }
        }

        return buf;
    }

    private static byte PixelId(byte[] bgra, int width, int x, int y) => bgra[(y * width + x) * 4];

    [Fact]
    public void ApplyOrientation_HandlesAllEightExifOrientations()
    {
        var src = MakeGrid2x3();

        // 1: identity (2x3)
        var (r1, w1, h1) = ClipboardImageEncoder.ApplyOrientation(src, 2, 3, 1);
        Assert.Equal((2, 3), (w1, h1));
        Assert.Equal(0, PixelId(r1, w1, 0, 0));
        Assert.Equal(10, PixelId(r1, w1, 1, 0));
        Assert.Equal(2, PixelId(r1, w1, 0, 2));
        Assert.Equal(12, PixelId(r1, w1, 1, 2));

        // 2: flip horizontal (2x3)
        var (r2, w2, h2) = ClipboardImageEncoder.ApplyOrientation(src, 2, 3, 2);
        Assert.Equal((2, 3), (w2, h2));
        Assert.Equal(10, PixelId(r2, w2, 0, 0));
        Assert.Equal(0, PixelId(r2, w2, 1, 0));
        Assert.Equal(12, PixelId(r2, w2, 0, 2));

        // 3: rotate 180 (2x3)
        var (r3, w3, h3) = ClipboardImageEncoder.ApplyOrientation(src, 2, 3, 3);
        Assert.Equal((2, 3), (w3, h3));
        Assert.Equal(12, PixelId(r3, w3, 0, 0));
        Assert.Equal(2, PixelId(r3, w3, 1, 0));
        Assert.Equal(0, PixelId(r3, w3, 1, 2));

        // 4: flip vertical (2x3)
        var (r4, w4, h4) = ClipboardImageEncoder.ApplyOrientation(src, 2, 3, 4);
        Assert.Equal((2, 3), (w4, h4));
        Assert.Equal(2, PixelId(r4, w4, 0, 0));
        Assert.Equal(12, PixelId(r4, w4, 1, 0));
        Assert.Equal(0, PixelId(r4, w4, 0, 2));

        // 5: transpose (3x2): (x,y) -> (y,x)
        var (r5, w5, h5) = ClipboardImageEncoder.ApplyOrientation(src, 2, 3, 5);
        Assert.Equal((3, 2), (w5, h5));
        Assert.Equal(0, PixelId(r5, w5, 0, 0));
        Assert.Equal(1, PixelId(r5, w5, 1, 0));
        Assert.Equal(2, PixelId(r5, w5, 2, 0));
        Assert.Equal(10, PixelId(r5, w5, 0, 1));
        Assert.Equal(12, PixelId(r5, w5, 2, 1));

        // 6: rotate 90 CW (3x2): (0,2)->(0,0), (0,0)->(2,0), (1,2)->(0,1), (1,0)->(2,1)
        var (r6, w6, h6) = ClipboardImageEncoder.ApplyOrientation(src, 2, 3, 6);
        Assert.Equal((3, 2), (w6, h6));
        Assert.Equal(2, PixelId(r6, w6, 0, 0));
        Assert.Equal(1, PixelId(r6, w6, 1, 0));
        Assert.Equal(0, PixelId(r6, w6, 2, 0));
        Assert.Equal(12, PixelId(r6, w6, 0, 1));
        Assert.Equal(10, PixelId(r6, w6, 2, 1));

        // 7: transverse (3x2): (1,2)->(0,0), (0,0)->(2,1)
        var (r7, w7, h7) = ClipboardImageEncoder.ApplyOrientation(src, 2, 3, 7);
        Assert.Equal((3, 2), (w7, h7));
        Assert.Equal(12, PixelId(r7, w7, 0, 0));
        Assert.Equal(10, PixelId(r7, w7, 2, 0));
        Assert.Equal(0, PixelId(r7, w7, 2, 1));

        // 8: rotate 270 CW / 90 CCW (3x2): (1,0)->(0,0), (1,2)->(2,0), (0,0)->(0,1), (0,2)->(2,1)
        var (r8, w8, h8) = ClipboardImageEncoder.ApplyOrientation(src, 2, 3, 8);
        Assert.Equal((3, 2), (w8, h8));
        Assert.Equal(10, PixelId(r8, w8, 0, 0));
        Assert.Equal(12, PixelId(r8, w8, 2, 0));
        Assert.Equal(0, PixelId(r8, w8, 0, 1));
        Assert.Equal(2, PixelId(r8, w8, 2, 1));
    }

    [Fact]
    public void ApplyOrientation_ComposesPendingClockwiseTurn()
    {
        var src = MakeGrid2x3();
        // Orientation 6 (90 CW) + another 270 CW = identity!
        var (result, w, h) = ClipboardImageEncoder.ApplyOrientation(src, 2, 3, orientation: 6, clockwiseTurnDegrees: 270);
        Assert.Equal((2, 3), (w, h));
        Assert.Equal(src, result);
    }

    [Fact]
    public void EncodeDib24_WritesValidBottomUpHeaderStrideAndWhiteAlphaComposite()
    {
        // 3x2 image (stride = ((3*3)+3)&~3 = 12 bytes per row, 3 bytes padding per row)
        // Row 0 (top):    [opaque blue (200,10,20,255)], [transparent (0,0,0,0)], [50% red (0,0,255,128)]
        // Row 1 (bottom): [opaque green (0,180,0,255)],  [opaque black (0,0,0,255)], [opaque white (255,255,255,255)]
        var bgra = new byte[]
        {
            200, 10, 20, 255,    0, 0, 0, 0,      0, 0, 255, 128,
            0, 180, 0, 255,      0, 0, 0, 255,    255, 255, 255, 255,
        };

        var dib = ClipboardImageEncoder.EncodeDib24(bgra, width: 3, height: 2);

        // Header checks
        Assert.Equal(40 + 12 * 2, dib.Length);
        Assert.Equal(40, BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(0, 4)));    // biSize
        Assert.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(4, 4)));     // biWidth
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(8, 4)));     // biHeight (+2 bottom-up)
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(dib.AsSpan(12, 2)));    // biPlanes
        Assert.Equal(24, BinaryPrimitives.ReadInt16LittleEndian(dib.AsSpan(14, 2)));   // biBitCount
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(16, 4)));    // BI_RGB
        Assert.Equal(24, BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(20, 4)));   // biSizeImage

        // First DIB row = bottom source row (y = 1)
        var rowBottom = 40;
        Assert.Equal(new byte[] { 0, 180, 0 }, dib[rowBottom..(rowBottom + 3)]);
        Assert.Equal(new byte[] { 0, 0, 0 }, dib[(rowBottom + 3)..(rowBottom + 6)]);
        Assert.Equal(new byte[] { 255, 255, 255 }, dib[(rowBottom + 6)..(rowBottom + 9)]);
        Assert.Equal(new byte[] { 0, 0, 0 }, dib[(rowBottom + 9)..(rowBottom + 12)]); // padding

        // Second DIB row = top source row (y = 0)
        var rowTop = 40 + 12;
        Assert.Equal(new byte[] { 200, 10, 20 }, dib[rowTop..(rowTop + 3)]);          // opaque BGR
        Assert.Equal(new byte[] { 255, 255, 255 }, dib[(rowTop + 3)..(rowTop + 6)]);  // transparent -> white
        // 50% red (0,0,255,128) over white: B=(0*128+255*127+127)/255=127, G=127, R=255
        Assert.Equal(new byte[] { 127, 127, 255 }, dib[(rowTop + 6)..(rowTop + 9)]);
        Assert.Equal(new byte[] { 0, 0, 0 }, dib[(rowTop + 9)..(rowTop + 12)]);       // padding
    }

    [Fact]
    public void ClientAssembly_DoesNotReferenceCore()
    {
        var referenced = typeof(BrowserViewModel).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToArray();
        Assert.DoesNotContain("JeekPhoto.Core", referenced);
        Assert.Contains("JeekPhoto.Contracts", referenced);
    }

    [Fact]
    public async Task CopyFilePath_And_VideoGuard_RespectLocalAndRemoteModes()
    {
        AppLocalization.Initialize("zh");
        var photo = new MediaItem { Id = 101, Kind = MediaKind.Photo, Width = 800, Height = 600, Version = 1 };
        var video = new MediaItem { Id = 102, Kind = MediaKind.Video, Width = 1920, Height = 1080, Version = 1 };

        // Local mode
        var localPaths = new Dictionary<long, string>
        {
            [101] = @"D:\Photos\2026\a.jpg",
            [102] = @"D:\Photos\2026\b.mp4",
        };
        using var localBrowser = CreateBrowser(new FakePhotoSource(isLocal: true, localPaths), out var localClipboard);

        Assert.True(localBrowser.CopyFilePath(photo));
        Assert.Equal(@"D:\Photos\2026\a.jpg", localClipboard.LastText);

        Assert.True(localBrowser.CopyFilePath(video));
        Assert.Equal(@"D:\Photos\2026\b.mp4", localClipboard.LastText);

        Assert.False(await localBrowser.CopyImageAsync(video));
        Assert.Null(localClipboard.LastImage);

        // Remote mode
        using var remoteBrowser = CreateBrowser(new FakePhotoSource(isLocal: false, []), out var remoteClipboard);
        Assert.False(remoteBrowser.CopyFilePath(photo));
        Assert.Null(remoteClipboard.LastText);
        Assert.False(await remoteBrowser.CopyImageAsync(video));
        Assert.Null(remoteClipboard.LastImage);
    }

    [Fact]
    public void ViewerViewModel_CopyAvailability_MatchesModeAndKind()
    {
        AppLocalization.Initialize("en");
        var photo = new MediaItem { Id = 1, Kind = MediaKind.Photo, Width = 1000, Height = 800, Version = 1 };
        var video = new MediaItem { Id = 2, Kind = MediaKind.Video, Width = 1920, Height = 1080, Version = 1 };

        using var localBrowser = CreateBrowser(new FakePhotoSource(isLocal: true, new()
        {
            [1] = @"D:\Photos\1.jpg",
            [2] = @"D:\Photos\2.mp4",
        }), out _);
        using (var photoViewer = new ViewerViewModel(localBrowser, new FixedMediaList([photo]), 0))
        {
            Assert.True(photoViewer.IsPhoto);
            Assert.True(photoViewer.CanCopyFilePath);
            Assert.True(photoViewer.CanCopyAny);
        }
        using (var videoViewer = new ViewerViewModel(localBrowser, new FixedMediaList([video]), 0))
        {
            Assert.False(videoViewer.IsPhoto);
            Assert.True(videoViewer.CanCopyFilePath);
            Assert.True(videoViewer.CanCopyAny);
        }

        using var remoteBrowser = CreateBrowser(new FakePhotoSource(isLocal: false, []), out _);
        using (var photoViewer = new ViewerViewModel(remoteBrowser, new FixedMediaList([photo]), 0))
        {
            Assert.True(photoViewer.IsPhoto);
            Assert.False(photoViewer.CanCopyFilePath);
            Assert.True(photoViewer.CanCopyAny);
        }
        using (var videoViewer = new ViewerViewModel(remoteBrowser, new FixedMediaList([video]), 0))
        {
            Assert.False(videoViewer.IsPhoto);
            Assert.False(videoViewer.CanCopyFilePath);
            Assert.False(videoViewer.CanCopyAny);
        }
    }

    [Fact]
    public void GridContextMenu_ShowsCopyActionsAccordingToModeAndKind()
    {
        AppLocalization.Initialize("en");
        var photo = new MediaItem { Id = 11, Kind = MediaKind.Photo, Width = 800, Height = 600, Version = 1 };
        var video = new MediaItem { Id = 12, Kind = MediaKind.Video, Width = 1920, Height = 1080, Version = 1 };

        using var localBrowser = CreateBrowser(new FakePhotoSource(isLocal: true, new()
        {
            [11] = @"D:\Photos\11.jpg",
            [12] = @"D:\Photos\12.mp4",
        }), out _);
        var localPage = new FolderPageViewModel(localBrowser, 0, favoritesOnly: false);

        var localPhotoNames = MenuNames(GridActions.ContextMenuFor(localPage, photo));
        Assert.Contains("GridCopyImageMenuItem", localPhotoNames);
        Assert.Contains("GridCopyFilePathMenuItem", localPhotoNames);

        var localVideoNames = MenuNames(GridActions.ContextMenuFor(localPage, video));
        Assert.DoesNotContain("GridCopyImageMenuItem", localVideoNames);
        Assert.Contains("GridCopyFilePathMenuItem", localVideoNames);

        using var remoteBrowser = CreateBrowser(new FakePhotoSource(isLocal: false, []), out _);
        var remotePage = new FolderPageViewModel(remoteBrowser, 0, favoritesOnly: false);

        var remotePhotoNames = MenuNames(GridActions.ContextMenuFor(remotePage, photo));
        Assert.Contains("GridCopyImageMenuItem", remotePhotoNames);
        Assert.DoesNotContain("GridCopyFilePathMenuItem", remotePhotoNames);

        var remoteVideoNames = MenuNames(GridActions.ContextMenuFor(remotePage, video));
        Assert.DoesNotContain("GridCopyImageMenuItem", remoteVideoNames);
        Assert.DoesNotContain("GridCopyFilePathMenuItem", remoteVideoNames);
    }

    [Fact]
    public void BrowseCopyShortcut_ResolvesSelectedOrFocusedTarget()
    {
        var p1 = new MediaItem { Id = 1, Kind = MediaKind.Photo, Width = 100, Height = 80, Version = 1 };
        var p2 = new MediaItem { Id = 2, Kind = MediaKind.Photo, Width = 100, Height = 80, Version = 1 };
        var v3 = new MediaItem { Id = 3, Kind = MediaKind.Video, Width = 1920, Height = 1080, Version = 1 };
        var list = new FixedMediaList([p1, p2, v3]);
        IReadOnlyList<MediaSection> sections =
        [
            new MediaSection("Day 1", list, 0, 2),
            new MediaSection("Day 2", list, 2, 1),
        ];

        // No selection: uses focused cursor item.
        Assert.Equal(p2, GridActions.ResolveCopyTarget(sections, cursor: (0, 1), selection: null));
        Assert.Equal(v3, GridActions.ResolveCopyTarget(sections, cursor: (1, 0), selection: new HashSet<long>()));
        Assert.Null(GridActions.ResolveCopyTarget(sections, cursor: null, selection: null));

        // Selection active and cursor is inside selection: prefers cursor item.
        Assert.Equal(p2, GridActions.ResolveCopyTarget(sections, cursor: (0, 1), selection: new HashSet<long> { 1, 2 }));

        // Selection active and cursor is outside selection (or null): picks first selected item in section order.
        Assert.Equal(p2, GridActions.ResolveCopyTarget(sections, cursor: (0, 0), selection: new HashSet<long> { 2, 3 }));
        Assert.Equal(v3, GridActions.ResolveCopyTarget(sections, cursor: null, selection: new HashSet<long> { 3 }));
    }

    [Fact]
    public void BrowseCopyShortcut_RespectsFocusPopupAndModeGuards()
    {
        Assert.Equal(
            BrowseCopyAction.CopyImage,
            GridActions.DecideBrowseCopyShortcut(Key.C, KeyModifiers.Control, isBrowsing: true, isTextInputFocused: false, hasOpenPopupOrDialog: false, focusedInCardGrid: false, hasSelection: false));
        Assert.Equal(
            BrowseCopyAction.CopyFilePath,
            GridActions.DecideBrowseCopyShortcut(Key.C, KeyModifiers.Control | KeyModifiers.Shift, isBrowsing: true, isTextInputFocused: false, hasOpenPopupOrDialog: false, focusedInCardGrid: false, hasSelection: false));

        // TextBox / search input focused: must not intercept text copy.
        Assert.Equal(
            BrowseCopyAction.None,
            GridActions.DecideBrowseCopyShortcut(Key.C, KeyModifiers.Control, isBrowsing: true, isTextInputFocused: true, hasOpenPopupOrDialog: false, focusedInCardGrid: false, hasSelection: true));
        Assert.Equal(
            BrowseCopyAction.None,
            GridActions.DecideBrowseCopyShortcut(Key.C, KeyModifiers.Control | KeyModifiers.Shift, isBrowsing: true, isTextInputFocused: true, hasOpenPopupOrDialog: false, focusedInCardGrid: false, hasSelection: true));

        // Open popup / menu / dialog: must not intercept.
        Assert.Equal(
            BrowseCopyAction.None,
            GridActions.DecideBrowseCopyShortcut(Key.C, KeyModifiers.Control, isBrowsing: true, isTextInputFocused: false, hasOpenPopupOrDialog: true, focusedInCardGrid: false, hasSelection: false));

        // Viewer open: browse shortcut stays idle (ViewerView handles its own Ctrl+C / Ctrl+Shift+C).
        Assert.Equal(
            BrowseCopyAction.None,
            GridActions.DecideBrowseCopyShortcut(Key.C, KeyModifiers.Control, isBrowsing: false, isTextInputFocused: false, hasOpenPopupOrDialog: false, focusedInCardGrid: false, hasSelection: false));

        // CardGrid focused without media selection: do not copy unrelated photo; allowed when media selection exists.
        Assert.Equal(
            BrowseCopyAction.None,
            GridActions.DecideBrowseCopyShortcut(Key.C, KeyModifiers.Control, isBrowsing: true, isTextInputFocused: false, hasOpenPopupOrDialog: false, focusedInCardGrid: true, hasSelection: false));
        Assert.Equal(
            BrowseCopyAction.CopyImage,
            GridActions.DecideBrowseCopyShortcut(Key.C, KeyModifiers.Control, isBrowsing: true, isTextInputFocused: false, hasOpenPopupOrDialog: false, focusedInCardGrid: true, hasSelection: true));
    }

    [Fact]
    public async Task BrowseCopyShortcut_ExecutesImageAndPathWithVideoAndRemoteGuards()
    {
        AppLocalization.Initialize("en");
        var photo = new MediaItem { Id = 21, Kind = MediaKind.Photo, Width = 4, Height = 3, Version = 1 };
        var video = new MediaItem { Id = 22, Kind = MediaKind.Video, Width = 1920, Height = 1080, Version = 1 };
        var pngBytes = EncodeTestPng(4, 3);

        // Local mode: photo Ctrl+C writes PNG + DIB; photo/video Ctrl+Shift+C writes path; video Ctrl+C is a no-op.
        var localPaths = new Dictionary<long, string>
        {
            [21] = @"D:\Photos\21.png",
            [22] = @"D:\Photos\22.mp4",
        };
        var images = new Dictionary<long, byte[]> { [21] = pngBytes };
        using var localBrowser = CreateBrowser(new FakePhotoSource(isLocal: true, localPaths, images), out var localClipboard);

        Assert.True(await GridActions.ExecuteBrowseCopyAsync(localBrowser, photo, BrowseCopyAction.CopyImage));
        Assert.NotNull(localClipboard.LastImage);
        Assert.Equal((4, 3), (localClipboard.LastImage!.Width, localClipboard.LastImage.Height));
        Assert.True(localClipboard.LastImage.PngBytes.Length > 0);
        Assert.True(localClipboard.LastImage.DibBytes.Length > 40);

        Assert.True(await GridActions.ExecuteBrowseCopyAsync(localBrowser, photo, BrowseCopyAction.CopyFilePath));
        Assert.Equal(@"D:\Photos\21.png", localClipboard.LastText);

        Assert.True(await GridActions.ExecuteBrowseCopyAsync(localBrowser, video, BrowseCopyAction.CopyFilePath));
        Assert.Equal(@"D:\Photos\22.mp4", localClipboard.LastText);

        var imageBeforeVideo = localClipboard.LastImage;
        Assert.False(await GridActions.ExecuteBrowseCopyAsync(localBrowser, video, BrowseCopyAction.CopyImage));
        Assert.Same(imageBeforeVideo, localClipboard.LastImage);

        // Remote mode: photo Ctrl+C still writes image; Ctrl+Shift+C does not write an invalid path.
        using var remoteBrowser = CreateBrowser(new FakePhotoSource(isLocal: false, [], images), out var remoteClipboard);
        Assert.True(await GridActions.ExecuteBrowseCopyAsync(remoteBrowser, photo, BrowseCopyAction.CopyImage));
        Assert.NotNull(remoteClipboard.LastImage);

        Assert.False(await GridActions.ExecuteBrowseCopyAsync(remoteBrowser, photo, BrowseCopyAction.CopyFilePath));
        Assert.Null(remoteClipboard.LastText);

        Assert.False(await GridActions.ExecuteBrowseCopyAsync(remoteBrowser, video, BrowseCopyAction.CopyImage));
        Assert.False(await GridActions.ExecuteBrowseCopyAsync(remoteBrowser, video, BrowseCopyAction.CopyFilePath));
        Assert.Null(remoteClipboard.LastText);
    }

    private static byte[] EncodeTestPng(int width, int height)
    {
        using var bmp = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        bmp.Erase(new SKColor(40, 120, 220, 255));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static List<string> MenuNames(ContextMenu menu) =>
        (menu.ItemsSource as System.Collections.IEnumerable ?? Array.Empty<object>())
            .OfType<MenuItem>()
            .Select(m => m.Name ?? "")
            .ToList();

    private static BrowserViewModel CreateBrowser(IPhotoSource source, out FakeClipboard clipboard)
    {
        var settingsPath = Path.Combine(Path.GetTempPath(), $"JeekPhotoClipTest_{Guid.NewGuid():N}", "browser.json");
        var session = new BrowserSession(source, settingsPath);
        var browser = new BrowserViewModel(session);
        clipboard = new FakeClipboard();
        browser.Clipboard = clipboard;
        browser.ImageEncoder = (bytes, turn) =>
        {
            using var bmp = SKBitmap.Decode(bytes);
            var bgra = bmp.Bytes;
            var orientation = ExifOrientation.CombineWithClockwiseTurn(ExifOrientation.Read(bytes), turn);
            var (upright, w, h) = ClipboardImageEncoder.ApplyOrientation(bgra, bmp.Width, bmp.Height, orientation);
            var dib = ClipboardImageEncoder.EncodeDib24(upright, w, h);
            return new ClipboardImageData(bytes, dib, w, h);
        };
        return browser;
    }

    private sealed class FakeClipboard : IClipboardService
    {
        public string? LastText { get; private set; }
        public ClipboardImageData? LastImage { get; private set; }

        public void SetText(string text) => LastText = text;
        public void SetImage(ClipboardImageData image) => LastImage = image;
    }

    private sealed class FakePhotoSource(bool isLocal, Dictionary<long, string> localPaths, Dictionary<long, byte[]>? images = null) : IPhotoSource
    {
        public string Name => "TestServer";
        public bool IsLocal => isLocal;
        public ConnectionStatus Status => ConnectionStatus.Connected;
        public event Action? StatusChanged { add { } remove { } }
        public void Reconnect() { }

        public Task<FolderDetail?> GetFolderAsync(long id, bool favorites, CancellationToken cancellationToken = default) => Task.FromResult<FolderDetail?>(null);
        public Task<IReadOnlyList<FolderOption>> GetAllFoldersAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<FolderOption>>([]);
        public Task<IReadOnlyList<MediaItem>?> GetFolderMediaAsync(long id, bool recursive, bool favorites, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MediaItem>?>([]);
        public Task<IReadOnlyList<DayBucket>> GetDaysAsync(bool favorites, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<DayBucket>>([]);
        public Task<IReadOnlyList<MediaItem>> GetMonthMediaAsync(string month, bool favorites, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MediaItem>>([]);
        public Task<PhonePhotoSourcesResponse> GetPhonePhotoSourcesAsync(CancellationToken cancellationToken = default) => Task.FromResult(new PhonePhotoSourcesResponse([], false));
        public Task<PhonePhotoDaysResponse?> GetPhonePhotoDaysAsync(string deviceId, SyncCategory category, CancellationToken cancellationToken = default) => Task.FromResult<PhonePhotoDaysResponse?>(null);
        public Task<IReadOnlyList<MediaItem>> GetPhonePhotoMonthMediaAsync(string deviceId, SyncCategory category, string month, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MediaItem>>([]);
        public Task RefreshPhonePhotosAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ServerStatus?> GetStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult<ServerStatus?>(null);
        public Task<ImportFoldersResponse> GetImportFoldersAsync(string year, string? prefix = null, CancellationToken cancellationToken = default) => Task.FromResult(new ImportFoldersResponse(year, []));
        public Task<OrganizePhonePhotosResponse?> OrganizePhonePhotosAsync(IReadOnlyList<long> ids, string? year = null, string? folderName = null, CancellationToken cancellationToken = default) => Task.FromResult<OrganizePhonePhotosResponse?>(null);
        public Task<MediaDetail?> GetMediaDetailAsync(long id, CancellationToken cancellationToken = default) => Task.FromResult<MediaDetail?>(null);
        public Task<IReadOnlyList<MediaItem>> LookupMediaAsync(IReadOnlyList<long> ids, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MediaItem>>([]);
        public Task<SearchResult> SearchAsync(string query, CancellationToken cancellationToken = default) => Task.FromResult(new SearchResult([], [], 0));
        public Task<PeopleOverview> GetPeopleAsync(CancellationToken cancellationToken = default) => Task.FromResult(new PeopleOverview(false, 0, false, [], []));
        public Task<IReadOnlyList<MediaItem>?> GetPersonMediaAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MediaItem>?>([]);
        public Task<IReadOnlyList<MediaItem>?> GetGroupMediaAsync(long id, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MediaItem>?>([]);
        public Task<PersonSummary?> NameGroupAsync(long id, string name) => Task.FromResult<PersonSummary?>(null);
        public Task<PersonSummary?> RenamePersonAsync(string id, string name) => Task.FromResult<PersonSummary?>(null);
        public Task<PersonSummary?> RemoveFromPersonAsync(string id, IReadOnlyList<long> mediaIds) => Task.FromResult<PersonSummary?>(null);
        public Task<bool> ForgetPersonAsync(string id) => Task.FromResult(false);
        public Task<MediaItem?> RotateAsync(long id, int clockwiseDegrees) => Task.FromResult<MediaItem?>(null);
        public Task<MediaItem?> SetFavoriteAsync(long id, bool favorite) => Task.FromResult<MediaItem?>(null);
        public Task<RenameMediaResponse?> RenameMediaAsync(long id, string newName) => Task.FromResult<RenameMediaResponse?>(null);
        public Task<MoveMediaResponse?> MoveMediaAsync(IReadOnlyList<long> ids, long? targetFolderId, string? targetRelativePath) => Task.FromResult<MoveMediaResponse?>(null);
        public Task<DeleteMediaResponse> DeleteMediaAsync(IReadOnlyList<long> ids) => Task.FromResult(new DeleteMediaResponse([]));
        public Task<FolderSummary?> RenameFolderAsync(long id, string newName) => Task.FromResult<FolderSummary?>(null);
        public Task<FolderSummary?> MoveFolderAsync(long id, long? targetParentFolderId, string? targetParentPath) => Task.FromResult<FolderSummary?>(null);
        public Task<DeleteFolderResponse?> DeleteFolderAsync(long id) => Task.FromResult<DeleteFolderResponse?>(null);
        public Task<Stream?> OpenImageAsync(ImageRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream?>(images is not null && images.TryGetValue(request.Id, out var bytes) ? new MemoryStream(bytes, writable: false) : null);
        public Task<VideoSource?> GetVideoAsync(MediaItem item, CancellationToken cancellationToken = default) => Task.FromResult<VideoSource?>(null);
        public string? LocalPath(long id) => localPaths.TryGetValue(id, out var path) ? path : null;
        public void Dispose() { }
    }
}
