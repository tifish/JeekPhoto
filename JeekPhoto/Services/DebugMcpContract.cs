using System.Linq;
using System.Text.Json.Nodes;

namespace JeekPhoto.Services;

/// <summary>
/// Tool schemas of the Debug MCP surface. Linked into the JeekPhotoMcp adapter so it can list
/// the tools while the app is not running. A tool missing here is invisible to clients.
/// </summary>
public static class DebugMcpContract
{
    public const string PathHelp =
        "Paths start from a root: App (the Application), Desktop (the desktop lifetime), MainWindow, " +
        "MainVm (MainWindow.DataContext), Browser (the photo browser window), BrowserVm (its view model), " +
        "Host (AppHost: settings and services) or Server (PhotoServer). " +
        "Segments: '.Member' reads a property or field (non-public included), '[0]' indexes a list, " +
        "'[\"key\"]' indexes a dictionary, and '#Name' finds a named control in the visual tree. " +
        "Examples: Server.Settings.PhotoRoot, MainWindow.#StatusText.Text";

    public static JsonArray BuildToolList() => new(
        Tool("describe", "Overview of the running app: instance, windows, roots, path syntax and log file. Start here.", new()),
        Tool("get_value", "Read a value from the app's object graph. " + PathHelp,
            new() { ["path"] = Prop("string", "Object path to read."), ["depth"] = Prop("integer", "Nested expansion depth, 0-5 (default 1).") }, ["path"]),
        Tool("set_value", "Write a property, field or list element on the UI thread. " + PathHelp,
            new() { ["path"] = Prop("string", "Object path to write."), ["value"] = new JsonObject { ["description"] = "New JSON value; {$path: ...} passes a live object." } }, ["path", "value"]),
        Tool("invoke", "Execute an ICommand or call a method on the UI thread; awaits returned tasks. " + PathHelp,
            new() { ["path"] = Prop("string", "Object path ending with a command or method."), ["args"] = new JsonObject { ["type"] = "array", ["description"] = "JSON arguments." }, ["depth"] = Prop("integer", "Return expansion depth, 0-5 (default 1).") }, ["path"]),
        Tool("list_members", "List properties, fields and methods at a path. " + PathHelp,
            new() { ["path"] = Prop("string", "Object path to inspect.") }, ["path"]),
        Tool("visual_tree", "Dump the visual tree below a visual.",
            new() { ["path"] = Prop("string", "Starting Visual path (default MainWindow)."), ["max_depth"] = Prop("integer", "Maximum depth (default 12).") }),
        Tool("screenshot", "Render a window to PNG (the main window unless a path to another window is given).",
            new() { ["path"] = Prop("string", "Window path (default MainWindow).") }),
        Tool("show_main_window", "Open (or activate) the management window.", new()),
        Tool("show_sync_window", "Open (or activate) the management window on the phone photo Sync tab.", new()),
        Tool("show_mobile_download_window", "Open (or activate) the PC-hosted companion Android QR download dialog (serves directly from this PC's server and auto-syncs the latest Android APK).", new()),
        Tool("get_mobile_download",
            "Return PC-hosted Android APK download URLs (/download and optional temporary /d/{token}), serverEnabled state, localPackage metadata, and QR PNG. Pass sync=true to sync latest APK from CNB/GitHub before returning.",
            new() { ["sync"] = Prop("boolean", "Sync the latest Android APK from CNB/GitHub into the PC's Android directory before returning."), ["probe"] = Prop("boolean", "Alias for sync for compatibility.") }),
        Tool("set_server_enabled",
            "Enable or manually disable this PC's HTTPS network service port (defaults to true; local photo browsing continues when disabled).",
            new() { ["enabled"] = Prop("boolean", "True to enable and start listening; false to stop the network service port.") }, ["enabled"]),
        Tool("show_about_window", "Open (or activate) the About & Update dialog and return current version, dev build timestamp, and tray tooltip text.", new()),
        Tool("check_update",
            "Check CNB + GitHub fixed latest channel for desktop updates and also ensure the PC's local Android companion APK is synced to the latest release.",
            new() { ["manual"] = Prop("boolean", "Allow checking even on dev builds (default true).") }),
        Tool("show_pairing_window", "Open the management window and the pairing QR code window.", new()),
        Tool("show_browser",
            "Open (or activate) the photo browser window over this computer's library, read in process. Drive it through the BrowserVm root; " +
            "capture it with Tools\\WindowShot.ps1 (the screenshot tool garbles its drawn grids). With remote=true, a second browser that goes " +
            "through this server's HTTPS API like another computer (roots RemoteBrowser, RemoteBrowserVm).",
            new() { ["remote"] = Prop("boolean", "Browse over HTTPS (loopback, pinned certificate, debug token) instead of in process.") }),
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
        Tool("pair_viewer",
            "Start this worktree's standalone viewer (bin\\Viewer\\JeekPhotoViewer.exe) with a fresh pairing link for this server over loopback; " +
            "it pairs at once. The link is never returned. Then use Tools\\DebugMcp.ps1 -Viewer to drive it. With picture=true it gets a " +
            "screenshot-like JPEG of the QR code instead and pairs by recognizing it (Debug builds); stop a running viewer first.",
            new() { ["picture"] = Prop("boolean", "Pair from a picture of the QR code instead of the link.") }),
        Tool("pairing_check",
            "End-to-end pairing self test over HTTPS: create a code, pair a throwaway device, verify its token works, revoke it, " +
            "verify it is rejected, and verify a wrong code is refused. Reports PASS/FAIL only; no secret leaves the app.",
            new()),
        Tool("pair_android_device",
            "Pair the debug Android app over adb: creates a one-time code and opens the jeekphoto://pair deep link on the device. " +
            "The code goes straight to adb and is never returned. The emulator reaches this computer as 10.0.2.2.",
            new()
            {
                ["host"] = Prop("string", "Host the phone should use (default 10.0.2.2, the emulator's alias of this computer)."),
                ["serial"] = Prop("string", "adb device serial (default: the only device)."),
                ["package"] = Prop("string", "Android package (default com.tinyfish.jeekphoto.debug)."),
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
        Tool("lan_discovery_probe",
            "Send a loopback UDP LAN discovery probe to verify the server's LanDiscoveryBeacon responds with its current LAN hosts and port.",
            new()
            {
                ["timeoutMs"] = Prop("integer", "Probe timeout in milliseconds (default 1500)."),
                ["fpPrefix"] = Prop("string", "Certificate fingerprint prefix to probe (default: this server's prefix)."),
            }),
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
            "into the Android device's Pictures over adb, for testing pairing from a picture. The code goes straight to the device.",
            new()
            {
                ["host"] = Prop("string", "Host the phone should use (default 10.0.2.2, the emulator's alias of this computer)."),
                ["serial"] = Prop("string", "adb device serial (default: the only device)."),
            }),
        Tool("server_status", "Server snapshot: HTTPS endpoint, certificate fingerprint, index and generation progress.", new()),
        Tool("auto_start_status", "Wait for startup registration, then read this instance's actual scheduled-task state, saved preference and initialization error. Change the GUI switch through MainVm.AutoStartEnabled.", new()),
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
