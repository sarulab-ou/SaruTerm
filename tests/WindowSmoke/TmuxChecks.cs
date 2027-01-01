using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SaruTerm;

internal static partial class Program
{
    private static async Task CheckTmuxAsync(string distribution)
    {
        var (profile, directory) = ShellProfile.Parse(["-p", "wsl"]);
        Check(profile.Label == distribution, "Specify the WSL distribution configured in SaruTerm.");
        var window = new MainWindow(profile, directory) { ShowActivated = false };
        var socket = $"saruterm-{Guid.NewGuid():N}";
        var journal = new TmuxJournal(window);
        const string shell = "/bin/bash --noprofile --norc";
        const int lines = 4096;

        // The GUI starts the server. Every external command targets this test's socket
        // explicitly and must fail rather than silently starting a different server.
        async Task<string> Tmux(params string[] args)
        {
            var start = new ProcessStartInfo(profile.Executable)
            {
                ArgumentList = { "-d", distribution, "--exec", "/usr/bin/tmux", "-N", "-L", socket, "-f", "/dev/null" },
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            try
            {
                await Task.WhenAll(stdout, stderr, process.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(12));
            }
            catch (TimeoutException)
            {
                if (!process.HasExited) process.Kill();
                throw new TimeoutException($"WSL tmux {args[0]} timed out.");
            }
            if (process.ExitCode != 0 && args[0] != "kill-server")
                throw new Exception($"WSL tmux {args[0]} failed: {await stderr}");
            return (await stdout).Trim();
        }

        Task Type(string command) => window.Browser.ExecuteScriptAsync(
            $"term.input({JsonSerializer.Serialize(command + "\r")}, true)");
        Task Send(string pane, string command) => Tmux("send-keys", "-t", pane, " " + command, "Enter");

        async Task<string> Attach(bool create, int attempt)
        {
            int begin = journal.Count;
            string operation = create ? $"new-session -s work '{shell}'" : "attach-session -t work";
            await Type($" env TERM=xterm-256color HISTFILE=/dev/null /usr/bin/tmux -L {socket} -f /dev/null " +
                $"{operation}; printf 'OUTER-%s\\n' {attempt}");
            var attached = await journal.Event("tmux.attach", begin);
            Check(attached["sessionId"] == "$0" && attached["sessionName"] == "work" &&
                attached["serverId"].Length > 0, "Invalid tmux attachment identity.");
            await journal.Event("tmux.pane.open", begin, "%0");
            return attached["serverId"];
        }

        async Task CheckSize()
        {
            // tmux's default one-row status bar is the only allowed difference.
            var expected = await window.Browser.ExecuteScriptAsync("term.cols + 'x' + (term.rows - 1)");
            var actual = await Tmux("display-message", "-p", "-t", "%0", "#{window_width}x#{window_height}");
            Check(actual == JsonSerializer.Deserialize<string>(expected), $"Unexpected tmux size: {actual}, wanted {expected}.");
        }

        async Task OutsideLog(string pane, string value)
        {
            await Send(pane, $"printf 'OMIT-%s\\n' {value}");
            await UntilAsync(async () => (await Tmux("capture-pane", "-p", "-t", pane)).Contains("OMIT-" + value),
                $"Test pane did not emit {value}.", 15);
        }

        async Task Switch(string tty, string target, string sessionId, string pane, string server)
        {
            int begin = journal.Count;
            await Tmux("switch-client", "-c", tty, "-t", target);
            await journal.Event("tmux.detach", begin);
            var attached = await journal.Event("tmux.attach", begin);
            Check(attached["serverId"] == server && attached["sessionId"] == sessionId, "Wrong switch target.");
            await journal.Event("tmux.pane.open", begin, pane);
        }

        try
        {
            window.Show();
            await UntilAsync(async () => window.ToolsMenu.IsEnabled && window.LogPath != null &&
                !string.IsNullOrWhiteSpace(await ScreenAsync(window)), "WSL terminal did not start.", 20);
            await Type(" unset HISTFILE; set +o history; printf 'PLAIN-%s\\n' BEFORE");
            await journal.Text("PLAIN-BEFORE");
            var server = await Attach(true, 1);
            await CheckSize();
            await Type(" printf 'GUI-%s 日本語\\n' ACTIVE");
            await journal.Text("GUI-ACTIVE 日本語", "%0");
            await journal.Text("GUI-ACTIVE");
            int metadata = journal.Count;
            await Tmux("rename-window", "-t", "@0", "実験 1");
            await Tmux("select-pane", "-t", "%0", "-T", "ビルド");
            await UntilAsync(() =>
            {
                _ = journal.Count;
                return Task.FromResult(journal.Entries.Skip(metadata).Any(e => e.Kind == "tmux.window.update" &&
                    e["windowName"] == "実験 1") && journal.Entries.Skip(metadata).Any(e => e.Kind == "tmux.pane.update" &&
                    e["pane"] == "%0" && e["title"] == "ビルド" && e["command"] == "bash"));
            }, "Missing tmux window name, pane title or foreground command.", 8);
            await Send("%0", @"printf '\033[36mANSI-%s\\134\033[0m\n' ok");
            await journal.Text("\x1b[36mANSI-ok\\134\x1b[0m\r\n", "%0");

            await Tmux("split-window", "-dh", "-t", "%0", shell);
            await journal.Event("tmux.pane.open", 0, "%1");
            await Send("%1", "printf 'SPLIT-%s\\n' two");
            await journal.Text("SPLIT-two", "%1");
            await Tmux("split-window", "-dv", "-t", "%0", shell);
            await Tmux("split-window", "-dv", "-t", "%1", shell);
            await journal.Event("tmux.pane.open", 0, "%2");
            await journal.Event("tmux.pane.open", 0, "%3");
            await Tmux("swap-pane", "-d", "-s", "%0", "-t", "%3");
            int selected = journal.Count;
            await Tmux("select-pane", "-t", "%2");
            await journal.Event("tmux.pane.select", selected, "%2");
            await Tmux("resize-pane", "-Z", "-t", "%2");
            await CheckSize();

            // Produce over a megabyte across four panes, including three hidden by zoom.
            // Command echo contains a printf format, never the matching numbered lines.
            var payload = new string('x', 50);
            await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Send($"%{i}",
                $"for ((n=1;n<={lines};n++)); do printf 'ST{i}-日本語-%04d-{payload}!\\n' $n; " +
                "((n % 128)) || sleep .02; done")));
            for (int i = 0; i < 4; i++)
                await journal.Text($"ST{i}-日本語-{lines}-{payload}!", $"%{i}", 45);
            for (int i = 0; i < 4; i++)
            {
                var matches = Regex.Matches(journal.Output($"%{i}"), @"ST(\d)-日本語-(\d{4})-x{50}!");
                Check(matches.Count == lines && matches.Select((m, j) => m.Groups[1].Value == i.ToString() &&
                    int.Parse(m.Groups[2].Value) == j + 1).All(ok => ok), $"Pane %{i} lost, duplicated or mixed lines.");
            }
            Check(await Tmux("display-message", "-p", "-t", "%2", "#{window_zoomed_flag}") == "1",
                "Logging disturbed the zoomed layout.");
            await Tmux("resize-pane", "-Z", "-t", "%2");

            await Tmux("break-pane", "-d", "-s", "%3", "-n", "moved");
            Check((await journal.Event("tmux.window.open", selected))["windowId"] == "@1", "New window ID missing.");
            await Tmux("select-window", "-t", "@1");
            await Send("%3", "printf 'MOVED-%s\\n' window");
            await journal.Text("MOVED-window", "%3");
            Check(journal.Output("%3", "@1").Contains("MOVED-window"), "Pane lost its new window ID.");
            await Tmux("select-window", "-t", "@0");
            await Tmux("kill-pane", "-t", "%3");
            await journal.Event("tmux.pane.close", 0, "%3");
            await journal.Event("tmux.window.close", selected);
            await Tmux("new-session", "-d", "-s", "other", shell);
            await OutsideLog("%4", "other");

            window.RecordLogMenu.IsChecked = false;
            await ClickMenuAsync(window.FileMenu, window.RecordLogMenu);
            await OutsideLog("%1", "paused");
            int resumed = journal.Count;
            window.RecordLogMenu.IsChecked = true;
            await ClickMenuAsync(window.FileMenu, window.RecordLogMenu);
            Check((await journal.Event("tmux.attach", resumed))["serverId"] == server, "Server changed on resume.");
            await journal.Event("tmux.pane.open", resumed, "%1");
            await Send("%1", "printf 'RESUMED-%s\\n' ok");
            await journal.Text("RESUMED-ok", "%1");

            int detached = journal.Count;
            await window.Browser.ExecuteScriptAsync(@"term.input('\x02d', true)");
            await journal.Event("tmux.detach", detached);
            await journal.Text("OUTER-1");
            await UntilAsync(async () => await Tmux("list-clients") == "", "Control client survived detach.", 15);
            await OutsideLog("%0", "detached");
            Check(await Attach(false, 2) == server, "Reattaching changed the live server ID.");
            await Send("%0", "printf 'REJOIN-%s\\n' ok");
            await journal.Text("REJOIN-ok", "%0");
            Check(!journal.Entries.Where(e => e.Kind == "tmux.output").Any(e => e["sessionId"] != "$0" ||
                e["serverId"] != server || e["pane"] == "%4"), "Captured output for the wrong session or server.");

            var tty = await Tmux("list-clients", "-t", "work", "-f", "#{==:#{client_control_mode},0}", "-F", "#{client_tty}");
            Check(tty.StartsWith("/dev/") && !tty.Contains('\n'), "Expected exactly one visible test client.");
            await Switch(tty, "other", "$1", "%4", server);
            await OutsideLog("%0", "work");
            await Send("%4", "printf 'OTHER-%s\\n' ok");
            await journal.Text("OTHER-ok", "%4");
            await Switch(tty, "work", "$0", "%0", server);
            await OutsideLog("%4", "again");
            await Send("%0", "printf 'BACK-%s\\n' ok");
            await journal.Text("BACK-ok", "%0");
            for (int i = 0; i <= 4; i++)
                Check(!journal.Output($"%{i}").Contains("OMIT-"), "Captured paused, detached or unrelated output.");

            int restart = journal.Count;
            await Tmux("kill-server");
            await journal.Event("tmux.detach", restart);
            await journal.Text("OUTER-2");
            var fresh = await Attach(true, 3);
            Check(fresh != server, "Server ID reused after restarting the same socket.");
            await Send("%0", "printf 'FRESH-%s\\n' ok");
            await journal.Text("FRESH-ok", "%0");
            Check(journal.Entries.Skip(restart).Where(e => e.Kind == "tmux.output")
                .Any(e => e["serverId"] == fresh && e["sessionId"] == "$0" && e["pane"] == "%0"),
                "Fresh pane output not associated with the restarted server.");
            int leaving = journal.Count;
            await window.Browser.ExecuteScriptAsync(@"term.input('\x02d', true)");
            await journal.Event("tmux.detach", leaving);
            await journal.Text("OUTER-3");
            await Type(" printf 'PLAIN-%s\\n' AFTER");
            await journal.Text("PLAIN-AFTER");

            Check(await Attach(false, 4) == fresh, "Server changed before closing the attached GUI.");
            int closing = journal.Count;
            window.Close();
            Check((await journal.Event("tmux.detach", closing))["reason"] == "closed", "Missing close boundary.");
            Check(journal.Entries.Last().Kind == "session.close", "Log not drained on close.");
            journal.CheckIntervals();
            await UntilAsync(async () => await Tmux("list-clients") == "", "Client leaked after closing the terminal.", 15);
            Check(await Tmux("display-message", "-p", "-t", "work:", "#{session_id}:#{pane_id}") == "$0:%0",
                "Closing the terminal destroyed the session or its pane.");
            Console.WriteLine($"tmux OK: {distribution}, 4 panes × {lines} rows, moves, zoom, switch, isolation, pause, detach, restart, close.");
        }
        finally
        {
            if (window.IsVisible) window.Close();
            await Tmux("kill-server");
        }
    }

    private sealed record TmuxEntry(string Kind, JsonElement Data)
    {
        public string this[string name] => Data.TryGetProperty(name, out var field) ? field.GetString() ?? "" : "";
    }

    private sealed class TmuxJournal(MainWindow window)
    {
        private long _offset;
        public List<TmuxEntry> Entries { get; } = [];
        public int Count { get { Read(); return Entries.Count; } }

        public void CheckIntervals()
        {
            int? interval = null;
            string session = "", server = "";
            var plain = new StringBuilder();
            var attached = new StringBuilder();
            foreach (var entry in Entries)
            {
                switch (entry.Kind)
                {
                    case "tmux.attach":
                        Check(interval == null, "Overlapping tmux intervals.");
                        interval = entry.Data.GetProperty("intervalId").GetInt32();
                        session = entry["sessionId"];
                        server = entry["serverId"];
                        break;
                    case "tmux.detach":
                        Check(interval == entry.Data.GetProperty("intervalId").GetInt32() &&
                            session == entry["sessionId"] && server == entry["serverId"], "Mismatched tmux detach.");
                        interval = null;
                        break;
                    case "output":
                        Check(entry.Data.TryGetProperty("tmuxInterval", out var tag)
                            ? tag.GetInt32() == interval : interval == null, "Incorrect terminal output interval.");
                        (interval == null ? plain : attached).Append(entry["text"]);
                        break;
                    case "tmux.output":
                        Check(interval != null && entry["serverId"] == server && entry["sessionId"] == session &&
                            session == (entry["pane"] == "%4" ? "$1" : "$0"), "Pane output crossed sessions.");
                        break;
                }
            }
            Check(interval == null && attached.ToString().Contains("GUI-ACTIVE") &&
                plain.ToString().Contains("PLAIN-BEFORE") && plain.ToString().Contains("PLAIN-AFTER"),
                "Missing ordinary terminal output before, inside or after tmux.");
        }

        // A concurrent flush can end between UTF-8 bytes. Consume only complete JSON lines.
        private void Read()
        {
            using var file = new FileStream(window.LogPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            file.Position = _offset;
            var bytes = new byte[file.Length - _offset];
            file.ReadExactly(bytes);
            int end = Array.LastIndexOf(bytes, (byte)'\n');
            if (end < 0) return;
            foreach (var line in Encoding.UTF8.GetString(bytes, 0, end).Split('\n'))
            {
                var entry = JsonElement.Parse(line);
                Entries.Add(new(entry.GetProperty("event").GetString()!, entry.GetProperty("data")));
            }
            _offset += end + 1;
        }

        public async Task<TmuxEntry> Event(string kind, int start, string? pane = null)
        {
            TmuxEntry? found = null;
            await UntilAsync(() =>
            {
                Read();
                found = Entries.Skip(start).FirstOrDefault(e => e.Kind == kind && (pane == null || e["pane"] == pane));
                return Task.FromResult(found != null);
            }, $"Missing {kind} {pane}.", 20);
            return found!;
        }

        public string Output(string? pane, string? windowId = null) =>
            string.Concat(Entries.Where(e => e.Kind == (pane == null ? "output" : "tmux.output")
                && (pane == null || e["pane"] == pane) && (windowId == null || e["windowId"] == windowId))
                .Select(e => e["text"]));

        public Task Text(string marker, string? pane = null, int seconds = 15) => UntilAsync(() =>
        {
            Read();
            return Task.FromResult(Output(pane).Contains(marker));
        }, $"Missing {marker} in {pane ?? "ordinary output"}.", seconds);
    }
}
