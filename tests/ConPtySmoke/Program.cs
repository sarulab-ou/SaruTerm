using System.ComponentModel;
using System.Text;
using SaruTerm;

try
{
    return await RunAsync(args);
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    return 1;
}

static async Task<int> RunAsync(string[] args)
{
    // Run this executable as a console client to inspect its actual screen dimensions.
    if (args is ["client"])
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.InputEncoding = new UTF8Encoding(false);
        Console.WriteLine($"ready={Console.WindowWidth}x{Console.WindowHeight}");
        var line = Console.ReadLine();
        if (!SpinWait.SpinUntil(() => Console.WindowWidth == 101 && Console.WindowHeight == 37,
                TimeSpan.FromSeconds(5))) return 2;
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"received={line}");
        Console.ResetColor();
        return 7;
    }

    var timeout = TimeSpan.FromSeconds(15);
    string client = Environment.ProcessPath!;
    string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
    string powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

    using (var probe = new Probe(client, "client"))
    {
        probe.WaitFor("ready=80x25");
        probe.Session.Resize(101, 37);
        probe.Session.Write("日本");
        probe.Session.Write("語\r");
        probe.VerifyExit(7);
        string[] red = ["\x1b[91m", "\x1b[1;31m", "\x1b[38;5;9m"];
        if (!probe.Output.Contains("received=日本語") || !red.Any(probe.Output.Contains))
            throw new Exception($"UTF-8 or color failure: {probe.Output}");
    }

    using (var probe = new Probe(cmd, "/d /q /k echo READY"))
    {
        probe.WaitFor("READY");
        probe.Session.Write("echo SHELL_OK\rexit 12\r");
        probe.VerifyExit(12);
        probe.WaitFor("SHELL_OK");
    }

    using (var probe = new Probe(powershell, "-NoLogo -NoProfile -Command \"Write-Host ('POWERSHELL_' + 42); exit 9\""))
    {
        probe.VerifyExit(9);
        probe.WaitFor("POWERSHELL_42");
    }

    using (var probe = new Probe(client, "client"))
    {
        probe.WaitFor("ready=");
        probe.Session.Dispose();
        probe.Session.Dispose();
        await probe.Exit.Task.WaitAsync(timeout);
        probe.Session.Resize(100, 40);
        probe.Session.Write("ignored");
    }

    try
    {
        using var invalid = new Probe(Path.Combine(Environment.SystemDirectory, "SaruTermMissing.exe"), "");
        throw new Exception("Missing executable unexpectedly launched.");
    }
    catch (Win32Exception ex) when (ex.NativeErrorCode == 2) { }

    Console.WriteLine("ConPTY OK: resize, Japanese I/O, ANSI color, cmd.exe, PowerShell, exit, disposal, failed launch.");
    return 0;
}

internal sealed class Probe : IDisposable
{
    private readonly StringBuilder _log = new();
    public TaskCompletionSource<int> Exit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string Output { get { lock (_log) return _log.ToString(); } }
    public ConPtySession Session { get; }

    public Probe(string program, string arguments)
    {
        Session = ConPtySession.Start(program, arguments, Environment.CurrentDirectory, 80, 25,
            text => { lock (_log) _log.Append(text); }, Exit.SetResult);
    }

    public void WaitFor(string expected)
    {
        if (!SpinWait.SpinUntil(() => Output.Contains(expected), TimeSpan.FromSeconds(10)))
            throw new Exception($"Timed out waiting for '{expected}': {Output}");
    }

    public void VerifyExit(int expected)
    {
        if (!Exit.Task.Wait(TimeSpan.FromSeconds(15)) || Exit.Task.Result != expected)
            throw new Exception($"Expected exit={expected}: {Output}");
    }

    public void Dispose() => Session.Dispose();
}
