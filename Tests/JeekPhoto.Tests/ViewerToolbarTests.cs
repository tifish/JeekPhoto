using Avalonia;
using Avalonia.Input;
using Avalonia.Rendering;
using JeekPhoto.Client;
using JeekPhoto.Client.Controls;
using JeekPhoto.Client.Models;
using JeekPhoto.Client.ViewModels;
using JeekPhoto.Core;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Media;

namespace JeekPhoto.Tests;

public sealed class ViewerToolbarTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "JeekPhotoTests", "ViewerToolbar_" + Guid.NewGuid().ToString("N"));

    public ViewerToolbarTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
                Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void BrowserSettings_DefaultToolbarVisible_IsTrue_AndBackwardCompatible()
    {
        var path = Path.Combine(_dir, "LegacyBrowser.json");
        File.WriteAllText(path, """{"CellSize":200,"LastTab":"Timeline"}""");

        using var session = new BrowserSession(new StubPhotoSource(), path);
        Assert.True(session.Settings.ViewerToolbarVisible);
        Assert.Equal(200, session.Settings.CellSize);
        Assert.Equal("Timeline", session.Settings.LastTab);
    }

    [Fact]
    public void ViewerViewModel_ToggleToolbar_PersistsAcrossReopenAndSessionRestart()
    {
        var settingsPath = Path.Combine(_dir, "Browser.json");
        var photo = CreatePhoto(1);

        // First run: starts visible (default), toggle hides and saves to Browser.json.
        using (var session = new BrowserSession(new StubPhotoSource(), settingsPath))
        using (var browser = new BrowserViewModel(session))
        {
            browser.OpenViewer(new FixedMediaList([photo]), 0);
            Assert.NotNull(browser.Viewer);
            Assert.True(browser.Viewer!.ToolbarVisible);

            browser.Viewer.ToggleToolbarCommand.Execute(null);
            Assert.False(browser.Viewer.ToolbarVisible);
            Assert.False(session.Settings.ViewerToolbarVisible);

            // Re-entering viewer within the same run preserves hidden state.
            browser.CloseViewer();
            browser.OpenViewer(new FixedMediaList([photo]), 0);
            Assert.False(browser.Viewer!.ToolbarVisible);
        }

        // Simulated restart (new BrowserSession reading the same Browser.json, matching JeekPhoto & JeekPhotoViewer).
        using (var restartedSession = new BrowserSession(new StubPhotoSource(), settingsPath))
        using (var restartedBrowser = new BrowserViewModel(restartedSession))
        {
            Assert.False(restartedSession.Settings.ViewerToolbarVisible);
            restartedBrowser.OpenViewer(new FixedMediaList([photo]), 0);
            Assert.False(restartedBrowser.Viewer!.ToolbarVisible);

            restartedBrowser.Viewer.ToggleToolbarCommand.Execute(null);
            Assert.True(restartedBrowser.Viewer.ToolbarVisible);
            Assert.True(restartedSession.Settings.ViewerToolbarVisible);
        }

        // Next restart restores visible=true.
        using (var thirdSession = new BrowserSession(new StubPhotoSource(), settingsPath))
        {
            Assert.True(thirdSession.Settings.ViewerToolbarVisible);
        }
    }

    [Fact]
    public void ChromeLayout_SdrPhoto_TogglesToolbarAndShowsFloatingBackWhenHidden()
    {
        var shown = ViewerChromeLayout.Compute(
            preferredToolbarVisible: true,
            playingVideo: false,
            hdrActive: false,
            canPrevious: true,
            canNext: true);
        Assert.True(shown.ShowToolbar);
        Assert.False(shown.ShowStageBackButton);
        Assert.False(shown.ShowHdrBackPopup);
        Assert.True(shown.ShowPreviousSideButton);
        Assert.True(shown.ShowNextSideButton);
        Assert.False(shown.ShowToolbarNavButtons);

        var hidden = ViewerChromeLayout.Compute(
            preferredToolbarVisible: false,
            playingVideo: false,
            hdrActive: false,
            canPrevious: true,
            canNext: false);
        Assert.False(hidden.ShowToolbar);
        Assert.True(hidden.ShowStageBackButton);
        Assert.False(hidden.ShowHdrBackPopup);
        Assert.True(hidden.ShowPreviousSideButton);
        Assert.False(hidden.ShowNextSideButton);
        Assert.False(hidden.ShowToolbarNavButtons);
    }

    [Fact]
    public void ChromeLayout_HdrPhoto_UsesPopupBackWhenHidden_AndToolbarNavWhenShown()
    {
        var shown = ViewerChromeLayout.Compute(
            preferredToolbarVisible: true,
            playingVideo: false,
            hdrActive: true,
            canPrevious: true,
            canNext: true);
        Assert.True(shown.ShowToolbar);
        Assert.False(shown.ShowStageBackButton);
        Assert.False(shown.ShowHdrBackPopup);
        Assert.False(shown.ShowPreviousSideButton);
        Assert.False(shown.ShowNextSideButton);
        Assert.True(shown.ShowToolbarNavButtons);

        var hidden = ViewerChromeLayout.Compute(
            preferredToolbarVisible: false,
            playingVideo: false,
            hdrActive: true,
            canPrevious: true,
            canNext: true);
        Assert.False(hidden.ShowToolbar);
        Assert.False(hidden.ShowStageBackButton);
        Assert.True(hidden.ShowHdrBackPopup);
        Assert.False(hidden.ShowPreviousSideButton);
        Assert.False(hidden.ShowNextSideButton);
        Assert.False(hidden.ShowToolbarNavButtons);
    }

    [Fact]
    public void ChromeLayout_PlayingVideo_KeepsToolbarDockedOverNativeSurface()
    {
        var layout = ViewerChromeLayout.Compute(
            preferredToolbarVisible: false,
            playingVideo: true,
            hdrActive: false,
            canPrevious: true,
            canNext: false);
        Assert.True(layout.ShowToolbar);
        Assert.False(layout.ShowStageBackButton);
        Assert.False(layout.ShowHdrBackPopup);
        Assert.False(layout.ShowPreviousSideButton);
        Assert.False(layout.ShowNextSideButton);
        Assert.True(layout.ShowToolbarNavButtons);
    }

    [Fact]
    public void ClickGestureTracker_CleanClickAndMicroJitter_SchedulesSingleClick()
    {
        var tracker = new ImageClickGestureTracker();
        var bounds = new Rect(0, 0, 800, 600);

        Assert.Equal(ImageClickAction.None, tracker.OnLeftPressed(new Point(200, 200), clickCount: 1));
        Assert.False(tracker.OnPointerMoved(new Point(203, 202))); // distance ~3.6 <= 5
        Assert.True(tracker.OnLeftReleased(new Point(203, 202), bounds));
        Assert.True(tracker.HasPendingSingleClick);
        Assert.True(tracker.OnSingleClickTimerElapsed());
        Assert.False(tracker.HasPendingSingleClick);
        Assert.False(tracker.OnSingleClickTimerElapsed());
    }

    [Fact]
    public void ClickGestureTracker_DragOrReturnToOrigin_DoesNotTriggerSingleClick()
    {
        var tracker = new ImageClickGestureTracker();
        var bounds = new Rect(0, 0, 800, 600);

        // Simple drag
        tracker.OnLeftPressed(new Point(200, 200), clickCount: 1);
        Assert.True(tracker.OnPointerMoved(new Point(220, 200)));
        Assert.False(tracker.OnLeftReleased(new Point(220, 200), bounds));
        Assert.False(tracker.HasPendingSingleClick);

        // Drag out and return to press origin
        tracker.OnLeftPressed(new Point(200, 200), clickCount: 1);
        Assert.True(tracker.OnPointerMoved(new Point(240, 240)));
        Assert.True(tracker.OnPointerMoved(new Point(200, 200)));
        Assert.False(tracker.OnLeftReleased(new Point(200, 200), bounds));
        Assert.False(tracker.HasPendingSingleClick);

        // Release outside control bounds
        tracker.OnLeftPressed(new Point(2, 2), clickCount: 1);
        Assert.False(tracker.OnLeftReleased(new Point(-1, 2), bounds));
        Assert.False(tracker.HasPendingSingleClick);
    }

    [Fact]
    public void ClickGestureTracker_DoubleClick_CancelsPendingSingleClickAndTriggersZoom()
    {
        var tracker = new ImageClickGestureTracker();
        var bounds = new Rect(0, 0, 800, 600);
        var pos = new Point(300, 250);

        // First click completes and arms the pending single-click timer.
        Assert.Equal(ImageClickAction.None, tracker.OnLeftPressed(pos, clickCount: 1));
        Assert.True(tracker.OnLeftReleased(pos, bounds));
        Assert.True(tracker.HasPendingSingleClick);

        // Second click arrives before timer elapses: cancels pending single click and triggers double-click.
        Assert.Equal(ImageClickAction.DoubleClick, tracker.OnLeftPressed(pos, clickCount: 2));
        Assert.False(tracker.HasPendingSingleClick);
        Assert.False(tracker.OnSingleClickTimerElapsed());

        // Second release must not schedule a single click.
        Assert.False(tracker.OnLeftReleased(pos, bounds));
        Assert.False(tracker.HasPendingSingleClick);
    }

    [Fact]
    public void ClickGestureTracker_Cancel_ClearsPendingSingleClick()
    {
        var tracker = new ImageClickGestureTracker();
        var bounds = new Rect(0, 0, 800, 600);
        var pos = new Point(150, 150);

        tracker.OnLeftPressed(pos, clickCount: 1);
        Assert.True(tracker.OnLeftReleased(pos, bounds));
        Assert.True(tracker.HasPendingSingleClick);

        tracker.Cancel();
        Assert.False(tracker.HasPendingSingleClick);
        Assert.False(tracker.OnSingleClickTimerElapsed());
    }

    [Fact]
    public void ClickGestureTracker_CancelActivePress_PreservesPendingSingleClick_AndAbortsInFlightPress()
    {
        var tracker = new ImageClickGestureTracker();
        var bounds = new Rect(0, 0, 800, 600);
        var pos = new Point(250, 200);

        // Capture lost during normal release teardown must keep pending single click intact.
        Assert.Equal(ImageClickAction.None, tracker.OnLeftPressed(pos, clickCount: 1));
        Assert.True(tracker.OnLeftReleased(pos, bounds));
        tracker.CancelActivePress();
        Assert.True(tracker.HasPendingSingleClick);
        Assert.True(tracker.OnSingleClickTimerElapsed());

        // Unexpected capture lost before release must abort the active press.
        Assert.Equal(ImageClickAction.None, tracker.OnLeftPressed(pos, clickCount: 1));
        tracker.CancelActivePress();
        Assert.False(tracker.OnLeftReleased(pos, bounds));
        Assert.False(tracker.HasPendingSingleClick);
    }

    [Fact]
    public void ZoomImage_LeftSingleClick_SurvivesCaptureRelease_AndRaisesSingleClicked()
    {
        var zoom = CreateSizedZoomImage();
        var singleClicks = 0;
        zoom.SingleClicked += () => singleClicks++;

        var captured = false;
        var captureLostCount = 0;
        void Capture() => captured = true;
        void ReleaseCapture()
        {
            if (!captured)
                return;
            captured = false;
            captureLostCount++;
            zoom.HandlePointerCaptureLost();
        }

        var pos = new Point(400, 300);

        Assert.False(zoom.HandlePointerPressed(pos, isLeftButtonPressed: true, clickCount: 1, Capture, ReleaseCapture));
        Assert.True(captured);

        // HandlePointerReleased releases capture, which synchronously invokes HandlePointerCaptureLost.
        zoom.HandlePointerReleased(pos, MouseButton.Left, ReleaseCapture);
        Assert.False(captured);
        Assert.Equal(1, captureLostCount);
        Assert.True(zoom.HasPendingSingleClick);

        zoom.FlushSingleClickForTest();
        Assert.Equal(1, singleClicks);
        Assert.False(zoom.HasPendingSingleClick);
    }

    [Fact]
    public void ZoomImage_DoubleClickDragRightClickAndMidPressCaptureLoss_DoNotRaiseSingleClicked()
    {
        var zoom = CreateSizedZoomImage();
        var singleClicks = 0;
        zoom.SingleClicked += () => singleClicks++;

        var captured = false;
        void Capture() => captured = true;
        void ReleaseCapture()
        {
            if (!captured)
                return;
            captured = false;
            zoom.HandlePointerCaptureLost();
        }

        var pos = new Point(400, 300);

        // 1. Double-click within the pending window cancels single click and toggles zoom.
        zoom.HandlePointerPressed(pos, isLeftButtonPressed: true, clickCount: 1, Capture, ReleaseCapture);
        zoom.HandlePointerReleased(pos, MouseButton.Left, ReleaseCapture);
        Assert.True(zoom.HasPendingSingleClick);

        Assert.True(zoom.HandlePointerPressed(pos, isLeftButtonPressed: true, clickCount: 2, Capture, ReleaseCapture));
        zoom.HandlePointerReleased(pos, MouseButton.Left, ReleaseCapture);
        Assert.False(zoom.HasPendingSingleClick);
        Assert.True(zoom.IsZoomed);
        zoom.FlushSingleClickForTest();
        Assert.Equal(0, singleClicks);

        // 2. Drag (> 5 DIP) pans when zoomed and does not trigger single click.
        var dragEnd = new Point(460, 330);
        zoom.HandlePointerPressed(pos, isLeftButtonPressed: true, clickCount: 1, Capture, ReleaseCapture);
        zoom.HandlePointerMoved(dragEnd);
        zoom.HandlePointerReleased(dragEnd, MouseButton.Left, ReleaseCapture);
        Assert.False(zoom.HasPendingSingleClick);
        Assert.NotEqual(default, zoom.PanOffset);
        zoom.FlushSingleClickForTest();
        Assert.Equal(0, singleClicks);

        // 3. Unexpected capture loss before release aborts the press.
        zoom.HandlePointerPressed(pos, isLeftButtonPressed: true, clickCount: 1, Capture, ReleaseCapture);
        Assert.True(captured);
        ReleaseCapture(); // unexpected capture loss mid-press
        zoom.HandlePointerReleased(pos, MouseButton.Left, ReleaseCapture);
        Assert.False(zoom.HasPendingSingleClick);
        zoom.FlushSingleClickForTest();
        Assert.Equal(0, singleClicks);

        // 4. Right button press cancels any pending single click.
        zoom.HandlePointerPressed(pos, isLeftButtonPressed: true, clickCount: 1, Capture, ReleaseCapture);
        zoom.HandlePointerReleased(pos, MouseButton.Left, ReleaseCapture);
        Assert.True(zoom.HasPendingSingleClick);

        zoom.HandlePointerPressed(pos, isLeftButtonPressed: false, clickCount: 1, Capture, ReleaseCapture);
        Assert.False(zoom.HasPendingSingleClick);
        zoom.FlushSingleClickForTest();
        Assert.Equal(0, singleClicks);
    }

    [Fact]
    public void ZoomImage_HitTest_CoversEntireBoundsIncludingSuppressDraw()
    {
        var zoom = CreateSizedZoomImage();
        zoom.SuppressDraw = true;
        var hitTest = (ICustomHitTest)zoom;

        Assert.True(hitTest.HitTest(new Point(0, 0)));
        Assert.True(hitTest.HitTest(new Point(400, 300)));
        Assert.True(hitTest.HitTest(new Point(799, 599)));
        Assert.False(hitTest.HitTest(new Point(-1, 300)));
        Assert.False(hitTest.HitTest(new Point(801, 300)));
    }

    private static ZoomImage CreateSizedZoomImage()
    {
        var zoom = new ZoomImage
        {
            Width = 800,
            Height = 600,
            ContentSize = new Size(4000, 3000),
        };
        zoom.Measure(new Size(800, 600));
        zoom.Arrange(new Rect(0, 0, 800, 600));
        zoom.Fit();
        return zoom;
    }

    [Fact]
    public void SpaceKeyPolicy_ResolvesPhotoVideoFocusAndPopupConflicts()
    {
        // Photo with neutral focus -> toggles toolbar.
        Assert.Equal(ViewerSpaceAction.ToggleToolbar, ViewerSpaceKeyPolicy.Decide(
            modifiers: KeyModifiers.None,
            hasOpenPopupOrDialog: false,
            isTextInputFocused: false,
            isInteractiveControlFocused: false,
            isVideo: false,
            showPlayButton: false,
            playing: false));

        // Modifiers do not toggle toolbar.
        Assert.Equal(ViewerSpaceAction.Ignore, ViewerSpaceKeyPolicy.Decide(
            KeyModifiers.Alt, false, false, false, false, false, false));
        Assert.Equal(ViewerSpaceAction.Ignore, ViewerSpaceKeyPolicy.Decide(
            KeyModifiers.Control, false, false, false, false, false, false));

        // Focused interactive control (Button, Slider, ComboBox, etc.) or TextBox is not hijacked.
        Assert.Equal(ViewerSpaceAction.Ignore, ViewerSpaceKeyPolicy.Decide(
            KeyModifiers.None, false, false, isInteractiveControlFocused: true, false, false, false));
        Assert.Equal(ViewerSpaceAction.Ignore, ViewerSpaceKeyPolicy.Decide(
            KeyModifiers.None, false, isTextInputFocused: true, false, false, false, false));

        // Open flyout / modal dialog suppresses Space.
        Assert.Equal(ViewerSpaceAction.Ignore, ViewerSpaceKeyPolicy.Decide(
            KeyModifiers.None, hasOpenPopupOrDialog: true, false, false, false, false, false));
        Assert.Equal(ViewerSpaceAction.Ignore, ViewerSpaceKeyPolicy.Decide(
            KeyModifiers.None, hasOpenPopupOrDialog: true, false, false, isVideo: true, showPlayButton: true, playing: false));

        // Video playback keeps Play / TogglePause priority and never toggles toolbar.
        Assert.Equal(ViewerSpaceAction.PlayVideo, ViewerSpaceKeyPolicy.Decide(
            KeyModifiers.None, false, false, false, isVideo: true, showPlayButton: true, playing: false));
        Assert.Equal(ViewerSpaceAction.ToggleVideoPause, ViewerSpaceKeyPolicy.Decide(
            KeyModifiers.None, false, false, false, isVideo: true, showPlayButton: false, playing: true));
        Assert.Equal(ViewerSpaceAction.Ignore, ViewerSpaceKeyPolicy.Decide(
            KeyModifiers.None, false, false, false, isVideo: true, showPlayButton: false, playing: false));
    }

    private static MediaItem CreatePhoto(long id) => new()
    {
        Id = id,
        Kind = MediaKind.Photo,
        Width = 4000,
        Height = 3000,
        TakenAt = "2026-08-08T10:11:12",
        Version = 1,
        Favorite = false,
        Hdr = false,
        ImageRev = 0,
    };

    private sealed class StubPhotoSource : IPhotoSource
    {
        public string Name => "Stub";
        public bool IsLocal => true;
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
        public Task<Stream?> OpenImageAsync(ImageRequest request, CancellationToken cancellationToken = default) => Task.FromResult<Stream?>(null);
        public Task<VideoSource?> GetVideoAsync(MediaItem item, CancellationToken cancellationToken = default) => Task.FromResult<VideoSource?>(null);
        public string? LocalPath(long id) => null;
        public void Dispose() { }
    }
}
