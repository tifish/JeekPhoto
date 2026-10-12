using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Security.Cryptography;
using JeekPhoto.Client.Remote;
using JeekPhoto.Client.ViewModels;
using JeekPhoto.Core;
using JeekPhoto.Core.Api;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhotoViewer;

/// <summary>
/// Self-update from the paired server, like the phone app: after connecting, a newer version
/// shows an "update" button; it downloads the zip through the pinned connection, checks its
/// SHA-256, unpacks it next to the old version and lets a small script copy it over this
/// folder once the viewer has exited, then start it again. Debug builds only check when asked
/// (Debug MCP), so a Release package never replaces a development build by itself.
/// </summary>
internal sealed class ViewerUpdater(RemotePhotoSource source, BrowserViewModel browser)
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(ViewerUpdater));

    public static int CurrentVersion => typeof(ViewerUpdater).Assembly.GetName().Version?.Major ?? 0;

    /// <summary>The release offered by the server when it is newer than this one.</summary>
    public AppRelease? Available { get; private set; }

    public async Task<AppRelease?> CheckAsync()
    {
        try
        {
            using var response = await source.Connection.SendAsync(host => new HttpRequestMessage(HttpMethod.Get, host + "/api/v1/app/windows"));
            if (!response.IsSuccessStatusCode)
                return null;
            var release = await response.Content.ReadFromJsonAsync<AppRelease>(ApiJson.Options);
            if (release is null || release.VersionCode <= CurrentVersion)
                return null;
            Available = release;
            browser.Update = new PageAction($"更新到 {release.VersionCode}", () => InstallAsync(release));
            return release;
        }
        catch (Exception ex)
        {
            Log.ZLogDebug($"Update check failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>Installs the offered release (the update button; Debug MCP).</summary>
    public Task InstallAvailableAsync() => Available is { } release ? InstallAsync(release) : Task.CompletedTask;

    private async Task InstallAsync(AppRelease release)
    {
        var target = AppContext.BaseDirectory;
        if (!CanWrite(target))
        {
            browser.ShowToast($"不能写入 {target}，请在浏览器里从服务器的下载页下载新版本。");
            return;
        }

        var work = Path.Combine(Path.GetTempPath(), "JeekPhotoViewerUpdate");
        try
        {
            if (Directory.Exists(work))
                Directory.Delete(work, recursive: true);
            Directory.CreateDirectory(work);
            var zip = Path.Combine(work, "JeekPhotoViewer.zip");
            browser.ShowToast($"正在下载 {release.Size / 1024.0 / 1024:0} MB…");
            using (var response = await source.Connection.SendAsync(host => new HttpRequestMessage(HttpMethod.Get, host + "/api/v1/app/windows/zip"),
                       HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                await using var file = File.Create(zip);
                await response.Content.CopyToAsync(file);
            }

            string sha256;
            await using (var stream = File.OpenRead(zip))
                sha256 = Convert.ToHexString(await SHA256.HashDataAsync(stream));
            if (!sha256.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                browser.ShowToast("下载的文件校验失败，请稍后再试。");
                return;
            }

            var unpacked = Path.Combine(work, "App");
            await Task.Run(() => ZipFile.ExtractToDirectory(zip, unpacked));
            if (!File.Exists(Path.Combine(unpacked, "JeekPhotoViewer.exe")))
            {
                browser.ShowToast("安装包不完整。");
                return;
            }

            StartReplacement(unpacked, target);
            Log.ZLogInformation($"Updating to {release.VersionCode}; exiting");
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Update failed");
            browser.ShowToast($"更新失败：{ex.Message}");
        }
    }

    /// <summary>A hidden PowerShell waits for this process to exit, copies the new files over the old ones and starts the viewer.</summary>
    private static void StartReplacement(string source, string target)
    {
        var exe = Path.Combine(target, "JeekPhotoViewer.exe");
        var script = Path.Combine(Path.GetDirectoryName(source)!, "Update.ps1");
        var log = Path.Combine(Path.GetDirectoryName(source)!, "Update.log");
        File.WriteAllText(script, $$"""
            Start-Transcript -Path '{{log.Replace("'", "''")}}' -Force | Out-Null
            $ErrorActionPreference = "Continue"
            Wait-Process -Id {{Environment.ProcessId}} -Timeout 60 -ErrorAction SilentlyContinue
            Start-Sleep -Milliseconds 500
            Copy-Item -Path '{{source.Replace("'", "''")}}\*' -Destination '{{target.TrimEnd('\\').Replace("'", "''")}}' -Recurse -Force
            Start-Process -FilePath '{{exe.Replace("'", "''")}}'
            """);
        Process.Start(new ProcessStartInfo("powershell.exe")
        {
            ArgumentList = { "-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-File", script },
            UseShellExecute = false,
            CreateNoWindow = true,
        });
    }

    private static bool CanWrite(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, $".write-test-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
