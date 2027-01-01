using System.Diagnostics;
using System.IO;
using System.Text;

namespace SaruTerm;

// One observer per WSL terminal. All log transitions share the same gate as
// MainWindow.Record, so an old pipe cannot write across a pause or close.
internal sealed class TmuxRecorder(ShellProfile profile, SessionLog log)
{
    private CancellationTokenSource? _stop;
    private Task _worker = Task.CompletedTask;
    private int _interval;
    private TmuxTarget? _active;
    public string Marker { get; } = Guid.NewGuid().ToString("N");
    public int? Interval => _active == null ? null : _interval;

    public void Start()
    {
        lock (log)
        {
            if (_stop != null) return;
            var source = _stop = new CancellationTokenSource();
            var previous = _worker;
            _worker = Task.Run(async () =>
            {
                await previous;
                try { await ObserveAsync(source.Token); }
                catch (OperationCanceledException) when (source.IsCancellationRequested) { }
                catch (Exception) { Detach("error"); } // Optional side channel; never fail the terminal.
                finally
                {
                    lock (log)
                    {
                        if (_stop == source) _stop = null;
                        source.Dispose();
                    }
                }
            });
        }
    }

    public void Stop(string reason)
    {
        lock (log)
        {
            _stop?.Cancel();
            _stop = null;
            Detach(reason);
        }
    }

    public void WaitForStop() => _worker.Wait(TimeSpan.FromSeconds(2));

    private void Detach(string reason)
    {
        lock (log)
        {
            if (_active is not { } target) return;
            _active = null;
            log.Record("tmux.detach", new
            {
                serverId = target.ServerId, sessionId = target.SessionId, intervalId = _interval, reason
            });
        }
    }

    private async Task ObserveAsync(CancellationToken token)
    {
        using var script = typeof(TmuxRecorder).Assembly.GetManifestResourceStream("SaruTerm.Tmux.discover.pl")!;
        using var reader = new StreamReader(script);
        var program = (await reader.ReadToEndAsync(token)).ReplaceLineEndings("\n") + "\n";
        while (!token.IsCancellationRequested)
        {
            string reason = "error";
            try
            {
                using var process = StartHelper();
                try
                {
                    // Perl reads the embedded program up to __END__, then execs
                    // the control client in place. Only fixed queries follow.
                    await process.StandardInput.WriteAsync(program.AsMemory(), token);
                    await process.StandardInput.FlushAsync(token);
                    string? header = await process.StandardOutput.ReadLineAsync().WaitAsync(token);
                    if (!TmuxTarget.TryParse(header, out var target)) return;
                    void Attach(string sessionName)
                    {
                        lock (log)
                        {
                            if (token.IsCancellationRequested) return;
                            _active = target;
                            log.Record("tmux.attach", new
                            {
                                serverId = target.ServerId, sessionId = target.SessionId, sessionName,
                                intervalId = ++_interval
                            });
                        }
                    }
                    void Record(string kind, object data)
                    {
                        lock (log)
                            if (!token.IsCancellationRequested && _active == target) log.Record(kind, data);
                    }

                    var control = new TmuxControl(target, Attach, Record);
                    reason = await control.RunAsync(process.StandardOutput, process.StandardInput, token);
                }
                finally
                {
                    Detach(reason);
                    await CloseHelperAsync(process);
                }
            }
            catch (IOException) { }
            await Task.Delay(reason is "error" or "exit" ? 900 : 100, token);
        }
    }

    private Process StartHelper()
    {
        var start = new ProcessStartInfo(profile.Executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.Latin1
        };
        if (profile.Distribution is string name)
        {
            start.ArgumentList.Add("--distribution");
            start.ArgumentList.Add(name);
        }
        foreach (var arg in new[] { "--exec", "/usr/bin/perl", "-", Marker }) start.ArgumentList.Add(arg);
        var process = Process.Start(start) ?? throw new IOException("Unable to run WSL observer.");
        _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        return process;
    }

    private static async Task CloseHelperAsync(Process process)
    {
        // EOF terminates both the idle probe and tmux -C. Never signal the
        // tmux server, its panes, or any other clients.
        try { process.StandardInput.Close(); } catch (IOException) { }
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(1)); }
        catch (TimeoutException) { if (!process.HasExited) process.Kill(); }
    }
}

internal sealed record TmuxTarget(string ClientPid, string ClientTty, string ServerPid, string ServerId, string SessionId)
{
    public static bool TryParse(string? header, out TmuxTarget target)
    {
        target = null!;
        if (header?.Split(' ') is not ["SARUTERM", var client, var tty, var server, var start, var session]
            || !int.TryParse(client, out _) || !int.TryParse(server, out _) || !long.TryParse(start, out _)
            || !tty.StartsWith("/dev/", StringComparison.Ordinal) || !session.StartsWith('$')
            || !int.TryParse(session.AsSpan(1), out _)) return false;
        target = new(client, tty, server, $"s{server}-{start}", session);
        return true;
    }
}
