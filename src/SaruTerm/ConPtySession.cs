using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SaruTerm;

/// <summary>One Windows pseudoconsole and its initial shell process.</summary>
internal sealed class ConPtySession : IDisposable
{
    private readonly BlockingCollection<string> _pending = new();
    private readonly AutoResetEvent _changed = new(false);
    private readonly Lock _gate = new();
    private Coord _size;
    private bool _closing;

    public int ProcessId { get; }

    public static ConPtySession Start(string executable, string arguments, string workingDirectory,
        int columns, int rows, Action<string> output, Action<int> exited, string? wslWindow = null)
    {
        var input = new AnonymousPipeServerStream(PipeDirection.Out);
        AnonymousPipeServerStream? result = null;
        nint console = 0;
        try
        {
            result = new AnonymousPipeServerStream(PipeDirection.In);
            // Only conhost should retain these pipe ends after CreateProcess.
            using var inputRead = input.ClientSafePipeHandle;
            using var outputWrite = result.ClientSafePipeHandle;
            Marshal.ThrowExceptionForHR(CreatePseudoConsole(
                SizeOf(columns, rows), inputRead, outputWrite, 0, out console));
            var child = Launch(console, executable, arguments, workingDirectory, wslWindow);
            return new ConPtySession(console, child, input, result, output, exited);
        }
        catch
        {
            input.Dispose();
            result?.Dispose();
            if (console != 0) ClosePseudoConsole(console);
            throw;
        }
    }

    private ConPtySession(nint console, ProcessInfo child, Stream input, Stream result,
        Action<string> output, Action<int> exited)
    {
        ProcessId = child.ProcessId;
        var process = new ProcessSignal(child.Process);
        // ConPTY uses synchronous pipes. Drain output independently, including during
        // ClosePseudoConsole, which can block until the final frame is consumed.
        var reader = StartThread("output", () => ReadOutput(result, output));
        var writer = StartThread("input", () => WriteInput(input));
        StartThread("control", () =>
        {
            WaitHandle[] events = [process, _changed];
            while (WaitHandle.WaitAny(events) == 1)
            {
                Coord size;
                lock (_gate)
                {
                    if (_closing) break;
                    size = _size;
                }
                ResizePseudoConsole(console, size);
            }
            Dispose();
            ClosePseudoConsole(console);
            reader.Join();
            writer.Join();
            int code = process.WaitOne(TimeSpan.FromSeconds(10)) &&
                GetExitCodeProcess(process.SafeWaitHandle, out var status) ? status : -1;
            process.Dispose();
            _pending.Dispose();
            _changed.Dispose();
            exited(code);
        });
    }

    private Thread StartThread(string role, ThreadStart work)
    {
        var thread = new Thread(work) { IsBackground = true, Name = $"ConPTY {ProcessId} {role}" };
        thread.Start();
        return thread;
    }

    public void Write(string text)
    {
        lock (_gate)
        {
            if (!_closing && text.Length > 0) _pending.Add(text);
        }
    }

    public void Resize(int columns, int rows)
    {
        lock (_gate)
        {
            if (_closing) return;
            _size = SizeOf(columns, rows);
            _changed.Set();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closing) return;
            _closing = true;
            _pending.CompleteAdding();
            _changed.Set();
        }
    }

    private void WriteInput(Stream input)
    {
        using (input)
        {
            try
            {
                foreach (var text in _pending.GetConsumingEnumerable())
                {
                    if (_pending.IsAddingCompleted) break;
                    input.Write(Encoding.UTF8.GetBytes(text));
                }
            }
            catch (IOException) { Dispose(); } // Pipe closed while writing.
        }
    }

    private void ReadOutput(Stream result, Action<string> output)
    {
        using (result)
        {
            var decoder = Encoding.UTF8.GetDecoder();
            var bytes = new byte[16384];
            var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
            try
            {
                int count;
                do
                {
                    count = result.Read(bytes);
                    int length = decoder.GetChars(bytes, 0, count, chars, 0, flush: count == 0);
                    if (length > 0) output(new string(chars, 0, length));
                } while (count > 0);
            }
            catch (IOException) { /* Pipe closed by conhost. */ }
            finally { Dispose(); }
        }
    }

    // Only this shell inherits the marker. Leave the parent, login profile and command line alone.
    private static nint WslEnvironment(string marker)
    {
        var variables = Environment.GetEnvironmentVariables();
        const string name = "SARUTERM_WINDOW";
        variables[name] = marker;
        variables["WSLENV"] = name + "/u" + (variables["WSLENV"] is string { Length: > 0 } old ? ":" + old : "");
        var block = string.Concat(variables.Keys.Cast<string>().Order(StringComparer.OrdinalIgnoreCase)
            .Select(key => $"{key}={variables[key]}\0"));
        return Marshal.StringToHGlobalUni(block);
    }

    private static ProcessInfo Launch(nint console, string executable, string arguments, string directory, string? wslWindow)
    {
        const nuint PseudoConsoleAttribute = 0x00020016;
        const uint ExtendedStartupInfoPresent = 0x00080000;
        const uint CreateUnicodeEnvironment = 0x00000400;
        const int StartfUseStdHandles = 0x100;
        nuint bytes = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref bytes);
        if (bytes == 0) throw new Win32Exception();
        nint list = Marshal.AllocHGlobal(checked((nint)bytes));
        nint environment = 0;
        bool initialized = false;
        try
        {
            initialized = InitializeProcThreadAttributeList(list, 1, 0, ref bytes);
            if (!initialized || !UpdateProcThreadAttribute(
                    list, 0, PseudoConsoleAttribute, console, (nuint)nint.Size, 0, 0))
                throw new Win32Exception();

            // Explicit null handles keep redirected parent stdio out of the shell.
            var startup = new StartupInfoEx
            {
                Size = Marshal.SizeOf<StartupInfoEx>(),
                Flags = StartfUseStdHandles,
                Attributes = list
            };
            var command = new StringBuilder($"\"{executable}\" {arguments}");
            if (wslWindow != null) environment = WslEnvironment(wslWindow);
            if (!CreateProcessW(executable, command, 0, 0, false, ExtendedStartupInfoPresent | CreateUnicodeEnvironment,
                    environment, directory, ref startup, out var child))
                throw new Win32Exception();
            CloseHandle(child.Thread);
            return child;
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(list);
            Marshal.FreeHGlobal(environment);
        }
    }

    private sealed class ProcessSignal : WaitHandle
    {
        public ProcessSignal(nint handle) => SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: true);
    }

    private static Coord SizeOf(int columns, int rows) =>
        new((short)Math.Clamp(columns, 1, short.MaxValue), (short)Math.Clamp(rows, 1, short.MaxValue));

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Coord(short X, short Y);

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, FillAttribute, Flags;
        public short ShowWindow, ReservedSize;
        public nint ReservedData, Stdin, Stdout, Stderr, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll")]
    private static extern int CreatePseudoConsole(Coord size, SafePipeHandle input, SafePipeHandle output,
        uint flags, out nint console);

    [DllImport("kernel32.dll")]
    private static extern int ResizePseudoConsole(nint console, Coord size);

    [DllImport("kernel32.dll")]
    private static extern void ClosePseudoConsole(nint console);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, int flags, nuint attribute,
        nint value, nuint bytes, nint previous, nint returned);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder command,
        nint processAttributes, nint threadAttributes, bool inheritHandles, uint flags, nint environment,
        string directory, ref StartupInfoEx startupInfo, out ProcessInfo processInfo);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(SafeWaitHandle process, out int status);
}
