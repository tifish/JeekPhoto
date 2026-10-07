using System.Linq;
using System.Text.Json.Nodes;

namespace JeekPhoto.Services;

/// <summary>
/// Tool schemas of the Debug MCP surface. Linked into the JeekPhotoMcp adapter so it can list
/// the tools while the app is not running. A tool missing here is invisible to clients.
/// </summary>
public static class DebugMcpContract
{
    public const string PathHelp =
        "Paths start from a root: App (the Application), Desktop (the desktop lifetime), MainWindow, " +
        "MainVm (MainWindow.DataContext), Host (AppHost: settings and services) or Server (PhotoServer). " +
        "Segments: '.Member' reads a property or field (non-public included), '[0]' indexes a list, " +
        "'[\"key\"]' indexes a dictionary, and '#Name' finds a named control in the visual tree. " +
        "Examples: Server.Settings.PhotoRoot, MainWindow.#StatusText.Text";

    public static JsonArray BuildToolList() => new(
        Tool("describe", "Overview of the running app: instance, windows, roots, path syntax and log file. Start here.", new()),
        Tool("get_value", "Read a value from the app's object graph. " + PathHelp,
            new() { ["path"] = Prop("string", "Object path to read."), ["depth"] = Prop("integer", "Nested expansion depth, 0-5 (default 1).") }, ["path"]),
        Tool("set_value", "Write a property, field or list element on the UI thread. " + PathHelp,
            new() { ["path"] = Prop("string", "Object path to write."), ["value"] = new JsonObject { ["description"] = "New JSON value; {$path: ...} passes a live object." } }, ["path", "value"]),
        Tool("invoke", "Execute an ICommand or call a method on the UI thread; awaits returned tasks. " + PathHelp,
            new() { ["path"] = Prop("string", "Object path ending with a command or method."), ["args"] = new JsonObject { ["type"] = "array", ["description"] = "JSON arguments." }, ["depth"] = Prop("integer", "Return expansion depth, 0-5 (default 1).") }, ["path"]),
        Tool("list_members", "List properties, fields and methods at a path. " + PathHelp,
            new() { ["path"] = Prop("string", "Object path to inspect.") }, ["path"]),
        Tool("visual_tree", "Dump the visual tree below a visual.",
            new() { ["path"] = Prop("string", "Starting Visual path (default MainWindow)."), ["max_depth"] = Prop("integer", "Maximum depth (default 12).") }),
        Tool("screenshot", "Render a window to PNG (the main window unless a path to another window is given).",
            new() { ["path"] = Prop("string", "Window path (default MainWindow).") }),
        Tool("show_main_window", "Open (or activate) the management window.", new()),
        Tool("read_logs", "Read the current app log tail.",
            new() { ["lines"] = Prop("integer", "Lines, 1-2000 (default 200)."), ["filter"] = Prop("string", "Case-insensitive filter.") }),
        Tool("server_status", "Server snapshot: HTTPS endpoint, certificate fingerprint, index and generation progress.", new()),
        Tool("api_request",
            "Send an HTTPS request to this instance's own API as a built-in debug device, pinning the server certificate. " +
            "JSON responses are returned as text; binary responses report status, content type, length and image size.",
            new()
            {
                ["path"] = Prop("string", "Path and query, e.g. /api/v1/folders/0."),
                ["method"] = Prop("string", "HTTP method (default GET)."),
                ["body"] = Prop("string", "Optional JSON request body."),
                ["auth"] = Prop("boolean", "Send the debug device token (default true)."),
                ["headers"] = new JsonObject { ["type"] = "object", ["description"] = "Extra request headers." },
            }, ["path"]));

    private static JsonObject Tool(string name, string description, JsonObject properties, string[]? required = null)
    {
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (required is { Length: > 0 })
            schema["required"] = new JsonArray(required.Select(JsonNode (r) => r).ToArray());
        return new JsonObject { ["name"] = name, ["description"] = description, ["inputSchema"] = schema };
    }

    private static JsonObject Prop(string type, string description) =>
        new() { ["type"] = type, ["description"] = description };
}
