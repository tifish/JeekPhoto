# JeekPhoto

English | [简体中文](README.zh-CN.md)

A home photo server for Windows with an Android app: browse the photo folders on your PC from your phone, at home or anywhere.

The server is a tray app built with .NET 10, ASP.NET Core and Avalonia. The client is a native Android app (Kotlin + Jetpack Compose).

## Features

- Reads an existing photo folder as is; never writes to it, so it works next to Syncthing.
- Browse by folder (album titles and dates parsed from folder names) or by time, with a fast scroller.
- Text search over folder names, file names, dates (`2007.5`) and camera models.
- JPEG, PNG, GIF, BMP, WebP, HEIC and RAW (PEF, ARW, CR2, NEF, DNG; embedded previews) photos.
- Videos: MP4/MOV stream directly; MJPEG, AVI and AVCHD clips are converted to H.264 in the background.
- Thumbnails and previews are generated in the background, throttled by what you are doing on the PC.
- Full-size originals on demand: automatically when zooming in on Wi-Fi, with a button on mobile data.
- Automatic cache on the phone, plus folders, months or selections kept offline.
- HTTPS with a self-signed certificate pinned by the app; one-time QR code pairing; a token per phone that can be revoked.
- The app updates itself from the server.

## Requirements

- Windows 10/11 with the .NET 10 Desktop Runtime and ASP.NET Core Runtime.
- `ffmpeg.exe` and `ffprobe.exe` on `PATH` (or in `bin\ffmpeg\`) for videos.
- Android 8.0 or later.
- For access from outside: a public IPv4 address, a (dynamic) domain name and a router port mapping.

## Setup

1. Build with `Build.cmd` (Release, into `bin\`) and run `bin\JeekPhoto.exe`. It lives in the tray.
2. In the management window, set the photo folder and, for remote access, your domain and the router's public port. Optionally click *Allow through firewall* and enable *Start when I log on*.
3. Install the app on a phone: in the management window choose *Devices → Phone download link* and scan the QR code with the phone. It opens a page offering `bin\Android\app-release.apk`; the link works from anywhere for 24 hours, and the LAN address always works at home. `Build.cmd` builds the APK when the Android SDK is installed. Later versions deployed there are offered to paired phones as updates.
4. Choose *Pair phone* in the tray menu and scan the QR code with the app. The code works once and expires in ten minutes.

## Development

See [AGENTS.md](AGENTS.md) and the design documents in [docs](docs) (Chinese). `Run.cmd` builds and starts the Debug build; the Debug MCP (`JeekPhotoDebugMcp.cmd`) lets an agent drive the running app.
