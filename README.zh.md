# JeekPhoto

[English](README.md) | 简体中文

运行在 Windows 上的 **私有家庭照片与视频服务器**，配套原生 **Android App** 与 **Windows 独立远程客户端**：无论在家还是在外，都能流畅浏览电脑里几十万张本地照片与视频，内置本地 AI 搜图与人脸归组、Ultra HDR 显示、手机双向同步，无云账号、不改原目录结构。

**下载**：[Windows 一键安装 (install.cmd)](https://cnb.cool/tifish-dev/JeekPhoto/-/releases/download/latest/install.cmd) | [Windows 桌面服务端 (zip)](https://cnb.cool/tifish-dev/JeekPhoto/-/releases/download/latest/JeekPhoto-desktop-win-x64.zip) | [Windows 独立远程客户端 (zip)](https://cnb.cool/tifish-dev/JeekPhoto/-/releases/download/latest/JeekPhotoViewer-win-x64.zip) | [Android 版 (apk)](https://cnb.cool/tifish-dev/JeekPhoto/-/releases/download/latest/JeekPhoto-android.apk)

## 核心特色

### 围绕现有目录组织，专为海量家庭照片库打磨
- **不侵入原目录，兼容 Syncthing**：直接索引你现有的照片目录，不复制、不重排文件；仅在明确操作时受控写入（无损旋转并保持原修改时间、手机整理移入、以及重命名/移动/删至 Windows 回收站）。
- **十万级照片依然丝滑**：支持按文件夹（自动从目录名解析相册日期与标题）或按时间线快速滚动浏览；缩略图与预览图在后台按电脑忙碌程度自动调速生成。
- **全格式照片、视频与 Ultra HDR**：支持 JPEG、PNG、GIF、BMP、WebP、HEIC、RAW（PEF/ARW/CR2/NEF/DNG 内嵌预览）与 Ultra HDR 原生高亮显示；MP4/MOV 直接流式播放，老格式 MJPEG/AVI/AVCHD 后台自动转码为 H.264。

### 本地 AI 画面搜图与家庭人物归组
- **用自然语言搜画面**：直接输入画面描述（如“猫”“海边”“小孩在沙滩上玩”）按相似度检索照片和视频，支持叠加日期与人物组合筛选（如“妈妈 海边 2015”），全程本地计算不上传隐私。
- **自动人脸归组与全家共享收藏**：自动聚类人物并支持在手机端命名、合并和纠错，收藏与人物标注全家共享。

### 手机双向同步、智能整理与离线缓存
- **手机照片/截图双向同步**：支持在 Wi-Fi 下将手机相机与截图目录和电脑双向同步，基于同步基线精准同步删除（电脑端进回收站）并保留冲突副本。
- **一键整理手机照片到电脑**：本地按天浏览（支持一键筛选单日 ≥10 张），自动从照片 EXIF 和视频 GPS 识别地点并按“年份/日期.地点.说明”后台队列归档；若已通过同步传到电脑，直接本地复用免重复上传。
- **省流原图与主动离线缓存**：日常浏览优先预览图，Wi-Fi 放大自动加载原图、移动网络按需加载；支持将指定相册、月份或选中照片视频主动缓存到手机或远程电脑离线浏览。

### 直连加密、多端一体与免装运行库
- **HTTPS 自签名证书固定**：通过一次性二维码（或二维码截图）配对手机及独立远程电脑客户端（`install.cmd -Viewer`），每台设备独立令牌可随时吊销，自动检测配置防火墙与开机启动。
- **Native AOT 独立发布与自动更新**：Windows 服务端与独立客户端均无需安装 .NET 运行时，支持双源测速自更新，已配对的 Android 手机自动从本机电脑服务端获取最新版本（电脑端自动同步镜像安装包）。

## 开发

设计文档见 [docs/](docs/)，开发约定见 [AGENTS.md](AGENTS.md)。`Run.cmd` 用于 Debug 启动，`Build.cmd` 用于 Release 打包。

许可证：[Apache-2.0](LICENSE)
