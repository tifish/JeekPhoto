using System.Linq;
using System.Text.Json.Nodes;

namespace JeekPhoto.Services;

/// <summary>
/// Tool schemas of the Debug MCP surface. Linked into the JeekPhotoMcp adapter so it can list
/// the tools while the app is not running. A tool missing here is invisible to clients.
/// </summary>
public static class DebugMcpContract
{
    public static JsonArray BuildToolList() => new(
        Tool("describe", "Overview of the running app: instance, windows, server paths and log file. Start here.", new()),
        Tool("visual_tree", "Dump the visual tree below a window or named control.",
            new()
            {
                ["path"] = Prop("string", "Root window name or 'MainWindow.#ControlName' (default MainWindow)."),
                ["max_depth"] = Prop("integer", "Maximum depth (default 12)."),
                ["include_fonts"] = Prop("boolean", "Include font families used by the shaped text runs of visible TextBlocks."),
            }),
        Tool("screenshot", "Render a window to PNG (the main window unless a path to another window is given).",
            new() { ["path"] = Prop("string", "Window path (default MainWindow).") }),
        Tool("show_main_window", "Open (or activate) the management window.", new()),
        Tool("show_settings_window", "Open (or activate) the management window on the unified Settings tab (Device Pairing, Root Folder, Phone Sync Folders, Network & System).",
            new()
            {
                ["expandConnectPc"] = Prop("boolean", "Optional: expand the inline Connect Another PC pairing input."),
            }),
        Tool("show_sync_window", "Open (or activate) the management window directly on the unified Sync tab (Active Syncs, PC-to-PC Sync, Phone Sync).",
            new()
            {
                ["section"] = Prop("string", "Optional: 'activity', 'pc'/'mesh', or 'phone'/'phone_sync'."),
                ["expandConnectPc"] = Prop("boolean", "Optional: expand the inline Connect Another PC pairing input."),
            }),
        Tool("sync_probe",
            "Inspect or test the unified Sync UI across Browser left-rail Sync button, MainWindow Sync tab, Status tab, and Tray tooltip (Debug only).",
            new()
            {
                ["action"] = Prop("string", "status (default), click_browser_sync, simulate_active, or clear_simulated."),
                ["preset"] = Prop("string", "For simulate_active: mixed (default), phone_download, phone_upload, mesh_upload, mesh_download."),
                ["durationSeconds"] = Prop("integer", "Auto-expiry duration in seconds for simulate_active (default 30, max 120)."),
            }),
        Tool("show_mobile_download_window", "Open (or activate) the PC-hosted companion Android QR download dialog (serves directly from this PC's server and auto-syncs the latest Android APK).", new()),
        Tool("get_mobile_download",
            "Return PC-hosted Android APK download URLs (/download and optional temporary /d/{token}), serverEnabled state, localPackage metadata, and QR PNG. Pass sync=true to sync latest APK from CNB/GitHub before returning.",
            new() { ["sync"] = Prop("boolean", "Sync the latest Android APK from CNB/GitHub into the PC's Android directory before returning."), ["probe"] = Prop("boolean", "Alias for sync for compatibility.") }),
        Tool("set_server_enabled",
            "Enable or manually disable this PC's HTTPS network service port (defaults to true; local photo browsing continues when disabled).",
            new() { ["enabled"] = Prop("boolean", "True to enable and start listening; false to stop the network service port.") }, ["enabled"]),
        Tool("show_about_window", "Open (or activate) the About & Update dialog and return current version, dev build timestamp, and tray tooltip text.", new()),
        Tool("check_update",
            "Check CNB + GitHub fixed latest channel for desktop updates and independently sync the PC's local Android companion APK even when the desktop check fails.",
            new() { ["manual"] = Prop("boolean", "Allow checking even on dev builds (default true).") }),
        Tool("update_ui_probe",
            "Inspect or trigger the tray update menu item, management window Software Update card, auto-download toggle, and idle gate state.",
            new()
            {
                ["action"] = Prop("string", "status (default), click_tray_update, check_only, or set_auto_download."),
                ["enabled"] = Prop("boolean", "For set_auto_download: true or false."),
            }),
        Tool("show_pairing_window", "Open the management window and the pairing QR code window.", new()),
        Tool("show_browser",
            "Open (or activate) the photo browser window over this computer's library, read in process. Drive it with viewer_probe and send_keys; " +
            "capture it with Tools\\WindowShot.ps1 (the screenshot tool garbles its drawn grids). With remote=true, opens a second browser that goes " +
            "through this server's HTTPS API like another computer (visual root RemoteBrowser).",
            new() { ["remote"] = Prop("boolean", "Browse over HTTPS (loopback, pinned certificate, debug token) instead of in process.") }),
        Tool("window_state_probe",
            "Inspect or drive MainWindow/Browser window state (status, show, close, maximize, normal, minimize, fullscreen) and report persisted machine-local maximized settings.",
            new()
            {
                ["window"] = Prop("string", "'main' (default) or 'browser'."),
                ["action"] = Prop("string", "status (default), show, close, maximize, normal, minimize, or fullscreen."),
            }),
        Tool("click_tray_icon",
            "Simulate clicking the system tray icon through its real Clicked callback and report whether the browser or management window is visible.",
            new()),
        Tool("send_keys",
            "Press keys in a window of this app, as raised input events routed from its focused element (tunnel, bubble, focus " +
            "navigation), never through the system, so nothing reaches other applications. Space-separated chords: " +
            "Right Down Enter Esc Backspace Home End PageDown Space F1 F11 Menu ? / Ctrl+2 Ctrl+= Shift+F10 Ctrl+Shift+F R O. " +
            "Returns, per key, the element that took it and what has the focus after.",
            new()
            {
                ["keys"] = Prop("string", "Space-separated key chords."),
                ["path"] = Prop("string", "Window path (default Browser; also RemoteBrowser, MainWindow)."),
            }, ["keys"]),
        Tool("drag_select_grid",
            "Simulate a mouse drag-selection on the visible MediaGrid in a browser window, through the grid's real pointer handlers, and return the resulting selection.",
            new()
            {
                ["fromSection"] = Prop("integer", "Starting section index (default 0)."),
                ["fromIndex"] = Prop("integer", "Starting cell index within fromSection (default 0)."),
                ["toSection"] = Prop("integer", "Ending section index (default fromSection)."),
                ["toIndex"] = Prop("integer", "Ending cell index within toSection (default fromIndex)."),
                ["midSection"] = Prop("integer", "Optional waypoint section index before moving to toSection/toIndex."),
                ["midIndex"] = Prop("integer", "Optional waypoint cell index within midSection."),
                ["cancelWithEsc"] = Prop("boolean", "Cancel the drag with Escape instead of releasing (default false)."),
                ["path"] = Prop("string", "Root visual path (default Browser; also RemoteBrowser)."),
            }),
        Tool("viewer_probe",
            "Inspect or drive the desktop browser and photo/video viewer in Browser (or RemoteBrowser): browser tab/page/folder contents/grid size/nav rail/synced phone photos/window state, switch tabs/folders/devices/categories, open a folder or synced phone item in the viewer, start/pause playback, inspect zoom/info/favorite/volume/mute, visibility, and focus.",
            new()
            {
                ["action"] = Prop("string", "status (default), select_tab, open_folder, select_phone_device, select_phone_category, toggle_busy_days, open_phone_media, organize_selected, organize_current, organize_day, refresh, open_media, open_folder_media, play, click_play, toggle_toolbar, click_floating_back, click_stage, double_click_stage, drag_stage, right_click_stage, next, previous, close, grid_context_menu, viewer_context_menu."),
                ["path"] = Prop("string", "Root visual path (default Browser; also RemoteBrowser)."),
                ["xRatio"] = Prop("number", "Horizontal ratio within viewer Stage for click_stage/double_click_stage/drag_stage/right_click_stage (default 0.5)."),
                ["yRatio"] = Prop("number", "Vertical ratio within viewer Stage for click_stage/double_click_stage/drag_stage/right_click_stage (default 0.5)."),
                ["dragDx"] = Prop("number", "Horizontal drag delta in DIPs for drag_stage (default 80)."),
                ["dragDy"] = Prop("number", "Vertical drag delta in DIPs for drag_stage (default 40)."),
                ["waitMs"] = Prop("integer", "Milliseconds to wait after pointer input for click_stage/double_click_stage/drag_stage/right_click_stage (default 380)."),
                ["tab"] = Prop("string", "Tab name for select_tab (Folders, Timeline, People, Search, PhonePhotos, Offline, Settings)."),
                ["deviceId"] = Prop("string", "Device id for select_phone_device."),
                ["category"] = Prop("string", "Category for select_phone_category (Photos or Screenshots)."),
                ["day"] = Prop("string", "Day string (yyyy-MM-dd) for organize_day (defaults to first visible day)."),
                ["index"] = Prop("integer", "0-based item index for open_phone_media."),
                ["folderId"] = Prop("integer", "Folder id for open_folder or open_folder_media (0 is root)."),
                ["favorites"] = Prop("boolean", "Optional favorites filter override for open_folder."),
                ["mediaId"] = Prop("integer", "Media id for open_media, open_folder_media, organize_selected, or grid_context_menu."),
                ["kind"] = Prop("string", "Optional media kind filter (Photo or Video) for grid_context_menu."),
                ["invoke"] = Prop("string", "Optional menu action to invoke (copy_image or copy_path) for grid_context_menu / viewer_context_menu."),
                ["year"] = Prop("string", "For organize_*: optional 4-digit year override in the organize target dialog."),
                ["folderName"] = Prop("string", "For organize_*: optional folder name override in the organize target dialog."),
                ["location"] = Prop("string", "For organize_*: optional location field input in the organize target dialog."),
                ["note"] = Prop("string", "For organize_*: optional note field input in the organize target dialog."),
                ["cancelOrganize"] = Prop("boolean", "For organize_*: set true to cancel the organize target dialog."),
            }),
        Tool("phone_photos_test_sources",
            "Inspect or temporarily override synced phone photo sources in memory (Debug builds only, never modifies Settings.json) to test empty state, single phone, multi-phone, and incremental sync refresh.",
            new()
            {
                ["empty"] = Prop("boolean", "Set true to override with 0 synced phones (test empty state)."),
                ["reset"] = Prop("boolean", "Set true to clear override and restore real Settings.json sources."),
                ["refresh"] = Prop("boolean", "Set true to force reconcile of current synced phone directories."),
                ["devices"] = Prop("array", "Array of {deviceId, deviceName, photosDirectory, screenshotsDirectory, syncActive, statusText}."),
            }),
        Tool("phone_organize_probe",
            "Inspect or test synced phone AI recognition (CLIP & People) and organizing synced phone photos into the server's photo directory (PhotoRoot), including non-polluting in-memory PhotoRoot test overrides.",
            new()
            {
                ["action"] = Prop("string", "status (default), set_photo_root_test, reset_photo_root_test, inspect_media_ai, render_synced, organize."),
                ["directory"] = Prop("string", "For set_photo_root_test: '' to simulate unconfigured PhotoRoot, or an absolute test directory path (never writes Settings.json)."),
                ["mediaId"] = Prop("integer", "For inspect_media_ai: positive library ID or negative synced phone ID."),
                ["mediaIds"] = Prop("array", "For render_synced or organize: array of negative synced phone media IDs."),
                ["year"] = Prop("string", "For organize: optional 4-digit target year under PhotoRoot."),
                ["folderName"] = Prop("string", "For organize: optional target folder name under PhotoRoot/<year>."),
            }),
        Tool("set_language",
            "Get or live-switch the desktop UI language ('', 'auto', 'en', or 'zh'). Optionally opens the Settings tab.",
            new()
            {
                ["language"] = Prop("string", "Language code: '' / 'auto', 'en', or 'zh'. Omit to read current state."),
                ["showSettings"] = Prop("boolean", "Open the Management window on the Settings tab."),
                ["persist"] = Prop("boolean", "Also save the language to roaming settings (default false)."),
            }),
        Tool("set_theme",
            "Get or live-switch the desktop UI theme ('', 'system', 'light', or 'dark'). Optionally opens the Settings tab and/or browser window.",
            new()
            {
                ["theme"] = Prop("string", "Theme code: '' / 'system', 'light', or 'dark'. Omit to read current state."),
                ["showSettings"] = Prop("boolean", "Open the Management window on the Settings tab."),
                ["showBrowser"] = Prop("boolean", "Also open/activate the photo browser window."),
                ["persist"] = Prop("boolean", "Also save the theme to roaming settings (default false)."),
            }),
        Tool("settings_storage_probe",
            "Inspect or test roaming/machine settings storage location (UserDirectory / ProgramDirectory / CustomDirectory), migration, and reload.",
            new()
            {
                ["action"] = Prop("string", "'status' (default), 'switch', or 'reload'."),
                ["location"] = Prop("string", "For action='switch': 'user' | 'portable' | 'custom'."),
                ["customDir"] = Prop("string", "For location='custom': base folder without trailing Config."),
                ["moveFiles"] = Prop("boolean", "For action='switch': move existing Config files (default true)."),
                ["deletePortable"] = Prop("boolean", "For action='switch' leaving portable without moving: delete <ProgramDir>\\Config (default false)."),
                ["showSettings"] = Prop("boolean", "Open the Management window on the Settings tab after the action."),
            }),
        Tool("photo_root_probe",
            "Inspect or drive the Photo Root setting in MainWindow (apply, type_enter, type_blur, type_close, clear, close) and compare UI, server, and Settings.json state.",
            new()
            {
                ["action"] = Prop("string", "status (default), apply, type_enter, type_blur, type_close, clear, or close."),
                ["path"] = Prop("string", "Path value for apply, type_enter, type_blur, or type_close."),
                ["showSettings"] = Prop("boolean", "Open the Settings tab scrolled to the Photo Root card first (default false)."),
            }),
        Tool("pair_viewer",
            "Start this worktree's standalone viewer (bin\\Viewer\\JeekPhotoViewer.exe) with a fresh pairing link for this server over loopback; " +
            "it pairs at once. The link is never returned. Then use Tools\\DebugMcp.ps1 -Viewer to drive it. Defaults to an ephemeral in-memory " +
            "pairing so tests do not pollute Devices.json or Mesh; pass persist=true to persist it. With picture=true it gets a " +
            "screenshot-like JPEG of the QR code instead and pairs by recognizing it (Debug builds); stop a running viewer first.",
            new()
            {
                ["picture"] = Prop("boolean", "Pair from a picture of the QR code instead of the link."),
                ["persist"] = Prop("boolean", "Persist the paired device to Devices.json/Mesh (default false: ephemeral in-memory only)."),
            }),
        Tool("pairing_check",
            "End-to-end pairing self test over HTTPS: create a code, pair a throwaway ephemeral device, verify its token works, revoke it, " +
            "verify it is rejected, and verify a wrong code is refused. Reports PASS/FAIL only; no secret leaves the app and no disk/mesh state is dirtied.",
            new()),
        Tool("pair_android_device",
            "Pair the debug Android app over adb: creates a one-time code and opens the jeekphoto://pair deep link on the device. " +
            "The code goes straight to adb and is never returned. The emulator reaches this computer as 10.0.2.2. Defaults to an ephemeral " +
            "in-memory pairing so emulator tests do not pollute Devices.json or Mesh; pass persist=true only when testing restart persistence.",
            new()
            {
                ["host"] = Prop("string", "Host the phone should use (default 10.0.2.2, the emulator's alias of this computer)."),
                ["serial"] = Prop("string", "adb device serial (default: the only device)."),
                ["package"] = Prop("string", "Android package (default com.tinyfish.jeekphoto.debug)."),
                ["persist"] = Prop("boolean", "Persist the paired device to Devices.json/Mesh (default false: ephemeral in-memory only)."),
            }),
        Tool("android_update_source",
            "Temporarily serve an Android debug APK from a test directory containing output-metadata.json, without touching bin/Android. " +
            "Omit directory to inspect; reset=true restores the deployed source. Only com.tinyfish.jeekphoto.debug is accepted.",
            new()
            {
                ["directory"] = Prop("string", "Absolute test directory containing APK and Gradle metadata."),
                ["reset"] = Prop("boolean", "Restore this worktree's bin/Android source."),
            }),
        Tool("import_test_root",
            "Temporarily redirect phone photo imports (/api/v1/imports/*) to an isolated test directory so the real photo library is untouched. " +
            "Omit directory to inspect; reset=true restores the library root.",
            new()
            {
                ["directory"] = Prop("string", "Absolute temporary directory to store test imports in."),
                ["reset"] = Prop("boolean", "Restore the library's real PhotoRoot."),
            }),
        Tool("sync_test_root",
            "Temporarily redirect phone photo sync (/api/v1/sync/* and /api/v1/imports/from-sync) to an isolated test directory (with Camera and Screenshots subfolders). " +
            "Omit directory to inspect; reset=true restores the configured sync directories.",
            new()
            {
                ["directory"] = Prop("string", "Absolute temporary directory to use as the sync root."),
                ["reset"] = Prop("boolean", "Restore configured sync directories."),
            }),
        Tool("sync_status",
            "Read server-side photo sync configuration, test root override, LAN discovery beacon status, and per-device live progress / last sync summaries.",
            new()),
        Tool("mesh_status",
            "Read this PC's decentralized peer-to-peer mesh identity (no secrets), known mesh peer servers, authorized devices, directory sync status, and revocation count.",
            new()),
        Tool("mesh_control",
            "Control peer-to-peer mesh sync on this PC (no secrets returned). action: pair (with uri), sync_now (optional deviceId), revoke (deviceId).",
            new()
            {
                ["action"] = Prop("string", "Action: pair, sync_now, or revoke."),
                ["uri"] = Prop("string", "Pairing URI (jeekphoto://pair?...) for action=pair."),
                ["deviceId"] = Prop("string", "Target peer/device ID."),
            }, ["action"]),
        Tool("lan_discovery_probe",
            "Send a loopback UDP LAN discovery probe to verify the server's LanDiscoveryBeacon responds with its current LAN hosts and port.",
            new()
            {
                ["timeoutMs"] = Prop("integer", "Probe timeout in milliseconds (default 1500)."),
                ["fpPrefix"] = Prop("string", "Certificate fingerprint prefix to probe (default: this server's prefix)."),
            }),
        Tool("lan_discovery_discover",
            "Send a loopback UDP LAN unpaired-server discovery packet (type=discover) and return discovered servers.",
            new()
            {
                ["timeoutMs"] = Prop("integer", "Discovery timeout in milliseconds (default 1500)."),
                ["port"] = Prop("integer", "Optional UDP discovery port override (defaults to this Debug worktree's isolated secondary port when available, otherwise 47821)."),
            }),
        Tool("lan_pairing_state",
            "Inspect the active LAN 2-digit confirmation pairing session and desktop confirmation / folder setup windows (Debug only).",
            new()),
        Tool("lan_pairing_action",
            "Drive the desktop LAN 2-digit pairing confirmation window or post-pairing folder setup window on the UI thread (Debug only). " +
            "action: select_choice (code or pickCorrect), reject, save_folders (optional photosDirectory, screenshotsDirectory), skip_folders, close_windows, reset_rate_limit.",
            new()
            {
                ["action"] = Prop("string", "Action: select_choice, reject, save_folders, skip_folders, close_windows, or reset_rate_limit."),
                ["code"] = Prop("string", "Specific 2-digit code to select for action=select_choice."),
                ["pickCorrect"] = Prop("boolean", "When action=select_choice and code is omitted: true picks the matching code, false picks a decoy."),
                ["photosDirectory"] = Prop("string", "Optional photos directory override for action=save_folders."),
                ["screenshotsDirectory"] = Prop("string", "Optional screenshots directory override for action=save_folders."),
            }, ["action"]),
        Tool("android_lan_pairing_probe",
            "Query or control Android LAN auto-discovery, cooldown throttling, ignored server list, and 2-digit pairing UI via explicit adb broadcast (Debug APK only). " +
            "mode: status (default), set_target (value: host:port or empty), foreground_check, scan, accept, reject, cancel, reset_ignored, set_cooldown (value: ms or empty), reset_cooldown, unpair.",
            new()
            {
                ["serial"] = Prop("string", "Explicit adb serial of the test emulator."),
                ["mode"] = Prop("string", "Action mode (default status)."),
                ["value"] = Prop("string", "Optional string payload for set_target or set_cooldown."),
            }, ["serial"]),
        Tool("android_sync_probe",
            "Query or control Android photo sync through an explicit adb broadcast; no file content or credentials. " +
            "mode: status (default), enable_all, enable_photos, enable_screenshots, disable_all, wifi_only_on, wifi_only_off, sync_now, sync_now_metered, clear_sync_state, set_excluded_wifis (value: comma-separated SSIDs), set_mock_wifi (value: SSID or empty to clear).",
            new()
            {
                ["serial"] = Prop("string", "Explicit adb serial of the test emulator."),
                ["mode"] = Prop("string", "Action mode (default status)."),
                ["value"] = Prop("string", "Optional string payload for set_excluded_wifis or set_mock_wifi."),
            }, ["serial"]),
        Tool("android_local_photos_probe",
            "Read Android local photo permissions, media-management status, background move queue state, album counts and day groups through an explicit adb broadcast; no image content or URIs. " +
            "mode can also be force_cellular, normal_network, clear_move_queue or reset_permission_prompt for testing move rules.",
            new()
            {
                ["serial"] = Prop("string", "Explicit adb serial of the test emulator."),
                ["mode"] = Prop("string", "status (default), force_cellular, normal_network, clear_move_queue or reset_permission_prompt."),
            }, ["serial"]),
        Tool("android_update_probe",
            "Query the Android debug updater through an explicit adb broadcast. Reports state, session/cache counts and last actual installer status, never secrets. " +
            "require_confirmation makes the next session request Android confirmation; normal restores the default.",
            new()
            {
                ["serial"] = Prop("string", "adb serial; always explicit to avoid connected phones."),
                ["mode"] = Prop("string", "status (default), require_confirmation or normal."),
            }, ["serial"]),
        Tool("read_logs", "Read the current app log tail.",
            new() { ["lines"] = Prop("integer", "Lines, 1-2000 (default 200)."), ["filter"] = Prop("string", "Case-insensitive filter.") }),
        Tool("push_pairing_qr_image",
            "Render a fresh pairing QR code like a forwarded chat screenshot (QR on a large canvas, JPEG-compressed) and push it " +
            "into the Android device's Pictures over adb, for testing pairing from a picture. The code goes straight to the device. " +
            "Defaults to an ephemeral in-memory pairing so tests do not pollute Devices.json or Mesh.",
            new()
            {
                ["host"] = Prop("string", "Host the phone should use (default 10.0.2.2, the emulator's alias of this computer)."),
                ["serial"] = Prop("string", "adb device serial (default: the only device)."),
                ["persist"] = Prop("boolean", "Persist the paired device to Devices.json/Mesh (default false: ephemeral in-memory only)."),
            }),
        Tool("server_status", "Server snapshot: HTTPS endpoint, certificate fingerprint, index and generation progress.", new()),
        Tool("auto_start_status", "Wait for startup registration, then read this instance's actual scheduled-task state, saved preference and initialization error.", new()),
        Tool("firewall_status", "Read automatic firewall state. repair=true starts the same repair as the GUI and returns immediately; poll awaiting_user while UAC is open. inspect=true reads actual rules without changing them.",
            new() { ["repair"] = Prop("boolean", "Start repair for this worktree and its current HTTPS port."), ["inspect"] = Prop("boolean", "Read current Windows rules.") }),
        Tool("background_activity", "Read CPU/GPU, fullscreen/media signals, pause reason and database cache refresh count. Optional scenario simulates scheduling only, expires within 120 seconds; real restores native signals.",
            new() { ["scenario"] = Prop("string", "real, idle, active, fullscreen, media, cpu or gpu; omit to inspect only."), ["seconds"] = Prop("integer", "Simulation lifetime, 1-120 (default 60).") }),
        Tool("download_link_check",
            "Create an app download link and check the download page: page and APK through the link, a wrong link gets 404, " +
            "the LAN page opens from this computer, the API still needs a token. The link itself is not returned.", new()),
        Tool("show_download_link_window", "Open the management window's download link window (QR code of a new link).", new()),
        Tool("rerender_media",
            "Render one item's thumbnail and preview again, as after a change in rendering; its imageRev goes up, so phones fetch the new images.",
            new() { ["id"] = Prop("integer", "Media id.") }, ["id"]),
        Tool("content_search",
            "Content search (CLIP) straight on the server: ids, scores and paths of the items whose picture matches the words, best first. " +
            "Date terms filter by shooting date; model numbers and file names are ignored. With sheet=true also writes a contact sheet " +
            "of the shown thumbnails (rank and score on each) and returns its path. Progress is in server_status (content*).",
            new()
            {
                ["query"] = Prop("string", "Words describing the picture, e.g. 猫, 海边 2015."),
                ["limit"] = Prop("integer", "Matches to list, 1-300 (default 40)."),
                ["sheet"] = Prop("boolean", "Also write a contact sheet JPEG (default false)."),
            }, ["query"]),
        Tool("people_sheet",
            "Contact sheet of a named person's or an unnamed group's faces (the people page's ids, see GET /api/v1/people), " +
            "a random sample in photo order; returns the JPEG's path. For checking that a group is one person.",
            new()
            {
                ["person"] = Prop("string", "Person id."),
                ["group"] = Prop("integer", "Unnamed group id."),
                ["count"] = Prop("integer", "Faces to show, 1-240 (default 96)."),
            }),
        Tool("install_models",
            "Install the missing models from the management window's button: runs bin\\Scripts\\*.py through uv (downloaded to %LocalAppData%\\JeekPhoto\\uv " +
            "when not on PATH), then loads them. Returns at once; call again with start=false to poll running, message and which models are available.",
            new()
            {
                ["start"] = Prop("boolean", "Start installing unless already running (default true)."),
                ["cancel"] = Prop("boolean", "Cancel a running install."),
            }),
        Tool("regroup_faces", "Group all faces again now (normally after 2,000 new faces); takes a minute or two. Returns the new counts.", new()),
        Tool("media_file_state",
            "One item's file on disk next to its index row: orientation read from the file (HEIC: irot, plus its EXIF tag), size, creation and modification times, " +
            "SHA-256 prefix; and the index's orientation, size, version and imageRev. For checking rotation (POST /api/v1/media/{id}/rotate).",
            new() { ["id"] = Prop("integer", "Media id.") }, ["id"]),
        Tool("api_request",
            "Send an HTTPS request to this instance's own API as a built-in debug device, pinning the server certificate. " +
            "JSON responses are returned as text; binary responses report status, content type, length and image size.",
            new()
            {
                ["path"] = Prop("string", "Path and query, e.g. /api/v1/folders/0."),
                ["method"] = Prop("string", "HTTP method (default GET)."),
                ["body"] = Prop("string", "Optional JSON request body."),
                ["auth"] = Prop("boolean", "Send the debug device token (default true)."),
                ["headers"] = new JsonObject { ["type"] = "object", ["description"] = "Extra request headers." },
            }, ["path"]));

    private static JsonObject Tool(string name, string description, JsonObject properties, string[]? required = null)
    {
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (required is { Length: > 0 })
            schema["required"] = new JsonArray(required.Select(JsonNode (r) => r).ToArray());
        return new JsonObject { ["name"] = name, ["description"] = description, ["inputSchema"] = schema };
    }

    private static JsonObject Prop(string type, string description) =>
        new() { ["type"] = type, ["description"] = description };
}
