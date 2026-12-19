## Project

Design docs live in `docs/` (Chinese): requirements, technology selection, design. Read the relevant one before changing a mechanism and update it when intent or a constraint changes.

| Path | Purpose |
|---|---|
| `JeekPhoto/` | Avalonia tray app: tray, management window, PC browser over the local library, Debug MCP host. |
| `JeekPhoto.Core/` | Server: index, imaging, HTTPS API. Must not reference Avalonia. |
| `JeekPhoto.Contracts/` | API wire types shared by the server and the PC client; no dependencies. |
| `JeekPhoto.Client/` | PC photo browser (views, view models, remote source). Must not reference `JeekPhoto.Core`. |
| `JeekPhotoViewer/` | Standalone PC client for other computers; Debug builds go to `bin\Viewer` with their own data. |
| `Tools/JeekPhotoMcp/` | Debug MCP stdio adapter. |
| `Tests/JeekPhoto.Tests/` | Unit tests. |
| `android/` | Android client (Kotlin + Jetpack Compose). |
| `api/openapi.json` | API contract generated from the server (`dotnet run --project Tools/OpenApiExport -- api/openapi.json`); the Android client is generated from it. Regenerate and commit it with every API change. |

- `Run.cmd` builds Debug and calls `Launch.cmd`; `Launch.cmd` only (re)starts this worktree's `bin\JeekPhoto.exe` through WMI. `Build.cmd` is the Release ship script and never touches `bin\Data` or `bin\Cache`.
- Without an MCP client in the session, call a Debug MCP tool with `Tools\DebugMcp.ps1 <tool> '<json args>'` (it goes through `JeekPhotoDebugMcp.cmd`). `api_request` calls the running server's HTTPS API with the certificate pinned.
- PC browser: `show_browser` opens it; drive it with `viewer_probe` and `send_keys`. Its grids are drawn, not built from controls, and come out garbled in the `screenshot` tool's re-render; capture the real window with `Tools\WindowShot.ps1 -Title 浏览照片 -Path shot.png`. `show_browser {"remote":true}` opens a second browser that goes through the HTTPS API (visual root `RemoteBrowser`). Test keyboard handling with `send_keys` (raised inside the app from the focused element); never send real keystrokes (SendKeys), which land in whatever window is in front.
- HDR: `dotnet run --project Tools/HdrCapture -- <window title part> [out.png]` captures a window from an HDR screen as linear light and prints its luminance in nits; ordinary screenshots clip HDR. It brings the window to the front. Titles take `\u` escapes.
- Standalone viewer: build `JeekPhotoViewer` (Debug), then the tray's `pair_viewer` tool starts and pairs it over loopback; drive it with `Tools\DebugMcp.ps1 <tool> '<args>' -Viewer` (through `JeekPhotoViewerDebugMcp.cmd`).
- Android: dot-source `Tools\Android.ps1` for `Deploy` (build, install, restart), `Ui` (texts and test tags with coordinates), `TapOn <regex>`, `Tap`, `Swipe`, `Shot <name>`. Test on the `Pixel_10` emulator. Compose test tags are exposed as resource ids; dialogs are separate windows, so tap their buttons by text.
- Pair the emulator with the Debug MCP tool `pair_android_device` (the emulator reaches the PC as 10.0.2.2), or push a screenshot-like QR picture with `push_pairing_qr_image` to test pairing from a picture; the one-time code goes straight to adb and is never returned.
- Release APK: `android\gradlew.bat assembleRelease`, signed with `..\signing.properties` (outside the repo) when present. versionCode is the git commit count, so build after committing. Phones self-update from `bin\Android\` (APK plus `output-metadata.json`); `Build.cmd` fills it, or copy both files there by hand.
- Testing self-update on the Play emulator: Play Protect blocks app-initiated installs ("App not installed"); `adb shell pm disable-user --user 0 com.android.vending` during the test, `pm enable` afterwards. `-PversionCodeOverride=1` builds an old version to update from.
- After committing and pushing validated changes, automatically publish the Android update: build a signed Release APK using the final commit's normal git commit count (never `versionCodeOverride`), deploy the APK and its matching `output-metadata.json` together to `bin\Android`, and verify the offered version, size and hash against the downloadable APK through this worktree's Debug MCP. Use the existing external signing configuration; do not run root `Build.cmd`.
- Do not copy runtime files from the source directory; keep and version-control them directly under `bin\` (e.g., `bin\Scripts\`).
