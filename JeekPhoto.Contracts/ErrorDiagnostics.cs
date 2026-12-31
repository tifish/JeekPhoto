using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace JeekPhoto.Core;

/// <summary>One candidate server host attempt and why it failed.</summary>
public sealed record HostAttempt(string Host, bool? IsLan, string Reason);

/// <summary>
/// Two-tier user-facing error formatter shared across PC server, PC client, and standalone viewer:
/// produces a concise summary plus compact structured diagnostic lines (time, version, stage,
/// target/host, exception chain, HTTP status/body, host probe attempts) with secrets redacted.
/// </summary>
public static partial class ErrorDiagnostics
{
    private static readonly string CachedVersion = ResolveAppVersion();

    public static string AppVersion => CachedVersion;

    public static string Format(
        string summary,
        string operation,
        Exception? error = null,
        string? target = null,
        string? host = null,
        IReadOnlyList<HostAttempt>? attempts = null,
        IEnumerable<(string Label, string Value)>? extra = null,
        DateTimeOffset? now = null)
    {
        var details = FormatDetails(operation, error, target, host, attempts, extra, now);
        return string.IsNullOrWhiteSpace(details) ? summary : $"{summary}\n{details}";
    }

    public static string FormatDetails(
        string operation,
        Exception? error = null,
        string? target = null,
        string? host = null,
        IReadOnlyList<HostAttempt>? attempts = null,
        IEnumerable<(string Label, string Value)>? extra = null,
        DateTimeOffset? now = null)
    {
        var lines = new List<string>(8);
        var ts = (now ?? DateTimeOffset.Now).ToString("yyyy-MM-dd HH:mm:ss");
        lines.Add($"时间：{ts} · 版本：{CachedVersion}");
        if (!string.IsNullOrWhiteSpace(operation))
            lines.Add($"阶段：{Sanitize(operation, 160)}");

        var env = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(target))
            env.Add($"目标：{Sanitize(target, 80)}");
        if (!string.IsNullOrWhiteSpace(host))
            env.Add($"地址：{Sanitize(host, 120)}");
        if (env.Count > 0)
            lines.Add(string.Join(" · ", env));

        if (extra is not null)
        {
            foreach (var (label, value) in extra)
            {
                var clean = Sanitize(value, 180);
                if (clean.Length > 0)
                    lines.Add($"{label}：{clean}");
            }
        }

        if (error is not null)
            lines.Add($"原因：{DescribeException(error)}");

        if (attempts is { Count: > 0 })
            lines.Add($"地址尝试：{FormatHostAttempts(attempts)}");

        return string.Join("\n", lines);
    }

    public static string DescribeException(Exception ex)
    {
        var top = FormatSingleException(ex, 180);
        var root = RootCauseOf(ex);
        if (ReferenceEquals(root, ex))
            return top;
        var rootText = FormatSingleException(root, 140);
        return top.Contains(rootText, StringComparison.Ordinal) ? top : $"{top} <- {rootText}";
    }

    public static string FormatHostAttempts(IReadOnlyList<HostAttempt> attempts, int maxItems = 6)
    {
        if (attempts.Count == 0)
            return "无";

        var sb = new StringBuilder();
        var count = Math.Min(attempts.Count, maxItems);
        for (var i = 0; i < count; i++)
        {
            if (i > 0) sb.Append("; ");
            var a = attempts[i];
            var tier = a.IsLan switch
            {
                true => "LAN/",
                false => "外网/",
                null => "",
            };
            sb.Append(a.Host).Append('(').Append(tier).Append(Sanitize(a.Reason, 90)).Append(')');
        }
        if (attempts.Count > maxItems)
            sb.Append("; 等共 ").Append(attempts.Count).Append(" 个地址");
        return sb.ToString();
    }

    public static string? ExtractHttpErrorDetail(string? rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
            return null;
        var trimmed = rawBody.Trim();
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in (ReadOnlySpan<string>)["detail", "error", "message", "title"])
                {
                    if (doc.RootElement.TryGetProperty(key, out var prop) &&
                        prop.ValueKind == JsonValueKind.String &&
                        prop.GetString() is { Length: > 0 } val)
                    {
                        return Sanitize(val, 160);
                    }
                }
            }
        }
        catch
        {
        }
        return Sanitize(trimmed, 160);
    }

    public static string Sanitize(string? raw, int maxLength = 220)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        var collapsed = WhitespaceRegex().Replace(raw.Replace('\r', ' ').Replace('\n', ' '), " ").Trim();
        collapsed = BearerRegex().Replace(collapsed, "Bearer ***");
        collapsed = SecretParamRegex().Replace(collapsed, "$1$2***");
        return collapsed.Length <= maxLength ? collapsed : collapsed[..(maxLength - 1)] + "…";
    }

    private static string FormatSingleException(Exception ex, int maxMsgLen)
    {
        var typeName = ex.GetType().Name;
        var extraTag = ex switch
        {
            SocketException se => $"[{se.SocketErrorCode}] ",
            HttpRequestException hre when hre.StatusCode is { } sc => $"[HTTP {(int)sc}] ",
            HttpRequestException hre when hre.HttpRequestError != HttpRequestError.Unknown => $"[{hre.HttpRequestError}] ",
            AuthenticationException => "[TLS] ",
            _ => "",
        };
        var msg = Sanitize(ex.Message, maxMsgLen);
        return msg.Length > 0 ? $"{typeName}: {extraTag}{msg}" : $"{typeName}{(extraTag.Length > 0 ? ": " + extraTag.Trim() : "")}";
    }

    private static Exception RootCauseOf(Exception ex)
    {
        var cur = ex;
        var depth = 0;
        while (cur.InnerException is { } inner && depth < 8)
        {
            if (cur is AggregateException agg && agg.InnerExceptions.Count == 1)
                cur = agg.InnerExceptions[0];
            else
                cur = inner;
            depth++;
        }
        return cur;
    }

    private static string ResolveAppVersion()
    {
        try
        {
            var entry = Assembly.GetEntryAssembly();
            var info = entry?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                var plus = info.IndexOf('+');
                var clean = plus > 0 ? info[..plus] : info;
                return clean.StartsWith('v') ? clean : "v" + clean;
            }
            var ver = entry?.GetName().Version;
            if (ver is not null)
                return $"v{ver.Major}.{ver.Minor}.{ver.Build}";
        }
        catch
        {
        }
        return "v?";
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\bBearer\s+[A-Za-z0-9._~+/=-]+", RegexOptions.IgnoreCase)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"\b(token|code|meshKey|pollSecret|password|secret)\s*([=:])\s*([^\s&,""'}\]）]+)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretParamRegex();
}
