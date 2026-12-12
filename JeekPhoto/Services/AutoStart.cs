using System.Diagnostics;
using System.Security;
using System.Text;
using System.Text.Json;
using JeekTools;

namespace JeekPhoto.Services;

/// <summary>
/// Starts JeekPhoto when the user logs on, through Task Scheduler rather than the Run key:
/// a task can restart the app every minute if it fails, and has no time limit.
/// </summary>
public static class AutoStart
{
    private static readonly object Gate = new();

    public static bool? SavedPreference(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, "AutoStart.json");
        if (!File.Exists(path))
            return null;
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        return json.RootElement.GetProperty("Enabled").GetBoolean();
    }

    /// <summary>New and upgraded installs opt in once; an explicit opt-out survives restarts.</summary>
    public static string? EnsureDefault(string dataDirectory)
    {
        lock (Gate)
        {
            try
            {
                return SavedPreference(dataDirectory) == false ? null : SetEnabled(true, dataDirectory);
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }
    }

    public static string? SetEnabled(bool enabled, string dataDirectory)
    {
        lock (Gate)
        {
            try
            {
                var error = enabled ? Enable() : IsEnabled() ? Disable() : null;
                if (error is not null)
                    return error;
                SharedDataFile.WriteAllTextAtomic(
                    Path.Combine(dataDirectory, "AutoStart.json"),
                    new System.Text.Json.Nodes.JsonObject { ["Enabled"] = enabled }
                        .ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return null;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }
    }

    public static string TaskName => DebugInstanceContext.IsDebugBuild
        ? $"JeekPhoto (Debug {DebugInstanceContext.InstanceId})"
        : "JeekPhoto";

    public static bool IsEnabled() => RunSchtasks(["/Query", "/TN", TaskName], out _) == 0;

    public static string? Enable()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown executable path.");
        var xmlPath = Path.Combine(Path.GetTempPath(), $"JeekPhoto-task-{Guid.NewGuid():N}.xml");
        File.WriteAllText(xmlPath, TaskXml(exe), Encoding.Unicode);
        try
        {
            return RunSchtasks(["/Create", "/F", "/TN", TaskName, "/XML", xmlPath], out var output) == 0 ? null : output;
        }
        finally
        {
            File.Delete(xmlPath);
        }
    }

    public static string? Disable() =>
        RunSchtasks(["/Delete", "/F", "/TN", TaskName], out var output) == 0 ? null : output;

    internal static string TaskXml(string exe)
    {
        var user = SecurityElement.Escape($"{Environment.UserDomainName}\\{Environment.UserName}");
        var command = SecurityElement.Escape(exe);
        var directory = SecurityElement.Escape(Path.GetDirectoryName(exe)!);
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>JeekPhoto photo server for phones.</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{user}</UserId>
                  <Delay>PT30S</Delay>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{user}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>LeastPrivilege</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <StartWhenAvailable>true</StartWhenAvailable>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
                <RestartOnFailure>
                  <Interval>PT1M</Interval>
                  <Count>999</Count>
                </RestartOnFailure>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{command}</Command>
                  <WorkingDirectory>{directory}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private static int RunSchtasks(string[] arguments, out string output)
    {
        var start = new ProcessStartInfo("schtasks.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(15_000))
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            try { stdoutTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
            try { stderrTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
            output = "schtasks timed out.";
            return -1;
        }

        output = (stdoutTask.Result + stderrTask.Result).Trim();
        return process.ExitCode;
    }
}
