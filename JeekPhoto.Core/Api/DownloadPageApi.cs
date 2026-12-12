using System.Net;
using JeekPhoto.Core.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;

namespace JeekPhoto.Core.Api;

/// <summary>
/// A plain web page for installing the app on a phone (or the PC client on another computer)
/// that does not have it yet, opened in a browser: <see cref="LanPath"/> from the home network, <see cref="LinkPath"/>/{token}
/// through a temporary link from anywhere. Anything else gets the same bare 404 as an unknown
/// path and counts towards a ban, so the page is not discoverable from the internet. Not part of
/// the app's API, so not in the OpenAPI contract.
/// </summary>
internal static class DownloadPageApi
{
    public const string LanPath = "/download";
    public const string LinkPath = "/d";
    private const string ApkName = "JeekPhoto.apk";
    private const string ZipName = WindowsClientUpdates.ZipName;

    public static bool IsPagePath(PathString path)
    {
        var value = path.Value ?? "";
        if (value.Equals(LanPath, StringComparison.OrdinalIgnoreCase)
            || value.Equals($"{LanPath}/{ApkName}", StringComparison.OrdinalIgnoreCase)
            || value.Equals($"{LanPath}/{ZipName}", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!path.StartsWithSegments(LinkPath, StringComparison.OrdinalIgnoreCase, out var remaining))
            return false;
        var rest = remaining.Value ?? "";
        if (rest.Length <= 1 || rest[0] != '/')
            return false;
        var tail = rest.AsSpan(1);
        var slash = tail.IndexOf('/');
        if (slash < 0)
            return true;
        var filePart = tail[(slash + 1)..];
        return slash > 0 && (filePart.Equals(ApkName, StringComparison.OrdinalIgnoreCase) || filePart.Equals(ZipName, StringComparison.OrdinalIgnoreCase));
    }

    public static void Map(IEndpointRouteBuilder app, PhotoServer server)
    {
        app.MapGet(LanPath, (HttpContext context) =>
                Local(context) ? Page(server, LanPath) : Denied(server, context))
            .ExcludeFromDescription();
        app.MapGet($"{LanPath}/{ZipName}", (HttpContext context) =>
                Local(context) ? Zip(server) : Denied(server, context))
            .ExcludeFromDescription();
        app.MapGet($"{LanPath}/{ApkName}", (HttpContext context) =>
                Local(context) ? Apk(server) : Denied(server, context))
            .ExcludeFromDescription();
        app.MapGet($"{LinkPath}/{{token}}", (string token, HttpContext context) =>
                server.DownloadLinks.IsValid(token) ? Page(server, $"{LinkPath}/{token}") : Denied(server, context))
            .ExcludeFromDescription();
        app.MapGet($"{LinkPath}/{{token}}/{ZipName}", (string token, HttpContext context) =>
                server.DownloadLinks.IsValid(token) ? Zip(server) : Denied(server, context))
            .ExcludeFromDescription();
        app.MapGet($"{LinkPath}/{{token}}/{ApkName}", (string token, HttpContext context) =>
                server.DownloadLinks.IsValid(token) ? Apk(server) : Denied(server, context))
            .ExcludeFromDescription();
    }

    private static bool Local(HttpContext context) =>
        !ProxyProtocolV2.IsProxied(context) && DownloadLinks.IsLocal(context.Connection.RemoteIpAddress);

    private static IResult Denied(PhotoServer server, HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        server.Guard.Unauthorized((address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address)?.ToString() ?? "");
        return Results.NotFound();
    }

    private static IResult Apk(PhotoServer server) =>
        server.AppUpdates.Current() is { } current
            ? Results.File(current.ApkPath, "application/vnd.android.package-archive",
                $"JeekPhoto-{current.Release.VersionCode}.apk",
                entityTag: new EntityTagHeaderValue($"\"{current.Release.Sha256}\""), enableRangeProcessing: true)
            : Results.NotFound();

    private static IResult Zip(PhotoServer server) =>
        server.WindowsClient.Current() is { } current
            ? Results.File(current.ZipPath, "application/zip", $"JeekPhotoViewer-{current.Release.VersionCode}.zip",
                entityTag: new EntityTagHeaderValue($"\"{current.Release.Sha256}\""), enableRangeProcessing: true)
            : Results.NotFound();

    /// <param name="basePath">The page's own path; the files are below it.</param>
    private static IResult Page(PhotoServer server, string basePath)
    {
        var apkPath = $"{basePath}/{ApkName}";
        var name = WebUtility.HtmlEncode(server.Settings.ServerName);
        var body = server.AppUpdates.Current() is not { Release: var release }
            ? "<p>电脑上还没有部署安装包。</p>"
            : $"""
               <p class="meta">版本 {release.VersionCode} · {release.Size / 1024.0 / 1024:0.0} MB · Android 8.0 及以上</p>
               <a class="button" href="{apkPath}">下载安装包</a>
               <ol>
                 <li>下载后打开安装包。第一次安装时，按提示允许浏览器“安装未知应用”。</li>
                 <li>浏览器提示“文件可能有害”时选择保留，这是因为它不是从应用商店下载的。</li>
                 <li>装好后打开 JeekPhoto，扫描电脑上的配对二维码。</li>
               </ol>
               """;
        if (server.WindowsClient.Current() is { Release: var pc })
        {
            body += $"""
                <h2>电脑客户端</h2>
                <p class="meta">版本 {pc.VersionCode} · {pc.Size / 1024.0 / 1024:0.0} MB · Windows 10 及以上（64 位）</p>
                <a class="button" href="{basePath}/{ZipName}">下载电脑客户端</a>
                <ol>
                  <li>解压到一个固定的文件夹，运行 JeekPhotoViewer.exe。以后有新版本时它会自己更新。</li>
                  <li>在装有 JeekPhoto 的电脑上打开“设备 → 配对新手机…”，点“复制配对链接”，粘贴到客户端里。</li>
                </ol>
                """;
        }


        var html = $$"""
            <!DOCTYPE html>
            <html lang="zh-CN">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="robots" content="noindex">
            <title>安装 JeekPhoto</title>
            <style>
              body { font-family: system-ui, sans-serif; margin: 0; padding: 32px 24px; max-width: 520px; line-height: 1.6;
                     color: #1c1b1f; background: #fffbfe; }
              h1 { font-size: 24px; margin: 0 0 4px; }
              h2 { font-size: 20px; margin: 32px 0 4px; }
              .meta { color: #666; margin: 0 0 24px; }
              .button { display: block; text-align: center; padding: 14px; border-radius: 24px; background: #4a5c92;
                        color: #fff; text-decoration: none; font-size: 18px; margin-bottom: 24px; }
              ol { padding-left: 20px; color: #444; }
              @media (prefers-color-scheme: dark) { body { color: #e6e1e5; background: #1c1b1f; } .meta, ol { color: #aaa; } }
            </style>
            </head>
            <body>
            <h1>JeekPhoto 手机端</h1>
            <p class="meta">浏览电脑“{{name}}”上的照片</p>
            {{body}}
            </body>
            </html>
            """;
        return Results.Content(html, "text/html; charset=utf-8");
    }
}
