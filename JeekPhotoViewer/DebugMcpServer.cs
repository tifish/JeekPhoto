using System.Text;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using JeekPhoto.Services;
using JeekTools;

namespace JeekPhotoViewer;

/// <summary>
/// The viewer's Debug MCP surface (Debug builds only), on the pipe the JeekPhotoMcp adapter
/// derives from this exe's directory: JeekPhotoViewerDebugMcp.cmd at the repo root starts it.
/// Only the standard object-graph tools; drive the browser through the BrowserVm root and
/// capture windows with Tools\WindowShot.ps1.
/// </summary>
internal static class DebugMcpServer
{
    private static readonly ObjectGraph Graph = new(new ObjectGraphOptions
    {
        ResolveRoot = ResolveRoot,
        RootNamesHelp = "App, Browser, BrowserVm, Source, Pair",
    });

    private static McpHost? _host;

    public static void Start()
    {
        _host = new McpHost(new McpHostOptions
        {
            ServerName = "jeekphotoviewer-debug",
            ServerTitle = "JeekPhotoViewer Debug Server",
            Graph = Graph,
            GetVersion = () => typeof(Program).Assembly.GetName().Version?.Major.ToString() ?? "0",
            Enabled = Program.IsDebugBuild,
            PipeName = McpPipeNames.Debug(Program.InstanceId),
            DefaultPort = 0,
            UiInvoker = func => Dispatcher.UIThread.InvokeAsync(func).GetTask().WaitAsync(TimeSpan.FromSeconds(15)),
            Describe = Describe,
        });
        _host.Start();
    }

    private static App CurrentApp => (App)Application.Current!;

    private static object ResolveRoot(string name) => name switch
    {
        "App" => CurrentApp,
        "Browser" => CurrentApp.Browser ?? throw new InvalidOperationException("Not paired: no browser window."),
        "BrowserVm" => CurrentApp.Browser?.Browser ?? throw new InvalidOperationException("Not paired: no browser window."),
        "Source" => CurrentApp.Source ?? throw new InvalidOperationException("Not paired."),
        "Pair" => CurrentApp.Pair ?? throw new InvalidOperationException("The pairing window is not open."),
        _ => throw new InvalidOperationException($"Unknown root '{name}'. Available roots: App, Browser, BrowserVm, Source, Pair."),
    };

    private static string Describe()
    {
        var sb = new StringBuilder();
        sb.AppendLine("JeekPhotoViewer debug MCP server.");
        sb.AppendLine($"InstanceId: {Program.InstanceId}");
        sb.AppendLine($"Data: {Program.DataDirectory}");
        sb.AppendLine($"Log file: {LogManager.CurrentRollingLogFile}");
        sb.AppendLine($"Paired: {CurrentApp.Source is not null} ({CurrentApp.Source?.Name}), status {CurrentApp.Source?.Status}, host {CurrentApp.Source?.Connection.Host}");
        sb.AppendLine("Roots: App, Browser (window), BrowserVm (BrowserViewModel), Source (RemotePhotoSource), Pair (PairViewModel while pairing).");
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            foreach (var window in desktop.Windows)
                sb.AppendLine($"- Window \"{window.Title}\" Visible={window.IsVisible}");
        }

        return sb.ToString();
    }
}
