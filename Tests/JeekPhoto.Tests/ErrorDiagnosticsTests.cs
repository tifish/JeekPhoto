using System.Net;
using System.Net.Sockets;
using JeekPhoto.Core;
using Xunit;

namespace JeekPhoto.Tests;

public class ErrorDiagnosticsTests
{
    [Fact]
    public void Format_IncludesTimeVersionStageTargetHostExceptionAndAttempts()
    {
        var inner = new SocketException((int)SocketError.TimedOut);
        var outer = new HttpRequestException("Connection timed out", inner);
        var attempts = new List<HostAttempt>
        {
            new("192.168.0.109:52443", true, "SocketException: [TimedOut] timeout"),
            new("fxt.example.com:52443", false, "HTTP 502: Bad Gateway"),
        };

        var text = ErrorDiagnostics.Format(
            summary: "无法连接电脑 FXT",
            operation: "探测服务器地址 (GET /api/v1/status)",
            error: outer,
            target: "FXT",
            host: "192.168.0.109:52443",
            attempts: attempts,
            extra: [("触发", "手动重试")],
            now: new DateTimeOffset(2026, 4, 12, 9, 4, 5, TimeSpan.FromHours(8)));

        Assert.StartsWith("无法连接电脑 FXT\n", text);
        Assert.Contains("时间：2026-04-12 09:04:05", text);
        Assert.Contains("版本：", text);
        Assert.Contains("阶段：探测服务器地址 (GET /api/v1/status)", text);
        Assert.Contains("目标：FXT · 地址：192.168.0.109:52443", text);
        Assert.Contains("触发：手动重试", text);
        Assert.Contains("HttpRequestException", text);
        Assert.Contains("SocketException: [TimedOut]", text);
        Assert.Contains("192.168.0.109:52443(LAN/", text);
        Assert.Contains("fxt.example.com:52443(外网/HTTP 502: Bad Gateway)", text);
    }

    [Fact]
    public void Sanitize_RedactsBearerTokensAndSecretParameters()
    {
        var raw = "Authorization: Bearer abc.def_123 token=secret1 meshKey:0123abcd code=998877 pollSecret=top";
        var clean = ErrorDiagnostics.Sanitize(raw);

        Assert.DoesNotContain("abc.def_123", clean);
        Assert.DoesNotContain("secret1", clean);
        Assert.DoesNotContain("0123abcd", clean);
        Assert.DoesNotContain("998877", clean);
        Assert.DoesNotContain("top", clean);
        Assert.Contains("Bearer ***", clean);
        Assert.Contains("token=***", clean);
        Assert.Contains("meshKey:***", clean);
        Assert.Contains("code=***", clean);
        Assert.Contains("pollSecret=***", clean);
    }

    [Fact]
    public void ExtractHttpErrorDetail_ParsesProblemDetailsJsonOrFallsBackToSnippet()
    {
        Assert.Equal("目录不存在", ErrorDiagnostics.ExtractHttpErrorDetail("""{"detail":"目录不存在","status":404}"""));
        Assert.Equal("plain error text", ErrorDiagnostics.ExtractHttpErrorDetail("  plain\nerror\ttext  "));
        Assert.Null(ErrorDiagnostics.ExtractHttpErrorDetail("   "));
    }
}
