using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using JeekPhoto.Core;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Services;

/// <summary>
/// App-specific configuration over the generic <see cref="McpHost"/>: object-graph roots,
/// '#Name' visual-tree lookup, Avalonia tools and server probes. Compiled into every
/// configuration, but only Debug builds listen. Agents reach it through the fixed per-user
/// JeekPhotoMcp.exe via the repo-root JeekPhotoDebugMcp.cmd, which forwards stdio to this
/// worktree's named pipe.
/// </summary>
internal static partial class DebugMcpServer
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(DebugMcpServer));
    private static readonly JsonSerializerOptions PrettyOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly ObjectGraph Graph = new(new ObjectGraphOptions
    {
        ResolveRoot = ResolveRoot,
        RootNamesHelp = "App, Desktop, MainWindow, MainVm, Host, Server",
        FindNamedChild = (target, name) => target is Visual visual
            ? FindDescendantByName(visual, name)
            : throw new InvalidOperationException($"'#{name}' requires a Visual; {target.GetType().Name} is not one."),
    });

    private static readonly McpHost Host = CreateHost();

    public static void Start()
    {
        Host.Start();
        if (Host.PipeName.Length > 0)
            Log.ZLogInformation($"Debug MCP listening on \\\\.\\pipe\\{Host.PipeName}");
    }

    public static void Stop() => Host.Stop();

    private static McpHost CreateHost()
    {
        var host = new McpHost(new McpHostOptions
        {
            ServerName = "jeekphoto-debug",
            ServerTitle = "JeekPhoto Debug Server",
            Graph = Graph,
            GetVersion = () => AppVersion.Current,
            Enabled = DebugInstanceContext.IsDebugBuild,
            PipeName = DebugInstanceContext.DebugMcpPipeName,
            DefaultPort = 0,
            UiInvoker = func => Dispatcher.UIThread.InvokeAsync(func).GetTask().WaitAsync(TimeSpan.FromSeconds(15)),
            Describe = BuildDescribeText,
            ToolListProvider = DebugMcpContract.BuildToolList,
        });

        host.AddTool("visual_tree", VisualTreeAsync);
        host.AddTool("screenshot", ScreenshotAsync);
        host.AddTool("show_main_window", async _ =>
        {
            await OnUiAsync(() =>
            {
                CurrentApp.ShowMainWindow();
                return true;
            });
            return ToolText("Main window shown.");
        });
        host.AddTool("server_status", _ => Task.FromResult(ToolText(
            JsonSerializer.Serialize(BuildServerSnapshot(), PrettyOptions))));
        host.AddTool("api_request", ApiRequestAsync);
        return host;
    }

    private static Task<T> OnUiAsync<T>(Func<T> func) => Host.OnUiAsync(func);

    private static JsonObject ToolText(string text, bool isError = false) => McpHost.ToolText(text, isError);

    private static App CurrentApp => (App)Application.Current!;

    private static PhotoServer Server => CurrentApp.Host.Server;

    #region Roots

    private static IClassicDesktopStyleApplicationLifetime? Desktop =>
        Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;

    private static object ResolveRoot(string name) => name switch
    {
        "App" => CurrentApp,
        "Desktop" => Desktop ?? throw new InvalidOperationException("No desktop lifetime."),
        "MainWindow" => Desktop?.MainWindow
                        ?? throw new InvalidOperationException("The main window is not open; call show_main_window first."),
        "MainVm" => Desktop?.MainWindow?.DataContext
                    ?? throw new InvalidOperationException("The main window is not open; call show_main_window first."),
        "Host" => CurrentApp.Host,
        "Server" => Server,
        _ => throw new InvalidOperationException($"Unknown root '{name}'. Available roots: App, Desktop, MainWindow, MainVm, Host, Server."),
    };

    private static Visual? FindDescendantByName(Visual root, string name)
    {
        var queue = new Queue<Visual>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var visual = queue.Dequeue();
            if (visual is StyledElement styled && styled.Name == name)
                return visual;
            foreach (var child in visual.GetVisualChildren())
                queue.Enqueue(child);
        }

        return null;
    }

    #endregion

    #region Describe

    private static string BuildDescribeText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"JeekPhoto debug MCP server (version {AppVersion.Current}).");
        sb.AppendLine($"InstanceId: {DebugInstanceContext.InstanceId}");
        sb.AppendLine($"WorkspaceRoot: {DebugInstanceContext.WorkspaceRoot}");
        sb.AppendLine($"ProcessId: {Environment.ProcessId}");
        sb.AppendLine($"Pipe: \\\\.\\pipe\\{Host.PipeName}");
        sb.AppendLine($"Process uptime: {DateTime.Now - Process.GetCurrentProcess().StartTime:hh\\:mm\\:ss}");
        sb.AppendLine($"Log file: {LogManager.CurrentRollingLogFile}");
        sb.AppendLine($"HTTPS: https://127.0.0.1:{Server.Port} (listening={Server.IsRunning})");
        sb.AppendLine($"Data: {CurrentApp.Host.Paths.DataDirectory}");
        sb.AppendLine($"Cache: {Server.CacheDirectory}");
        sb.AppendLine();
        sb.AppendLine("Roots for object paths:");
        sb.AppendLine("- App: the Avalonia Application (ShowMainWindow, ExitAsync)");
        sb.AppendLine("- Desktop: the desktop lifetime");
        sb.AppendLine("- MainWindow / MainVm: the management window and its view model (open it with show_main_window)");
        sb.AppendLine("- Host: AppHost (Paths, Server)");
        sb.AppendLine("- Server: PhotoServer (Settings, status, services)");
        sb.AppendLine();
        sb.AppendLine(DebugMcpContract.PathHelp);
        sb.AppendLine();

        if (Desktop is { } desktop)
        {
            sb.AppendLine($"Windows ({desktop.Windows.Count}):");
            foreach (var window in desktop.Windows)
            {
                sb.AppendLine($"- {window.GetType().Name} \"{window.Title}\" Visible={window.IsVisible} " +
                              $"State={window.WindowState} ClientSize={window.ClientSize}");
            }
        }

        return sb.ToString();
    }

    private static object BuildServerSnapshot() => new
    {
        status = Server.GetStatus(),
        fingerprint = Server.CertificateFingerprint,
        cacheDirectory = Server.CacheDirectory,
        settings = new
        {
            Server.Settings.PhotoRoot,
            Server.Settings.CacheDirectory,
            Server.Settings.Port,
            Server.Settings.PublicHost,
            Server.Settings.PublicPort,
            Server.Settings.ServerName,
            Server.Settings.MaxParallelism,
        },
    };

    #endregion

    #region Avalonia tools

    private const int MaxVisualNodes = 2000;

    private static async Task<JsonObject> VisualTreeAsync(JsonObject args)
    {
        var path = args["path"]?.GetValue<string>() ?? "MainWindow";
        var maxDepth = Math.Max(1, args["max_depth"]?.GetValue<int>() ?? 12);

        var text = await OnUiAsync(() =>
        {
            if (Graph.Resolve(path) is not Visual root)
                throw new InvalidOperationException($"'{path}' is not a Visual.");

            var sb = new StringBuilder();
            var count = 0;
            AppendVisual(sb, root, 0, maxDepth, ref count);
            if (count >= MaxVisualNodes)
                sb.AppendLine($"... truncated at {MaxVisualNodes} nodes.");
            return sb.ToString();
        });

        return ToolText(text);
    }

    private static void AppendVisual(StringBuilder sb, Visual visual, int depth, int maxDepth, ref int count)
    {
        if (count >= MaxVisualNodes)
            return;
        count++;

        sb.Append(' ', depth * 2).Append(visual.GetType().Name);
        if (visual is StyledElement { Name.Length: > 0 } named)
            sb.Append(" #").Append(named.Name);
        var bounds = visual.Bounds;
        sb.Append($" [{bounds.X:0},{bounds.Y:0} {bounds.Width:0}x{bounds.Height:0}]");
        if (!visual.IsVisible)
            sb.Append(" HIDDEN");
        switch (visual)
        {
            case TextBlock { Text.Length: > 0 } textBlock:
                sb.Append($" Text=\"{ObjectGraph.Truncate(textBlock.Text, 80)}\"");
                break;
            case TextBox textBox:
                sb.Append($" Text=\"{ObjectGraph.Truncate(textBox.Text ?? "", 80)}\"");
                break;
            case ContentControl { Content: string content }:
                sb.Append($" Content=\"{ObjectGraph.Truncate(content, 80)}\"");
                break;
        }

        sb.AppendLine();
        if (depth >= maxDepth)
            return;
        foreach (var child in visual.GetVisualChildren())
            AppendVisual(sb, child, depth + 1, maxDepth, ref count);
    }

    private static async Task<JsonObject> ScreenshotAsync(JsonObject args)
    {
        var path = args["path"]?.GetValue<string>() ?? "MainWindow";
        var (bytes, width, height) = await OnUiAsync(() =>
        {
            if (Graph.Resolve(path) is not TopLevel window)
                throw new InvalidOperationException($"'{path}' is not a window.");
            var scaling = window.RenderScaling;
            var size = new PixelSize(
                Math.Max(1, (int)Math.Ceiling(window.ClientSize.Width * scaling)),
                Math.Max(1, (int)Math.Ceiling(window.ClientSize.Height * scaling)));
            using var bitmap = new RenderTargetBitmap(size, new Vector(96 * scaling, 96 * scaling));
            bitmap.Render(window);
            using var stream = new MemoryStream();
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
            return (stream.ToArray(), size.Width, size.Height);
        });

        return new JsonObject
        {
            ["content"] = new JsonArray(
                new JsonObject { ["type"] = "text", ["text"] = $"Screenshot of {path}, {width}x{height}px." },
                new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(bytes), ["mimeType"] = "image/png" }),
        };
    }

    #endregion

    #region API probe

    private static async Task<JsonObject> ApiRequestAsync(JsonObject args)
    {
        var path = McpHost.RequiredString(args, "path");
        var method = new HttpMethod(args["method"]?.GetValue<string>() ?? "GET");
        var auth = args["auth"]?.GetValue<bool>() ?? true;

        using var handler = new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All };
        var fingerprint = Server.CertificateFingerprint;
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            certificate is not null && Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(certificate.GetRawCertData())) == fingerprint;
        using var client = new HttpClient(handler) { BaseAddress = new Uri($"https://127.0.0.1:{Server.Port}") };
        using var request = new HttpRequestMessage(method, path);
        request.Version = new Version(2, 0);
        if (args["body"]?.GetValue<string>() is { Length: > 0 } body)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (auth && DebugDeviceToken() is { Length: > 0 } token)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (args["headers"] is JsonObject headers)
        {
            foreach (var (name, value) in headers)
                request.Headers.TryAddWithoutValidation(name, value?.GetValue<string>());
        }

        var watch = Stopwatch.StartNew();
        using var response = await client.SendAsync(request);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        watch.Stop();

        var sb = new StringBuilder();
        sb.AppendLine($"HTTP/{response.Version} {(int)response.StatusCode} {response.ReasonPhrase} in {watch.ElapsedMilliseconds} ms");
        foreach (var header in response.Headers.Concat(response.Content.Headers))
            sb.AppendLine($"{header.Key}: {string.Join(", ", header.Value)}");
        sb.AppendLine();

        var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
        if (contentType.Contains("json") || contentType.StartsWith("text/"))
        {
            var text = Encoding.UTF8.GetString(bytes);
            if (contentType.Contains("json"))
            {
                try
                {
                    text = JsonNode.Parse(text)?.ToJsonString(PrettyOptions) ?? text;
                }
                catch (JsonException)
                {
                }
            }

            sb.Append(ObjectGraph.Truncate(text, 30000));
        }
        else
        {
            sb.Append($"{bytes.Length} bytes of {contentType}");
            if (ImageProbe.TryGetSize(bytes) is { } size)
                sb.Append($", image {size.Width}x{size.Height}");
        }

        return ToolText(sb.ToString());
    }

    private static string? DebugDeviceToken() => null;

    #endregion
}
