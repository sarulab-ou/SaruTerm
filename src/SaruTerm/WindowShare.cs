using System.IO;
using System.IO.Pipes;
using System.Text.Json;

namespace SaruTerm;

internal enum ShareMode { Off, Read, Control }

// A pipe exists only while this particular window is shared. All state changes
// and calls into the terminal are serialized on the window's dispatcher.
internal sealed class WindowShare : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<int, Task<string>> _read;
    private readonly Action<string> _write;
    private readonly Action _pulse;
    private readonly string _shell;
    private readonly Action<Exception> _failed;
    private readonly Action<string, object> _record;
    private readonly string _id = Guid.NewGuid().ToString("N");
    public string Id => _id;

    public string ShortId => _id[..8];
    public ShareMode Mode { get; set; }

    public WindowShare(ShareMode mode, string shell, Func<int, Task<string>> read, Action<string> write,
        Action pulse, Action<Exception> failed, Action<string, object> record)
    {
        Mode = mode;
        _shell = shell;
        _read = read;
        _write = write;
        _pulse = pulse;
        _failed = failed;
        _record = record;
    }

    public void Dispose()
    {
        Mode = ShareMode.Off;
        _stop.Cancel();
    }

    public async Task ListenAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using var pipe = new NamedPipeServerStream("SaruTerm.v1." + _id, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(_stop.Token);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                limit.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    var reply = await ProcessRequestAsync(pipe, limit.Token);
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(reply, JsonSerializerOptions.Web);
                    await pipe.WriteAsync(bytes, limit.Token);
                    await pipe.WriteAsync("\n"u8.ToArray(), limit.Token);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException
                                            or InvalidDataException or InvalidOperationException)
                {
                    // Abandoned, malformed or timed-out client. Never replay its input.
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_stop.IsCancellationRequested) _failed(ex);
        }
        finally { _stop.Dispose(); }
    }

    private async Task<Reply> ProcessRequestAsync(Stream pipe, CancellationToken token)
    {
        var operation = new Operation();
        bool ok = false;
        try
        {
            var request = await ReadRequestAsync(pipe, token);
            token.ThrowIfCancellationRequested();
            _pulse();
            var reply = await HandleAsync(request, operation).WaitAsync(token);
            ok = !reply.IsError;
            return reply;
        }
        finally
        {
            // Record acceptance before replying. A lost reply cannot undo queued input.
            string tool = operation.Tool;
            _record("mcp", operation switch
            {
                { Lines: int lines } => new { id = _id, tool, ok, lines },
                { Count: int count } => new { id = _id, tool, ok, count, enter = operation.Enter },
                { Key: string key } => new { id = _id, tool, ok, key },
                _ => new { id = _id, tool, ok }
            });
        }
    }

    private static async Task<JsonElement> ReadRequestAsync(Stream pipe, CancellationToken token)
    {
        // The longest allowed single line may be escaped as 16,384 JSON \uXXXX sequences.
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        while (buffer.Length < 128 * 1024)
        {
            int n = await pipe.ReadAsync(chunk, token);
            if (n == 0) throw new EndOfStreamException();
            int end = Array.IndexOf(chunk, (byte)'\n', 0, n);
            buffer.Write(chunk, 0, end < 0 ? n : end);
            if (end >= 0) return JsonElement.Parse(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        }
        throw new InvalidDataException("Request too large.");
    }

    private sealed record Reply(string Text, bool IsError = false);

    // Only allowlisted names, key labels and validated counts cross into the log.
    private sealed class Operation
    {
        public string Tool = "unknown";
        public int? Lines;
        public int? Count;
        public bool Enter;
        public string? Key;
    }

    private static string? StringField(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private async Task<Reply> HandleAsync(JsonElement request, Operation operation)
    {
        string? name = StringField(request, "name");
        if (name is "saruterm_list" or "saruterm_read" or "saruterm_send" or "saruterm_key")
            operation.Tool = name;
        if (Mode == ShareMode.Off) return new("Sharing disabled.", true);
        if (name == "saruterm_list")
            return new($"{_id}  {_shell}  {(Mode == ShareMode.Control ? "read/write" : "read only")}");
        if (name == null || !request.TryGetProperty("arguments", out var args) || StringField(args, "id") != _id)
            return new("Window ID mismatch.", true);

        if (name == "saruterm_read")
        {
            int count = 80;
            if (args.TryGetProperty("lines", out var lines) &&
                (lines.ValueKind != JsonValueKind.Number || !lines.TryGetInt32(out count) || count is < 1 or > 500))
                return new("Invalid row count.", true);
            operation.Lines = count;
            return new(await _read(count));
        }
        if (Mode != ShareMode.Control) return new("This window is read only.", true);

        string? input;
        if (name == "saruterm_send")
        {
            if (args.TryGetProperty("enter", out var enter) && enter.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return new("Invalid enter value.", true);
            bool submit = enter.ValueKind == JsonValueKind.True;
            input = StringField(args, "text");
            if (input == null || input.Length > 16384 || input.Any(char.IsControl) || (input.Length == 0 && !submit))
                return new("Expected a single line of text.", true);
            operation.Count = input.Length;
            operation.Enter = submit;
            if (submit) input += "\r";
        }
        else if (name == "saruterm_key")
        {
            string? key = StringField(args, "key");
            input = key switch
            {
                "enter" => "\r", "ctrl+c" => "\x03", "ctrl+d" => "\x04", "escape" => "\x1b", "tab" => "\t",
                "up" => "\x1b[A", "down" => "\x1b[B", "right" => "\x1b[C", "left" => "\x1b[D",
                "backspace" => "\x7f", _ => null
            };
            if (input == null) return new("Unsupported key.", true);
            operation.Key = key;
        }
        else return new("Unknown tool.", true);
        _write(input);
        return new("Input queued. Read the screen to verify the result.");
    }
}
