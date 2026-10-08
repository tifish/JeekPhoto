using System.Net;
using JeekPhoto.Core.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;

namespace JeekPhoto.Core.Api;

/// <summary>
/// A plain web page for installing the app on a phone that does not have it yet, opened in the
/// phone's browser: <see cref="LanPath"/> from the home network, <see cref="LinkPath"/>/{token}
/// through a temporary link from anywhere. Anything else gets the same bare 404 as an unknown
/// path and counts towards a ban, so the page is not discoverable from the internet. Not part of
/// the app's API, so not in the OpenAPI contract.
/// </summary>
internal static class DownloadPageApi
{
    public const string LanPath = "/download";
    public const string LinkPath = "/d";
    private const string ApkName = "JeekPhoto.apk";

    public static bool IsPagePath(PathString path) => path.StartsWithSegments(LanPath) || path.StartsWithSegments(LinkPath);

    public static void Map(IEndpointRouteBuilder app, PhotoServer server)
    {
        app.MapGet(LanPath, (HttpContext context) =>
                Local(server, context) ? Page(server, $"{LanPath}/{ApkName}") : Denied(server, context))
            .ExcludeFromDescription();
        app.MapGet($"{LanPath}/{ApkName}", (HttpContext context) =>
                Local(server, context) ? Apk(server) : Denied(server, context))
            .ExcludeFromDescription();
        app.MapGet($"{LinkPath}/{{token}}", (string token, HttpContext context) =>
                server.DownloadLinks.IsValid(token) ? Page(server, $"{LinkPath}/{token}/{ApkName}") : Denied(server, context))
            .ExcludeFromDescription();
        app.MapGet($"{LinkPath}/{{token}}/{ApkName}", (string token, HttpContext context) =>
                server.DownloadLinks.IsValid(token) ? Apk(server) : Denied(server, context))
            .ExcludeFromDescription();
    }

    private static bool Local(PhotoServer server, HttpContext context) => DownloadLinks.IsLocal(context.Connection.RemoteIpAddress);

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

    private static IResult Page(PhotoServer server, string apkPath)
    {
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
