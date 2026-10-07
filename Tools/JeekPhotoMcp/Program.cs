using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JeekPhoto.Services;

[assembly: SupportedOSPlatform("windows")]

// JeekPhoto Debug MCP stdio adapter.
//
// An agent launches this executable (through the repo-root JeekPhotoDebugMcp.cmd) as an
// ordinary stdio MCP server; it forwards JSON-RPC lines to the running app over the named pipe
// of the worktree given by --app. It reconnects when the app restarts and tells the client to
// re-list tools when the app it reaches offers a different list.

var options = AdapterOptions.Parse(args);

using var stdin = new StreamReader(Console.OpenStandardInput(), AdapterText.Utf8);
await using var stdout = new StreamWriter(Console.OpenStandardOutput(), AdapterText.Utf8) { AutoFlush = true };
using var stdoutGate = new SemaphoreSlim(1, 1);

async Task WriteStdoutAsync(string line)
{
    await stdoutGate.WaitAsync().ConfigureAwait(false);
    try
    {
        await stdout.WriteLineAsync(line).ConfigureAwait(false);
    }
    finally
    {
        stdoutGate.Release();
    }
}

using var connection = new PipeConnection(options.PipeName, WriteStdoutAsync);

string? clientToolsJson = null;
var clientToolsGate = new object();
var inFlight = new ConcurrentDictionary<int, Task>();
var nextTaskId = 0;

while (await stdin.ReadLineAsync().ConfigureAwait(false) is { } line)
{
    if (string.IsNullOrWhiteSpace(line))
        continue;

    JsonNode? message;
    try
    {
        message = JsonNode.Parse(line);
    }
    catch (Exception ex)
    {
        await WriteStdoutAsync(AdapterText.RpcError(null, -32700, $"Parse error: {ex.Message}").ToJsonString()).ConfigureAwait(false);
        continue;
    }

    if (message is null)
        continue;

    var taskId = Interlocked.Increment(ref nextTaskId);
    var task = HandleAsync(message);
    inFlight[taskId] = task;
    _ = task.ContinueWith(
        _ => inFlight.TryRemove(taskId, out var removed),
        CancellationToken.None,
        TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default);
}

await Task.WhenAll(inFlight.Values).ConfigureAwait(false);

async Task HandleAsync(JsonNode message)
{
    var envelope = message as JsonObject;
    var method = envelope?["method"]?.GetValue<string>();
    var id = envelope?["id"]?.DeepClone();

    string? response;
    try
    {
        response = await connection.SendAsync(message, AdapterText.ExpectsResponse(message)).ConfigureAwait(false);
    }
    catch (Exception ex)
    {
        var offline = OfflineResponse(method, id, ex.Message);
        if (method == "tools/list")
        {
            lock (clientToolsGate)
                clientToolsJson = ToolsJson(offline);
        }

        if (AdapterText.ExpectsResponse(message))
            await WriteStdoutAsync(offline.ToJsonString()).ConfigureAwait(false);
        return;
    }

    if (response is not null)
    {
        if (method == "initialize")
            response = AdvertiseListChanged(response);
        else if (method == "tools/list")
        {
            lock (clientToolsGate)
                clientToolsJson = ToolsJson(JsonNode.Parse(response));
        }

        await WriteStdoutAsync(response).ConfigureAwait(false);
    }

    // A fresh pipe means a different app process than the one the client's tool list came from.
    if (connection.TakeFreshConnection() && method != "tools/list")
    {
        lock (clientToolsGate)
        {
            if (clientToolsJson is null)
                return;
        }

        await NotifyIfToolsChangedAsync().ConfigureAwait(false);
    }
}

async Task NotifyIfToolsChangedAsync()
{
    string? current;
    try
    {
        var reply = await connection.SendAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = "jeekphoto-adapter-tools-refresh-" + Guid.NewGuid().ToString("N"),
                ["method"] = "tools/list",
            },
            expectsResponse: true).ConfigureAwait(false);
        current = reply is null ? null : ToolsJson(JsonNode.Parse(reply));
    }
    catch
    {
        return;
    }

    lock (clientToolsGate)
    {
        if (current is null || current == clientToolsJson)
            return;
        clientToolsJson = current;
    }

    await WriteStdoutAsync(
        new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/tools/list_changed" }.ToJsonString()).ConfigureAwait(false);
}

