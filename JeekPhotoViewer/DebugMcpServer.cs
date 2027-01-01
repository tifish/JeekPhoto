using System.Text;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using JeekPhoto.Services;
using JeekTools;
using JeekTools.Mcp;

namespace JeekPhotoViewer;

/// <summary>
/// Unified AOT-safe MCP server for JeekPhotoViewer, active in both Debug and Release builds.
/// </summary>
internal static class DebugMcpServer
{
    private static McpHost? _host;

    public static void Start()
    {
        _host = new McpHost(new McpHostOptions
        {
            ServerName = "jeekphotoviewer",
            ServerTitle = "JeekPhotoViewer MCP Server",
            GetVersion = () => typeof(Program).Assembly.GetName().Version?.Major.ToString() ?? "0",
            Enabled = true,
            PipeName = Program.IsDebugBuild ? McpPipeNames.Debug(Program.InstanceId) : McpPipeNames.ViewerBase,
            DefaultPort = 0,
            UiInvoker = func => Dispatcher.UIThread.InvokeAsync(func).GetTask().WaitAsync(TimeSpan.FromSeconds(15)),
            Describe = Describe,
        });
        _host.Start();
    }

    private static App CurrentApp => (App)Application.Current!;

    private static string Describe()
    {
        var sb = new StringBuilder();
        sb.AppendLine("JeekPhotoViewer MCP server.");
        sb.AppendLine($"InstanceId: {Program.InstanceId}");
        sb.AppendLine($"Data: {Program.DataDirectory}");
        sb.AppendLine($"Log file: {LogManager.CurrentRollingLogFile}");
        sb.AppendLine($"Paired: {CurrentApp.Source is not null} ({CurrentApp.Source?.Name}), status {CurrentApp.Source?.Status}, host {CurrentApp.Source?.Connection.Host}");
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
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
}
