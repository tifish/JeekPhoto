## Project

Design docs live in `docs/` (Chinese): requirements, technology selection, design, implementation plan. Read the relevant one before changing a mechanism and update it when intent or a constraint changes.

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
- PC browser: `show_browser` opens it; drive it through the `BrowserVm` root (`SelectTab`, `OpenFolder`, `OpenMediaAsync(id)`, `Viewer.*`). Its grids are drawn, not built from controls, and come out garbled in the `screenshot` tool's re-render; capture the real window with `Tools\WindowShot.ps1 -Title 浏览照片 -Path shot.png`. `show_browser {"remote":true}` opens a second browser that goes through the HTTPS API (roots `RemoteBrowser*`). Test keyboard handling with `send_keys` (raised inside the app from the focused element); never send real keystrokes (SendKeys), which land in whatever window is in front.
- HDR: `Tools\HdrCapture <window title part> [out.png]` (build `Tools\HdrCapture` first) captures a window from an HDR screen as linear light and prints its luminance in nits; ordinary screenshots clip HDR. It brings the window to the front. Titles take `\u` escapes.
- Standalone viewer: build `JeekPhotoViewer` (Debug), then the tray's `pair_viewer` tool starts and pairs it over loopback; drive it with `Tools\DebugMcp.ps1 <tool> '<args>' -Viewer` (through `JeekPhotoViewerDebugMcp.cmd`).
- Android: dot-source `Tools\Android.ps1` for `Deploy` (build, install, restart), `Ui` (texts and test tags with coordinates), `TapOn <regex>`, `Tap`, `Swipe`, `Shot <name>`. Test on the `Pixel_10` emulator. Compose test tags are exposed as resource ids; dialogs are separate windows, so tap their buttons by text.
- Pair the emulator with the Debug MCP tool `pair_android_device` (the emulator reaches the PC as 10.0.2.2), or push a screenshot-like QR picture with `push_pairing_qr_image` to test pairing from a picture; the one-time code goes straight to adb and is never returned.
- Release APK: `android\gradlew.bat assembleRelease`, signed with `..\signing.properties` (outside the repo) when present. versionCode is the git commit count, so build after committing. Phones self-update from `bin\Android\` (APK plus `output-metadata.json`); `Build.cmd` fills it, or copy both files there by hand.
- Testing self-update on the Play emulator: Play Protect blocks app-initiated installs ("App not installed"); `adb shell pm disable-user --user 0 com.android.vending` during the test, `pm enable` afterwards. `-PversionCodeOverride=1` builds an old version to update from.

## Rules

- After finishing a feature or fixing a bug
  - Add any interface it needs for testing to the debug MCP interface.
  - Automatically build and launch the program **as Debug** (e.g. `Run.cmd` or `dotnet build` without `-c Release`). Debug MCP only listens in Debug builds.
    - Do **not** use root `Build.cmd` for this loop: it is the **Release** ship script (cleans `bin`, strips PDBs). Use it for packaging/deploy, not agent feature testing.
    - If the program from the current worktree is already running, kill only the process whose executable path matches this worktree, then run it again. Leave Debug instances from other worktrees running.
  - Use the current worktree's Debug MCP (`<App>DebugMcp.cmd` at the repo root, which starts the fixed per-user `<App>Mcp.exe` with `--surface debug --app <this worktree\bin\<App>.exe>` and forwards stdio to this worktree's named pipe) to test the feature or bug, if anything wrong, try to fix it and test again, until all done.
- When reading code, logs and the Debug MCP are not enough to locate a problem, use a debugger:
  - Use netcoredbg on the Debug build to set breakpoints, step, and inspect variables; feed it a command script via stdin, and drive the program to the breakpoint through the Debug MCP.
  - Use dotnet-dump to analyze hangs and crashes.
  - Only attach to the current worktree's process, run the session with a timeout, and always detach when done.
- Always use rebase and fast-forward for Git, never merge.
- After completing changes and the required validation, automatically commit the task's changes without asking for confirmation. Do not include unrelated user changes or push unless requested.
- After committing validated changes, automatically publish the Android update: build a signed Release APK using the final commit's normal git commit count (never `versionCodeOverride`), deploy the APK and its matching `output-metadata.json` together to `bin\Android`, and verify the offered version, size and hash against the downloadable APK through this worktree's Debug MCP. Use the existing external signing configuration; do not run root `Build.cmd` or automatically git push.
- Use English for commit messages, keeping them to a brief sentence or two stating the purpose without elaborating on implementation details.
- Commit and push a submodule before the parent commit that moves its pointer.
- Do not copy runtime files from the source directory; keep and version-control them directly under the bin directory.

## MCP

Agents talk to a running instance over a Windows named pipe, never a TCP port. There is no loopback HTTP listener, so nothing to allocate or collide over.

- **Stable adapter path.** Agents launch `%LocalAppData%\<App>\Mcp\<App>Mcp.exe` (product configs) or this worktree's root `<App>DebugMcp.cmd` (Debug only; keep it out of `bin\`), not `bin\<App>Mcp.exe`. The file under `bin\` is only the build output the app copies to the fixed path on startup; a running agent must not lock it, or rebuilds fail. Do not install the fixed adapter during the build step.
- **Debug routing.** The debug launcher passes `--surface debug --app <this worktree\bin\<App>.exe>`. The adapter derives the worktree instance id from that app directory (or uses HKCU registration) so parallel Debug worktrees never answer for each other. It reconnects on its own when the app restarts.
- **Two surfaces, never merged.** `--surface debug` exposes the object graph, visual tree, and probes, and only listens in Debug builds. `--surface product` exposes the app's own features to a user's agent and ships in Release. The debug `invoke` tool can call anything in the process, so it must never be reachable from a user's agent.
- **Register a tool in two places**: the handler on the host, and its schema in the surface's contract class. A tool missing from the contract is invisible to clients.
- **Secrets are write-only.** No tool returns a password, a passphrase, or an encrypted blob — only `hasPassword`-style booleans. Build responses from an explicit field whitelist, never by serializing a model, so a field added later cannot leak.
- **Anything that needs the user happens in the GUI.** Secrets the user must type are entered there, never as tool arguments; destructive actions are confirmed there. Activate the window and return a status the agent can poll (`awaiting_user`) rather than blocking a tool call indefinitely.
- Tool work that touches UI state runs on the UI thread through the host's invoker.