static string? ToolsJson(JsonNode? reply) => reply?["result"]?["tools"]?.ToJsonString();

static string AdvertiseListChanged(string response)
{
    if (JsonNode.Parse(response) is not JsonObject reply || reply["result"] is not JsonObject result)
        return response;
    if (result["capabilities"] is not JsonObject capabilities)
        result["capabilities"] = capabilities = new JsonObject();
    if (capabilities["tools"] is not JsonObject tools)
        capabilities["tools"] = tools = new JsonObject();
    tools["listChanged"] = true;
    return reply.ToJsonString();
}

// The app is unreachable. Keep the session usable: the handshake succeeds, the tool list comes
// from the shared contract, and only real tool calls report why nothing happened.
JsonNode OfflineResponse(string? method, JsonNode? id, string reason) => method switch
{
    "initialize" => AdapterText.RpcResult(id, new JsonObject
    {
        ["protocolVersion"] = "2025-06-18",
        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = true } },
        ["serverInfo"] = new JsonObject { ["name"] = "jeekphoto-debug", ["title"] = "JeekPhoto Debug Server", ["version"] = "0" },
    }),
    "ping" => AdapterText.RpcResult(id, new JsonObject()),
    "tools/list" => AdapterText.RpcResult(id, new JsonObject { ["tools"] = DebugMcpContract.BuildToolList() }),
    "tools/call" => AdapterText.RpcResult(id, new JsonObject
    {
        ["content"] = new JsonArray(new JsonObject
        {
            ["type"] = "text",
            ["text"] = $"JeekPhoto is not reachable on \\\\.\\pipe\\{options.PipeName}. Build and launch the Debug app (Run.cmd), then retry. Details: {reason}",
        }),
        ["isError"] = true,
    }),
    _ => AdapterText.RpcError(id, -32601, $"Method not available while JeekPhoto is closed: {method}"),
};

internal static class AdapterText
{
    internal static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    internal static bool ExpectsResponse(JsonNode message) => message switch
    {
        JsonObject single => single["id"] is not null,
        JsonArray batch => batch.Any(item => item is JsonObject entry && entry["id"] is not null),
        _ => true,
    };

    internal static JsonObject RpcResult(JsonNode? id, JsonNode result) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    internal static JsonObject RpcError(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };
}

internal sealed record AdapterOptions(string PipeName)
{
    public static AdapterOptions Parse(string[] args)
    {
        string? pipe = null;
        string? appPath = null;
        for (var i = 0; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--pipe" when value is not null:
                    pipe = value;
                    i++;
                    break;
                case "--app" when value is not null:
                    appPath = value;
                    i++;
                    break;
                case "--surface" when value is not null:
                    i++;
                    break;
            }
        }

        if (pipe is { Length: > 0 })
            return new AdapterOptions(pipe);

        // The instance id is derived from the app directory, exactly as the app derives it.
        var directory = appPath is { Length: > 0 }
            ? Path.GetDirectoryName(Path.GetFullPath(appPath))!
            : AppContext.BaseDirectory;
        return new AdapterOptions(McpPipeNames.Debug(McpPipeNames.InstanceId(directory)));
    }
}

