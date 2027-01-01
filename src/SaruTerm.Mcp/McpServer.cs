using System.Text.Json;

namespace SaruTerm.Mcp;

internal sealed class McpServer(string pipePrefix)
{
    private const string Modern = "2026-07-28";
    private static readonly string[] Legacy = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];
    private static readonly object ServerInfo = new
    {
        name = "saruterm", version = typeof(McpServer).Assembly.GetName().Version!.ToString(3)
    };
    private static readonly object Capabilities = new { tools = new { } };
    private readonly WindowTools _tools = new(pipePrefix);
    private readonly Dictionary<string, CancellationTokenSource> _pending = [];

    // JsonElement decodes escapes lazily. Validate IDs before echoing them in a response.
    private static string? ReadString(JsonElement field)
    {
        try { return field.ValueKind == JsonValueKind.String ? field.GetString() : null; }
        catch (InvalidOperationException) { return null; }
    }

    private static string? RequestKey(JsonElement id) => id.ValueKind == JsonValueKind.Number
        ? id.GetRawText() : ReadString(id) is string value ? "s" + value : null;

    public async Task RunAsync(TextReader input, TextWriter output)
    {
        // Keep tool calls in input order while still accepting cancellation notifications.
        var tail = Task.CompletedTask;
        while (await input.ReadLineAsync() is string line)
        {
            JsonElement message;
            try
            {
                message = JsonElement.Parse(line, new JsonDocumentOptions { AllowDuplicateProperties = false });
            }
            catch (JsonException)
            {
                Write(Error(null, -32700, "Parse error"));
                continue;
            }

            if (message.ValueKind != JsonValueKind.Object ||
                !message.TryGetProperty("jsonrpc", out var rpc) || ReadString(rpc) != "2.0" ||
                !message.TryGetProperty("method", out var field) || ReadString(field) is not string method)
            {
                Write(Error(null, -32600, "Invalid request"));
                continue;
            }

            message.TryGetProperty("params", out var parameters);
            if (!message.TryGetProperty("id", out var id))
            {
                if (method == "notifications/cancelled" && parameters.ValueKind == JsonValueKind.Object &&
                    parameters.TryGetProperty("requestId", out var cancelled) && RequestKey(cancelled) is string cancelKey)
                {
                    lock (_pending)
                        _pending.GetValueOrDefault(cancelKey)?.Cancel();
                }
                continue;
            }
            if (RequestKey(id) is not string key)
            {
                Write(Error(null, -32600, "Invalid request ID"));
                continue;
            }
            if (parameters.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
            {
                Write(Error(id, -32602, "Expected an object for params"));
                continue;
            }
            if (parameters.ValueKind == JsonValueKind.Undefined)
                parameters = JsonElement.Parse("{}");
            var source = new CancellationTokenSource();
            lock (_pending)
            {
                if (!_pending.TryAdd(key, source))
                {
                    source.Dispose();
                    Write(Error(id, -32600, "Duplicate request ID"));
                    continue;
                }
            }
            tail = RespondAsync(tail, id, key, method, parameters, source, output);
        }
        await tail;

        void Write(object response)
        {
            lock (_pending)
                output.WriteLine(JsonSerializer.Serialize(response));
        }
    }

    private async Task RespondAsync(Task previous, JsonElement id, string key, string method,
        JsonElement parameters, CancellationTokenSource source, TextWriter output)
    {
        await previous;
        object response;
        try
        {
            source.Token.ThrowIfCancellationRequested();
            response = await DispatchAsync(id, method, parameters, source.Token);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            response = Error(id, -32603, "SaruTerm request failed. Check the window before retrying input.");
        }
        lock (_pending)
        {
            _pending.Remove(key);
            if (!source.IsCancellationRequested)
                output.WriteLine(JsonSerializer.Serialize(response));
            source.Dispose();
        }
    }

    private async Task<object> DispatchAsync(JsonElement id, string method, JsonElement parameters, CancellationToken cancellation)
    {
        var modern = parameters.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object &&
            meta.TryGetProperty("io.modelcontextprotocol/protocolVersion", out _);
        if (modern)
        {
            var requested = ReadString(meta.GetProperty("io.modelcontextprotocol/protocolVersion"));
            if (requested is null || !meta.TryGetProperty("io.modelcontextprotocol/clientCapabilities", out var client) ||
                client.ValueKind != JsonValueKind.Object)
                return Error(id, -32602, "Invalid MCP request metadata");
            if (requested != Modern)
                return Error(id, -32022, "Unsupported protocol version", new { supported = new[] { Modern }, requested });
        }

        object result;
        switch (method)
        {
            case "initialize" when !modern:
                if (!parameters.TryGetProperty("protocolVersion", out var version) || version.ValueKind != JsonValueKind.String)
                    return Error(id, -32602, "Missing protocolVersion");
                result = new
                {
                    protocolVersion = Legacy.Contains(version.GetString()) ? version.GetString() : Legacy[0],
                    capabilities = Capabilities, serverInfo = ServerInfo
                };
                break;
            case "server/discover":
                modern = true;
                result = new { supportedVersions = new[] { Modern }, capabilities = Capabilities };
                break;
            case "ping" when !modern:
                result = new { };
                break;
            case "tools/list":
                result = new { tools = WindowTools.Definitions };
                break;
            case "tools/call":
                if (!parameters.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
                    return Error(id, -32602, "Expected a tool name");
                parameters.TryGetProperty("arguments", out var arguments);
                var reply = await _tools.CallAsync(name.GetString()!, arguments, cancellation);
                if (reply is null)
                    return Error(id, -32602, "Unknown tool");
                result = new { content = new[] { new { type = "text", text = reply.Text } }, isError = reply.IsError };
                break;
            default:
                return Error(id, -32601, "Method not found");
        }

        if (modern)
        {
            var complete = JsonSerializer.SerializeToNode(result)!.AsObject();
            complete["resultType"] = "complete";
            if (method is "server/discover" or "tools/list")
            {
                complete["ttlMs"] = 0;
                complete["cacheScope"] = "private";
            }
            complete["_meta"] = new System.Text.Json.Nodes.JsonObject
            {
                ["io.modelcontextprotocol/serverInfo"] = JsonSerializer.SerializeToNode(ServerInfo)
            };
            result = complete;
        }
        return new { jsonrpc = "2.0", id, result };
    }

    private static object Error(JsonElement? id, int code, string message, object? data = null) =>
        new { jsonrpc = "2.0", id, error = new { code, message, data } };
}
