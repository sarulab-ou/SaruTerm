using System.IO;
using System.Text;

namespace SaruTerm;

// Only fixed read-only commands go to the side channel. Titles and names
// never become commands. Remove control bytes before using tab-separated rows.
internal sealed class TmuxControl(TmuxTarget target, Action<string> attach, Action<string, object> record)
{
    private const string Query =
        "list-clients -F 'C\t#{pid}\t#{client_pid}\t#{client_tty}\t#{client_control_mode}\t#{session_id}'\n" +
        "list-panes -s -F 'P\t#{session_id}\t#{window_id}\t#{pane_id}\t#{window_active}\t#{pane_active}" +
        "\t#{s/[\u0001-\u001f]/ /:session_name}\t#{s/[\u0001-\u001f]/ /:window_name}" +
        "\t#{s/[\u0001-\u001f]/ /:pane_title}\t#{s/[\u0001-\u001f]/ /:pane_current_command}'\n";

    private sealed record Pane(string? Window, string Title, string Command);
    private readonly string serverId = target.ServerId;
    private readonly string sessionId = target.SessionId;
    private readonly ControlCodec _codec = new();
    private readonly Dictionary<string, string> _windows = [];
    private readonly Dictionary<string, Pane> _panes = [];
    private readonly List<string> _block = [];
    private string? _sessionName, _selected;
    private bool _refresh, _inside;
    private int _pending;

    public async Task<string> RunAsync(StreamReader output, StreamWriter input, CancellationToken token)
    {
        var tick = Task.Delay(1000, token);
        int overdue = 0;
        while (true)
        {
            var read = output.ReadLineAsync();
            while (!read.IsCompleted || tick.IsCompleted)
            {
                if (!tick.IsCompleted && await Task.WhenAny(read, tick) == read) break;
                token.ThrowIfCancellationRequested();
                if ((_pending > 0 || _inside) && ++overdue >= 5) return "error";
                tick = Task.Delay(1000, token);
                _refresh = true;
                await RefreshAsync(input, token);
            }
            token.ThrowIfCancellationRequested();
            string? line = await read;
            var reason = line == null ? "exit" : Accept(line);
            if (reason != null)
            {
                foreach (var pane in _codec.Panes.ToArray()) Emit(pane, _codec.Finish(pane));
                return reason;
            }
            if (_pending == 0 && !_inside) overdue = 0;
            if (_refresh) await RefreshAsync(input, token);
        }
    }

    private async Task RefreshAsync(StreamWriter input, CancellationToken token)
    {
        if (_pending != 0 || _inside) return;
        _refresh = false;
        _pending = 2;
        await input.WriteAsync(Query.AsMemory(), token);
        await input.FlushAsync(token);
    }

    private string? Accept(string line)
    {
        // tmux guards command replies with %begin/%end or %error. Never
        // interpret command results as notifications or terminal data.
        if (_inside)
        {
            if (line.StartsWith("%error ", StringComparison.Ordinal)) return "error";
            if (!line.StartsWith("%end ", StringComparison.Ordinal))
            {
                _block.Add(line);
                return null;
            }
            _inside = false;
            if (_pending == 2)
            {
                var client = $"C\t{target.ServerPid}\t{target.ClientPid}\t{target.ClientTty}\t0\t{sessionId}";
                if (!_block.Contains(client)) return "detached";
            }
            if (_pending == 1 && !Snapshot()) return "switch";
            if (_pending > 0) _pending--;
            return null;
        }
        if (line.StartsWith("%begin ", StringComparison.Ordinal))
        {
            _inside = true;
            _block.Clear();
            return null;
        }
        if (_sessionName != null && _codec.TryOutput(line, out var pane, out var text))
        {
            // A pane can already emit bytes before the layout notification
            // or disappear before the next snapshot. Keep those bytes too.
            if (!_panes.ContainsKey(pane))
            {
                SetPane(pane, new(null, "", ""));
                _refresh = true;
            }
            Emit(pane, text);
            return null;
        }
        var parts = line.Split(' ', 4);
        switch (parts[0])
        {
            case "%exit": return "exit";
            case "%client-detached" when parts.Length >= 2 && parts[1] == target.ClientTty:
                return "detached";
            case "%client-session-changed" when parts.Length >= 3 && parts[1] == target.ClientTty:
                if (parts[2] != sessionId) return "switch";
                break;
            case "%session-changed":
                if (parts.Length < 2 || parts[1] != sessionId) return "switch";
                _refresh = true;
                break;
            case "%layout-change" or "%window-add" or "%window-close" or "%window-renamed" or
                 "%window-pane-changed" or "%session-window-changed" or "%session-renamed":
                _refresh = true;
                break;
        }
        return null;
    }

    private bool Snapshot()
    {
        if (_block.Count == 0) return false;
        var seenWindows = new HashSet<string>();
        var seenPanes = new HashSet<string>();
        string? active = null;
        foreach (string line in _block)
        {
            var fields = Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(line)).Split('\t');
            if (fields is not ["P", var sid, var windowId, var pane, var winActive, var paneActive,
                    var sessionName, var windowName, var title, var command] || sid != sessionId ||
                !windowId.StartsWith('@') || !pane.StartsWith('%')) return false;

            if (_sessionName == null) attach(sessionName);
            else if (_sessionName != sessionName)
                record("tmux.session.update", new { serverId, sessionId, sessionName });
            _sessionName = sessionName;
            if (seenWindows.Add(windowId) && _windows.GetValueOrDefault(windowId) != windowName)
            {
                record(_windows.ContainsKey(windowId) ? "tmux.window.update" : "tmux.window.open",
                    new { serverId, sessionId, windowId, windowName });
                _windows[windowId] = windowName;
            }
            seenPanes.Add(pane);
            SetPane(pane, new(windowId, title, command));
            if (winActive == "1" && paneActive == "1") active = pane;
        }

        foreach (var pane in _panes.Keys.Where(id => !seenPanes.Contains(id)).ToArray())
        {
            Emit(pane, _codec.Finish(pane));
            record("tmux.pane.close", new { serverId, sessionId, windowId = _panes[pane].Window, pane });
            _panes.Remove(pane);
        }
        foreach (var windowId in _windows.Keys.Where(id => !seenWindows.Contains(id)).ToArray())
        {
            record("tmux.window.close", new { serverId, sessionId, windowId });
            _windows.Remove(windowId);
        }
        if (active != null && active != _selected)
            record("tmux.pane.select", new { serverId, sessionId, windowId = _panes[active].Window, pane = active });
        _selected = active;
        return true;
    }

    private void SetPane(string pane, Pane info)
    {
        if (_panes.TryGetValue(pane, out var old) && old == info) return;
        record(old == null ? "tmux.pane.open" : "tmux.pane.update",
            new { serverId, sessionId, windowId = info.Window, pane, title = info.Title, command = info.Command });
        _panes[pane] = info;
    }

    private void Emit(string pane, string text)
    {
        if (text.Length > 0 && _panes.TryGetValue(pane, out var info))
            record("tmux.output", new { serverId, sessionId, windowId = info.Window, pane, text });
    }
}