/// <summary>Lazily connected, self-healing named pipe client.</summary>
internal sealed class PipeConnection(string pipeName, Func<string, Task> forwardNotification) : IDisposable
{
    private readonly object _stateGate = new();
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    private sealed class PipeSession(NamedPipeClientStream pipe)
    {
        public NamedPipeClientStream Pipe { get; } = pipe;
        public StreamReader Reader { get; } = new(pipe, AdapterText.Utf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        public StreamWriter Writer { get; } = new(pipe, AdapterText.Utf8, leaveOpen: true) { AutoFlush = true };
        public ConcurrentDictionary<string, TaskCompletionSource<string>> Pending { get; } = new(StringComparer.Ordinal);
    }

    private PipeSession? _session;
    private int _freshConnection;
    private bool _disposed;

    public bool TakeFreshConnection() => Interlocked.Exchange(ref _freshConnection, 0) != 0;

    /// <summary>
    /// Forwards one message and returns the matching response line, or null for notifications.
    /// Retries once on a broken pipe so an app restart does not end the agent's session.
    /// </summary>
    public async Task<string?> SendAsync(JsonNode message, bool expectsResponse)
    {
        var payload = message.ToJsonString();
        for (var attempt = 0; ; attempt++)
        {
            TaskCompletionSource<string>? reply = null;
            string? requestKey = null;
            PipeSession? session = null;
            try
            {
                session = await ConnectAsync().ConfigureAwait(false);
                if (expectsResponse)
                {
                    requestKey = RequestKey(message)
                                 ?? throw new InvalidOperationException("A request expecting a response must have an id.");
                    reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    lock (_stateGate)
                    {
                        if (!ReferenceEquals(session, _session))
                            throw new IOException("The app pipe changed before the request could be registered.");
                        if (!session.Pending.TryAdd(requestKey, reply))
                            throw new InvalidOperationException($"A request with id {requestKey} is already in flight.");
                    }
                }

                await _writeGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (!ReferenceEquals(session, _session) || !session.Pipe.IsConnected)
                        throw new IOException("The app pipe changed before the request could be written.");
                    await session.Writer.WriteLineAsync(payload).ConfigureAwait(false);
                }
                finally
                {
                    _writeGate.Release();
                }

                return reply is null ? null : await reply.Task.ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt == 0 && ex is IOException or ObjectDisposedException or TimeoutException or JsonException)
            {
                if (session is not null)
                    Reset(ex, session);
            }
            finally
            {
                if (requestKey is not null && reply is not null && session is not null)
                    session.Pending.TryRemove(new KeyValuePair<string, TaskCompletionSource<string>>(requestKey, reply));
            }
        }
    }

    private async Task<PipeSession> ConnectAsync()
    {
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_session is { Pipe.IsConnected: true } existing)
                return existing;
        }

        await _connectGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_stateGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_session is { Pipe.IsConnected: true } existing)
                    return existing;
            }

            Reset(new IOException("Replacing an unusable app pipe."));
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(1500).ConfigureAwait(false);
            }
            catch
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            var session = new PipeSession(pipe);
            lock (_stateGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _session = session;
                Interlocked.Exchange(ref _freshConnection, 1);
            }

            _ = Task.Run(() => ReadLoopAsync(session));
            return session;
        }
        finally
        {
            _connectGate.Release();
        }
    }

    private async Task ReadLoopAsync(PipeSession session)
    {
        Exception ended = new IOException("The app closed the pipe before replying.");
        try
        {
            while (await session.Reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length == 0)
                    continue;
                var message = JsonNode.Parse(line);
                var key = message is null ? null : RequestKey(message);
                if (key is not null && session.Pending.TryRemove(key, out var reply))
                    reply.TrySetResult(line);
                else if (message is JsonObject notification && notification["id"] is null)
                    await forwardNotification(line).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            ended = ex;
        }
        finally
        {
            Reset(ended, session);
        }
    }

    private static string? RequestKey(JsonNode message) => message switch
    {
        JsonObject single => single["id"]?.ToJsonString(),
        JsonArray batch => batch.OfType<JsonObject>().Select(entry => entry["id"]).FirstOrDefault(id => id is not null)?.ToJsonString(),
        _ => null,
    };

    private void Reset(Exception reason, PipeSession? expectedSession = null)
    {
        PipeSession? session;
        lock (_stateGate)
        {
            if (expectedSession is not null && !ReferenceEquals(expectedSession, _session))
                return;
            session = _session;
            _session = null;
        }

        if (session is null)
            return;
        try { session.Pipe.Dispose(); } catch { /* torn down */ }
        try { session.Reader.Dispose(); } catch { /* torn down */ }
        try { session.Writer.Dispose(); } catch { /* torn down */ }
        foreach (var pending in session.Pending.ToArray())
        {
            if (session.Pending.TryRemove(pending.Key, out var reply))
                reply.TrySetException(reason);
        }
    }

    public void Dispose()
    {
        lock (_stateGate)
            _disposed = true;
        Reset(new ObjectDisposedException(nameof(PipeConnection)));
        _connectGate.Dispose();
        _writeGate.Dispose();
    }
}
