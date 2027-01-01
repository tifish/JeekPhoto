using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;
using JeekPhoto.Client;
using JeekPhoto.Client.Remote;
using JeekPhoto.Client.ViewModels;
using JeekPhoto.Client.Views;
using JeekPhoto.Core;
using JeekPhoto.Core.Security;
using JeekPhoto.ViewModels;
using JeekPhoto.Views;
using JeekTools;
using JeekTools.Mcp;
using JeekTools.Sync;
using JeekTools.Update;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Services;

/// <summary>
/// App-specific configuration over the generic <see cref="McpHost"/>: object-graph roots,
/// '#Name' visual-tree lookup, Avalonia tools and server probes. Compiled into every
/// configuration, but only Debug builds listen. Agents reach it through the fixed per-user
/// JeekPhotoMcp.exe via the repo-root JeekPhotoDebugMcp.cmd, which forwards stdio to this
/// worktree's named pipe.
/// </summary>
internal static class DebugMcpServer
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(DebugMcpServer));
    private static readonly JsonSerializerOptions PrettyOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly McpHost Host = CreateHost();

    public static void Start()
    {
        Host.Start();
        if (Host.PipeName.Length > 0)
            Log.ZLogInformation($"MCP listening on \\\\.\\pipe\\{Host.PipeName}");
    }

    public static void Stop() => Host.Stop();

    private static McpHost CreateHost()
    {
        var host = new McpHost(new McpHostOptions
        {
            ServerName = "jeekphoto",
            ServerTitle = "JeekPhoto MCP Server",
            GetVersion = () => AppVersion.Current,
            Enabled = true,
            PipeName = DebugInstanceContext.DebugMcpPipeName,
            DefaultPort = 0,
            UiInvoker = func => Dispatcher.UIThread.InvokeAsync(func).GetTask().WaitAsync(TimeSpan.FromSeconds(15)),
            Describe = BuildDescribeText,
            ToolListProvider = DebugMcpContract.BuildToolList,
        });

        host.AddTool("visual_tree", VisualTreeAsync);
        host.AddTool("screenshot", ScreenshotAsync);
        host.AddTool("show_main_window", async _ =>
        {
            await OnUiAsync(() =>
            {
                CurrentApp.ShowMainWindow();
                return true;
            });
            return ToolText("Main window shown.");
        });
        host.AddTool("show_settings_window", async args =>
        {
            var expandConnectPc = args["expandConnectPc"]?.GetValue<bool>() == true;
            var section = args["section"]?.GetValue<string>();
            var summary = await OnUiAsync(() =>
            {
                CurrentApp.ShowSettings(expandConnectPc, section);
                if (Desktop?.MainWindow is Views.MainWindow mw && mw.DataContext is ViewModels.MainWindowViewModel vm)
                {
                    var storage = CurrentApp.Host.Preferences.GetSnapshot();
                    return $"Settings tab shown (theme='{JeekPhoto.Client.AppTheme.SavedTheme}', language='{JeekPhoto.Client.AppLocalization.SavedLanguage}', storage={storage.EffectiveLocation}, roamingDir='{storage.ActiveRoamingConfigDir}', pairedDevices={vm.PairedDevices.Count}, photoRoot='{vm.PhotoRoot}', phoneSyncEnabled={vm.PhoneSyncEnabled}, phoneEditors={vm.PhoneSyncDeviceFolders.Count}, expandConnectPc={vm.IsConnectPcExpanded}).";
                }
                return "Settings tab shown.";
            });
            return ToolText(summary);
        });
        host.AddTool("show_sync_window", async args =>
        {
            var section = args["section"]?.GetValue<string>();
            var expandConnectPc = args["expandConnectPc"]?.GetValue<bool>() == true
                || string.Equals(section, "pc", StringComparison.OrdinalIgnoreCase);
            var summary = await OnUiAsync(() =>
            {
                CurrentApp.ShowSync(expandConnectPc, section);
                if (Desktop?.MainWindow is Views.MainWindow mw && mw.DataContext is ViewModels.MainWindowViewModel vm)
                {
                    return $"Sync tab shown (activeTab={mw.ActiveTabName}, activeSyncs={vm.ActiveSyncItems.Count}, meshPeers={vm.MeshPeerItems.Count}, phoneSyncEnabled={vm.PhoneSyncEnabled}, phoneEditors={vm.PhoneSyncDeviceFolders.Count}, expandConnectPc={vm.IsConnectPcExpanded}).";
                }
                return "Sync tab shown.";
            });
            return ToolText(summary);
        });
        host.AddTool("sync_probe", async args =>
        {
            var action = (args["action"]?.GetValue<string>() ?? "status").Trim().ToLowerInvariant();
            switch (action)
            {
                case "click_browser_sync":
                {
                    var clicked = await await OnUiAsync(async () =>
                    {
                        var browser = CurrentApp.ShowBrowser()
                            ?? throw new InvalidOperationException("Browser window could not be opened.");
                        var btn = browser.GetVisualDescendants()
                            .OfType<Avalonia.Controls.Button>()
                            .FirstOrDefault(b => b.Name == "LocalSyncButton");
                        var visible = btn is { IsVisible: true };
                        if (browser.Browser.SyncAction is { } syncAction)
                            await syncAction.Run();
                        var mw = Desktop?.MainWindow as Views.MainWindow;
                        return new JsonObject
                        {
                            ["buttonFound"] = btn is not null,
                            ["buttonVisible"] = visible,
                            ["mainWindowVisible"] = mw?.IsVisible == true,
                            ["activeTab"] = mw?.ActiveTabName ?? "",
                        };
                    });
                    return ToolText(clicked.ToJsonString(PrettyOptions));
                }
                case "simulate_active":
                {
#if DEBUG
                    var preset = (args["preset"]?.GetValue<string>() ?? "mixed").Trim().ToLowerInvariant();
                    var durationSec = Math.Clamp(args["durationSeconds"]?.GetValue<int>() ?? 30, 1, 120);
                    var duration = TimeSpan.FromSeconds(durationSec);
                    var now = DateTimeOffset.Now;
                    var phoneList = new List<JeekPhoto.Core.Sync.DeviceSyncStatus>();
                    var meshList = new List<JeekPhoto.Core.Sync.MeshActiveSyncStatus>();

                    if (preset is "mixed" or "phone_download")
                    {
                        phoneList.Add(new JeekPhoto.Core.Sync.DeviceSyncStatus
                        {
                            DeviceId = "sim-phone-1",
                            DeviceName = "Pixel 10",
                            Active = true,
                            Direction = JeekPhoto.Core.Api.SyncTransferDirection.Download,
                            Category = JeekPhoto.Core.Api.SyncCategory.Photos,
                            Phase = "上传",
                            Done = 4,
                            Total = 12,
                            CurrentFile = "PXL_20260401_102030.jpg",
                            UpdatedAt = now,
                        });
                    }
                    if (preset is "phone_upload")
                    {
                        phoneList.Add(new JeekPhoto.Core.Sync.DeviceSyncStatus
                        {
                            DeviceId = "sim-phone-2",
                            DeviceName = "Pixel 10",
                            Active = true,
                            Direction = JeekPhoto.Core.Api.SyncTransferDirection.Upload,
                            Category = JeekPhoto.Core.Api.SyncCategory.Screenshots,
                            Phase = "下载",
                            Done = 2,
                            Total = 5,
                            CurrentFile = "Screenshot_20260401.png",
                            UpdatedAt = now,
                        });
                    }
                    if (preset is "mixed" or "mesh_upload")
                    {
                        meshList.Add(new JeekPhoto.Core.Sync.MeshActiveSyncStatus
                        {
                            PeerId = "sim-pc-1",
                            PeerName = "Office-PC",
                            Role = JeekPhoto.Core.Sync.MeshSyncRole.Initiator,
                            Direction = JeekPhoto.Core.Api.SyncTransferDirection.Upload,
                            Scope = "root",
                            Phase = "root",
                            CurrentFile = "2026/0401/DSC_0123.JPG",
                            Done = 7,
                            Total = 18,
                            StartedAt = DateTimeOffset.UtcNow,
                            UpdatedAt = DateTimeOffset.UtcNow,
                        });
                    }
                    if (preset is "mixed" or "mesh_download")
                    {
                        meshList.Add(new JeekPhoto.Core.Sync.MeshActiveSyncStatus
                        {
                            PeerId = "sim-pc-2",
                            PeerName = "Laptop-PC",
                            Role = JeekPhoto.Core.Sync.MeshSyncRole.Responder,
                            Direction = JeekPhoto.Core.Api.SyncTransferDirection.Download,
                            Scope = "database",
                            Phase = "database",
                            CurrentFile = "",
                            Done = 0,
                            Total = 0,
                            StartedAt = DateTimeOffset.UtcNow,
                            UpdatedAt = DateTimeOffset.UtcNow,
                        });
                    }

                    if (phoneList.Count > 0)
                        Server.Sync.SetSimulatedActiveStatuses(phoneList, duration);
                    else
                        Server.Sync.ClearSimulatedActiveStatuses();

                    if (meshList.Count > 0)
                        Server.MeshSync.SetSimulatedActiveSyncs(meshList, duration);
                    else
                        Server.MeshSync.ClearSimulatedActiveSyncs();

                    await await OnUiAsync(async () =>
                    {
                        if (Desktop?.MainWindow is Views.MainWindow mw && mw.DataContext is ViewModels.MainWindowViewModel vm)
                        {
                            vm.RefreshPairedDevices();
                            vm.RefreshSyncStatus();
                        }
                        CurrentApp.RefreshBrowserSyncIndicator();
                        await CurrentApp.UpdateBackgroundStateAsync();
                        return true;
                    });
#endif
                    break;
                }
                case "clear_simulated":
                {
#if DEBUG
                    Server.Sync.ClearSimulatedActiveStatuses();
                    Server.MeshSync.ClearSimulatedActiveSyncs();
                    await await OnUiAsync(async () =>
                    {
                        if (Desktop?.MainWindow is Views.MainWindow mw && mw.DataContext is ViewModels.MainWindowViewModel vm)
                        {
                            vm.RefreshPairedDevices();
                            vm.RefreshSyncStatus();
                        }
                        CurrentApp.RefreshBrowserSyncIndicator();
                        await CurrentApp.UpdateBackgroundStateAsync();
                        return true;
                    });
#endif
                    break;
                }
                case "status":
                    break;
                default:
                    throw new ArgumentException($"Unknown sync_probe action '{action}'.");
            }

            var snapshot = await OnUiAsync(() =>
            {
                var mw = Desktop?.MainWindow as Views.MainWindow;
                var vm = mw?.DataContext as ViewModels.MainWindowViewModel;
                var browser = CurrentApp.Browser;
                var browserBtn = browser?.GetVisualDescendants()
                    .OfType<Avalonia.Controls.Button>()
                    .FirstOrDefault(b => b.Name == "LocalSyncButton");
                var activeSessions = ViewModels.SyncStatusFormatter.BuildActiveSessions(
                    Server.Sync.GetStatuses(),
                    Server.MeshSync.GetActiveSyncs());
                var sessionsJson = new JsonArray();
                foreach (var s in activeSessions)
                {
                    sessionsJson.Add(new JsonObject
                    {
                        ["peerId"] = s.PeerId,
                        ["peerName"] = s.PeerName,
                        ["isPhone"] = s.IsPhone,
                        ["isResponder"] = s.IsResponder,
                        ["direction"] = s.Direction.ToString(),
                        ["directionBadge"] = s.DirectionBadgeText,
                        ["detail"] = s.DetailText,
                        ["progress"] = s.ProgressText,
                    });
                }
                return new JsonObject
                {
                    ["activeTab"] = mw?.ActiveTabName ?? "",
                    ["mainWindowVisible"] = mw?.IsVisible == true,
                    ["activeSyncCount"] = activeSessions.Count,
                    ["activeSyncs"] = sessionsJson,
                    ["mainSyncText"] = vm?.SyncText ?? "",
                    ["mainHasActiveSync"] = vm?.HasActiveSync ?? false,
                    ["meshPeerCount"] = vm?.MeshPeerItems.Count ?? Server.Mesh.ListPeers().Count,
                    ["phoneSyncEnabled"] = Server.Settings.PhoneSyncEnabled,
                    ["browserOpen"] = browser is not null,
                    ["browserSyncButtonVisible"] = browserBtn is { IsVisible: true },
                    ["browserIsSyncActive"] = browser?.Browser.IsSyncActive ?? false,
                    ["browserSyncTooltip"] = browser?.Browser.SyncTooltip ?? "",
                    ["trayText"] = CurrentApp.TrayText,
                };
            });
            return ToolText(snapshot.ToJsonString(PrettyOptions));
        });
        host.AddTool("show_mobile_download_window", async _ =>
        {
            var info = await OnUiAsync(() =>
            {
                var win = CurrentApp.ShowMobileDownload();
                return new JsonObject
                {
                    ["title"] = win.Title,
                    ["phase"] = win.Phase,
                    ["headline"] = win.Headline,
                    ["qrVisible"] = win.QrVisible,
                    ["activeSource"] = win.ActiveSourceName,
                    ["activeUrl"] = win.ActiveUrl,
                };
            });
            return ToolText(info.ToJsonString(PrettyOptions));
        });
        host.AddTool("get_mobile_download", async args =>
        {
            var explicitSync = args["sync"]?.GetValue<bool>();
            var probe = args["probe"]?.GetValue<bool>();
            var shouldSync = explicitSync ?? (probe ?? (Server.AppUpdates.Current() is null));
            CompanionSyncResult? synced = null;
            string? syncError = null;
            if (shouldSync)
            {
                try { synced = await CurrentApp.Host.Updater.SyncCompanionApkAsync(); }
                catch (Exception ex) { syncError = ex.Message; }
            }

            var current = Server.AppUpdates.Current()?.Release;
            var (link, publicUrl, lanUrls) = Server.CreateDownloadLink();
            var recommendedUrl = lanUrls.FirstOrDefault() ?? publicUrl;
            var qrBase64 = recommendedUrl is { Length: > 0 }
                ? Convert.ToBase64String(CompanionDownloadResolver.EncodeQrPng(recommendedUrl))
                : null;
            var lanUrlsArray = new JsonArray();
            foreach (var u in lanUrls)
                lanUrlsArray.Add((JsonNode)JsonValue.Create(u)!);
            var payload = new JsonObject
            {
                ["mode"] = "pc_server",
                ["serverEnabled"] = Server.Settings.ServerEnabled,
                ["listening"] = Server.IsRunning,
                ["port"] = Server.Port,
                ["recommendedSource"] = "PC",
                ["recommendedUrl"] = recommendedUrl,
                ["lanUrls"] = lanUrlsArray,
                ["publicUrl"] = publicUrl,
                ["publicExpiresAt"] = publicUrl is not null ? link.ExpiresAt : null,
                ["localPackage"] = new JsonObject
                {
                    ["available"] = current is not null,
                    ["downloaded"] = synced?.Downloaded ?? false,
                    ["sourceName"] = synced?.SourceName,
                    ["syncing"] = CurrentApp.Host.Updater.CompanionApk.IsSyncing,
                    ["applicationId"] = current?.ApplicationId,
                    ["versionCode"] = current?.VersionCode,
                    ["versionName"] = current?.VersionName,
                    ["size"] = current?.Size,
                    ["sha256"] = current?.Sha256,
                    ["error"] = syncError ?? CurrentApp.Host.Updater.CompanionApk.LastError,
                },
                ["qrPngBase64"] = qrBase64,
            };
            return ToolText(payload.ToJsonString(PrettyOptions));
        });
        host.AddTool("set_server_enabled", async args =>
        {
            var enabled = args["enabled"]?.GetValue<bool>()
                ?? throw new ArgumentException("enabled (boolean) is required.");
            await CurrentApp.Host.SetServerEnabledAsync(enabled);
            var payload = new JsonObject
            {
                ["serverEnabled"] = Server.Settings.ServerEnabled,
                ["listening"] = Server.IsRunning,
                ["port"] = Server.Port,
                ["listenError"] = Server.ListenError,
            };
            return ToolText(payload.ToJsonString(PrettyOptions));
        });
        host.AddTool("set_language", async args =>
        {
            var langArg = args["language"]?.GetValue<string>();
            var showSettings = args["showSettings"]?.GetValue<bool>() == true;
            var persist = args["persist"]?.GetValue<bool>() == true;
            var payload = await OnUiAsync(() =>
            {
                if (langArg is not null)
                    JeekPhoto.Client.AppLocalization.ApplyLanguage(langArg);
                if (showSettings)
                    CurrentApp.ShowSettings();
                return new JsonObject
                {
                    ["savedLanguage"] = JeekPhoto.Client.AppLocalization.SavedLanguage,
                    ["effectiveLanguage"] = Jeek.Avalonia.Localization.Localizer.Language,
                    ["trayText"] = CurrentApp.TrayText,
                };
            });
            if (langArg is not null && persist)
            {
                var language = JeekPhoto.Client.AppLocalization.SavedLanguage;
                await CurrentApp.Host.UpdateSettingsAsync(s => s.Language = language);
            }
            return ToolText(payload.ToJsonString(PrettyOptions));
        });
        host.AddTool("set_theme", async args =>
        {
            var themeArg = args["theme"]?.GetValue<string>();
            var showSettings = args["showSettings"]?.GetValue<bool>() == true;
            var showBrowser = args["showBrowser"]?.GetValue<bool>() == true;
            var persist = args["persist"]?.GetValue<bool>() == true;
            var payload = await OnUiAsync(() =>
            {
                if (themeArg is not null)
                    JeekPhoto.Client.AppTheme.ApplyTheme(themeArg);
                if (showSettings)
                    CurrentApp.ShowSettings();
                if (showBrowser)
                    CurrentApp.ShowBrowser();
                return new JsonObject
                {
                    ["savedTheme"] = JeekPhoto.Client.AppTheme.SavedTheme,
                    ["appRequestedTheme"] = CurrentApp.RequestedThemeVariant?.Key?.ToString() ?? "Default",
                    ["appActualTheme"] = CurrentApp.ActualThemeVariant?.Key?.ToString() ?? "",
                    ["mainWindowTheme"] = (Desktop?.MainWindow as Window)?.ActualThemeVariant?.Key?.ToString() ?? "",
                    ["browserWindowTheme"] = CurrentApp.Browser?.ActualThemeVariant?.Key?.ToString() ?? "",
                };
            });
            if (themeArg is not null && persist)
            {
                var theme = JeekPhoto.Client.AppTheme.SavedTheme;
                await CurrentApp.Host.UpdateSettingsAsync(s => s.Theme = theme);
            }
            return ToolText(payload.ToJsonString(PrettyOptions));
        });
        host.AddTool("settings_storage_probe", async args =>
        {
            var action = (args["action"]?.GetValue<string>() ?? "status").Trim().ToLowerInvariant();
            var showSettings = args["showSettings"]?.GetValue<bool>() == true;
            StorageSwitchResult? switchResult = null;
            bool? reloaded = null;

            if (action == "switch")
            {
                var locStr = (args["location"]?.GetValue<string>() ?? "user").Trim().ToLowerInvariant();
                var target = locStr switch
                {
                    "portable" or "program" or "programdirectory" => StorageLocation.ProgramDirectory,
                    "custom" or "customdirectory" => StorageLocation.CustomDirectory,
                    _ => StorageLocation.UserDirectory,
                };
                var customDir = args["customDir"]?.GetValue<string>();
                var moveFiles = args["moveFiles"]?.GetValue<bool>() ?? true;
                var deletePortable = args["deletePortable"]?.GetValue<bool>() ?? false;
                switchResult = await CurrentApp.Host.Preferences.SwitchStorageLocationAsync(
                    target,
                    customDir,
                    moveExistingFiles: moveFiles,
                    deletePortableWhenNotMoving: deletePortable);
            }
            else if (action == "reload")
            {
                reloaded = CurrentApp.Host.Preferences.ReloadRoamingIfChanged();
            }

            var payload = await OnUiAsync(() =>
            {
                if (showSettings)
                    CurrentApp.ShowSettings();
                var snap = CurrentApp.Host.Preferences.GetSnapshot();
                var roaming = CurrentApp.Host.Preferences.Roaming;
                var obj = new JsonObject
                {
                    ["action"] = action,
                    ["savedLocation"] = snap.SavedLocation.ToString(),
                    ["effectiveLocation"] = snap.EffectiveLocation.ToString(),
                    ["isPortableForced"] = snap.IsPortableForced,
                    ["customConfigDirectory"] = snap.CustomConfigDirectory,
                    ["activeRoamingConfigDir"] = snap.ActiveRoamingConfigDir,
                    ["localConfigDir"] = snap.LocalConfigDir,
                    ["programConfigDir"] = snap.ProgramConfigDir,
                    ["userRoamingConfigDir"] = snap.UserRoamingConfigDir,
                    ["roamingLanguage"] = roaming.Language,
                    ["roamingTheme"] = roaming.Theme,
                    ["roamingUpdateIntervalHours"] = roaming.UpdateCheckIntervalHours,
                    ["roamingAutoDownloadUpdates"] = roaming.AutoDownloadUpdates,
                    ["roamingDisableUpdateMirror"] = roaming.DisableUpdateMirror,
                };
                if (switchResult is not null)
                {
                    obj["switchSuccess"] = switchResult.Success;
                    obj["switchCancelled"] = switchResult.Cancelled;
                    obj["switchReloadedFromTarget"] = switchResult.ReloadedFromTarget;
                    obj["switchError"] = switchResult.Error;
                }
                if (reloaded is not null)
                    obj["reloaded"] = reloaded.Value;
                return obj;
            });
            return ToolText(payload.ToJsonString(PrettyOptions));
        });
        host.AddTool("photo_root_probe", async args =>
        {
            var action = (args["action"]?.GetValue<string>() ?? "status").Trim().ToLowerInvariant();
            var path = args["path"]?.GetValue<string>() ?? "";
            var showSettings = args["showSettings"]?.GetValue<bool>() == true;
            var needWait = false;

            await OnUiAsync(async () =>
            {
                if (showSettings && action != "close")
                    CurrentApp.ShowSettings(section: "root");

                var mw = Desktop?.MainWindow as Views.MainWindow;
                var vm = mw?.DataContext as ViewModels.MainWindowViewModel;
                switch (action)
                {
                    case "status":
                        break;
                    case "apply":
                        if (vm is null) throw new InvalidOperationException("MainWindow is not open.");
                        await vm.ApplyPhotoRootAsync(path);
                        break;
                    case "type_enter":
                        if (mw is null) throw new InvalidOperationException("MainWindow is not open.");
                        mw.PhotoRootBox.Text = path;
                        mw.PhotoRootBox.RaiseEvent(new Avalonia.Input.KeyEventArgs
                        {
                            RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent,
                            Key = Avalonia.Input.Key.Enter,
                            Source = mw.PhotoRootBox,
                        });
                        needWait = true;
                        break;
                    case "type_blur":
                        if (mw is null) throw new InvalidOperationException("MainWindow is not open.");
                        mw.PhotoRootBox.Text = path;
                        mw.PhotoRootBox.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs
                        {
                            RoutedEvent = Avalonia.Input.InputElement.LostFocusEvent,
                            Source = mw.PhotoRootBox,
                        });
                        needWait = true;
                        break;
                    case "type_close":
                        if (mw is null) throw new InvalidOperationException("MainWindow is not open.");
                        mw.PhotoRootBox.Text = path;
                        mw.Close();
                        needWait = true;
                        break;
                    case "clear":
                        if (vm is null) throw new InvalidOperationException("MainWindow is not open.");
                        await vm.ClearPhotoRootCommand.ExecuteAsync(null);
                        break;
                    case "close":
                        mw?.Close();
                        break;
                    default:
                        throw new ArgumentException($"Unknown action: {action}");
                }
            }).Unwrap();

            if (needWait)
                await Task.Delay(350);

            var payload = await OnUiAsync(() =>
            {
                var mw = Desktop?.MainWindow as Views.MainWindow;
                var vm = mw?.DataContext as ViewModels.MainWindowViewModel;
                return new JsonObject
                {
                    ["action"] = action,
                    ["mainWindowOpen"] = mw is not null,
                    ["vmPhotoRoot"] = vm?.PhotoRoot,
                    ["boxText"] = mw?.PhotoRootBox.Text,
                    ["message"] = vm?.PhotoRootMessage,
                    ["messageIsError"] = vm?.PhotoRootMessageIsError,
                    ["serverPhotoRoot"] = CurrentApp.Host.Server.Settings.PhotoRoot,
                    ["diskPhotoRoot"] = ServerSettings.Load(CurrentApp.Host.Paths).PhotoRoot,
                    ["photoRootConfigured"] = CurrentApp.Host.Server.IsPhotoRootConfigured,
                };
            });
            return ToolText(payload.ToJsonString(PrettyOptions));
        });
        host.AddTool("show_about_window", async _ =>
        {
            var info = await OnUiAsync(() =>
            {
                var win = CurrentApp.ShowAbout();
                return new JsonObject
                {
                    ["title"] = win.Title,
                    ["version"] = AppVersion.Major,
                    ["isDev"] = AppVersion.IsDev,
                    ["buildTime"] = AppVersion.BuildTimeText,
                    ["displayVersion"] = AppVersion.DisplayText,
                    ["versionText"] = win.VersionText,
                    ["buildTimeText"] = win.BuildTimeText,
                    ["trayText"] = CurrentApp.TrayText,
                };
            });
            return ToolText(info.ToJsonString(PrettyOptions));
        });
        host.AddTool("check_update", async args =>
        {
            var manual = args["manual"]?.GetValue<bool>() ?? true;
            var outcome = await CurrentApp.Host.Updater.CheckWithCompanionAsync(manual: manual);
            var check = outcome.Desktop;
            var desktopError = outcome.DesktopError?.Message;
            var companionSync = outcome.Companion;
            var companionError = outcome.CompanionError?.Message;
            var currentApk = Server.AppUpdates.Current()?.Release;
            var payload = new JsonObject
            {
                ["currentVersion"] = AppVersion.Major,
                ["isDev"] = AppVersion.IsDev,
                ["buildTime"] = AppVersion.BuildTimeText,
                ["displayVersion"] = AppVersion.DisplayText,
                ["updateAvailable"] = check is not null,
                ["desktopError"] = desktopError,
                ["latestVersion"] = check?.Manifest.Version,
                ["latestDisplayVersion"] = check?.Manifest.DisplayVersion,
                ["source"] = check?.ManifestSource.Name,
                ["packageUrl"] = check?.ManifestSource.PackageUrl,
                ["size"] = check?.Manifest.Size,
                ["companionPackage"] = new JsonObject
                {
                    ["available"] = currentApk is not null,
                    ["downloaded"] = companionSync?.Downloaded ?? false,
                    ["sourceName"] = companionSync?.SourceName,
                    ["versionCode"] = currentApk?.VersionCode,
                    ["versionName"] = currentApk?.VersionName,
                    ["size"] = currentApk?.Size,
                    ["sha256"] = currentApk?.Sha256,
                    ["error"] = companionError,
                },
            };
            return ToolText(payload.ToJsonString(PrettyOptions));
        });
        host.AddTool("update_ui_probe", async args =>
        {
            var action = args["action"]?.GetValue<string>() ?? "status";
            if (string.Equals(action, "click_tray_update", StringComparison.OrdinalIgnoreCase))
                await Dispatcher.UIThread.InvokeAsync(() => CurrentApp.TriggerTrayUpdateActionAsync(autoApply: false));
            else if (string.Equals(action, "check_only", StringComparison.OrdinalIgnoreCase)
                || string.Equals(action, "check_from_main_window", StringComparison.OrdinalIgnoreCase))
            {
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    CurrentApp.ShowMainWindow(selectStatusTab: true);
                    await CurrentApp.Host.Updater.CheckWithCompanionAsync(manual: true);
                });
            }
            else if (string.Equals(action, "set_auto_download", StringComparison.OrdinalIgnoreCase))
            {
                var enabled = args["enabled"]?.GetValue<bool>()
                    ?? throw new ArgumentException("enabled is required for set_auto_download.");
                await CurrentApp.Host.UpdateSettingsAsync(s => s.AutoDownloadUpdates = enabled);
            }

            var serverStatus = await Task.Run(Server.GetStatus);
            var activeSyncCount = SyncStatusFormatter.BuildActiveSessions(
                Server.Sync.GetStatuses(),
                Server.MeshSync.GetActiveSyncs()).Count;

            var info = await OnUiAsync(() =>
            {
                var trayItem = CurrentApp.FindTrayUpdateMenuItem();
                var snap = CurrentApp.Host.Updater.Snapshot;
                var mainWin = (CurrentApp.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow as MainWindow;
                var vm = mainWin?.DataContext as MainWindowViewModel;
                var idleState = CurrentApp.CaptureAutoUpdateIdleState(serverStatus, activeSyncCount);
                var idleDecision = AutoUpdateIdlePolicy.EvaluateDesktopServer(idleState);
                var blockReasons = new JsonArray();
                foreach (var r in idleDecision.Reasons)
                    blockReasons.Add(r.ToString());
                return new JsonObject
                {
                    ["state"] = snap.State.ToString(),
                    ["hasAvailableUpdate"] = snap.HasAvailableUpdate,
                    ["isReadyToInstall"] = snap.IsReadyToInstall,
                    ["isApplying"] = snap.IsApplying,
                    ["availableVersion"] = snap.Available?.Manifest.DisplayVersion,
                    ["deferredReason"] = snap.DeferredReason.ToString(),
                    ["lastError"] = snap.LastError,
                    ["lastErrorKind"] = snap.LastErrorKind.ToString(),
                    ["lastCheckedAt"] = snap.LastCheckedAt?.ToString("O"),
                    ["autoDownloadUpdates"] = Server.Settings.AutoDownloadUpdates,
                    ["disableMirror"] = snap.DisableMirror,
                    ["intervalHours"] = Server.Settings.UpdateCheckIntervalHours,
                    ["idleCanAutoInstall"] = idleDecision.CanAutoInstall,
                    ["idleBlockReasons"] = blockReasons,
                    ["trayMenuHeader"] = trayItem?.Header,
                    ["trayMenuEnabled"] = trayItem?.IsEnabled,
                    ["trayText"] = CurrentApp.TrayText,
                    ["mainWindowOpen"] = mainWin is { IsVisible: true },
                    ["mainWindowAutoDownloadChecked"] = vm?.AutoDownloadUpdates,
                    ["mainWindowUpdateStatus"] = vm?.UpdateStatusText,
                    ["mainWindowUpdateBadgeVisible"] = vm?.HasAvailableUpdate,
                    ["mainWindowUpdateBadgeText"] = vm?.UpdateBadgeText,
                    ["mainWindowApplyText"] = vm?.ApplyUpdateButtonText,
                    ["mainWindowHasNotes"] = vm?.HasUpdateNotes,
                    ["mainWindowCanCheck"] = vm?.CanCheckUpdate,
                };
            });
            return ToolText(info.ToJsonString(PrettyOptions));
        });
        host.AddTool("show_browser", async args =>
        {
            if (args["remote"]?.GetValue<bool>() == true)
            {
                await OnUiAsync(ShowRemoteBrowser);
                return ToolText("Remote browser window shown (HTTPS over loopback, pinned, debug token).");
            }

            await OnUiAsync(() => CurrentApp.ShowBrowser());
            return ToolText("Browser window shown.");
        });
        host.AddTool("window_state_probe", WindowStateProbeAsync);
        host.AddTool("click_tray_icon", async _ =>
        {
            var result = await OnUiAsync(ClickTrayIconOnUi);
            return ToolText(result.ToJsonString(PrettyOptions));
        });
        host.AddTool("pair_viewer", args => Task.FromResult(PairViewer(
            picture: args["picture"]?.GetValue<bool>() == true,
            persist: args["persist"]?.GetValue<bool>() == true)));
        host.AddTool("send_keys", async args =>
        {
            var keys = McpHost.RequiredString(args, "keys");
            var path = args["path"]?.GetValue<string>() ?? "Browser";
            var log = await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (ResolveVisualRoot(path) is not TopLevel top)
                    throw new InvalidOperationException($"'{path}' is not a window.");
                return await DebugKeys.PressAsync(top, keys);
            }).WaitAsync(TimeSpan.FromSeconds(15));
            return ToolText(string.Join("\n", log));
        });
        host.AddTool("drag_select_grid", async args =>
        {
            var path = args["path"]?.GetValue<string>() ?? "Browser";
            var fromSection = args["fromSection"]?.GetValue<int>() ?? 0;
            var fromIndex = args["fromIndex"]?.GetValue<int>() ?? 0;
            var toSection = args["toSection"]?.GetValue<int>() ?? fromSection;
            var toIndex = args["toIndex"]?.GetValue<int>() ?? fromIndex;
            (int, int)? through = args["midSection"] is not null || args["midIndex"] is not null
                ? (args["midSection"]?.GetValue<int>() ?? fromSection, args["midIndex"]?.GetValue<int>() ?? fromIndex)
                : null;
            var cancelWithEsc = args["cancelWithEsc"]?.GetValue<bool>() == true;
            var result = await OnUiAsync(() =>
            {
                var root = ResolveVisualRoot(path);
                var grid = root.GetVisualDescendants().OfType<JeekPhoto.Client.Controls.MediaGrid>()
                    .FirstOrDefault(g => g.IsEffectivelyVisible)
                    ?? throw new InvalidOperationException($"No visible MediaGrid under '{path}'.");
                grid.SimulateDragSelect(fromSection, fromIndex, toSection, toIndex, through, cancelWithEsc: cancelWithEsc);
                var selection = grid.Selection?.Order().ToList() ?? [];
                var ids = new JsonArray();
                foreach (var id in selection.Take(50))
                    ids.Add((JsonNode)JsonValue.Create(id)!);
                return new JsonObject
                {
                    ["canSelect"] = grid.CanSelect,
                    ["selectedCount"] = selection.Count,
                    ["selectedIds"] = ids,
                };
            });
            return ToolText(result.ToJsonString(PrettyOptions));
        });
        host.AddTool("viewer_probe", ViewerProbeAsync);
        host.AddTool("show_pairing_window", async _ =>
        {
            await OnUiAsync(() => CurrentApp.ShowPairing() is not null);
            return ToolText("Pairing window shown.");
        });
        host.AddTool("pairing_check", _ => PairingCheckAsync());
        host.AddTool("mesh_status", _ => Task.FromResult(MeshStatus()));
        host.AddTool("mesh_control", MeshControlAsync);
        host.AddTool("download_link_check", _ => DownloadLinkCheckAsync());
        host.AddTool("show_download_link_window", async _ =>
            ToolText(await OnUiAsync(() => CurrentApp.ShowDownloadLink() is not null) ? "Opened the download link window." : "No main window."));
        host.AddTool("pair_android_device", PairAndroidDeviceAsync);
        host.AddTool("android_update_probe", AndroidUpdateProbeAsync);
        host.AddTool("android_local_photos_probe", args =>
        {
            var mode = args["mode"]?.GetValue<string>() ?? "status";
            if (mode is not ("status" or "force_cellular" or "normal_network" or "clear_move_queue" or "reset_permission_prompt"))
                throw new ArgumentException("mode must be status, force_cellular, normal_network, clear_move_queue or reset_permission_prompt.");
            return AndroidProbeAsync(args, "com.tinyfish.jeekphoto.data.LocalPhotosDebugReceiver", mode);
        });
        host.AddTool("android_update_source", async args => await OnUiAsync(() =>
        {
#if DEBUG
            if (args["reset"]?.GetValue<bool>() == true)
                Server.SetAppUpdateSourceForTesting(null);
            else if (args["directory"]?.GetValue<string>() is { } directory)
            {
                if (!Path.IsPathFullyQualified(directory))
                    throw new ArgumentException("An absolute test directory is required.");
                var test = new AppUpdates(directory);
                if (test.Current()?.Release.ApplicationId != "com.tinyfish.jeekphoto.debug")
                    throw new ArgumentException("The test source must offer com.tinyfish.jeekphoto.debug.");
                Server.SetAppUpdateSourceForTesting(directory);
            }
            var current = Server.AppUpdates.Current()?.Release;
            return ToolText(new JsonObject
            {
                ["directory"] = Server.AppUpdates.Directory,
                ["applicationId"] = current?.ApplicationId,
                ["versionCode"] = current?.VersionCode,
                ["size"] = current?.Size,
            }.ToJsonString(PrettyOptions));
#else
            return ToolText("Only available in Debug builds.", isError: true);
#endif
        }));
        host.AddTool("import_test_root", async args => await OnUiAsync(() =>
        {
#if DEBUG
            if (args["reset"]?.GetValue<bool>() == true)
                Server.SetImportRootForTesting(null);
            else if (args["directory"]?.GetValue<string>() is { } directory)
            {
                if (!Path.IsPathFullyQualified(directory))
                    throw new ArgumentException("An absolute test directory is required.");
                Directory.CreateDirectory(directory);
                Server.SetImportRootForTesting(directory);
            }
            return ToolText(new JsonObject
            {
                ["importRoot"] = Server.ResolveImportRoot(),
                ["overridden"] = Server.IsImportRootOverridden,
            }.ToJsonString(PrettyOptions));
#else
            return ToolText("Only available in Debug builds.", isError: true);
#endif
        }));
        host.AddTool("sync_test_root", async args => await OnUiAsync(() =>
        {
#if DEBUG
            if (args["reset"]?.GetValue<bool>() == true)
                Server.Sync.SetSyncRootForTesting(null);
            else if (args["directory"]?.GetValue<string>() is { } directory)
            {
                if (!Path.IsPathFullyQualified(directory))
                    throw new ArgumentException("An absolute test directory is required.");
                Directory.CreateDirectory(directory);
                Directory.CreateDirectory(Path.Combine(directory, "Camera"));
                Directory.CreateDirectory(Path.Combine(directory, "Screenshots"));
                Server.Sync.SetSyncRootForTesting(directory);
            }
            Server.SyncedPhones.ReloadSources();
            return ToolText(new JsonObject
            {
                ["syncRoot"] = Server.Sync.SyncRootOverride,
                ["overridden"] = Server.Sync.IsSyncRootOverridden,
            }.ToJsonString(PrettyOptions));
#else
            return ToolText("Only available in Debug builds.", isError: true);
#endif
        }));
        host.AddTool("phone_photos_test_sources", async args =>
        {
#if DEBUG
            if (args["reset"]?.GetValue<bool>() == true)
            {
                Server.SyncedPhones.SetTestDevicesForTesting(null, triggerReload: false);
                await Server.SyncedPhones.RefreshAsync();
            }
            else if (args["empty"]?.GetValue<bool>() == true)
            {
                Server.SyncedPhones.SetTestDevicesForTesting([]);
            }
            else if (args["devices"] is JsonArray deviceNodes)
            {
                var list = new List<JeekPhoto.Core.Sync.SyncedPhoneTestDevice>(deviceNodes.Count);
                foreach (var node in deviceNodes)
                {
                    if (node is not JsonObject obj)
                        continue;
                    var deviceId = obj["deviceId"]?.GetValue<string>() ?? throw new ArgumentException("deviceId is required.");
                    var deviceName = obj["deviceName"]?.GetValue<string>() ?? deviceId;
                    var photosDir = obj["photosDirectory"]?.GetValue<string>();
                    var screenshotsDir = obj["screenshotsDirectory"]?.GetValue<string>();
                    var syncActive = obj["syncActive"]?.GetValue<bool>() ?? false;
                    var statusText = obj["statusText"]?.GetValue<string>() ?? "";
                    list.Add(new JeekPhoto.Core.Sync.SyncedPhoneTestDevice(deviceId, deviceName, photosDir, screenshotsDir, syncActive, statusText));
                }
                Server.SyncedPhones.SetTestDevicesForTesting(list, triggerReload: false);
                await Server.SyncedPhones.RefreshAsync();
            }
            else if (args["refresh"]?.GetValue<bool>() == true)
            {
                await Server.SyncedPhones.RefreshAsync();
            }

            var sources = Server.SyncedPhones.GetSources();
            var devicesJson = new JsonArray();
            foreach (var d in sources.Devices)
            {
                var catsJson = new JsonArray();
                foreach (var c in d.Categories)
                {
                    catsJson.Add(new JsonObject
                    {
                        ["category"] = c.Category.ToString(),
                        ["label"] = c.Label,
                        ["mediaCount"] = c.MediaCount,
                        ["directoryExists"] = c.DirectoryExists,
                        ["revision"] = c.Revision,
                        ["coverId"] = c.CoverId,
                    });
                }
                devicesJson.Add(new JsonObject
                {
                    ["deviceId"] = d.DeviceId,
                    ["deviceName"] = d.DeviceName,
                    ["syncActive"] = d.SyncActive,
                    ["statusText"] = d.StatusText,
                    ["totalCount"] = d.TotalCount,
                    ["categories"] = catsJson,
                });
            }
            return ToolText(new JsonObject
            {
                ["overridden"] = Server.SyncedPhones.IsTestDevicesOverridden,
                ["deviceCount"] = sources.Devices.Count,
                ["devices"] = devicesJson,
            }.ToJsonString(PrettyOptions));
#else
            return ToolText("Only available in Debug builds.", isError: true);
#endif
        });
        host.AddTool("phone_organize_probe", async args =>
        {
            var action = args["action"]?.GetValue<string>() ?? "status";
            switch (action)
            {
                case "status":
                {
                    return ToolText(new JsonObject
                    {
                        ["photoRoot"] = Server.Settings.PhotoRoot,
                        ["photoRootConfigured"] = Server.IsPhotoRootConfigured,
#if DEBUG
                        ["photoRootTestActive"] = Server.IsPhotoRootTestActive,
#endif
                        ["contentAvailable"] = Server.Content?.Available ?? false,
                        ["contentIndexedCount"] = Server.Content?.IndexedCount ?? 0,
                        ["contentSyncedIndexedCount"] = Server.Content?.CountSyncedIndexed() ?? 0,
                        ["contentPending"] = Server.Content?.CountPending() ?? 0,
                        ["peopleAvailable"] = Server.People?.Available ?? false,
                        ["peopleFaceCount"] = Server.People?.FaceCount ?? 0,
                        ["peopleSyncedFaceCount"] = Server.People?.CountSyncedFaces() ?? 0,
                        ["peoplePending"] = Server.People?.CountPending() ?? 0,
                        ["peopleCount"] = Server.People?.People.Count ?? 0,
                        ["groupsCount"] = Server.People?.Groups.Count ?? 0,
                    }.ToJsonString(PrettyOptions));
                }
                case "set_photo_root_test":
                {
#if DEBUG
                    var dir = args["directory"]?.GetValue<string>() ?? "";
                    if (dir.Length > 0 && !Path.IsPathFullyQualified(dir))
                        throw new ArgumentException("directory must be empty (to simulate unconfigured) or an absolute path.");
                    await Server.SetPhotoRootForTestingAsync(dir);
                    return ToolText(new JsonObject
                    {
                        ["photoRoot"] = Server.Settings.PhotoRoot,
                        ["photoRootConfigured"] = Server.IsPhotoRootConfigured,
                        ["photoRootTestActive"] = Server.IsPhotoRootTestActive,
                    }.ToJsonString(PrettyOptions));
#else
                    return ToolText("Only available in Debug builds.", isError: true);
#endif
                }
                case "reset_photo_root_test":
                {
#if DEBUG
                    await Server.ResetPhotoRootTestAsync();
                    return ToolText(new JsonObject
                    {
                        ["photoRoot"] = Server.Settings.PhotoRoot,
                        ["photoRootConfigured"] = Server.IsPhotoRootConfigured,
                        ["photoRootTestActive"] = Server.IsPhotoRootTestActive,
                    }.ToJsonString(PrettyOptions));
#else
                    return ToolText("Only available in Debug builds.", isError: true);
#endif
                }
                case "inspect_media_ai":
                {
                    var mediaId = args["mediaId"]?.GetValue<long>() ?? throw new ArgumentException("mediaId is required.");
                    var info = Server.Api.InspectMediaAi(mediaId) ?? throw new InvalidOperationException("Library is not ready.");
                    var faceIds = new JsonArray();
                    foreach (var fid in info.FaceIdsInMemory)
                        faceIds.Add(fid);
                    var peopleNames = new JsonArray();
                    foreach (var name in info.MatchedPeople)
                        peopleNames.Add(name);
                    return ToolText(new JsonObject
                    {
                        ["mediaId"] = info.MediaId,
                        ["hasContentVectorInDb"] = info.HasContentVectorInDb,
                        ["hasContentVectorInMemory"] = info.HasContentVectorInMemory,
                        ["contentPending"] = info.ContentPending,
                        ["faceCountInDb"] = info.FaceCountInDb,
                        ["faceIdsInMemory"] = faceIds,
                        ["hasFaceScanInDb"] = info.HasFaceScanInDb,
                        ["facesPending"] = info.FacesPending,
                        ["facePath"] = info.FacePath,
                        ["matchedPeople"] = peopleNames,
                    }.ToJsonString(PrettyOptions));
                }
                case "render_synced":
                {
                    List<long>? ids = null;
                    if (args["mediaIds"] is JsonArray idArr)
                        ids = idArr.Select(n => n!.GetValue<long>()).ToList();
                    var rendered = await Server.SyncedPhones.RenderExternalMediaAsync(ids);
                    Server.Content?.Wake();
                    Server.People?.Wake();
                    return ToolText(new JsonObject
                    {
                        ["rendered"] = rendered,
                    }.ToJsonString(PrettyOptions));
                }
                case "organize":
                {
                    if (args["mediaIds"] is not JsonArray idArr || idArr.Count == 0)
                        throw new ArgumentException("mediaIds is required.");
                    var ids = idArr.Select(n => n!.GetValue<long>()).ToList();
                    var year = args["year"]?.GetValue<string>();
                    var folderName = args["folderName"]?.GetValue<string>();
                    var res = await Server.Api.OrganizePhonePhotosAsync(ids, year, folderName)
                        ?? throw new InvalidOperationException("No matching synced phone items were found.");
                    var targetPaths = new JsonArray();
                    foreach (var p in res.TargetPaths)
                        targetPaths.Add(p);
                    var movedIds = new JsonArray();
                    foreach (var item in res.Moved)
                        movedIds.Add(item.Id);
                    return ToolText(new JsonObject
                    {
                        ["targetPaths"] = targetPaths,
                        ["movedIds"] = movedIds,
                        ["movedCount"] = res.Moved.Count,
                        ["migratedContentVectors"] = res.MigratedContentVectors,
                        ["migratedFacePhotos"] = res.MigratedFacePhotos,
                    }.ToJsonString(PrettyOptions));
                }
                default:
                    throw new ArgumentException($"Unknown action '{action}'.");
            }
        });
        host.AddTool("sync_status", _ => Task.FromResult(ToolText(new JsonObject
        {
            ["photoRoot"] = Server.Settings.PhotoRoot,
            ["photoRootConfigured"] = Server.IsPhotoRootConfigured,
            ["phoneSyncEnabled"] = Server.Settings.PhoneSyncEnabled,
            ["excludedPhoneRelativeDirs"] = new JsonArray(
                Server.Settings.GetExcludedPhoneRelativeDirectories().Select(d => (JsonNode)JsonValue.Create(d)!).ToArray()),
            ["deviceConfigs"] = JsonSerializer.SerializeToNode(
                Server.Settings.DeviceSyncFolders, JeekPhotoJsonContext.Default.ListDeviceSyncConfig),
            ["overridden"] = Server.Sync.IsSyncRootOverridden,
            ["watchedDirectoryCount"] = Server.Sync.WatchedDirectoryCount,
            ["lanDiscoveryListening"] = Server.IsLanDiscoveryListening,
            ["lanDiscoveryPort"] = Server.LanDiscoveryPort,
            ["statuses"] = JsonSerializer.SerializeToNode(
                Server.Sync.GetStatuses(), JeekPhotoJsonContext.Default.IReadOnlyListDeviceSyncStatus),
        }.ToJsonString(PrettyOptions))));
        host.AddTool("lan_discovery_probe", async args =>
        {
            var timeoutMs = Math.Clamp(args["timeoutMs"]?.GetValue<int>() ?? 1500, 100, 5000);
            var fpPrefix = args["fpPrefix"]?.GetValue<string>() ?? Server.CertificateFingerprint[..16];
            var port = Server.SecondaryLanDiscoveryPort > 0 ? Server.SecondaryLanDiscoveryPort : Server.LanDiscoveryPort;
            var reply = await LanDiscoveryBeacon.ProbeAsync(
                service: "jeekphoto",
                fingerprintPrefix: fpPrefix,
                timeout: TimeSpan.FromMilliseconds(timeoutMs),
                discoveryPort: port,
                targetAddress: System.Net.IPAddress.Loopback);
            return ToolText(new JsonObject
            {
                ["listening"] = Server.IsLanDiscoveryListening,
                ["discoveryPort"] = Server.LanDiscoveryPort,
                ["secondaryDiscoveryPort"] = Server.SecondaryLanDiscoveryPort,
                ["probedPort"] = port,
                ["found"] = reply is not null,
                ["reply"] = reply is not null
                    ? JsonSerializer.SerializeToNode(reply, JeekPhotoJsonContext.Default.LanDiscoveryReply)
                    : null,
            }.ToJsonString(PrettyOptions));
        });
        host.AddTool("lan_discovery_discover", async args =>
        {
            var timeoutMs = Math.Clamp(args["timeoutMs"]?.GetValue<int>() ?? 1500, 100, 5000);
            var port = args["port"]?.GetValue<int>()
                ?? (Server.SecondaryLanDiscoveryPort > 0 ? Server.SecondaryLanDiscoveryPort : Server.LanDiscoveryPort);
            var servers = await LanDiscoveryBeacon.DiscoverAsync(
                service: "jeekphoto",
                timeout: TimeSpan.FromMilliseconds(timeoutMs),
                discoveryPort: port,
                targetAddress: System.Net.IPAddress.Loopback);
            return ToolText(new JsonObject
            {
                ["listening"] = Server.IsLanDiscoveryListening,
                ["discoveryPort"] = Server.LanDiscoveryPort,
                ["secondaryDiscoveryPort"] = Server.SecondaryLanDiscoveryPort,
                ["probedPort"] = port,
                ["found"] = servers.Count > 0,
                ["servers"] = JsonSerializer.SerializeToNode(servers, JeekPhotoJsonContext.Default.IReadOnlyListLanDiscoveredServer),
            }.ToJsonString(PrettyOptions));
        });
        host.AddTool("lan_pairing_state", _ => OnUiAsync(() =>
        {
            var pending = Server.LanPairing.GetActivePendingSession();
            var reqWin = CurrentApp.CurrentLanPairingWindow;
            var folderWin = CurrentApp.CurrentFolderSetupWindow;
            var (defaultPhotos, defaultScreenshots) = LanPairingService.GetDefaultSyncFolders(Server.Settings.PhotoRoot);

            JsonObject? sessionObj = null;
            var snap = pending ?? (reqWin is not null ? Server.LanPairing.GetSession(reqWin.Session.SessionId) ?? reqWin.Session : null);
            if (snap is not null)
            {
                var choicesArr = new JsonArray();
                foreach (var c in snap.Choices)
                    choicesArr.Add((JsonNode?)JsonValue.Create(c));
                sessionObj = new JsonObject
                {
                    ["sessionId"] = snap.SessionId,
                    ["deviceName"] = snap.DeviceName,
                    ["remoteAddress"] = snap.RemoteAddress,
                    ["code"] = snap.Code,
                    ["choices"] = choicesArr,
                    ["status"] = snap.Status,
                    ["reason"] = snap.Reason,
                    ["expiresAt"] = snap.ExpiresAt,
                };
            }

            JsonObject? folderObj = null;
            if (folderWin is not null)
            {
                folderObj = new JsonObject
                {
                    ["open"] = folderWin.IsVisible,
                    ["deviceId"] = folderWin.DeviceId,
                    ["deviceName"] = folderWin.DeviceName,
                    ["photosDirectory"] = folderWin.PhotosDirectory,
                    ["screenshotsDirectory"] = folderWin.ScreenshotsDirectory,
                    ["saved"] = folderWin.Saved,
                    ["lastError"] = folderWin.LastError,
                };
            }

            return ToolText(new JsonObject
            {
                ["serverPort"] = Server.Port,
                ["lanDiscoveryPort"] = Server.LanDiscoveryPort,
                ["secondaryLanDiscoveryPort"] = Server.SecondaryLanDiscoveryPort,
                ["requestWindowOpen"] = reqWin is { IsVisible: true },
                ["requestWindowStatus"] = reqWin?.CurrentStatusText,
                ["session"] = sessionObj,
                ["folderSetupWindow"] = folderObj,
                ["defaultDesktopPhotos"] = defaultPhotos,
                ["defaultDesktopScreenshots"] = defaultScreenshots,
            }.ToJsonString(PrettyOptions));
        }));
        host.AddTool("lan_pairing_action", async args =>
        {
            var action = args["action"]?.GetValue<string>() ?? "";
            switch (action)
            {
                case "reset_rate_limit":
                    Server.LanPairing.ResetRateLimits();
                    return ToolText(new JsonObject { ["ok"] = true, ["action"] = action }.ToJsonString(PrettyOptions));

                case "select_choice":
                {
                    var explicitCode = args["code"]?.GetValue<string>();
                    var pickCorrect = args["pickCorrect"]?.GetValue<bool>() ?? true;
                    return await OnUiAsync(() =>
                    {
                        var win = CurrentApp.CurrentLanPairingWindow;
                        if (win is null)
                            return ToolText("No LanPairingRequestWindow is open.", isError: true);
                        var chosen = !string.IsNullOrWhiteSpace(explicitCode)
                            ? explicitCode.Trim()
                            : pickCorrect
                                ? win.Session.Code
                                : win.DisplayedChoices.FirstOrDefault(c => c != win.Session.Code) ?? "00";
                        var decision = win.SelectChoice(chosen);
                        var folderWin = CurrentApp.CurrentFolderSetupWindow;
                        return ToolText(new JsonObject
                        {
                            ["ok"] = true,
                            ["chosenCode"] = chosen,
                            ["approved"] = decision.Approved,
                            ["status"] = decision.Status,
                            ["reason"] = decision.Reason,
                            ["approvedDeviceId"] = decision.Device?.Id,
                            ["folderSetupOpened"] = folderWin is { IsVisible: true },
                            ["defaultPhotosDirectory"] = folderWin?.PhotosDirectory,
                            ["defaultScreenshotsDirectory"] = folderWin?.ScreenshotsDirectory,
                        }.ToJsonString(PrettyOptions));
                    });
                }

                case "reject":
                    return await OnUiAsync(() =>
                    {
                        var win = CurrentApp.CurrentLanPairingWindow;
                        if (win is null)
                            return ToolText("No LanPairingRequestWindow is open.", isError: true);
                        win.RejectRequest();
                        return ToolText(new JsonObject { ["ok"] = true, ["action"] = action }.ToJsonString(PrettyOptions));
                    });

                case "save_folders":
                {
                    var photosDir = args["photosDirectory"]?.GetValue<string>();
                    var screenshotsDir = args["screenshotsDirectory"]?.GetValue<string>();
                    return await Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        var win = CurrentApp.CurrentFolderSetupWindow;
                        if (win is null)
                            return ToolText("No DeviceSyncFolderSetupWindow is open.", isError: true);
                        if (photosDir is not null)
                            win.PhotosDirectory = photosDir;
                        if (screenshotsDir is not null)
                            win.ScreenshotsDirectory = screenshotsDir;
                        var deviceId = win.DeviceId;
                        var finalPhotos = win.PhotosDirectory;
                        var finalScreenshots = win.ScreenshotsDirectory;
                        var saved = await win.SaveAsync();
                        return ToolText(new JsonObject
                        {
                            ["ok"] = saved,
                            ["deviceId"] = deviceId,
                            ["photosDirectory"] = finalPhotos,
                            ["screenshotsDirectory"] = finalScreenshots,
                            ["error"] = win.LastError,
                        }.ToJsonString(PrettyOptions));
                    });
                }

                case "skip_folders":
                    return await OnUiAsync(() =>
                    {
                        var win = CurrentApp.CurrentFolderSetupWindow;
                        if (win is null)
                            return ToolText("No DeviceSyncFolderSetupWindow is open.", isError: true);
                        win.Skip();
                        return ToolText(new JsonObject { ["ok"] = true, ["action"] = action }.ToJsonString(PrettyOptions));
                    });

                case "close_windows":
                    return await OnUiAsync(() =>
                    {
                        CurrentApp.CurrentLanPairingWindow?.Close();
                        CurrentApp.CurrentFolderSetupWindow?.Close();
                        return ToolText(new JsonObject { ["ok"] = true, ["action"] = action }.ToJsonString(PrettyOptions));
                    });

                default:
                    throw new ArgumentException($"Unknown lan_pairing_action: {action}");
            }
        });
        host.AddTool("android_lan_pairing_probe", args =>
        {
            var mode = args["mode"]?.GetValue<string>() ?? "status";
            if (mode is not ("status" or "set_target" or "foreground_check" or "scan" or "accept" or "reject"
                or "cancel" or "reset_ignored" or "set_cooldown" or "reset_cooldown" or "unpair"))
            {
                throw new ArgumentException("Invalid mode for android_lan_pairing_probe.");
            }
            var extraValue = args["value"]?.GetValue<string>();
            return AndroidProbeAsync(args, "com.tinyfish.jeekphoto.data.LanPairingDebugReceiver", mode, extraValue);
        });
        host.AddTool("android_sync_probe", args =>
        {
            var mode = args["mode"]?.GetValue<string>() ?? "status";
            if (mode is not ("status" or "enable_all" or "enable_photos" or "enable_screenshots" or "disable_all"
                or "wifi_only_on" or "wifi_only_off" or "sync_now" or "sync_now_metered" or "clear_sync_state"
                or "set_excluded_wifis" or "set_mock_wifi"))
            {
                throw new ArgumentException("Invalid mode for android_sync_probe.");
            }
            var extraValue = args["value"]?.GetValue<string>();
            return AndroidProbeAsync(args, "com.tinyfish.jeekphoto.data.SyncDebugReceiver", mode, extraValue);
        });
        host.AddTool("push_pairing_qr_image", PushPairingQrImageAsync);
        host.AddTool("server_status", _ => Task.FromResult(ToolText(
            BuildServerSnapshot().ToJsonString(PrettyOptions))));
        host.AddTool("auto_start_status", async _ =>
        {
            var host = CurrentApp.Host;
            var error = await host.AutoStartInitialization;
            var enabled = await Task.Run(AutoStart.IsEnabled);
            bool? savedEnabled = null;
            try { savedEnabled = AutoStart.SavedPreference(host.Paths.DataDirectory); }
            catch (Exception ex) { error ??= ex.Message; }
            return ToolText(new JsonObject
            {
                ["taskName"] = AutoStart.TaskName,
                ["enabled"] = enabled,
                ["savedEnabled"] = savedEnabled,
                ["defaultEnabled"] = true,
                ["initializationError"] = error,
            }.ToJsonString(PrettyOptions));
        });
        host.AddTool("firewall_status", async args =>
        {
            var host = CurrentApp.Host;
            if (args["repair"]?.GetValue<bool>() == true)
                await OnUiAsync(() => { host.EnsureFirewall(); return true; });
            var state = args["inspect"]?.GetValue<bool>() == true
                ? await host.Firewall.InspectAsync(Server.Port) : host.Firewall.Status;
            return ToolText(new JsonObject
            {
                ["state"] = state.State,
                ["port"] = state.Port,
                ["ready"] = state.Ready,
                ["error"] = state.Error,
                ["ruleName"] = state.RuleName,
                ["automaticBlockCount"] = state.AutomaticBlockCount,
                ["customBlockCount"] = state.CustomBlockCount,
                ["isAdministrator"] = Firewall.IsElevated,
            }.ToJsonString(PrettyOptions));
        });
        host.AddTool("background_activity", async args => await OnUiAsync(() =>
        {
            var governor = CurrentApp.Host.Governor;
            if (args["scenario"]?.GetValue<string>() is { } scenario)
                governor.Simulate(scenario, args["seconds"]?.GetValue<int>() ?? 60);
            var state = governor.Current;
            return ToolText(new JsonObject
            {
                ["sample"] = JsonSerializer.SerializeToNode(state.Sample, JeekPhotoJsonContext.Default.ActivitySample),
                ["reason"] = governor.Describe(),
                ["allowedParallelism"] = governor.AllowedParallelism(Server.Settings.MaxParallelism),
                ["manuallyPaused"] = Server.GenerationPaused,
                ["simulated"] = state.Simulated,
                ["probeError"] = state.ProbeError,
                ["cachedQueryRefreshes"] = Server.Library?.Database.CachedQueryRefreshes,
            }.ToJsonString(PrettyOptions));
        }));
        host.AddTool("api_request", ApiRequestAsync);
        host.AddTool("rerender_media", async args =>
        {
            var id = args["id"]?.GetValue<long>() ?? 0;
            if (Server.Images is not { } images || Server.Library?.GetMediaRecord(id) is null)
                return ToolText($"No media {id}.", isError: true);
            var ok = await images.RerenderAsync(id);
            var rev = Server.Library!.GetMediaItems([id]).FirstOrDefault()?.ImageRev;
            return ToolText(ok ? $"Rendered media {id} again; imageRev is now {rev}." : $"Rendering media {id} failed.", isError: !ok);
        });
        host.AddTool("content_search", args => Task.Run(() =>
        {
            var query = args["query"]?.GetValue<string>() ?? "";
            var limit = Math.Clamp(args["limit"]?.GetValue<int>() ?? 40, 1, 300);
            if (Server.Content is not { Available: true } content || Server.Library is not { } library)
                return ToolText("Content search is not available (no model, or the library is not running).", isError: true);
            var watch = Stopwatch.StartNew();
            var matches = content.Search(query);
            var elapsed = watch.ElapsedMilliseconds;
            var shown = matches.Take(limit).ToList();
            var result = new JsonObject
            {
                ["query"] = query,
                ["count"] = matches.Count,
                ["elapsedMs"] = elapsed,
                ["matches"] = new JsonArray(shown.Select(m => (JsonNode)new JsonObject
                {
                    ["id"] = m.Id,
                    ["score"] = Math.Round(m.Score, 4),
                    ["path"] = library.GetMediaRecord(m.Id)?.RelPath,
                }).ToArray()),
            };
            if (args["sheet"]?.GetValue<bool>() == true && shown.Count > 0 && Server.Images is { } images)
                result["sheet"] = ContactSheet.Write(shown.Select(m => (images.ThumbPathOf(m.Id), $"{m.Score:F3}")).ToList(), query);
            return ToolText(result.ToJsonString(PrettyOptions));
        }));
        host.AddTool("people_sheet", args => Task.Run(() =>
        {
            if (Server.People is not { Available: true } people || Server.Images is not { } images)
                return ToolText("People are not available (no face models, or the library is not running).", isError: true);
            var entry = args["person"]?.GetValue<string>() is { } person ? people.FindPerson(person)
                : args["group"] is { } group ? people.FindGroup(group.GetValue<long>()) : null;
            if (entry is null)
                return ToolText("No such person or group.", isError: true);
            var count = Math.Clamp(args["count"]?.GetValue<int>() ?? 96, 1, 240);
            var random = new Random(1);
            var faces = entry.FaceIds.OrderBy(_ => random.Next()).Take(count).Order()
                .Select(id => people.FindFace(id) is { } f ? (f, id) : default).Where(f => f.id != 0)
                .Select(f => (images.PreviewPathOf(f.f.MediaId, false), f.f, f.id)).ToList();
            var path = ContactSheet.WriteFaces(faces.Select(f => (File.Exists(f.Item1) ? f.Item1 : images.PreviewPathOf(f.f.MediaId, true), f.f.X, f.f.Y, f.f.W, f.f.H)).ToList(),
                $"{(entry.Name.Length > 0 ? entry.Name : "group")}_{entry.Id}");
            return ToolText($"{entry.FaceIds.Count} faces in {entry.MediaIds.Count} items; sheet: {path}");
        }));
        host.AddTool("install_models", args =>
        {
            var models = CurrentApp.Host.Models;
            if (args["cancel"]?.GetValue<bool>() == true)
                models.Cancel();
            else if (args["start"]?.GetValue<bool>() ?? true)
                models.Start();
            return Task.FromResult(ToolText(new JsonObject
            {
                ["running"] = models.Running,
                ["message"] = models.Message,
                ["contentAvailable"] = Server.Content?.Available ?? false,
                ["peopleAvailable"] = Server.People?.Available ?? false,
            }.ToJsonString(PrettyOptions)));
        });
        host.AddTool("regroup_faces", _ => Task.Run(() =>
        {
            if (Server.People is not { Available: true } people)
                return ToolText("People are not available.", isError: true);
            var watch = Stopwatch.StartNew();
            people.Regroup(CancellationToken.None);
            return ToolText($"Regrouped {people.FaceCount} faces in {watch.Elapsed.TotalSeconds:F0}s: {people.People.Count} named people, {people.Groups.Count} unnamed groups.");
        }));
        host.AddTool("media_file_state", args =>
        {
            var id = args["id"]?.GetValue<long>() ?? 0;
            if (Server.Library is not { } library || library.GetMediaRecord(id) is not { } media)
                return Task.FromResult(ToolText($"No media {id}.", isError: true));
            var path = library.ToFullPath(media.RelPath);
            var info = new FileInfo(path);
            string sha256;
            using (var stream = File.OpenRead(path))
                sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream))[..16];
            byte[]? orientationBytes = media.MediaFormat is JeekPhoto.Core.Library.MediaFormat.Jpeg or JeekPhoto.Core.Library.MediaFormat.Heic
                && info.Length <= 100 * 1024 * 1024
                ? File.ReadAllBytes(path)
                : null;
            var item = library.GetMediaItems([id]).FirstOrDefault();
            var state = new JsonObject
            {
                ["path"] = media.RelPath,
                ["fileOrientation"] = orientationBytes is not null
                    ? JeekPhoto.Core.Imaging.LosslessRotation.ReadOrientation(orientationBytes, media.MediaFormat)
                    : 1,
                ["fileExifOrientation"] = orientationBytes is not null && media.MediaFormat == JeekPhoto.Core.Library.MediaFormat.Heic
                    ? JeekPhoto.Core.Imaging.LosslessRotation.ReadHeifExifOrientation(orientationBytes)
                    : null,
                ["fileSize"] = info.Length,
                ["created"] = info.CreationTime.ToString("O"),
                ["modified"] = info.LastWriteTime.ToString("O"),
                ["sha256"] = sha256,
                ["indexOrientation"] = media.Orientation,
                ["indexSize"] = media.Size,
                ["indexMtimeMatches"] = media.Mtime == info.LastWriteTimeUtc.Ticks,
                ["width"] = media.Width,
                ["height"] = media.Height,
                ["version"] = item?.Version,
                ["imageRev"] = item?.ImageRev,
                ["companion"] = media.Companion,
            };
            return Task.FromResult(ToolText(state.ToJsonString(PrettyOptions)));
        });
        return host;
    }

    private static Task<T> OnUiAsync<T>(Func<T> func) => Host.OnUiAsync(func);

    private static JsonObject ToolText(string text, bool isError = false) => McpHost.ToolText(text, isError);

    private static App CurrentApp => (App)Application.Current!;

    private static PhotoServer Server => CurrentApp.Host.Server;

    #region Roots

    private static IClassicDesktopStyleApplicationLifetime? Desktop =>
        Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "Trimming",
        "IL2075",
        Justification = "Best-effort tray click simulation for diagnostics.")]
    private static JsonObject ClickTrayIconOnUi()
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var icon = TrayIcon.GetIcons(CurrentApp)?.FirstOrDefault()
            ?? throw new InvalidOperationException("No tray icon registered.");
        var impl = typeof(TrayIcon).GetField("_impl", flags)?.GetValue(icon);
        var onClicked = impl?.GetType().GetProperty("OnClicked", flags)?.GetValue(impl) as Action;
        if (onClicked is not null)
        {
            onClicked();
        }
        else
        {
            var clicked = typeof(TrayIcon).GetField("Clicked", flags)?.GetValue(icon) as EventHandler
                ?? throw new InvalidOperationException("Tray icon has no Clicked handler.");
            clicked(icon, EventArgs.Empty);
        }

        return new JsonObject
        {
            ["browserOpen"] = CurrentApp.Browser is { IsVisible: true },
            ["browserTitle"] = CurrentApp.Browser?.Title,
            ["mainWindowOpen"] = Desktop?.MainWindow is { IsVisible: true },
            ["mainWindowTitle"] = Desktop?.MainWindow?.Title,
        };
    }

    private static Visual ResolveVisualRoot(string path)
    {
        var trimmed = path.Trim();
        string? controlName = null;
        string rootName = trimmed;
        int hashIndex = trimmed.IndexOf('#');
        if (hashIndex >= 0)
        {
            rootName = trimmed[..hashIndex].TrimEnd('.');
            controlName = trimmed[(hashIndex + 1)..].Trim();
        }

        Visual root = rootName switch
        {
            "" or "MainWindow" => Desktop?.MainWindow
                ?? throw new InvalidOperationException("The main window is not open; call show_main_window first."),
            "Browser" => CurrentApp.Browser
                ?? throw new InvalidOperationException("The browser window is not open; call show_browser first."),
            "RemoteBrowser" => _remoteBrowser
                ?? throw new InvalidOperationException("The remote browser is not open; call show_browser with remote=true first."),
            "MobileDownloadWindow" => (Visual?)Views.ServerMobileDownloadWindow.Current
                ?? throw new InvalidOperationException("The mobile download window is not open; call show_mobile_download_window first."),
            "AboutWindow" => AboutWindow.Current
                ?? throw new InvalidOperationException("The about window is not open; call show_about_window first."),
            _ => Desktop?.Windows.FirstOrDefault(w =>
                    w.GetType().Name.Equals(rootName, StringComparison.OrdinalIgnoreCase)
                    || (w.Title?.Equals(rootName, StringComparison.OrdinalIgnoreCase) ?? false))
                ?? throw new InvalidOperationException($"Unknown visual root '{rootName}'."),
        };

        if (!string.IsNullOrEmpty(controlName))
        {
            return FindDescendantByName(root, controlName)
                   ?? throw new InvalidOperationException($"Control '#{controlName}' not found under '{rootName}'.");
        }

        return root;
    }

    private static Visual? FindDescendantByName(Visual root, string name)
    {
        var queue = new Queue<Visual>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var visual = queue.Dequeue();
            if (visual is StyledElement styled && styled.Name == name)
                return visual;
            foreach (var child in visual.GetVisualChildren())
                queue.Enqueue(child);
        }

        return null;
    }

    #endregion

    #region Describe

    private static string BuildDescribeText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"JeekPhoto MCP server (version {AppVersion.Current}, display={AppVersion.DisplayText}, isDev={AppVersion.IsDev}).");
        sb.AppendLine($"TrayText: {CurrentApp.TrayText}");
        sb.AppendLine($"InstanceId: {DebugInstanceContext.InstanceId}");
        sb.AppendLine($"WorkspaceRoot: {DebugInstanceContext.WorkspaceRoot}");
        sb.AppendLine($"ProcessId: {Environment.ProcessId}");
        sb.AppendLine($"Pipe: \\\\.\\pipe\\{Host.PipeName}");
        sb.AppendLine($"Process uptime: {DateTime.Now - Process.GetCurrentProcess().StartTime:hh\\:mm\\:ss}");
        sb.AppendLine($"Log file: {LogManager.CurrentRollingLogFile}");
        sb.AppendLine($"HTTPS: https://127.0.0.1:{Server.Port} (listening={Server.IsRunning})");
        sb.AppendLine($"Data: {CurrentApp.Host.Paths.DataDirectory}");
        sb.AppendLine($"Cache: {Server.CacheDirectory}");
        sb.AppendLine();

        if (Desktop is { } desktop)
        {
            sb.AppendLine($"Windows ({desktop.Windows.Count}):");
            foreach (var window in desktop.Windows)
            {
                var screen = window.Screens?.ScreenFromWindow(window) ?? window.Screens?.Primary;
                var screenInfo = screen is null
                    ? ""
                    : $" WorkingArea={screen.WorkingArea} Scaling={screen.Scaling}";
                sb.AppendLine($"- {window.GetType().Name} \"{window.Title}\" Visible={window.IsVisible} " +
                              $"State={window.WindowState} Position={window.Position} ClientSize={window.ClientSize} " +
                              $"FrameSize={window.FrameSize}{screenInfo}");
            }
        }

        return sb.ToString();
    }

    private static JsonObject BuildServerSnapshot() => new()
    {
        ["trayText"] = CurrentApp.TrayText,
        ["keepingAwake"] = SleepGuard.IsHolding,
        ["lastPhoneRequest"] = Server.LastPhoneRequest,
        ["autoStartTask"] = AutoStart.TaskName,
        ["status"] = JsonSerializer.SerializeToNode(Server.GetStatus(), JeekPhotoJsonContext.Default.ServerStatus),
        ["fingerprint"] = Server.CertificateFingerprint,
        ["cacheDirectory"] = Server.CacheDirectory,
        ["settings"] = new JsonObject
        {
            ["ServerEnabled"] = Server.Settings.ServerEnabled,
            ["PhotoRoot"] = Server.Settings.PhotoRoot,
            ["CacheDirectory"] = Server.Settings.CacheDirectory,
            ["Port"] = Server.Settings.Port,
            ["PublicHost"] = Server.Settings.PublicHost,
            ["PublicPort"] = Server.Settings.PublicPort,
            ["ServerName"] = Server.Settings.ServerName,
            ["MaxParallelism"] = Server.Settings.MaxParallelism,
        },
    };

    #endregion

    #region Avalonia tools

    private const int MaxVisualNodes = 2000;

    private static async Task<JsonObject> ViewerProbeAsync(JsonObject args)
    {
        var action = args["action"]?.GetValue<string>() ?? "status";
        var path = args["path"]?.GetValue<string>() ?? "Browser";
        var result = await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (ResolveVisualRoot(path) is not BrowserWindow win)
                throw new InvalidOperationException($"'{path}' is not a BrowserWindow.");
            var browser = win.Browser;
            JsonObject? contextMenuProbe = null;

            switch (action)
            {
                case "status":
                    break;
                case "select_tab":
                {
                    var tabName = args["tab"]?.GetValue<string>() ?? throw new ArgumentException("tab is required.");
                    if (!Enum.TryParse<JeekPhoto.Client.ViewModels.BrowserTab>(tabName, ignoreCase: true, out var targetTab))
                        throw new ArgumentException($"Unknown tab '{tabName}'.");
                    browser.SelectTab(targetTab);
                    if (browser.Page is { } page)
                        await page.LoadAsync(silent: false);
                    break;
                }
                case "open_folder":
                {
                    var folderId = args["folderId"]?.GetValue<long>() ?? 0;
                    var favorites = args["favorites"]?.GetValue<bool>() ?? browser.FavoritesOnly;
                    if (browser.FavoritesOnly != favorites)
                        browser.ToggleFavoritesCommand.Execute(null);
                    browser.OpenFolder(folderId);
                    if (browser.Page is { } folderPage)
                        await folderPage.LoadAsync(silent: false);
                    break;
                }
                case "select_phone_device":
                {
                    var deviceId = args["deviceId"]?.GetValue<string>() ?? throw new ArgumentException("deviceId is required.");
                    if (browser.Tab != JeekPhoto.Client.ViewModels.BrowserTab.PhonePhotos)
                        browser.SelectTab(JeekPhoto.Client.ViewModels.BrowserTab.PhonePhotos);
                    var pp = browser.Page as JeekPhoto.Client.ViewModels.PhonePhotosViewModel
                        ?? throw new InvalidOperationException("PhonePhotos page is not active.");
                    if (pp.RawDevices.Count == 0)
                        await pp.LoadAsync(silent: false);
                    pp.SelectDevice(deviceId);
                    await pp.LoadAsync(silent: false);
                    break;
                }
                case "select_phone_category":
                {
                    var catName = args["category"]?.GetValue<string>() ?? throw new ArgumentException("category is required.");
                    if (!Enum.TryParse<JeekPhoto.Core.Api.SyncCategory>(catName, ignoreCase: true, out var cat))
                        throw new ArgumentException($"Unknown category '{catName}'.");
                    if (browser.Tab != JeekPhoto.Client.ViewModels.BrowserTab.PhonePhotos)
                        browser.SelectTab(JeekPhoto.Client.ViewModels.BrowserTab.PhonePhotos);
                    var pp = browser.Page as JeekPhoto.Client.ViewModels.PhonePhotosViewModel
                        ?? throw new InvalidOperationException("PhonePhotos page is not active.");
                    if (pp.RawDevices.Count == 0)
                        await pp.LoadAsync(silent: false);
                    pp.SelectCategory(cat);
                    await pp.LoadAsync(silent: false);
                    break;
                }
                case "open_phone_media":
                {
                    var index = args["index"]?.GetValue<int>() ?? 0;
                    var pp = browser.Page as JeekPhoto.Client.ViewModels.PhonePhotosViewModel
                        ?? throw new InvalidOperationException("PhonePhotos page is not active.");
                    if (pp.Count == 0)
                        await pp.LoadAsync(silent: false);
                    if (index < 0 || index >= pp.Count)
                        throw new ArgumentOutOfRangeException(nameof(index), $"Index {index} out of range (count={pp.Count}).");
                    if (pp.Sections.Count > 0 && pp.Sections[0].Tag is string firstDay)
                        await pp.LoadDayAsync(firstDay);
                    if (pp.ItemAt(index) is null)
                    {
                        foreach (var sec in pp.Sections)
                        {
                            if (index >= sec.Offset && index < sec.Offset + sec.Count && sec.Tag is string day)
                            {
                                await pp.LoadDayAsync(day);
                                break;
                            }
                        }
                    }
                    browser.OpenViewer(pp, index);
                    break;
                }
                case "toggle_busy_days":
                {
                    var pp = browser.Page as JeekPhoto.Client.ViewModels.PhonePhotosViewModel
                        ?? throw new InvalidOperationException("PhonePhotos page is not active.");
                    pp.ToggleBusyDaysCommand.Execute(null);
                    break;
                }
                case "organize_selected":
                case "organize_current":
                case "organize_day":
                {
                    var cancelOrganize = args["cancelOrganize"]?.GetValue<bool>() == true;
                    var explicitYear = args["year"]?.GetValue<string>();
                    var explicitFolder = args["folderName"]?.GetValue<string>();
                    var explicitLocation = args["location"]?.GetValue<string>();
                    var explicitNote = args["note"]?.GetValue<string>();
                    var autoConfirmOrganize = args["autoConfirmOrganize"]?.GetValue<bool>() != false;

                    var originalPickOrganize = browser.PickOrganizeTarget;
                    JsonObject? organizeDialogInfo = null;

                    if (autoConfirmOrganize || cancelOrganize || explicitYear is not null || explicitFolder is not null || explicitLocation is not null || explicitNote is not null)
                    {
                        browser.PickOrganizeTarget = async (targetItems, queryExisting) =>
                        {
                            var defaults = JeekPhoto.Core.Api.PhoneOrganizeNaming.ComputeDefaults(targetItems.Select(i => i.TakenAt));
                            var form = JeekPhoto.Core.Api.OrganizeFolderFormState.Create(defaults);
                            if (form.QueryPrefix is { } prefix && JeekPhoto.Core.Api.PhoneOrganizeNaming.ValidateYear(form.TrimmedYear) is null)
                            {
                                var resp = await queryExisting(form.TrimmedYear, prefix);
                                form = form.OnExistingFoldersLoaded(resp.ExistingFolders ?? []);
                            }
                            if (explicitLocation is not null)
                                form = form.OnLocationChanged(explicitLocation);
                            if (explicitNote is not null)
                                form = form.OnNoteChanged(explicitNote);
                            if (explicitYear is not null)
                                form = form.OnYearChanged(explicitYear);
                            if (explicitFolder is not null)
                                form = form.OnFolderNameChanged(explicitFolder);

                            var existingArr = new JsonArray();
                            foreach (var ef in form.ExistingFolders)
                                existingArr.Add(ef);
                            organizeDialogInfo = new JsonObject
                            {
                                ["daySummary"] = defaults.DaySummary,
                                ["defaultYear"] = defaults.Year,
                                ["datePrefix"] = defaults.DatePrefix,
                                ["existingFolders"] = existingArr,
                                ["autoSelectedFolder"] = form.AutoSelectedFolder,
                                ["finalYear"] = form.TrimmedYear,
                                ["finalFolderName"] = form.TrimmedFolder,
                                ["matchesExisting"] = form.MatchesExisting,
                            };

                            if (cancelOrganize)
                                return null;
                            return new JeekPhoto.Client.Views.OrganizePickResult(form.TrimmedYear, form.TrimmedFolder);
                        };
                    }

                    try
                    {
                        if (action == "organize_current")
                        {
                            var vm = browser.Viewer ?? throw new InvalidOperationException("Viewer is not open.");
                            await vm.OrganizeCommand.ExecuteAsync(null);
                        }
                        else if (action == "organize_day")
                        {
                            var pp = browser.Page as JeekPhoto.Client.ViewModels.PhonePhotosViewModel
                                ?? throw new InvalidOperationException("PhonePhotos page is not active.");
                            var day = args["day"]?.GetValue<string>()
                                ?? (pp.Sections.Count > 0 ? pp.Sections[0].Tag as string : null)
                                ?? throw new InvalidOperationException("No day section available to organize.");
                            await pp.OrganizeDayAsync(day);
                        }
                        else
                        {
                            var pp = browser.Page as JeekPhoto.Client.ViewModels.PhonePhotosViewModel
                                ?? throw new InvalidOperationException("PhonePhotos page is not active.");
                            var items = new List<JeekPhoto.Core.Api.MediaItem>();
                            for (var i = 0; i < pp.Count; i++)
                            {
                                if (pp.ItemAt(i) is { } it && pp.Selection.Contains(it.Id))
                                    items.Add(it);
                            }
                            if (items.Count == 0 && args["mediaId"]?.GetValue<long>() is { } explicitId)
                                items.AddRange(await browser.Session.Source.LookupMediaAsync([explicitId]));
                            if (await browser.OrganizePhonePhotosAsync(items))
                                pp.ClearSelection();
                        }
                    }
                    finally
                    {
                        browser.PickOrganizeTarget = originalPickOrganize;
                    }

                    if (organizeDialogInfo is not null)
                        args["__organizeDialog"] = organizeDialogInfo;
                    break;
                }
                case "refresh":
                    await browser.RefreshCommand.ExecuteAsync(null);
                    break;
                case "open_media":
                {
                    var mediaId = args["mediaId"]?.GetValue<long>() ?? throw new ArgumentException("mediaId is required.");
                    await browser.OpenMediaAsync(mediaId);
                    break;
                }
                case "open_folder_media":
                {
                    var folderId = args["folderId"]?.GetValue<long>() ?? throw new ArgumentException("folderId is required.");
                    var mediaId = args["mediaId"]?.GetValue<long>() ?? throw new ArgumentException("mediaId is required.");
                    var items = await browser.Session.Source.GetFolderMediaAsync(folderId, recursive: false, favorites: false)
                        ?? throw new InvalidOperationException($"Folder {folderId} returned no media.");
                    var index = -1;
                    for (var i = 0; i < items.Count; i++)
                    {
                        if (items[i].Id == mediaId)
                        {
                            index = i;
                            break;
                        }
                    }
                    if (index < 0)
                        throw new InvalidOperationException($"Media {mediaId} not found in folder {folderId}.");
                    browser.OpenViewer(new JeekPhoto.Client.Models.FixedMediaList(items), index);
                    break;
                }
                case "play":
                {
                    var vm = browser.Viewer ?? throw new InvalidOperationException("Viewer is not open.");
                    await vm.PlayCommand.ExecuteAsync(null);
                    break;
                }
                case "click_play":
                {
                    var btn = FindDescendantByName(win, "PlayButton") as Button
                        ?? throw new InvalidOperationException("PlayButton not found.");
                    btn.Focus();
                    if (btn.Command?.CanExecute(btn.CommandParameter) == true)
                        btn.Command.Execute(btn.CommandParameter);
                    break;
                }
                case "toggle_toolbar":
                    (browser.Viewer ?? throw new InvalidOperationException("Viewer is not open.")).ToggleToolbar();
                    break;
                case "click_floating_back":
                {
                    var btn = FindDescendantByName(win, "FloatingBackButton") as Button
                        ?? throw new InvalidOperationException("FloatingBackButton not found.");
                    if (!btn.IsVisible)
                        throw new InvalidOperationException("FloatingBackButton is not visible.");
                    btn.Focus();
                    if (btn.Command?.CanExecute(btn.CommandParameter) == true)
                        btn.Command.Execute(btn.CommandParameter);
                    break;
                }
                case "click_stage":
                case "double_click_stage":
                case "drag_stage":
                case "right_click_stage":
                {
                    _ = browser.Viewer ?? throw new InvalidOperationException("Viewer is not open.");
                    var stageCtrl = FindDescendantByName(win, "Stage") as Control
                        ?? throw new InvalidOperationException("Stage not found.");
                    var hdrViewCtrl = FindDescendantByName(win, "HdrView") as JeekPhoto.Client.Controls.HdrPhotoView;
                    var hdrSurfaceCtrl = FindDescendantByName(win, "HdrSurface") as JeekPhoto.Client.Controls.NativeSurface;
                    var targetHwnd = hdrViewCtrl is { IsVisible: true } && hdrSurfaceCtrl is { Handle: var hdrHwnd } && hdrHwnd != IntPtr.Zero
                        ? hdrHwnd
                        : win.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                    if (targetHwnd == IntPtr.Zero)
                        throw new InvalidOperationException("Target window handle is unavailable.");

                    var xRatio = Math.Clamp(args["xRatio"]?.GetValue<double>() ?? 0.5, 0.05, 0.95);
                    var yRatio = Math.Clamp(args["yRatio"]?.GetValue<double>() ?? 0.5, 0.05, 0.95);
                    var waitMs = Math.Clamp(args["waitMs"]?.GetValue<int>() ?? 380, 0, 5000);
                    var startLocal = new Point(stageCtrl.Bounds.Width * xRatio, stageCtrl.Bounds.Height * yRatio);
                    var startClient = ToClientPoint(stageCtrl, startLocal, targetHwnd);
                    var startLParam = MakeMouseLParam(startClient.X, startClient.Y);

                    if (action == "click_stage")
                    {
                        PostMessage(targetHwnd, WmMouseMove, IntPtr.Zero, startLParam);
                        PostMessage(targetHwnd, WmLButtonDown, (IntPtr)MkLButton, startLParam);
                        await Task.Delay(25);
                        PostMessage(targetHwnd, WmLButtonUp, IntPtr.Zero, startLParam);
                        if (waitMs > 0)
                            await Task.Delay(waitMs);
                    }
                    else if (action == "double_click_stage")
                    {
                        PostMessage(targetHwnd, WmMouseMove, IntPtr.Zero, startLParam);
                        PostMessage(targetHwnd, WmLButtonDown, (IntPtr)MkLButton, startLParam);
                        await Task.Delay(20);
                        PostMessage(targetHwnd, WmLButtonUp, IntPtr.Zero, startLParam);
                        await Task.Delay(40);
                        PostMessage(targetHwnd, WmLButtonDown, (IntPtr)MkLButton, startLParam);
                        await Task.Delay(20);
                        PostMessage(targetHwnd, WmLButtonUp, IntPtr.Zero, startLParam);
                        if (waitMs > 0)
                            await Task.Delay(waitMs);
                    }
                    else if (action == "drag_stage")
                    {
                        var dragDx = args["dragDx"]?.GetValue<double>() ?? 80;
                        var dragDy = args["dragDy"]?.GetValue<double>() ?? 40;
                        PostMessage(targetHwnd, WmMouseMove, IntPtr.Zero, startLParam);
                        PostMessage(targetHwnd, WmLButtonDown, (IntPtr)MkLButton, startLParam);
                        await Task.Delay(20);
                        IntPtr endLParam = startLParam;
                        const int steps = 4;
                        for (var step = 1; step <= steps; step++)
                        {
                            var frac = (double)step / steps;
                            var pt = ToClientPoint(stageCtrl, new Point(startLocal.X + dragDx * frac, startLocal.Y + dragDy * frac), targetHwnd);
                            endLParam = MakeMouseLParam(pt.X, pt.Y);
                            PostMessage(targetHwnd, WmMouseMove, (IntPtr)MkLButton, endLParam);
                            await Task.Delay(15);
                        }
                        PostMessage(targetHwnd, WmLButtonUp, IntPtr.Zero, endLParam);
                        if (waitMs > 0)
                            await Task.Delay(waitMs);
                    }
                    else if (action == "right_click_stage")
                    {
                        PostMessage(targetHwnd, WmMouseMove, IntPtr.Zero, startLParam);
                        PostMessage(targetHwnd, WmRButtonDown, (IntPtr)MkRButton, startLParam);
                        await Task.Delay(25);
                        PostMessage(targetHwnd, WmRButtonUp, IntPtr.Zero, startLParam);
                        await Task.Delay(Math.Max(120, Math.Min(waitMs, 500)));
                    }
                    break;
                }
                case "next":
                    (browser.Viewer ?? throw new InvalidOperationException("Viewer is not open.")).Next();
                    break;
                case "previous":
                    (browser.Viewer ?? throw new InvalidOperationException("Viewer is not open.")).Previous();
                    break;
                case "close":
                    browser.CloseViewer();
                    break;
                case "grid_context_menu":
                {
                    var page = browser.Page ?? throw new InvalidOperationException("No active page.");
                    var desiredKind = args["kind"]?.GetValue<string>();
                    var requestedId = args["mediaId"]?.GetValue<long>();
                    JeekPhoto.Core.Api.MediaItem? target = null;
                    if (requestedId is { } explicitId)
                    {
                        var found = await browser.Session.Source.LookupMediaAsync([explicitId]);
                        target = found.FirstOrDefault();
                    }

                    if (target is null)
                    {
                        var grid = win.GetVisualDescendants().OfType<JeekPhoto.Client.Controls.MediaGrid>().FirstOrDefault(g => g.IsEffectivelyVisible)
                            ?? win.GetVisualDescendants().OfType<JeekPhoto.Client.Controls.MediaGrid>().FirstOrDefault();
                        if (grid?.Sections is { } sections)
                        {
                            foreach (var sec in sections)
                            {
                                for (var i = 0; i < sec.Count; i++)
                                {
                                    if (sec.ItemAt(i) is not { } candidate)
                                        continue;
                                    if (!string.IsNullOrEmpty(desiredKind)
                                        && !string.Equals(candidate.Kind.ToString(), desiredKind, StringComparison.OrdinalIgnoreCase))
                                        continue;
                                    target = candidate;
                                    break;
                                }

                                if (target is not null)
                                    break;
                            }
                        }
                    }

                    if (target is null)
                        throw new InvalidOperationException("No matching media item found in the active grid.");

                    var menu = JeekPhoto.Client.Views.GridActions.ContextMenuFor(page, target);
                    contextMenuProbe = await ProbeContextMenuAsync(menu, target, browser.Session.Source.LocalPath(target.Id), args["invoke"]?.GetValue<string>(), isViewer: false);
                    break;
                }
                case "viewer_context_menu":
                {
                    var viewerVm = browser.Viewer ?? throw new InvalidOperationException("Viewer is not open.");
                    var viewerView = win.GetVisualDescendants().OfType<ViewerView>().FirstOrDefault()
                        ?? throw new InvalidOperationException("ViewerView is not attached.");
                    var target = viewerVm.Item ?? throw new InvalidOperationException("Viewer has no active item.");
                    var menu = viewerView.BuildContextMenu() ?? throw new InvalidOperationException("Viewer context menu could not be built.");
                    contextMenuProbe = await ProbeContextMenuAsync(menu, target, browser.Session.Source.LocalPath(target.Id), args["invoke"]?.GetValue<string>(), isViewer: true);
                    break;
                }
                default:
                    throw new ArgumentException($"Unknown action '{action}'.");
            }

            var viewer = browser.Viewer;
            var view = win.GetVisualDescendants().OfType<ViewerView>().FirstOrDefault();
            var player = view?.GetVisualDescendants().OfType<JeekPhoto.Client.Controls.VideoPlayer>().FirstOrDefault();
            var zoomImage = FindDescendantByName(win, "Image") as JeekPhoto.Client.Controls.ZoomImage;
            var image = zoomImage as Control;
            var toolbar = FindDescendantByName(win, "Toolbar") as Control;
            var stage = FindDescendantByName(win, "Stage") as Control;
            var floatingBackBtn = FindDescendantByName(win, "FloatingBackButton") as Control;
            var hdrView = FindDescendantByName(win, "HdrView") as JeekPhoto.Client.Controls.HdrPhotoView;
            var hdrBackPopup = FindDescendantByName(win, "HdrBackPopup") as Avalonia.Controls.Primitives.Popup;
            var prevBtn = FindDescendantByName(win, "PreviousButton") as Control;
            var nextBtn = FindDescendantByName(win, "NextButton") as Control;
            var toolbarPrevBtn = FindDescendantByName(win, "ToolbarPreviousButton") as Control;
            var toolbarNextBtn = FindDescendantByName(win, "ToolbarNextButton") as Control;
            var playBtn = FindDescendantByName(win, "PlayButton") as Control;
            var videoCover = FindDescendantByName(win, "VideoCover") as Control;
            var focused = win.FocusManager?.GetFocusedElement();
            var win32Focus = GetWin32Focus();
            var rootHwnd = win.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            var snapshot = player?.GetPlaybackSnapshot();
            var phoneTab = FindDescendantByName(win, "PhonePhotosTab") as RadioButton;
            JsonObject? phonePhotosObj = null;
            if (browser.Page is JeekPhoto.Client.ViewModels.PhonePhotosViewModel phonePage)
            {
                var devArr = new JsonArray();
                foreach (var d in phonePage.Devices)
                {
                    devArr.Add(new JsonObject
                    {
                        ["deviceId"] = d.DeviceId,
                        ["deviceName"] = d.DeviceName,
                        ["totalCount"] = d.TotalCount,
                        ["syncActive"] = d.SyncActive,
                        ["statusText"] = d.StatusText,
                        ["isSelected"] = d.IsSelected,
                    });
                }
                var catArr = new JsonArray();
                foreach (var c in phonePage.Categories)
                {
                    catArr.Add(new JsonObject
                    {
                        ["category"] = c.Category.ToString(),
                        ["label"] = c.Label,
                        ["mediaCount"] = c.MediaCount,
                        ["directoryExists"] = c.DirectoryExists,
                        ["isSelected"] = c.IsSelected,
                    });
                }
                var busyDaysBtn = FindDescendantByName(win, "BusyDaysFilterButton") as Control;
                var selActionsArr = new JsonArray();
                foreach (var act in phonePage.SelectionActions)
                    selActionsArr.Add(act.Label);
                phonePhotosObj = new JsonObject
                {
                    ["hasDevices"] = phonePage.HasDevices,
                    ["canOrganize"] = phonePage.CanOrganize,
                    ["busyDaysButtonVisible"] = busyDaysBtn?.IsVisible,
                    ["selectionActionLabels"] = selActionsArr,
                    ["selectedDeviceId"] = phonePage.SelectedDeviceId,
                    ["selectedDeviceName"] = phonePage.SelectedDeviceName,
                    ["selectedCategory"] = phonePage.SelectedCategory.ToString(),
                    ["totalCount"] = phonePage.TotalCount,
                    ["indexing"] = phonePage.Indexing,
                    ["statusBadge"] = phonePage.StatusBadge,
                    ["emptyText"] = phonePage.EmptyText,
                    ["error"] = phonePage.Error,
                    ["showConfigureSyncAction"] = phonePage.ShowConfigureSyncAction,
                    ["dayCount"] = phonePage.Sections.Count,
                    ["onlyBusyDays"] = phonePage.OnlyBusyDays,
                    ["firstDayActionLabel"] = phonePage.Sections.Count > 0 ? phonePage.Sections[0].ActionLabel : null,
                    ["devices"] = devArr,
                    ["categories"] = catArr,
                };
            }

            JsonObject? folderObj = null;
            if (browser.Page is JeekPhoto.Client.ViewModels.FolderPageViewModel folderVm)
            {
                var firstIds = new JsonArray();
                for (var i = 0; i < Math.Min(10, folderVm.Items.Count); i++)
                {
                    if (folderVm.Items.ItemAt(i) is { } fi)
                        firstIds.Add(fi.Id);
                }
                var childIds = new JsonArray();
                foreach (var child in folderVm.Detail?.Children ?? [])
                    childIds.Add(child.Id);
                folderObj = new JsonObject
                {
                    ["folderId"] = folderVm.FolderId,
                    ["favoritesOnly"] = folderVm.FavoritesOnly,
                    ["directCount"] = folderVm.Detail?.Folder.MediaCount,
                    ["totalCount"] = folderVm.Detail?.Folder.TotalCount,
                    ["childFolderCount"] = folderVm.Cards.Count,
                    ["childFolderIds"] = childIds,
                    ["mediaCount"] = folderVm.Items.Count,
                    ["sectionItemCount"] = folderVm.Sections.Sum(sec => sec.Count),
                    ["mediaHeader"] = folderVm.MediaHeader,
                    ["emptyText"] = folderVm.EmptyText,
                    ["error"] = folderVm.Error,
                    ["firstItemIds"] = firstIds,
                };
            }

            var organizeBtn = FindDescendantByName(win, "OrganizeButton") as Control;
            return new JsonObject
            {
                ["tab"] = browser.Tab.ToString(),
                ["pageTitle"] = browser.Page?.Title,
                ["pageSubtitle"] = browser.Page?.Subtitle,
                ["canGoBack"] = browser.CanGoBack,
                ["cellSize"] = browser.CellSize,
                ["selectionCount"] = browser.Page?.Selection.Count ?? 0,
                ["toast"] = browser.Toast,
                ["photoRootConfigured"] = Server.IsPhotoRootConfigured,
                ["canOrganizePhonePhotos"] = browser.CanOrganizePhonePhotos,
                ["organizeDialogPrompted"] = args.ContainsKey("__organizeDialog"),
                ["organizeDialog"] = args["__organizeDialog"]?.DeepClone(),
                ["viewerCanOrganize"] = viewer?.CanOrganizePhonePhoto,
                ["viewerCanMove"] = viewer?.CanMoveItem,
                ["phonePhotosTabVisible"] = phoneTab?.IsVisible,
                ["phonePhotosTabChecked"] = phoneTab?.IsChecked,
                ["phonePhotosTooltip"] = browser.PhonePhotosTooltip,
                ["syncedPhoneCount"] = browser.SyncedPhoneCount,
                ["isPhoneSyncActive"] = browser.IsPhoneSyncActive,
                ["folder"] = folderObj,
                ["phonePhotos"] = phonePhotosObj,
                ["windowState"] = win.WindowState.ToString(),
                ["contextMenu"] = contextMenuProbe,
                ["viewerOpen"] = viewer is not null,
                ["index"] = viewer?.Index,
                ["count"] = viewer?.List.Count,
                ["itemId"] = viewer?.Item?.Id,
                ["isLibraryItem"] = viewer?.IsLibraryItem,
                ["isPhonePhoto"] = viewer?.IsPhonePhoto,
                ["organizeButtonVisible"] = organizeBtn?.IsVisible,
                ["kind"] = viewer?.Item?.Kind.ToString(),
                ["isVideo"] = viewer?.IsVideo,
                ["playing"] = viewer?.Playing,
                ["showPlayButton"] = viewer?.ShowPlayButton,
                ["videoMessage"] = viewer?.VideoMessage,
                ["canPrevious"] = viewer?.CanPrevious,
                ["canNext"] = viewer?.CanNext,
                ["infoVisible"] = viewer?.InfoVisible,
                ["toolbarVisible"] = viewer?.ToolbarVisible,
                ["savedToolbarVisible"] = browser.Session.Settings.ViewerToolbarVisible,
                ["toolbarControlVisible"] = toolbar?.IsVisible,
                ["toolbarHeight"] = toolbar is { IsVisible: true } ? Math.Round(toolbar.Bounds.Height, 1) : 0,
                ["stageTop"] = stage is not null && view is not null && stage.TranslatePoint(default, view) is { } st ? Math.Round(st.Y, 1) : (double?)null,
                ["stageHeight"] = stage is not null ? Math.Round(stage.Bounds.Height, 1) : (double?)null,
                ["floatingBackButtonVisible"] = floatingBackBtn?.IsVisible,
                ["hdrActive"] = hdrView?.IsVisible,
                ["hdrBackPopupOpen"] = hdrBackPopup?.IsOpen,
                ["contextMenuOpen"] = view?.IsContextMenuOpen,
                ["isFavorite"] = viewer?.IsFavorite,
                ["isZoomed"] = zoomImage?.IsZoomed,
                ["zoomText"] = zoomImage?.ZoomText,
                ["zoomOffsetX"] = zoomImage is not null ? Math.Round(zoomImage.PanOffset.X, 1) : (double?)null,
                ["zoomOffsetY"] = zoomImage is not null ? Math.Round(zoomImage.PanOffset.Y, 1) : (double?)null,
                ["imageVisible"] = image?.IsVisible,
                ["playerVisible"] = player?.IsVisible,
                ["videoCoverVisible"] = videoCover?.IsVisible,
                ["playButtonVisible"] = playBtn?.IsVisible,
                ["previousButtonVisible"] = prevBtn?.IsVisible,
                ["nextButtonVisible"] = nextBtn?.IsVisible,
                ["toolbarPreviousButtonVisible"] = toolbarPrevBtn?.IsVisible,
                ["toolbarNextButtonVisible"] = toolbarNextBtn?.IsVisible,
                ["focusedElement"] = focused is Control fc ? $"{fc.GetType().Name}#{fc.Name}" : focused?.GetType().Name,
                ["win32FocusHex"] = $"0x{win32Focus.ToInt64():X}",
                ["rootHwndHex"] = $"0x{rootHwnd.ToInt64():X}",
                ["win32FocusIsRoot"] = win32Focus == rootHwnd,
                ["playback"] = snapshot is { } s ? new JsonObject
                {
                    ["state"] = s.State,
                    ["isPlaying"] = s.IsPlaying,
                    ["isSeekable"] = s.IsSeekable,
                    ["timeMs"] = s.TimeMs,
                    ["lengthMs"] = s.LengthMs,
                    ["position"] = s.Position,
                    ["volume"] = s.Volume,
                    ["muted"] = s.Muted,
                    ["hasSession"] = s.HasSession,
                    ["hasSurfaceHandle"] = s.HasSurfaceHandle,
                    ["surfaceVisible"] = s.SurfaceVisible,
                    ["timeText"] = s.TimeText,
                    ["decodedVideo"] = s.DecodedVideo,
                    ["displayedPictures"] = s.DisplayedPictures,
                    ["lostPictures"] = s.LostPictures,
                    ["lostAbuffers"] = s.LostAbuffers,
                    ["fps"] = s.Fps,
                    ["videoTrack"] = s.VideoTrack,
                    ["recentVlcLogs"] = new JsonArray(s.RecentVlcLogs.Select(l => (JsonNode)JsonValue.Create(l)!).ToArray()),
                } : null,
            };
        }).WaitAsync(TimeSpan.FromSeconds(15));
        return ToolText(result.ToJsonString(PrettyOptions));
    }

    private static async Task<JsonObject> ProbeContextMenuAsync(
        ContextMenu menu,
        JeekPhoto.Core.Api.MediaItem target,
        string? localPath,
        string? invoke,
        bool isViewer)
    {
        var itemsArr = new JsonArray();
        MenuItem? copyImageItem = null;
        MenuItem? copyPathItem = null;
        if (menu.ItemsSource is System.Collections.IEnumerable controls)
        {
            foreach (var obj in controls)
            {
                if (obj is MenuItem mi)
                {
                    itemsArr.Add(new JsonObject
                    {
                        ["name"] = mi.Name,
                        ["header"] = mi.Header?.ToString(),
                        ["isVisible"] = mi.IsVisible,
                        ["isEnabled"] = mi.IsEnabled,
                    });
                    if (mi.Name is "GridCopyImageMenuItem" or "ViewerCtxCopyImageMenuItem")
                        copyImageItem = mi;
                    else if (mi.Name is "GridCopyFilePathMenuItem" or "ViewerCtxCopyFilePathMenuItem")
                        copyPathItem = mi;
                }
            }
        }

        bool? invoked = null;
        if (!string.IsNullOrEmpty(invoke))
        {
            var chosen = invoke switch
            {
                "copy_image" => copyImageItem ?? throw new InvalidOperationException("Copy Image menu item is not present."),
                "copy_path" => copyPathItem ?? throw new InvalidOperationException("Copy File Path menu item is not present."),
                _ => throw new ArgumentException($"Unknown invoke target '{invoke}'."),
            };

            if (chosen.Command is CommunityToolkit.Mvvm.Input.IAsyncRelayCommand asyncCmd)
            {
                await asyncCmd.ExecuteAsync(chosen.CommandParameter);
                invoked = true;
            }
            else if (chosen.Command is { } cmd)
            {
                cmd.Execute(chosen.CommandParameter);
                invoked = true;
            }
            else
            {
                chosen.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                invoked = true;
            }
        }

        return new JsonObject
        {
            ["surface"] = isViewer ? "viewer" : "grid",
            ["mediaId"] = target.Id,
            ["kind"] = target.Kind.ToString(),
            ["width"] = target.Width,
            ["height"] = target.Height,
            ["localPath"] = localPath,
            ["hasCopyImage"] = copyImageItem is { IsVisible: true },
            ["hasCopyFilePath"] = copyPathItem is { IsVisible: true },
            ["invoked"] = invoke,
            ["invokeOk"] = invoked,
            ["items"] = itemsArr,
        };
    }

    private const uint WmMouseMove = 0x0200;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmRButtonDown = 0x0204;
    private const uint WmRButtonUp = 0x0205;
    private const int MkLButton = 0x0001;
    private const int MkRButton = 0x0002;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Win32Point
    {
        public int X;
        public int Y;
    }

    private static Win32Point ToClientPoint(Visual visual, Point localPoint, IntPtr targetHwnd)
    {
        var screen = visual.PointToScreen(localPoint);
        var pt = new Win32Point { X = screen.X, Y = screen.Y };
        ScreenToClient(targetHwnd, ref pt);
        return pt;
    }

    private static IntPtr MakeMouseLParam(int x, int y) =>
        (IntPtr)(((y & 0xFFFF) << 16) | (x & 0xFFFF));

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetFocus")]
    private static extern IntPtr GetWin32Focus();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hwnd, ref Win32Point lpPoint);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static async Task<JsonObject> VisualTreeAsync(JsonObject args)
    {
        var path = args["path"]?.GetValue<string>() ?? "MainWindow";
        var maxDepth = Math.Max(1, args["max_depth"]?.GetValue<int>() ?? 12);
        var includeFonts = args["include_fonts"]?.GetValue<bool>() ?? false;

        var text = await OnUiAsync(() =>
        {
            var root = ResolveVisualRoot(path);

            var sb = new StringBuilder();
            var count = 0;
            AppendVisual(sb, root, 0, maxDepth, includeFonts, ref count);
            if (count >= MaxVisualNodes)
                sb.AppendLine($"... truncated at {MaxVisualNodes} nodes.");
            return sb.ToString();
        });

        return ToolText(text);
    }

    private static void AppendVisual(StringBuilder sb, Visual visual, int depth, int maxDepth, bool includeFonts, ref int count)
    {
        if (count >= MaxVisualNodes)
            return;
        count++;

        sb.Append(' ', depth * 2).Append(visual.GetType().Name);
        if (visual is StyledElement { Name.Length: > 0 } named)
            sb.Append(" #").Append(named.Name);
        var bounds = visual.Bounds;
        sb.Append($" [{bounds.X:0},{bounds.Y:0} {bounds.Width:0}x{bounds.Height:0}]");
        if (!visual.IsVisible)
            sb.Append(" HIDDEN");
        switch (visual)
        {
            case TextBlock { Text.Length: > 0 } textBlock:
                sb.Append($" Text=\"{McpHost.Truncate(textBlock.Text, 80)}\"");
                if (includeFonts && textBlock.IsEffectivelyVisible && textBlock.IsArrangeValid)
                {
                    var fonts = textBlock.TextLayout.TextLines
                        .SelectMany(line => line.TextRuns)
                        .OfType<ShapedTextRun>()
                        .Select(run => run.ShapedBuffer.GlyphTypeface.FamilyName)
                        .Distinct();
                    sb.Append(" Fonts=[").AppendJoin(", ", fonts).Append(']');
                }
                break;
            case TextBox textBox:
                sb.Append($" Text=\"{McpHost.Truncate(textBox.Text ?? "", 80)}\"");
                break;
            case ContentControl { Content: string content }:
                sb.Append($" Content=\"{McpHost.Truncate(content, 80)}\"");
                break;
        }

        sb.AppendLine();
        if (depth >= maxDepth)
            return;
        foreach (var child in visual.GetVisualChildren())
            AppendVisual(sb, child, depth + 1, maxDepth, includeFonts, ref count);
    }

    private static async Task<JsonObject> ScreenshotAsync(JsonObject args)
    {
        var path = args["path"]?.GetValue<string>() ?? "MainWindow";
        var (bytes, width, height) = await OnUiAsync(() =>
        {
            if (ResolveVisualRoot(path) is not TopLevel window)
                throw new InvalidOperationException($"'{path}' is not a window.");
            var scaling = window.RenderScaling;
            var size = new PixelSize(
                Math.Max(1, (int)Math.Ceiling(window.ClientSize.Width * scaling)),
                Math.Max(1, (int)Math.Ceiling(window.ClientSize.Height * scaling)));
            using var bitmap = new RenderTargetBitmap(size, new Vector(96 * scaling, 96 * scaling));
            bitmap.Render(window);
            using var stream = new MemoryStream();
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
            return (stream.ToArray(), size.Width, size.Height);
        });

        return new JsonObject
        {
            ["content"] = new JsonArray(
                new JsonObject { ["type"] = "text", ["text"] = $"Screenshot of {path}, {width}x{height}px." },
                new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(bytes), ["mimeType"] = "image/png" }),
        };
    }

    #endregion

    #region API probe

    private static async Task<JsonObject> ApiRequestAsync(JsonObject args)
    {
        var path = McpHost.RequiredString(args, "path");
        var method = new HttpMethod(args["method"]?.GetValue<string>() ?? "GET");
        var auth = args["auth"]?.GetValue<bool>() ?? true;

        using var handler = JeekTools.Sync.TlsPinning.CreatePinnedHttpHandler(Server.CertificateFingerprint);
        handler.AutomaticDecompression = System.Net.DecompressionMethods.All;
        using var client = new HttpClient(handler) { BaseAddress = new Uri($"https://127.0.0.1:{Server.Port}") };
        using var request = new HttpRequestMessage(method, path);
        request.Version = new Version(2, 0);
        if (args["body"]?.GetValue<string>() is { Length: > 0 } body)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (auth && DebugDeviceToken() is { Length: > 0 } token)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (args["headers"] is JsonObject headers)
        {
            foreach (var (name, value) in headers)
                request.Headers.TryAddWithoutValidation(name, value?.GetValue<string>());
        }

        var watch = Stopwatch.StartNew();
        using var response = await client.SendAsync(request);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        watch.Stop();

        var sb = new StringBuilder();
        sb.AppendLine($"HTTP/{response.Version} {(int)response.StatusCode} {response.ReasonPhrase} in {watch.ElapsedMilliseconds} ms");
        foreach (var header in response.Headers.Concat(response.Content.Headers))
            sb.AppendLine($"{header.Key}: {string.Join(", ", header.Value)}");
        sb.AppendLine();

        var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
        if (contentType.Contains("json") || contentType.StartsWith("text/"))
        {
            var text = Encoding.UTF8.GetString(bytes);
            if (contentType.Contains("json"))
            {
                try
                {
                    text = JsonNode.Parse(text)?.ToJsonString(PrettyOptions) ?? text;
                }
                catch (JsonException)
                {
                }
            }

            sb.Append(McpHost.Truncate(text, 30000));
        }
        else
        {
            sb.Append($"{bytes.Length} bytes of {contentType}");
            if (ImageProbe.TryGetSize(bytes) is { } size)
                sb.Append($", image {size.Width}x{size.Height}");
        }

        return ToolText(sb.ToString());
    }

    private static async Task<JsonObject> WindowStateProbeAsync(JsonObject args)
    {
        var which = (args["window"]?.GetValue<string>() ?? "main").Trim().ToLowerInvariant();
        if (which is not ("main" or "browser"))
            throw new ArgumentException($"Unknown window '{which}'. Expected 'main' or 'browser'.");
        var action = (args["action"]?.GetValue<string>() ?? "status").Trim().ToLowerInvariant();

        Window? FindWindow() => which == "main"
            ? Desktop?.MainWindow as MainWindow
            : CurrentApp.Browser;

        if (action == "show")
        {
            await OnUiAsync(() =>
            {
                if (which == "main")
                    CurrentApp.ShowMainWindow();
                else
                    CurrentApp.ShowBrowser();
                return true;
            });
            await Task.Delay(150);
        }
        else if (action == "close")
        {
            var closed = await OnUiAsync(() =>
            {
                if (FindWindow() is not { } win)
                    return Task.CompletedTask;
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                win.Closed += (_, _) => tcs.TrySetResult();
                win.Close();
                return tcs.Task;
            });
            await closed.WaitAsync(TimeSpan.FromSeconds(5));
        }
        else if (action is "maximize" or "normal" or "minimize" or "fullscreen")
        {
            var target = action switch
            {
                "maximize" => WindowState.Maximized,
                "normal" => WindowState.Normal,
                "minimize" => WindowState.Minimized,
                "fullscreen" => WindowState.FullScreen,
                _ => throw new ArgumentException($"Unknown action '{action}'."),
            };
            await OnUiAsync(() =>
            {
                var win = FindWindow()
                    ?? throw new InvalidOperationException($"{which} window is not open; call with action='show' first.");
                win.WindowState = target;
                return true;
            });
            await Task.Delay(150);
        }
        else if (action != "status")
        {
            throw new ArgumentException($"Unknown action '{action}'.");
        }

        var result = await OnUiAsync(() =>
        {
            var win = FindWindow();
            var screen = win is null ? null : (win.Screens?.ScreenFromWindow(win) ?? win.Screens?.Primary);
            bool? insideWorkingArea = null;
            if (win is { IsVisible: true, WindowState: WindowState.Normal } && screen is not null)
            {
                var work = screen.WorkingArea;
                var scaling = screen.Scaling > 0 && double.IsFinite(screen.Scaling) ? screen.Scaling : 1.0;
                var frame = win.FrameSize ?? win.ClientSize;
                var outerW = (int)Math.Ceiling(frame.Width * scaling);
                var outerH = (int)Math.Ceiling(frame.Height * scaling);
                var pos = win.Position;
                insideWorkingArea = pos.X >= work.X
                    && pos.Y >= work.Y
                    && pos.X + outerW <= work.Right
                    && pos.Y + outerH <= work.Bottom;
            }
            var machine = CurrentApp.Host.Preferences.Machine;
            return new JsonObject
            {
                ["window"] = which == "main" ? "MainWindow" : "BrowserWindow",
                ["isOpen"] = win is not null,
                ["isVisible"] = win?.IsVisible == true,
                ["windowState"] = win?.WindowState.ToString(),
                ["restoreState"] = win is null ? null : WindowMaximizedTracker.GetRestoreState(win).ToString(),
                ["position"] = win?.Position.ToString(),
                ["clientSize"] = win?.ClientSize.ToString(),
                ["frameSize"] = win?.FrameSize?.ToString(),
                ["workingArea"] = screen?.WorkingArea.ToString(),
                ["scaling"] = screen?.Scaling,
                ["insideWorkingArea"] = insideWorkingArea,
                ["savedMainWindowMaximized"] = machine.MainWindowMaximized,
                ["savedBrowserWindowMaximized"] = machine.BrowserWindowMaximized,
                ["machineSettingsPath"] = CurrentApp.Host.Preferences.MachineSettingsPath,
                ["activeRoamingSettingsPath"] = CurrentApp.Host.Preferences.ActiveRoamingSettingsPath,
            };
        });
        return ToolText(result.ToJsonString(PrettyOptions));
    }

    private static string? _debugToken;

    /// <summary>In-memory token of the Debug MCP itself; never persisted, never returned.</summary>
    private static string DebugDeviceToken() => _debugToken ??= Server.Devices.AddEphemeral("Debug MCP");

    private static BrowserWindow? _remoteBrowser;

    /// <summary>
    /// The PC browser over this server's HTTPS API, as on another computer, paired as the debug
    /// device; its caches live in Data\RemoteBrowser.
    /// </summary>
    private static bool ShowRemoteBrowser()
    {
        if (_remoteBrowser is null)
        {
            var config = new RemoteConfig
            {
                ServerName = Server.Settings.ServerName,
                Hosts = [$"127.0.0.1:{Server.Port}"],
                Fingerprint = Server.CertificateFingerprint,
                Token = DebugDeviceToken(),
            };
            var data = Path.Combine(CurrentApp.Host.Paths.DataDirectory, "RemoteBrowser");
            var session = new BrowserSession(new RemotePhotoSource(config, data), Path.Combine(data, "Browser.json"));
            var window = new BrowserWindow(new BrowserViewModel(session), DebugInstanceContext.DecorateTitle(Jeek.Avalonia.Localization.Localizer.Get(JeekPhoto.Client.LocKeys.Browser_RemoteWindowTitle)))
            {
                Icon = CurrentApp.AppWindowIcon,
            };
            window.Closed += (_, _) => _remoteBrowser = null;
            _remoteBrowser = window;
        }

        if (_remoteBrowser.WindowState == WindowState.Minimized)
            _remoteBrowser.WindowState = WindowState.Normal;
        _remoteBrowser.Show();
        WindowPlacement.Clamp(_remoteBrowser);
        _remoteBrowser.Activate();
        return true;
    }

    /// <summary>
    /// Pairs this worktree's standalone viewer (bin\Viewer) with this server over loopback: starts it
    /// with a fresh pairing link, which it uses at once. The link is never returned.
    /// Defaults to an ephemeral in-memory pairing so debug tests do not pollute Devices.json or Mesh.
    /// </summary>
    private static JsonObject PairViewer(bool picture, bool persist = false)
    {
        var exe = Path.Combine(DebugInstanceContext.WorkspaceRoot, "bin", "Viewer", "JeekPhotoViewer.exe");
        if (!File.Exists(exe))
            return ToolText($"Build the viewer first: {exe} is missing.", isError: true);
        var offer = Server.CreatePairingOffer([$"127.0.0.1:{Server.Port}"], ephemeral: !persist);
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
        if (picture)
        {
            // The viewer reads the picture like one opened in its pairing page, then deletes it.
            var file = Path.Combine(Path.GetTempPath(), $"jeekphoto-pair-{Guid.NewGuid():N}.jpg");
            File.WriteAllBytes(file, PairingScreenshot(offer.Uri));
            start.ArgumentList.Add("--pair-picture");
            start.ArgumentList.Add(file);
        }
        else
        {
            start.ArgumentList.Add(offer.Uri);
        }

        // Started by this process, which runs outside the agent's job, so the viewer outlives the agent too.
        Process.Start(start);
        return ToolText("Started the viewer with a fresh pairing link; poll its describe (Tools\\DebugMcp.ps1 describe -Viewer) to see it paired.");
    }

    private static async Task<JsonObject> AndroidUpdateProbeAsync(JsonObject args)
    {
        var mode = args["mode"]?.GetValue<string>() ?? "status";
        if (mode is not ("status" or "require_confirmation" or "normal"))
            throw new ArgumentException("mode must be status, require_confirmation or normal.");
        return await AndroidProbeAsync(args, "com.tinyfish.jeekphoto.update.UpdateDebugReceiver", mode);
    }

    private static async Task<JsonObject> AndroidProbeAsync(JsonObject args, string receiver, string mode, string? value = null)
    {
        var start = new ProcessStartInfo("adb")
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-s", McpHost.RequiredString(args, "serial"), "shell", "am", "broadcast",
                     "--receiver-foreground", "-n", $"com.tinyfish.jeekphoto.debug/{receiver}",
                     "-a", "com.tinyfish.jeekphoto.debug.UPDATE_PROBE", "--es", "mode", mode })
            start.ArgumentList.Add(argument);
        if (!string.IsNullOrEmpty(value))
        {
            start.ArgumentList.Add("--es");
            start.ArgumentList.Add("value");
            start.ArgumentList.Add(value);
        }
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        return ToolText((await output + await error).Trim(), isError: process.ExitCode != 0);
    }

    private static HttpClient CreatePinnedClient()
    {
        var handler = JeekTools.Sync.TlsPinning.CreatePinnedHttpHandler(Server.CertificateFingerprint);
        handler.AutomaticDecompression = System.Net.DecompressionMethods.All;
        return new HttpClient(handler) { BaseAddress = new Uri($"https://127.0.0.1:{Server.Port}") };
    }

    /// <summary>Exercises the app download page through a new link; the link itself is never returned.</summary>
    private static async Task<JsonObject> DownloadLinkCheckAsync()
    {
        var report = new StringBuilder();
        var passed = true;

        void Check(bool condition, string what)
        {
            passed &= condition;
            report.AppendLine($"{(condition ? "PASS" : "FAIL")}: {what}");
        }

        using var client = CreatePinnedClient();
        var (link, publicUrl, lanUrls) = Server.CreateDownloadLink();
        report.AppendLine($"Public link: {(publicUrl is null ? "none (no public host)" : "yes")}, LAN addresses: {lanUrls.Count}, expires {link.ExpiresAt:yyyy-MM-dd HH:mm}");
        var release = Server.AppUpdates.Current()?.Release;

        var page = await client.GetAsync($"/d/{link.Token}");
        var html = await page.Content.ReadAsStringAsync();
        Check(page.IsSuccessStatusCode && page.Content.Headers.ContentType?.MediaType == "text/html", $"page through the link: HTTP {(int)page.StatusCode}");
        Check(release is null || html.Contains($"版本 {release.VersionCode}"), "page shows the offered version");

        var apk = await client.GetAsync($"/d/{link.Token}/JeekPhoto.apk", HttpCompletionOption.ResponseHeadersRead);
        Check(apk.IsSuccessStatusCode && apk.Content.Headers.ContentLength == release?.Size,
            $"APK through the link: HTTP {(int)apk.StatusCode}, {apk.Content.Headers.ContentLength} bytes, {apk.Content.Headers.ContentType?.MediaType}");
        if (apk.IsSuccessStatusCode && release is not null)
        {
            await using var stream = await apk.Content.ReadAsStreamAsync();
            var hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream));
            Check(hash.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase),
                $"downloaded APK matches version {release.VersionCode}, size {release.Size}, SHA-256 {hash}");
        }

        var wrong = await client.GetAsync("/d/not-a-real-link");
        Check(wrong.StatusCode == System.Net.HttpStatusCode.NotFound, $"wrong link: HTTP {(int)wrong.StatusCode}");
        var lan = await client.GetAsync("/download");
        Check(lan.IsSuccessStatusCode, $"LAN page from this computer: HTTP {(int)lan.StatusCode}");
        var api = await client.GetAsync("/api/v1/status");
        Check(api.StatusCode == System.Net.HttpStatusCode.Unauthorized, $"API still needs a token: HTTP {(int)api.StatusCode}");

        report.Insert(0, passed ? "All download page checks passed.\n" : "Some download page checks FAILED.\n");
        return ToolText(report.ToString(), isError: !passed);
    }

    private static async Task<JsonObject> PairingCheckAsync()
    {
        var report = new StringBuilder();
        var passed = true;

        void Check(bool condition, string what)
        {
            passed &= condition;
            report.AppendLine($"{(condition ? "PASS" : "FAIL")}: {what}");
        }

        using var client = CreatePinnedClient();
        var offer = Server.CreatePairingOffer([$"127.0.0.1:{Server.Port}"], ephemeral: true);
        var code = System.Web.HttpUtility.ParseQueryString(new Uri(offer.Uri).Query)["c"] ?? "";
        Check(offer.Uri.Contains("fp=" + Server.CertificateFingerprint), "QR payload carries the certificate fingerprint");

        var unauthenticated = await client.GetAsync("/api/v1/status");
        Check(unauthenticated.StatusCode == System.Net.HttpStatusCode.Unauthorized, $"no token -> 401 (got {(int)unauthenticated.StatusCode})");

        var deviceId = "";
        try
        {
            var pair = await client.PostAsync("/api/v1/pair", PairJsonContent(code, "pairing_check", "ephemeral-pairing-check"));
            Check(pair.IsSuccessStatusCode, $"valid code pairs (got {(int)pair.StatusCode})");
            var body = JsonNode.Parse(await pair.Content.ReadAsStringAsync());
            var token = body?["token"]?.GetValue<string>() ?? "";
            deviceId = body?["deviceId"]?.GetValue<string>() ?? "";
            Check(token.Length >= 40, "token is at least 256 bits");

            var reuse = await client.PostAsync("/api/v1/pair", PairJsonContent(code, "pairing_check reuse", "ephemeral-pairing-check"));
            Check(reuse.StatusCode == System.Net.HttpStatusCode.Forbidden, $"a used code is refused (got {(int)reuse.StatusCode})");

            using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/status"))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var response = await client.SendAsync(request);
                Check(response.IsSuccessStatusCode, $"paired token works (got {(int)response.StatusCode})");
            }

            Check(Server.RevokeDevice(deviceId), "device can be revoked");
            deviceId = "";
            using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/status"))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var response = await client.SendAsync(request);
                Check(response.StatusCode == System.Net.HttpStatusCode.Unauthorized, $"revoked token -> 401 (got {(int)response.StatusCode})");
            }

            Server.CreatePairingOffer([$"127.0.0.1:{Server.Port}"], ephemeral: true);
            var wrong = await client.PostAsync("/api/v1/pair", PairJsonContent("wrong-code", "x"));
            Check(wrong.StatusCode == System.Net.HttpStatusCode.Forbidden, $"wrong code -> 403 (got {(int)wrong.StatusCode})");
            Server.Pairing.Cancel();
        }
        finally
        {
            if (!string.IsNullOrEmpty(deviceId))
                Server.RevokeDevice(deviceId);
            Server.Pairing.Cancel();
        }

        return ToolText((passed ? "ALL PASS\n" : "FAILED\n") + report, isError: !passed);
    }

    private static async Task<JsonObject> PushPairingQrImageAsync(JsonObject args)
    {
        var host = args["host"]?.GetValue<string>() ?? "10.0.2.2";
        if (!host.Contains(':'))
            host += $":{Server.Port}";
        var serial = args["serial"]?.GetValue<string>();
        var persist = args["persist"]?.GetValue<bool>() == true;
        var offer = Server.CreatePairingOffer([host], ephemeral: !persist);

        var file = Path.Combine(Path.GetTempPath(), $"jeekphoto-pair-{Guid.NewGuid():N}.jpg");
        await File.WriteAllBytesAsync(file, PairingScreenshot(offer.Uri));
        const string remote = "/sdcard/Pictures/jeekphoto-pair.jpg";
        try
        {
            var output = new StringBuilder();
            output.AppendLine(await RunAdbAsync(serial, "push", file, remote));
            output.AppendLine(await RunAdbAsync(serial, "shell", "content", "call", "--uri", "content://media", "--method", "scan_volume", "--arg", "external_primary"));
            return ToolText($"Pushed a pairing QR picture for {host} to {remote}; the code is valid for {PairingService.Lifetime.TotalMinutes} minutes.\n{output.ToString().Trim()}");
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>A screenshot-like picture of a pairing code: the QR code on a phone-sized dark canvas, as JPEG.</summary>
    private static byte[] PairingScreenshot(string uri)
    {
        using var generator = new QRCoder.QRCodeGenerator();
        using var data = generator.CreateQrCode(uri, QRCoder.QRCodeGenerator.ECCLevel.M);
        using var pngCode = new QRCoder.PngByteQRCode(data);
        var png = pngCode.GetGraphic(9);
        using var rawQr = NetVips.Image.NewFromBuffer(png);
        using var qr = rawQr.Colourspace(NetVips.Enums.Interpretation.Srgb);
        using var flat = qr.HasAlpha() ? qr.Flatten(background: [255]) : qr.Copy();
        using var black = NetVips.Image.Black(1080, 2400, bands: 3);
        using var canvas = black.NewFromImage(32, 32, 36);
        using var rgb = flat.ExtractBand(0, Math.Min(3, flat.Bands));
        using var uchar = rgb.Cast(NetVips.Enums.BandFormat.Uchar);
        using var shot = canvas.Insert(uchar, (1080 - flat.Width) / 2, 700);
        return shot.JpegsaveBuffer(q: 70);
    }

    private static async Task<(int ExitCode, string Output)> ExecAdbAsync(string? serial, params string[] arguments)
    {
        var start = new ProcessStartInfo("adb")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (serial is { Length: > 0 })
        {
            start.ArgumentList.Add("-s");
            start.ArgumentList.Add(serial);
        }

        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Failed to start adb.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            throw;
        }

        var output = (await stdoutTask + await stderrTask).Trim();
        return (process.ExitCode, output);
    }

    private static async Task<string> RunAdbAsync(string? serial, params string[] arguments)
    {
        var (exitCode, output) = await ExecAdbAsync(serial, arguments);
        return $"adb {arguments[0]} exited with {exitCode}: {output}";
    }

    private static StringContent PairJsonContent(string code, string deviceName, string? deviceId = null)
    {
        var payload = new JsonObject { ["code"] = code, ["deviceName"] = deviceName };
        if (!string.IsNullOrWhiteSpace(deviceId))
            payload["deviceId"] = deviceId;
        return new(payload.ToJsonString(), Encoding.UTF8, "application/json");
    }

    private static async Task<JsonObject> PairAndroidDeviceAsync(JsonObject args)
    {
        var host = args["host"]?.GetValue<string>() ?? "10.0.2.2";
        if (!host.Contains(':'))
            host += $":{Server.Port}";
        var package = args["package"]?.GetValue<string>() ?? "com.tinyfish.jeekphoto.debug";
        var serial = args["serial"]?.GetValue<string>();
        var persist = args["persist"]?.GetValue<bool>() == true;
        var offer = Server.CreatePairingOffer([host], ephemeral: !persist);

        // adb joins the arguments into one remote shell command line, so quote the URI for that shell.
        var (exitCode, output) = await ExecAdbAsync(
            serial, "shell", "am", "start", "-W", "-a", "android.intent.action.VIEW", "-d", "'" + offer.Uri + "'", package);
        // The deep link carries the code; strip it from anything echoed back.
        output = output.Replace(offer.Uri, "<pairing uri>");
        return ToolText($"adb exited with {exitCode}; pairing code for {host} is valid for {PairingService.Lifetime.TotalMinutes} minutes.\n{output}",
            isError: exitCode != 0);
    }

    private static JsonObject MeshStatus()
    {
        var addresses = Server.GetAddresses();
        var peers = new JsonArray();
        foreach (var p in Server.Mesh.ListPeers())
        {
            var lanArr = new JsonArray();
            foreach (var h in p.LanHosts)
                lanArr.Add((JsonNode)JsonValue.Create(h)!);
            peers.Add((JsonNode)new JsonObject
            {
                ["deviceId"] = p.DeviceId,
                ["name"] = p.Name,
                ["platform"] = p.Platform,
                ["role"] = p.Role,
                ["fingerprint"] = p.Fingerprint,
                ["lanHosts"] = lanArr,
                ["publicHost"] = p.PublicHost,
                ["source"] = p.Source,
                ["introducedBy"] = p.IntroducedBy,
                ["hasToken"] = p.HasToken,
                ["lastSyncedAt"] = p.LastSyncedAt?.ToString("O"),
                ["lastSyncSummary"] = p.LastSyncSummary,
                ["lastError"] = p.LastError,
            });
        }

        var devices = new JsonArray();
        foreach (var d in Server.Devices.List())
        {
            devices.Add((JsonNode)new JsonObject
            {
                ["deviceId"] = d.Id,
                ["name"] = d.Name,
                ["role"] = d.Role,
                ["source"] = d.Source,
                ["introducedBy"] = d.IntroducedBy,
                ["lastSeenAt"] = d.LastSeenAt?.ToString("O"),
            });
        }

        var selfLan = new JsonArray();
        foreach (var h in addresses.LanHosts)
            selfLan.Add((JsonNode)JsonValue.Create(h)!);

        var directoryArr = new JsonArray();
        var selfEntry = Server.MeshSync.BuildSelfEntry();
        foreach (var entry in Server.Mesh.GetDirectorySnapshot(selfEntry))
        {
            var lanArr = new JsonArray();
            foreach (var h in entry.LanHosts)
                lanArr.Add((JsonNode)JsonValue.Create(h)!);
            directoryArr.Add((JsonNode)new JsonObject
            {
                ["deviceId"] = entry.DeviceId,
                ["name"] = entry.Name,
                ["platform"] = entry.Platform,
                ["role"] = entry.Role,
                ["fingerprint"] = entry.Fingerprint,
                ["lanHosts"] = lanArr,
                ["publicHost"] = entry.PublicHost,
                ["introducedBy"] = entry.IntroducedBy,
                ["updatedAtMs"] = entry.UpdatedAtMs,
            });
        }

        var phoneSyncConfig = Server.MeshSync.GetLocalPhoneSyncConfig();
        var phoneFoldersArr = new JsonArray();
        foreach (var f in phoneSyncConfig.Folders)
        {
            phoneFoldersArr.Add((JsonNode)new JsonObject
            {
                ["phoneDeviceId"] = f.PhoneDeviceId,
                ["category"] = f.Category.ToString(),
                ["directoryExists"] = f.DirectoryExists,
                ["markerValid"] = f.MarkerValid,
                ["revision"] = f.Revision,
            });
        }

        var payload = new JsonObject
        {
            ["deviceId"] = Server.Mesh.DeviceId,
            ["meshId"] = Server.Mesh.MeshId,
            ["serverName"] = Server.Settings.ServerName,
            ["fingerprint"] = Server.CertificateFingerprint,
            ["lanHosts"] = selfLan,
            ["publicHost"] = addresses.PublicHost,
            ["photoRootConfigured"] = Server.IsPhotoRootConfigured,
            ["phoneSyncEnabled"] = Server.Settings.PhoneSyncEnabled,
            ["rootSyncExcludedDirs"] = new JsonArray(
                Server.RootSync.ExcludedRelativeDirectories.Select(d => (JsonNode)JsonValue.Create(d)!).ToArray()),
            ["sharedPhoneSyncFolders"] = phoneFoldersArr,
            ["peers"] = peers,
            ["authorizedDevices"] = devices,
            ["directory"] = directoryArr,
            ["revokedCount"] = Server.Mesh.GetRevokedSnapshot().Count,
            ["favoritesCount"] = Server.Favorites.Paths().Count,
            ["peopleCount"] = Server.PeopleStore.Snapshot().Count,
            ["faceCount"] = Server.People?.FaceCount ?? 0,
        };
        return ToolText(payload.ToJsonString(PrettyOptions));
    }

    private static async Task<JsonObject> MeshControlAsync(JsonObject args)
    {
        var action = McpHost.RequiredString(args, "action").Trim().ToLowerInvariant();
        switch (action)
        {
            case "pair":
            {
                var uri = McpHost.RequiredString(args, "uri");
                var peer = await Server.MeshSync.PairWithServerAsync(uri);
                var obj = new JsonObject
                {
                    ["action"] = "pair",
                    ["deviceId"] = peer.DeviceId,
                    ["name"] = peer.Name,
                    ["source"] = peer.Source,
                };
                return ToolText(obj.ToJsonString(PrettyOptions));
            }
            case "sync_now":
            {
                var deviceId = args["deviceId"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(deviceId))
                {
                    var synced = await Server.MeshSync.SyncPeerAsync(deviceId, waitIfBusy: true);
                    return ToolText(new JsonObject { ["action"] = "sync_now", ["deviceId"] = deviceId, ["synced"] = synced }.ToJsonString(PrettyOptions));
                }
                var (count, failed) = await Server.MeshSync.SyncAllPeersAsync(waitIfBusy: true);
                return ToolText(new JsonObject { ["action"] = "sync_now", ["syncedPeers"] = count, ["failedPeers"] = failed }.ToJsonString(PrettyOptions));
            }
            case "revoke":
            {
                var deviceId = McpHost.RequiredString(args, "deviceId");
                Server.RevokeDevice(deviceId);
                return MeshStatus();
            }
            default:
                throw new ArgumentException($"Unknown mesh_control action '{action}'. Expected pair, sync_now, or revoke.");
        }
    }

    #endregion
}
