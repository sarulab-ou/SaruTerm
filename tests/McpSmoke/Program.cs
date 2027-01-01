using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using SaruTerm.Mcp;

// Keep discovery and test input isolated from real, possibly shared windows.
var prefix = $"SaruTerm.Smoke.{Guid.NewGuid():N}.";
var id = Guid.NewGuid().ToString("N");
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

async Task<JsonElement[]> Run(params string[] messages)
{
    using var input = new StringReader(string.Join('\n', messages));
    using var output = new StringWriter();
    await new McpServer(prefix).RunAsync(input, output).WaitAsync(deadline.Token);
    return output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => JsonElement.Parse(s)).ToArray();
}

async Task<JsonElement> ServeOnce(string target, string text, bool isError = false)
{
    using var pipe = new NamedPipeServerStream(prefix + target, PipeDirection.InOut, 1,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    await pipe.WaitForConnectionAsync(deadline.Token);
    using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
    var request = JsonElement.Parse((await reader.ReadLineAsync(deadline.Token))!);
    await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { text, isError }) + "\n"), deadline.Token);
    return request;
}

static string Call(string name, object arguments) => JsonSerializer.Serialize(new
{
    jsonrpc = "2.0", id = 7, method = "tools/call", @params = new { name, arguments }
});

async Task<string> Result(string request, bool error = false)
{
    var result = (await Run(request)).Single().GetProperty("result");
    Check(result.GetProperty("isError").GetBoolean() == error, result.ToString());
    return result.GetProperty("content")[0].GetProperty("text").GetString()!;
}

var rpc = await Run(
    "malformed",
    """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","clientInfo":{"name":"test","version":"1"},"capabilities":{}}}""",
    """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
    """{"jsonrpc":"2.0","id":"tools","method":"tools/list"}""",
    """{"jsonrpc":"2.0","id":3,"method":"ping"}""",
    """{"jsonrpc":"2.0","id":4,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}""",
    Call("unknown", new { }));
Check(rpc.Length == 6, "Notification generated a response");
Check(rpc[0].GetProperty("error").GetProperty("code").GetInt32() == -32700, "Malformed input");
Check(rpc[1].GetProperty("result").GetProperty("protocolVersion").GetString() == "2025-06-18", "Handshake");
Check(rpc[2].GetProperty("id").GetString() == "tools" && rpc[2].GetProperty("result").GetProperty("tools").GetArrayLength() == 4, "Tool list");
Check(rpc[3].GetProperty("result").GetRawText() == "{}", "Ping");
Check(rpc[4].GetProperty("result").GetProperty("resultType").GetString() == "complete", "Discovery");
Check(rpc[4].GetProperty("result").GetProperty("ttlMs").GetInt32() == 0 &&
    rpc[4].GetProperty("result").GetProperty("cacheScope").GetString() == "private", "Discovery cache hints");
Check(rpc[5].GetProperty("error").GetProperty("code").GetInt32() == -32602, "Unknown tool");
var malformed = await Run(
    """{"jsonrpc":"2.0","id":"\uDFFF","method":"ping"}""",
    """{"jsonrpc":"2.0","id":1,"method":"\uDFFF"}""");
Check(malformed.All(m => m.GetProperty("error").GetProperty("code").GetInt32() == -32600), "Malformed UTF-16 fields");

var visible = ServeOnce(id, id);
var other = ServeOnce(Guid.NewGuid().ToString("N"), "別の端末");
var privateWindow = ServeOnce(Guid.NewGuid().ToString("N"), "");
var listed = await Result(Call("saruterm_list", new { }));
Check(listed.Split('\n').Order().SequenceEqual(new[] { id, "別の端末" }.Order()), $"Unexpected windows {listed}");
await Task.WhenAll(visible, other, privateWindow);

var read = ServeOnce(id, "日本語\nPrompt>");
Check(await Result(Call("saruterm_read", new { id, lines = 500 })) == "日本語\nPrompt>", "Read");
Check((await read).GetProperty("arguments").GetProperty("lines").GetInt32() == 500, "Read arguments");
var send = ServeOnce(id, "sent");
await Result(Call("saruterm_send", new { id, text = "echo 日本語", enter = true }));
Check((await send).GetProperty("arguments").GetProperty("text").GetString() == "echo 日本語", "Unicode input");
var key = ServeOnce(id, "Sharing disabled", true);
Check(await Result(Call("saruterm_key", new { id, key = "ctrl+c" }), true) == "Sharing disabled", "Rejected key");
await key;

using var listener = new NamedPipeServerStream(prefix + id, PipeDirection.InOut, 1,
    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
var connected = listener.WaitForConnectionAsync(deadline.Token);
await Result(Call("saruterm_send", new { id, text = "hello\rworld" }), true);
await Result(Call("saruterm_send", new { id, text = new string('a', 16385) }), true);
await Result(Call("saruterm_read", new { id, lines = 501 }), true);
await Result(Call("saruterm_key", new { id, key = "invalid" }), true);
Check(!connected.IsCompleted, "Invalid inputs reached a window");
var cancelled = await Run(Call("saruterm_read", new { id }),
    """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":7}}""");
Check(cancelled.Length == 0, "Cancelled call generated a response");
Console.WriteLine("MCP smoke passed (stdio framing, discovery, isolated window pipes, UTF-8, validation, cancellation).");
