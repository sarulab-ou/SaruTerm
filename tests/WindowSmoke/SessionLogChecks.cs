using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using SaruTerm;

internal static class SessionLogChecks
{
    public static void Run(string root)
    {
        var folder = Path.Combine(Path.GetFullPath(root), "session-log-checks");
        var started = new DateTimeOffset(new DateTime(2027, 1, 1, 15, 42, 4, DateTimeKind.Local));
        var errors = new ConcurrentQueue<Exception>();
        var text = "日本語 \"\\ " + string.Concat(Enumerable.Range(0, 32).Select(i => (char)i));
        var first = new SessionLog(folder, errors.Enqueue, started);
        using (first) first.Record("input", new { text });
        if (errors.TryDequeue(out var error)) throw new Exception("Creating session log failed.", error);

        var path = first.FilePath ?? throw new Exception("Missing session log path.");
        var month = Path.Combine(folder, "2027", "01");
        const string name = "20270101_154204";
        if (path != Path.Combine(month, name + ".txt"))
            throw new Exception($"Unexpected session log path: {path}");
        var original = File.ReadAllBytes(path);
        var utf8 = new UTF8Encoding(false, true);
        var line = File.ReadAllLines(path, utf8).Single();
        if (!utf8.GetString(original).Contains("日本語") || line.Any(c => c < ' ') ||
            Data(line, "input").GetProperty("text").GetString() != text)
            throw new Exception("Session log did not preserve Japanese or escape all C0 controls.");

        const int count = 1024;
        var second = new SessionLog(folder, errors.Enqueue, started);
        using (second)
            for (int i = 0; i < count; i++) second.Record("output", new { index = i });
        if (errors.TryDequeue(out error)) throw new Exception("Writing session log failed.", error);
        var next = Path.Combine(Path.GetDirectoryName(path)!, name + "_01.txt");
        if (second.FilePath != next || !original.SequenceEqual(File.ReadAllBytes(path)))
            throw new Exception("Same-second session logs collided.");
        var lines = File.ReadAllLines(next, utf8);
        if (lines.Length != count) throw new Exception("Dispose did not drain all session log entries.");
        for (int i = 0; i < lines.Length; i++)
            if (Data(lines[i], "output").GetProperty("index").GetInt32() != i)
                throw new Exception($"Session log entries out of order at {i}.");

        // Use an existing file as the root so failure is independent of user permissions.
        var blocked = new SessionLog(path, errors.Enqueue, started);
        using (blocked) blocked.Record("input", new { text });
        blocked.Record("output", new { text });
        if (errors.IsEmpty || !original.SequenceEqual(File.ReadAllBytes(path)))
            throw new Exception("Invalid log directory was not reported safely.");
    }

    private static JsonElement Data(string line, string kind)
    {
        var entry = JsonElement.Parse(line);
        if (entry.GetProperty("event").GetString() != kind || entry.GetProperty("time").ValueKind == JsonValueKind.Null)
            throw new Exception("Missing timestamp or incorrect session event.");
        return entry.GetProperty("data");
    }
}
