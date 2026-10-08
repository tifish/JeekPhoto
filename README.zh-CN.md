# JeekPhoto

[English](README.md) | 简体中文

一个运行在 Windows 上的家庭照片服务器，配套 Android App：在家里或外面，都能用手机浏览电脑上的照片目录。

服务端是基于 .NET 10、ASP.NET Core 和 Avalonia 的托盘程序；客户端是原生 Android App（Kotlin + Jetpack Compose）。

## 功能

- 直接读取现有的照片目录，从不写入，可以和 Syncthing 一起使用。
- 按文件夹浏览（从目录名解析相册标题和日期），或按时间浏览，带快速滚动条。
- 文本搜索：文件夹名、文件名、日期（如 `2007.5`）、相机型号。
- 照片：JPEG、PNG、GIF、BMP、WebP、HEIC 和 RAW（PEF、ARW、CR2、NEF、DNG，使用内嵌预览）。
- 视频：MP4/MOV 直接播放；MJPEG、AVI、AVCHD 等在后台转成 H.264。
- 缩略图和预览图后台生成，按你使用电脑的情况自动调速。
- 原图按需加载：Wi-Fi 下放大时自动加载，移动网络下点按钮加载。
- 手机端自动缓存；文件夹、月份或选中的照片可以离线保存。
- HTTPS 自签名证书，App 固定证书指纹；一次性二维码配对；每台手机独立令牌，可单独吊销。
- App 从服务器自动更新。

## 运行要求

- Windows 10/11，安装 .NET 10 桌面运行时和 ASP.NET Core 运行时。
- 视频功能需要 `ffmpeg.exe` 和 `ffprobe.exe`，放在 `PATH` 中或 `bin\ffmpeg\` 下。
- Android 8.0 及以上。
- 在外网访问需要：公网 IPv4、（动态）域名、路由器端口映射。

## 安装

1. 用 `Build.cmd` 构建（Release，输出到 `bin\`），运行 `bin\JeekPhoto.exe`，程序常驻托盘。
2. 在管理窗口里设置照片目录；需要外网访问时，填写对外域名和路由器映射的端口。可以点“允许通过防火墙”，并勾选“登录 Windows 时自动启动”。
3. 在手机上安装 App：管理窗口“设备 → 手机下载链接…”，用手机扫描二维码打开下载页（提供 `bin\Android\app-release.apk`；外网链接 24 小时有效，在家时局域网地址一直可用）。装有 Android SDK 时 `Build.cmd` 会构建安装包。之后部署到那里的新版本，已配对的手机会提示更新。
4. 在托盘菜单里选“配对手机…”，用 App 扫描二维码。二维码只能使用一次，10 分钟内有效。

## 开发

见 [AGENTS.md](AGENTS.md) 和 [docs](docs) 下的设计文档。`Run.cmd` 构建并启动 Debug 版；Agent 可以通过 Debug MCP（`JeekPhotoDebugMcp.cmd`）操作正在运行的程序。
