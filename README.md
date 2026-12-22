# JeekPhoto

English | [简体中文](README.zh.md)

A **self-hosted home photo & video server for Windows** with native **Android** and **standalone Windows Viewer** clients: browse hundreds of thousands of local photos directly from your existing folders at home or anywhere, with offline AI content/face search, Ultra HDR display, two-way phone photo sync, and zero cloud lock-in.

**Download**: [Windows Installer (install.cmd)](https://github.com/tifish/JeekPhoto/releases/download/latest/install.cmd) | [Windows Server/Desktop (zip)](https://github.com/tifish/JeekPhoto/releases/download/latest/JeekPhoto-desktop-win-x64.zip) | [Windows Standalone Viewer (zip)](https://github.com/tifish/JeekPhoto/releases/download/latest/JeekPhotoViewer-win-x64.zip) | [Android (apk)](https://github.com/tifish/JeekPhoto/releases/download/latest/JeekPhoto-android.apk)

## Key Features

### Folder-First, Non-Destructive & Built for Huge Libraries
- **Direct Read Over Your Existing Folders**: Indexes your existing photo directories without restructuring or copying them — works cleanly alongside Syncthing. Modifications only occur on explicit user actions (lossless orientation fix preserving timestamps, organized phone imports, or rename/move/delete to Windows Recycle Bin).
- **Smooth at 100,000+ Photos**: Browse by folder (automatically parsing album titles and dates from folder names) or timeline with a fast scroller, backed by background thumbnail/preview generation that throttles itself around your PC activity.
- **Wide Photo, RAW, Video & Ultra HDR Support**: Supports JPEG, PNG, GIF, BMP, WebP, HEIC, RAW (PEF, ARW, CR2, NEF, DNG via embedded previews), and Ultra HDR display; streams MP4/MOV directly and transcodes legacy MJPEG/AVI/AVCHD clips to H.264 in the background.

### On-Device AI Search & Family Face Grouping
- **Natural-Language Content Search**: Search scenes by description (e.g. *cat*, *beach*, *kids playing in sand*) and combine with dates or people (e.g. *Mom beach 2015*), running locally without uploading your photos.
- **Automatic Face Clustering & Shared Favorites**: Groups faces automatically so family members can name, merge, and correct people on their phones; favorites and face labels are shared across the household.

### Two-Way Phone Sync, Smart Organizing & Offline Cache
- **Two-Way Phone Photo & Screenshot Sync**: Sync `DCIM/Camera` and screenshots/screen recordings between Android and PC over Wi-Fi with deletion tracking (PC deletes go to Recycle Bin) and conflict protection.
- **One-Tap Phone Cleanup & Smart Filing**: Browse local phone photos by day (filter days with ≥10 shots), auto-detect shooting location from EXIF/video GPS, move to your PC's `Year/Date.Location.Note` folder in a resumable background queue, and automatically reuse already-synced files locally without re-uploading.
- **Smart Bandwidth & Offline Viewing**: Automatically loads full originals on Wi-Fi zoom (on-demand on mobile data) and lets you pin folders, months, or selections offline on phone or remote PC.

### Private Direct HTTPS, Multi-Client & Zero Cloud Account
- **Self-Signed TLS with Certificate Pinning**: Pair phones or standalone `JeekPhotoViewer` PCs (`install.cmd -Viewer`) via one-time QR codes (or QR screenshots); each device gets its own revocable token.
- **Self-Contained Native AOT & In-App Updates**: Windows server and viewer ship as Native AOT binaries with no .NET installation required and self-update across dual mirrors; paired Android phones automatically receive updates from your PC server (which syncs the latest APK from mirrors).

## Development

See [AGENTS.md](AGENTS.md) and design docs in [docs/](docs/) (Chinese). Run `Run.cmd` for Debug builds; `Build.cmd` builds Release packages.

License: [Apache-2.0](LICENSE)
