using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Channels;

namespace SaruTerm;

// A single writer keeps the window's events in order and off the UI thread.
internal sealed class SessionLog : IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        // Keep Japanese readable. JSON still escapes newlines and terminal control codes.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly Channel<object> _events = Channel.CreateBounded<object>(
        new BoundedChannelOptions(512) { SingleReader = true });
    private readonly Task _writer;
    private volatile string? _path;
    public string? FilePath => _path;

    public SessionLog(string? root, Action<Exception> failed, DateTimeOffset? started = null)
    {
        var timestamp = started ?? DateTimeOffset.Now;
        _writer = Task.Run(async () =>
        {
            try
            {
                using var stream = CreateFile(root, timestamp);
                _path = stream.Name;
                using var writer = new StreamWriter(stream, new UTF8Encoding(false), 32768);
                while (await _events.Reader.WaitToReadAsync())
                {
                    for (int i = 0; i < 64 && _events.Reader.TryRead(out var item); i++)
                        writer.WriteLine(JsonSerializer.Serialize(item, Json));
                    writer.Flush();
                }
            }
            catch (Exception ex)
            {
                _events.Writer.TryComplete();
                while (_events.Reader.TryRead(out _)) { }
                failed(ex);
            }
        });
    }

    private static FileStream CreateFile(string? root, DateTimeOffset started)
    {
        if (root == null)
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (desktop.Length == 0) throw new DirectoryNotFoundException("デスクトップが見つかりません。");
            root = Path.Combine(desktop, "SaruTerm");
        }
        var folder = Path.Combine(root, started.ToString("yyyy", CultureInfo.InvariantCulture),
            started.ToString("MM", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        string stamp = started.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        for (int n = 0; ; n++)
        {
            var name = n == 0 ? stamp : $"{stamp}_{n:D2}";
            var path = Path.Combine(folder, name + ".jsonl");
            // Independent SaruTerm processes can open a window in the same second.
            try { return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 80 or 183) { }
        }
    }

    public void Record(string kind, object data)
    {
        var item = new { time = DateTimeOffset.Now, @event = kind, data };
        if (_events.Writer.TryWrite(item)) return;
        // Apply backpressure on sustained output instead of dropping or accumulating events.
        try { _events.Writer.WriteAsync(item).AsTask().GetAwaiter().GetResult(); }
        catch (ChannelClosedException) { }
    }

    public void Dispose()
    {
        _events.Writer.TryComplete();
        _writer.GetAwaiter().GetResult();
    }
}
