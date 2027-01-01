using System.IO;
using System.Text;
using System.Text.Json;
using SaruTerm;

internal static class ControlCodecChecks
{
    public static async Task RunAsync()
    {
        var codec = new ControlCodec();
        void Expect(string line, string id, string expected)
        {
            if (!codec.TryOutput(line, out var pane, out var text) || pane != id || text != expected)
                throw new Exception($"Unexpected tmux output for {id}: {line}");
        }

        foreach (var invalid in new[]
        {
            "", "%exit", "%output %1", "%output % bad", "%output %x text", "%output 1 text",
            "%extended-output %1 : x", "%extended-output %1 abc : x", "%extended-output %1 0 x",
            @"%output %1 \", @"%output %1 \01", @"%output %1 \300\08a", @"%output %1 \400",
            "%output %1 \r\n", "%output %1 字"
        })
            if (codec.TryOutput(invalid, out _, out _)) throw new Exception($"Accepted malformed tmux line: {invalid}");
        if (codec.Panes.Any()) throw new Exception("Malformed output created a pane.");

        Expect(@"%output %0   \134123\000\033[0m\015\012", "%0", "  \\123\0\x1b[0m\r\n");
        Expect("%extended-output %12 0 : ", "%12", "");
        Expect("%extended-output %12 49 x:y 2 :  a : b ", "%12", " a : b ");
        var raw = Encoding.Latin1.GetString(Encoding.UTF8.GetBytes("日本語😀"));
        Expect("%output %0 " + raw[..1], "%0", "");
        Expect(@"%output %12 \346\227", "%12", "");
        Expect("%extended-output %0 1 : " + raw[1..^1], "%0", "日本語");
        Expect(@"%output %12 \245", "%12", "日");
        Expect("%output %0 " + raw[^1], "%0", "😀");
        Expect(@"%output %12 \377A\346", "%12", "\uFFFDA");
        if (!codec.Panes.Order().SequenceEqual(["%0", "%12"]) ||
            codec.Finish("%12") != "\uFFFD" || codec.Finish("%12") != "" ||
            codec.Finish("%0") != "" || codec.Panes.Any())
            throw new Exception("Pane decoder flush or cleanup failed.");
        await CheckControlStreamAsync();
    }

    private static async Task CheckControlStreamAsync()
    {
        var target = new TmuxTarget("44", "/dev/tty2", "12", "s12-100", "$0");
        var events = new List<(string Kind, JsonElement Data)>();
        async Task<string> Replay(string tty, string session)
        {
            events.Clear();
            void Record(string kind, object data) => events.Add((kind, JsonSerializer.SerializeToElement(data)));
            var control = new TmuxControl(target, name => Record("tmux.attach", new { name }), Record);
            string stream =
                "%begin 1 1 0\n%end 1 1 0\n%session-changed $0 lab\n%output %0 before-check\n" +
                $"%begin 1 2 1\nC\t12\t44\t{tty}\t0\t$0\n%end 1 2 1\n" +
                $"%begin 1 3 1\nP\t{session}\t@0\t%0\t1\t1\tlab\twork\tbuild\tbash\n%end 1 3 1\n" +
                "%output %1 short-lived\n%output %0 tail\\346\n";
            using var reader = new StreamReader(new MemoryStream(Encoding.ASCII.GetBytes(stream)), Encoding.Latin1);
            using var writer = new StreamWriter(Stream.Null);
            return await control.RunAsync(reader, writer, CancellationToken.None);
        }

        if (await Replay("/dev/tty9", "$0") != "detached" || events.Count > 0 ||
            await Replay(target.ClientTty, "$1") != "switch" || events.Count > 0)
            throw new Exception("Recorded an unverified client or session.");
        var reason = await Replay(target.ClientTty, target.SessionId);
        var output = events.Where(e => e.Kind == "tmux.output").Select(e => e.Data).ToArray();
        if (reason != "exit" || output.Length != 3 || output[0].GetProperty("pane").GetString() != "%1" ||
            output[0].GetProperty("windowId").ValueKind != JsonValueKind.Null ||
            !output.Select(row => row.GetProperty("text").GetString()).SequenceEqual(["short-lived", "tail", "\uFFFD"]))
            throw new Exception("Lost a short-lived pane or mishandled control stream boundaries.");
    }
}
