using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using SaruTerm;

internal static partial class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Keep the test host independent of any running, installed SaruTerm.
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(AppContext.BaseDirectory, "WebView2"));
        var logs = Directory.CreateTempSubdirectory("SaruTerm-logs-");
        Environment.SetEnvironmentVariable("SARUTERM_LOG_ROOT", logs.FullName);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            int code = 1;
            try
            {
                if (args is ["--default-wsl", string distribution])
                    await CheckWslAsync(distribution);
                else if (args is ["--tmux", string tmuxDistribution])
                    await CheckTmuxAsync(tmuxDistribution);
                else
                {
                    SessionLogChecks.Run(logs.FullName);
                    await ControlCodecChecks.RunAsync();
                    await ExerciseAsync();
                    await CheckLogFailureAsync(logs.FullName);
                    Console.WriteLine("Window OK: session logs, menus, ID copy, help, search, zoom, stdio MCP, two shells, permissions, Japanese I/O, color and red pulse.");
                }
                code = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally { app.Shutdown(code); }
        };
        try { return app.Run(); }
        finally { logs.Delete(recursive: true); }
    }

    private static async Task CheckWslAsync(string distribution)
    {
        var (profile, directory) = ShellProfile.Parse([]);
        Check(profile.Key == "wsl" && profile.Label == distribution, "Unexpected default profile.");
        Check(directory == null, "Default WSL launch unexpectedly specified a Windows directory.");
        Check(ShellProfile.Parse(["-p", "cmd"]).Item1.Key == "cmd", "Explicit profile did not take precedence.");
        await using var client = new Client();
        await client.InitializeAsync();
        await CheckWslDirectoryAsync(client, profile, directory, distribution, "\"$HOME\"");

        var repo = Environment.CurrentDirectory;
        var (explicitProfile, explicitDirectory) = ShellProfile.Parse(["-p", "wsl", "-d", repo]);
        Check(explicitDirectory == repo, "Explicit -d was not preserved.");
        // Ask WSL for its own mount mapping. Quote the Windows path as a literal in Bash.
        var expected = "\"$(wslpath -u '" + repo.Replace("'", "'\\''") + "')\"";
        await CheckWslDirectoryAsync(client, explicitProfile, explicitDirectory, distribution, expected);
        Console.WriteLine($"WSL OK: {distribution}, default HOME, explicit -d, CLI override, Japanese I/O via MCP.");
    }

    private static async Task CheckWslDirectoryAsync(Client client, ShellProfile profile, string? directory,
        string distribution, string expected)
    {
        var launch = profile.NewWindowStartInfo(directory);
        Check(launch.ArgumentList.Contains("-d") == (directory != null),
            "New window did not preserve whether -d was supplied.");
        Check(ShellProfile.Parse(launch.ArgumentList.ToArray()) == (profile, directory),
            "New window changed the requested profile or directory.");
        Check(profile.ShellArguments(directory).EndsWith("--cd ~", StringComparison.Ordinal) == (directory == null),
            "Unexpected WSL home argument.");
        var window = new MainWindow(profile, directory) { ShowActivated = false };
        window.Show();
        await UntilAsync(() => Task.FromResult(window.ToolsMenu.IsEnabled && window.SharingRead.IsEnabled),
            "ConPTY did not start.", 15);
        Check(window.SharedId == null, "WSL was shared automatically.");
        await UntilAsync(async () => !string.IsNullOrWhiteSpace(await ScreenAsync(window)), "No WSL output.", 12);
        if (!window.ToolsMenu.IsEnabled || !window.SharingRead.IsEnabled)
            throw new Exception("WSL exited: " + await ScreenAsync(window));
        await ChooseSharingAsync(window, window.SharingOff, window.SharingControl);
        var id = window.SharedId ?? throw new Exception("No shared WSL ID.");
        // Print the comparison status, not the path. The typed command cannot match the expanded marker.
        await client.CallAsync("saruterm_send", new
        {
            id, text = $" test \"$PWD\" = {expected}; " + """printf 'SaruTerm-%s 日本語 cwd=%d\n' "$WSL_DISTRO_NAME" "$?" """,
            enter = true
        });
        var marker = $"SaruTerm-{distribution} 日本語 cwd=";
        await UntilAsync(async () =>
        {
            var screen = await ScreenAsync(window);
            return screen.Contains(marker + "0") || screen.Contains(marker + "1");
        }, "The selected WSL distribution did not echo the expected marker.", 20);
        Check((await client.CallAsync("saruterm_read", new { id })).Contains(marker + "0"),
            directory == null ? "WSL did not start in HOME." : "WSL did not honor -d.");
        if (directory == null)
        {
            // read -s consumes both samples without printing them. No real credentials are used.
            await client.CallAsync("saruterm_send", new
            {
                id, text = " printf 'prompt-%s' first; read -rs a; printf 'prompt-%s' second; read -rs b; unset a b; printf 'prompt-%s' done", enter = true
            });
            await UntilAsync(async () => (await ScreenAsync(window)).Contains("prompt-first"), "First hidden prompt missing.");
            await window.Browser.ExecuteScriptAsync(@"term.input('SYNTHETIC_LOCAL_SECRET\r', true)");
            await UntilAsync(async () => (await ScreenAsync(window)).Contains("prompt-second"), "Second hidden prompt missing.");
            await client.CallAsync("saruterm_send", new { id, text = "SYNTHETIC_MCP_SECRET", enter = true });
            await UntilAsync(async () => (await ScreenAsync(window)).Contains("prompt-done"), "Hidden input failed.");
        }
        await ChooseSharingAsync(window, window.SharingControl, window.SharingOff);
        window.Close();
        string log = File.ReadAllText(window.LogPath!);
        Check(log.Contains("日本語") && !log.Contains("SYNTHETIC_"), "Missing WSL output or captured non-echoed input.");
    }

    private static async Task ExerciseAsync()
    {
        var cmd = ShellProfile.All.Single(p => p.Key == "cmd");
        // Check the actual text passed to the clipboard without changing the user's clipboard.
        var copies = new List<string>();
        MainWindow Open(double offset)
        {
            var window = new MainWindow(cmd, Environment.CurrentDirectory)
            {
                ShowActivated = false, Width = 820, Height = 415, Left = offset, Top = offset,
                SetClipboardText = copies.Add
            };
            window.Show();
            return window;
        }

        // Use only IDs issued by the two windows we own, even if other terminals are running.
        var first = Open(70);
        var second = Open(30);
        await Task.WhenAll(ReadyAsync(first), ReadyAsync(second));
        Check(first.SharedId == null && second.SharedId == null, "A new terminal was shared by default.");
        Check(!first.CopyIdButton.IsVisible && !first.CopyIdMenu.IsEnabled, "ID copy available before sharing.");
        Check(Frame(first).A == 0 && Frame(second).A == 0, "Unexpected initial pulse.");
        await CheckMenusAsync(first);

        await using var mcp = new Client();
        await mcp.InitializeAsync();
        await ChooseSharingAsync(first, first.SharingOff, first.SharingRead);
        var id = first.SharedId ?? throw new Exception("No shared ID.");
        var list = await mcp.CallAsync("saruterm_list", new { });
        Check(list.Contains(id), "Shared terminal missing from list.");
        var read = await mcp.CallAsync("saruterm_read", new { id });
        Check(read.TrimEnd().EndsWith('>'), "No cmd prompt in MCP screen.");
        await mcp.CallAsync("saruterm_send", new { id, text = "echo DENIED", enter = true }, error: true);
        await mcp.CallAsync("saruterm_key", new { id, key = "enter" }, error: true);
        Check(!(await ScreenAsync(first)).Contains("DENIED"), "Read-only mode accepted input.");

        await ChooseSharingAsync(first, first.SharingRead, first.SharingControl);
        await ChooseSharingAsync(second, second.SharingOff, second.SharingRead);
        var otherId = second.SharedId ?? throw new Exception("Missing second ID.");
        Check(first.SharedId == id && id != otherId, "Unexpected window IDs.");
        second.Width = second.MinWidth;
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        Check(second.ShareId.ActualWidth >= 50 && second.CopyIdButton.ActualWidth > second.ShareId.ActualWidth &&
              second.CopyIdButton.TranslatePoint(new Point(), second.MainMenu).X >= second.MainMenu.ActualWidth,
              "ID copy button clipped or overlapping menus at minimum width.");
        first.CopyIdButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        second.CopyIdButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(first.ShareId.Text == "コピー済み" && second.ShareId.Text == "コピー済み", "Missing ID copy feedback.");
        await ClickMenuAsync(first.ToolsMenu, first.CopyIdMenu);
        Check(copies.SequenceEqual([id, otherId, id]) && id.Length == 32 && otherId.Length == 32,
              "ID copy did not use the full ID of the requested window.");
        await UntilAsync(() => Task.FromResult(first.ShareId.Text == id[..8] && second.ShareId.Text == otherId[..8]),
            "Copy feedback did not revert to the window IDs.");

        // Write through the same xterm event that receives local input. MCP then uses
        // the resulting shell state. The expanded value cannot come from command echo.
        await first.Browser.ExecuteScriptAsync(@"term.input('set SARUTERM_SMOKE=日本語', true)");
        await UntilAsync(async () => (await ScreenAsync(first)).Replace("\n", "").Contains("SARUTERM_SMOKE=日本語"),
            "Local input did not reach cmd.");
        await first.Browser.ExecuteScriptAsync(@"term.input('\r', true)");
        await mcp.CallAsync("saruterm_send", new { id, text = "color 0a & echo SHARED_%SARUTERM_SMOKE%" });
        await UntilAsync(async () => (await ScreenAsync(first)).Replace("\n", "").Contains("SHARED_%SARUTERM_SMOKE%"),
            "MCP typing did not reach the terminal.");
        await mcp.CallAsync("saruterm_key", new { id, key = "enter" });
        await UntilAsync(async () => (await ScreenAsync(first)).Contains("SHARED_日本語"),
            "cmd did not expand Japanese output.");
        read = await mcp.CallAsync("saruterm_read", new { id, lines = 80 });
        Check(read.Contains("SHARED_日本語"), "MCP screen diverged from the visible terminal.");
        string color = await first.Browser.ExecuteScriptAsync("""
            (() => {
              const buffer = term.buffer.active;
              for (let i = 0; i < buffer.length; i++) {
                const line = buffer.getLine(i);
                if (line.translateToString(true).startsWith('SHARED_日本語')) return line.getCell(0).getFgColor();
              }
            })()
            """);
        Check(color == "10", $"Expected bright green output, got color {color}.");
        await UntilAsync(() => Task.FromResult(Frame(first) is { R: > 220, G: < 90, B: < 90, A: > 190 }),
            "No bright red border.");
        await UntilAsync(() => Task.FromResult(Frame(first).A is > 0 and < 130), "Border did not pulse.");
        Check(Frame(second).A == 0, "Untargeted window flashed.");
        await CheckSearchAndZoomAsync(first);
        await UntilAsync(() => Task.FromResult(Frame(first).A == 0), "Border did not stop.");

        first.CopyIdButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await ChooseSharingAsync(first, first.SharingControl, first.SharingOff);
        Check(first.SharedId == null, "Failed to stop sharing.");
        first.CopyIdButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(copies.Count == 4 && first.ShareId.Text == "", "Stale ID after stopping sharing.");
        await ChooseSharingAsync(first, first.SharingOff, first.SharingRead);
        first.CopyIdButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(copies.Count == 5 && copies[^1] == first.SharedId && copies[^1] != id, "Copied stale ID after re-sharing.");
        await ChooseSharingAsync(first, first.SharingRead, first.SharingOff);
        await mcp.CallAsync("saruterm_read", new { id }, error: true);
        read = await mcp.CallAsync("saruterm_read", new { id = otherId });
        Check(!read.Contains("SHARED_") && read.TrimEnd().EndsWith('>'), "Shell state leaked to second window.");
        await ChooseSharingAsync(second, second.SharingRead, second.SharingOff);
        await CheckLogsAsync(first, second, id);
    }

    private static async Task CheckLogsAsync(MainWindow first, MainWindow second, string id)
    {
        Check(first.LogPath != null && second.LogPath != null && first.LogPath != second.LogPath, "Expected independent logs.");
        using (var live = new FileStream(first.LogPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            Check(live.Length > 0, "Log unreadable while running.");
        first.RecordLogMenu.IsChecked = false;
        await ClickMenuAsync(first.FileMenu, first.RecordLogMenu);
        Check(first.Title.Contains("ログ一時停止中") && first.OpenLogMenu.IsEnabled, "Missing pause state.");
        await first.Browser.ExecuteScriptAsync(@"term.input('echo LOG_PAUSED\r', true)");
        await UntilAsync(async () => (await ScreenAsync(first)).Split("LOG_PAUSED").Length >= 3, "Test command failed.");
        first.RecordLogMenu.IsChecked = true;
        await ClickMenuAsync(first.FileMenu, first.RecordLogMenu);
        Check(!first.Title.Contains("ログ一時停止中"), "Logging did not resume.");
        await first.Browser.ExecuteScriptAsync(@"term.input('exit\r', true)");
        await UntilAsync(() => Task.FromResult(!first.ToolsMenu.IsEnabled), "Shell did not exit.");
        first.Close();
        second.Close();
        var entries = File.ReadLines(first.LogPath!).Select(line => JsonElement.Parse(line)).ToArray();
        IEnumerable<JsonElement> Events(string kind) => entries.Where(e => e.GetProperty("event").GetString() == kind)
            .Select(e => e.GetProperty("data"));
        Check(entries.First().GetProperty("event").GetString() == "session.start" &&
            entries.Last().GetProperty("event").GetString() == "session.close" &&
            Events("shell.exit").Single().GetProperty("code").GetInt32() == 0, "Missing log boundaries.");
        bool Mcp(string tool, bool ok) => Events("mcp").Any(m => m.GetProperty("id").GetString() == id &&
            m.GetProperty("tool").GetString() == tool && m.GetProperty("ok").GetBoolean() == ok);
        Check(Mcp("saruterm_list", true) && Mcp("saruterm_read", true) && Mcp("saruterm_send", false) &&
            Mcp("saruterm_send", true) && Mcp("saruterm_key", true), "MCP audit events missing.");
        Check(Events("input").Any(e => e.GetProperty("line").GetString()?.Contains("SARUTERM_SMOKE=日本語") == true)
            && Events("ui").Any(e => e.GetProperty("action").GetString() == "find"), "Missing local command or search action.");
        var output = string.Concat(Events("output").Select(e => e.GetProperty("text").GetString()));
        Check(output.Contains("SHARED_日本語") && !File.ReadAllText(second.LogPath!).Contains("SHARED_"), "Window logs mixed.");
        Check(Events("recording.pause").Count() == 1 && Events("recording.resume").Count() == 1, "Missing pause markers.");
        Check(!File.ReadAllText(first.LogPath!).Contains("DENIED"), "Rejected MCP input was logged.");
        Check(!File.ReadAllText(first.LogPath!).Contains("LOG_PAUSED"), "Paused output was logged.");
    }

    private static async Task CheckLogFailureAsync(string root)
    {
        string blocked = Path.Combine(root, "blocked");
        File.WriteAllText(blocked, "Existing file");
        Environment.SetEnvironmentVariable("SARUTERM_LOG_ROOT", blocked);
        try
        {
            var cmd = ShellProfile.All.Single(p => p.Key == "cmd");
            var window = new MainWindow(cmd, null) { ShowActivated = false };
            window.Show();
            await ReadyAsync(window);
            await UntilAsync(() => Task.FromResult(window.LogNotice.IsVisible), "Missing log failure notification.");
            Check(!window.RecordLogMenu.IsEnabled && !window.RecordLogMenu.IsChecked && window.LogPath == null,
                "Recording appeared active after log failure.");
            await window.Browser.ExecuteScriptAsync(@"term.input('echo STILL_%OS%\r', true)");
            await UntilAsync(async () => (await ScreenAsync(window)).Contains("STILL_Windows_NT"),
                "Shell failed after logging error.");
            window.Close();
        }
        finally { Environment.SetEnvironmentVariable("SARUTERM_LOG_ROOT", root); }
    }

    private static async Task OpenMenuAsync(MenuItem menu)
    {
        Check(menu.IsVisible && menu.IsEnabled && menu.HasItems, $"Menu unavailable: {menu.Name}.");
        menu.IsSubmenuOpen = true;
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        Check(menu.IsSubmenuOpen && menu.Items.OfType<MenuItem>().Any(i => i.IsVisible && i.ActualWidth > 0),
            $"No visible entries in {menu.Name}.");
    }

    private static async Task ClickMenuAsync(MenuItem menu, MenuItem item)
    {
        await OpenMenuAsync(menu);
        Check(item.IsVisible && item.IsEnabled, $"Unavailable menu command: {item.Name}.");
        menu.IsSubmenuOpen = false;
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
    }

    private static async Task ChooseSharingAsync(MainWindow window, MenuItem current, MenuItem next)
    {
        Check(current.IsChecked, $"Expected {current.Name} to be checked.");
        await ClickMenuAsync(window.ToolsMenu, next);
        MenuItem[] modes = [window.SharingOff, window.SharingRead, window.SharingControl];
        Check(modes.Single(m => m.IsChecked) == next, "Wrong checked MCP permission.");
        bool shared = next != window.SharingOff;
        Check(window.CopyIdButton.IsVisible == shared && window.CopyIdMenu.IsEnabled == shared,
            "MCP menu and sharing indicator disagree.");
        if (shared) Check(window.ShareId.Text == window.SharedId![..8], "Missing short window ID.");
    }

    private static async Task CheckMenusAsync(MainWindow window)
    {
        string[] headers = ["ファイル(_F)", "編集(_E)", "表示(_V)", "ツール(_T)", "ヘルプ(_H)"];
        Check(window.MainMenu.IsVisible &&
            window.MainMenu.Items.OfType<MenuItem>().Select(m => m.Header.ToString()).SequenceEqual(headers),
            "Wrong menu bar order or access keys.");
        await window.Browser.ExecuteScriptAsync("""
            term.textarea.dispatchEvent(new KeyboardEvent('keydown', {key:'f', altKey:true, bubbles:true, cancelable:true}))
            """);
        await UntilAsync(() => Task.FromResult(window.FileMenu.IsSubmenuOpen), "Alt+F did not open the File menu.");
        await OpenMenuAsync(window.ProfilesMenu);
        var active = window.ProfilesMenu.Items.OfType<MenuItem>().Single(i => i.IsChecked);
        var cmd = ShellProfile.All.Single(p => p.Key == "cmd");
        Check(active.IsVisible && active.Header.ToString()!.Contains(cmd.Label), "Wrong shell selected.");
        window.ProfilesMenu.IsSubmenuOpen = false;
        window.FileMenu.IsSubmenuOpen = false;
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);

        await OpenMenuAsync(window.HelpMenu);
        Check(window.UpdateMenu.IsVisible && window.UpdateMenu.IsEnabled, "Missing update option.");
        Check(window.AboutMenu.IsVisible && window.AboutMenu.IsEnabled, "Missing help option.");
        window.HelpMenu.IsSubmenuOpen = false;
        // ShowDialog runs a nested dispatcher. Inspect and cancel from inside it.
        var inspect = window.Dispatcher.InvokeAsync(() =>
        {
            var dialog = window.OwnedWindows.OfType<HelpWindow>().Single();
            try
            {
                Check(dialog.IsVisible && dialog.Guide.IsVisible && !dialog.Updates.IsVisible, "Wrong help view.");
                Check(dialog.VersionLabel.Text.StartsWith('v'), "Missing version.");
                Check(dialog.Command.IsVisible && dialog.Command.IsReadOnly &&
                    dialog.CopyButton.IsVisible && dialog.CopyButton.IsEnabled, "Missing registration controls.");
                var path = Path.Combine(AppContext.BaseDirectory, "SaruTerm.Mcp.exe").Replace("'", "''");
                Check(dialog.Command.Text == $"codex mcp add saruterm -- '{path}'", "Wrong registration command.");
            }
            finally { dialog.DialogResult = false; }
        }, DispatcherPriority.ContextIdle);
        window.AboutMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await inspect;
        Check(window.IsVisible && window.OwnedWindows.Count == 0, "Help did not close cleanly.");
    }

    private static async Task CheckSearchAndZoomAsync(MainWindow window)
    {
        await ClickMenuAsync(window.EditMenu, window.SelectAllMenu);
        await UntilAsync(async () => await window.Browser.ExecuteScriptAsync("""
            term.getSelection().replace(/[\r\n]/g, '').includes('SARUTERM_SMOKE') &&
                term.getSelection().includes('SHARED_日本語')
            """) == "true", "Select All did not include both command and Japanese output.");
        await window.Browser.ExecuteScriptAsync("term.clearSelection()");
        await ClickMenuAsync(window.EditMenu, window.FindItemMenu);
        await UntilAsync(async () => await window.Browser.ExecuteScriptAsync(
            "document.activeElement.id === 'query' && !document.getElementById('find').hidden") == "true",
            "Search did not open.");
        Check(await window.Browser.ExecuteScriptAsync("""
            (() => {
              const input = document.getElementById('query');
              input.value = 'SHARED_日本語';
              input.dispatchEvent(new Event('input'));
              const hit = term.getSelection() === input.value;
              document.getElementById('close').click();
              return hit && document.getElementById('find').hidden && !term.hasSelection();
            })()
            """) == "true", "Search did not select Japanese text or close cleanly.");

        string initial = await window.Browser.ExecuteScriptAsync("term.options.fontSize");
        async Task ZoomAsync(MenuItem item, string comparison)
        {
            await ClickMenuAsync(window.ViewMenu, item);
            await UntilAsync(async () => await window.Browser.ExecuteScriptAsync(
                $"term.options.fontSize {comparison} {initial}") == "true", $"Zoom failed: {item.Name}.");
        }
        await ZoomAsync(window.ZoomInMenu, ">");
        await ZoomAsync(window.ZoomResetMenu, "===");
        await ZoomAsync(window.ZoomOutMenu, "<");
        await ZoomAsync(window.ZoomResetMenu, "===");

        Check(await window.Browser.ExecuteScriptAsync("""
            (() => {
              const key = k => term.textarea.dispatchEvent(new KeyboardEvent('keydown', {key:k, ctrlKey:true}));
              const size = term.options.fontSize, cols = term.cols;
              key('=');
              const larger = term.options.fontSize > size && term.cols < cols;
              key('0');
              return larger && term.options.fontSize === size && term.cols === cols;
            })()
            """) == "true", "Font zoom or reset failed.");
    }

    private static Color Frame(MainWindow window) => ((SolidColorBrush)window.ActivityFrame.BorderBrush).Color;

    private static async Task<string> ScreenAsync(MainWindow window) =>
        JsonSerializer.Deserialize<string>(await window.Browser.ExecuteScriptAsync("readScreen(80)")) ?? "";

    private static Task ReadyAsync(MainWindow window) => UntilAsync(async () =>
    {
        Check(string.IsNullOrEmpty(window.ErrorMessage.Text), window.ErrorMessage.Text);
        return window.ToolsMenu.IsEnabled && window.SharingRead.IsEnabled &&
            (await ScreenAsync(window)).TrimEnd().EndsWith('>');
    }, "Timed out waiting for terminal prompt.", 20);

    private static async Task UntilAsync(Func<Task<bool>> test, string message, int seconds = 5)
    {
        var clock = Stopwatch.StartNew();
        while (!await test().WaitAsync(TimeSpan.FromSeconds(seconds)))
        {
            Check(clock.Elapsed.TotalSeconds < seconds, message);
            await Task.Delay(25);
        }
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    private sealed class Client : IAsyncDisposable
    {
        private readonly Process _server = Process.Start(new ProcessStartInfo(
            Path.Combine(AppContext.BaseDirectory, "SaruTerm.Mcp.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        })!;
        private int _id;

        public async Task InitializeAsync()
        {
            await RequestAsync("initialize", new
            {
                protocolVersion = "2025-11-25", capabilities = new { },
                clientInfo = new { name = "WindowSmoke", version = "1" }
            });
            await _server.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        }

        public async Task<string> CallAsync(string name, object arguments, bool error = false)
        {
            var result = await RequestAsync("tools/call", new { name, arguments });
            Check(result.GetProperty("isError").GetBoolean() == error, $"Unexpected MCP result for {name}: {result}");
            return result.GetProperty("content")[0].GetProperty("text").GetString()!;
        }

        private async Task<JsonElement> RequestAsync(string method, object parameters)
        {
            var request = new { jsonrpc = "2.0", id = ++_id, method, @params = parameters };
            await _server.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));
            string? line = await _server.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8));
            var reply = JsonElement.Parse(line ?? throw new EndOfStreamException("MCP bridge exited."));
            Check(reply.GetProperty("id").GetInt32() == _id, "MCP ID mismatch.");
            return reply.GetProperty("result");
        }

        public async ValueTask DisposeAsync()
        {
            using (_server)
            {
                _server.StandardInput.Close();
                await _server.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            }
        }
    }
}
