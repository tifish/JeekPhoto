using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Services;

public sealed record FirewallStatus(string State, int Port, bool Ready = false, string Error = "",
    string RuleName = "", int AutomaticBlockCount = 0, int CustomBlockCount = 0);

/// <summary>Checks at startup or port changes; requests UAC only when repair is needed.</summary>
public sealed class Firewall
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(Firewall));
    private FirewallStatus _status = new("not_checked", 0);
    private readonly object _gate = new();
    private bool _running;
    private int _requestedPort;
    public FirewallStatus Status => Volatile.Read(ref _status);
    public Func<Task>? BeforeElevation { get; set; }

    public static string RuleName => DebugInstanceContext.IsDebugBuild
        ? $"JeekPhoto (Debug {DebugInstanceContext.InstanceId})"
        : "JeekPhoto";

    public static bool IsElevated
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public void Start(int port)
    {
        lock (_gate)
        {
            _requestedPort = port;
            if (_running) return;
            _running = true;
            SetStatus(new("checking", port));
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    int target;
                    lock (_gate) target = _requestedPort;
                    SetStatus(new("checking", target));
                    await EnsureAsync(target);
                    lock (_gate)
                    {
                        if (_requestedPort != target) continue;
                        _running = false;
                        return;
                    }
                }
            });
        }
    }

    public Task<FirewallStatus> InspectAsync(int port) => RunScriptAsync(port, repair: false);

    private void SetStatus(FirewallStatus status)
    {
        Volatile.Write(ref _status, status);
        Log.ZLogInformation($"Firewall: {status.State}, port={status.Port}, error={status.Error}");
    }

    private async Task EnsureAsync(int port)
    {
        try
        {
            var check = await InspectAsync(port);
            if (check.Ready || check.State == "blocked") { SetStatus(check); return; }
            if (IsElevated)
            {
                SetStatus(check with { State = "repairing" });
                check = await RunScriptAsync(port, repair: true);
            }
            else
            {
                SetStatus(check with { State = "awaiting_user" });
                if (BeforeElevation is { } activate) await activate();
                // runas waits for UAC. Keep it off the UI thread; MCP polls awaiting_user.
                var code = await Task.Run(async () =>
                {
                    var start = ScriptStart(port, repair: true);
                    start.UseShellExecute = true;
                    start.Verb = "runas";
                    start.WindowStyle = ProcessWindowStyle.Hidden;
                    using var process = Process.Start(start) ?? throw new IOException(Localizer.Get(LocKeys.Firewall_CannotStart));
                    SetStatus(check with { State = "repairing" });
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40));
                    return process.ExitCode;
                });
                check = await InspectAsync(port);
                if (!check.Ready && code != 0 && check.Error.Length == 0)
                    check = check with { State = "error", Error = Localizer.Get(LocKeys.Firewall_ExitCode, code) };
            }
            SetStatus(check);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            SetStatus(new("cancelled", port, Error: Localizer.Get(LocKeys.Firewall_UserCancelled)));
        }
        catch (Exception ex) { SetStatus(new("error", port, Error: ex.Message)); }
    }

    private static ProcessStartInfo ScriptStart(int port, bool repair)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var script = Path.Combine(AppContext.BaseDirectory, "Scripts", "Firewall.ps1");
        if (!File.Exists(script)) throw new FileNotFoundException(Localizer.Get(LocKeys.Firewall_MissingScript), script);
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
                     "-Port", port.ToString(System.Globalization.CultureInfo.InvariantCulture), "-RuleName", RuleName })
            start.ArgumentList.Add(argument);
        if (repair) start.ArgumentList.Add("-Repair");
        return start;
    }

    private static async Task<FirewallStatus> RunScriptAsync(int port, bool repair)
    {
        var start = ScriptStart(port, repair);
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.UTF8;
        using var process = Process.Start(start) ?? throw new IOException(Localizer.Get(LocKeys.Firewall_CannotCheck));
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40)); }
        catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
        var output = (await stdout).Trim();
        if (output.Length == 0) throw new IOException(Localizer.Get(LocKeys.Firewall_CannotRead, await stderr));
        return JsonSerializer.Deserialize(output, JeekPhotoJsonContext.Default.FirewallStatus)
            ?? throw new IOException(Localizer.Get(LocKeys.Firewall_CannotRead, await stderr));
    }
}
