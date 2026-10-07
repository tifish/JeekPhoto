using System.ComponentModel;
using System.Diagnostics;

namespace JeekPhoto.Services;

/// <summary>Allows phones through Windows Firewall: one inbound TCP rule for the HTTPS port (needs UAC).</summary>
public static class Firewall
{
    public static string RuleName => DebugInstanceContext.IsDebugBuild
        ? $"JeekPhoto (Debug {DebugInstanceContext.InstanceId})"
        : "JeekPhoto";

    /// <summary>Replaces the rule with one for <paramref name="port"/>; returns an error message or null.</summary>
    public static async Task<string?> AllowPortAsync(int port)
    {
        var script = $"netsh advfirewall firewall delete rule name=\"{RuleName}\" >nul 2>&1 & " +
                     $"netsh advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow protocol=TCP localport={port} profile=any";
        try
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c {script}")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            })!;
            await process.WaitForExitAsync();
            return process.ExitCode == 0 ? null : $"netsh 退出码 {process.ExitCode}";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return "已取消管理员授权";
        }
    }
}
