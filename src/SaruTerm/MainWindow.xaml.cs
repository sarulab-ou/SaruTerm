using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace SaruTerm;

public partial class MainWindow : Window
{
    private static readonly string Page = $"https://saruterm.invalid/index.html?build={Environment.OSVersion.Version.Build}";
    private readonly ShellProfile _profile;
    private readonly string? _directory;
    private readonly SessionLog _log;
    private readonly TmuxRecorder? _tmux;
    private bool _recording = true;
    private string? _titleDetail;
    private readonly CancellationTokenSource _closing = new();
    private readonly Channel<string> _output = Channel.CreateBounded<string>(64);
    private readonly DispatcherTimer _pulseTimer = new() { Interval = TimeSpan.FromMilliseconds(1650) };
    private readonly DispatcherTimer _copyTimer = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    private readonly SolidColorBrush _outline = new(Colors.Transparent);
    private ConPtySession? _session;
    private WindowShare? _share;
    private TaskCompletionSource? _rendered;
    private bool _started;
    private bool _finished;
    internal Action<string> SetClipboardText { get; init; } = Clipboard.SetText;

    internal MainWindow(ShellProfile profile, string? directory)
    {
        InitializeComponent();
        _profile = profile;
        _directory = directory;
        _log = new SessionLog(Environment.GetEnvironmentVariable("SARUTERM_LOG_ROOT"), LogFailed);
        if (profile.MonitorTmux) _tmux = new TmuxRecorder(profile, _log);
        Record("session.start", new
        {
            shell = profile.Label, profile = profile.Key,
            directory = directory ?? (profile.Key == "wsl" ? "~" : ShellProfile.DefaultDirectory)
        });
        SetWindowTitle();
        foreach (var shell in ShellProfile.All.Where(p => File.Exists(p.Executable)))
        {
            var item = new MenuItem { Header = shell.Label.Replace("_", "__"), IsChecked = shell == profile };
            item.Click += (_, _) => LaunchWindow(shell);
            ProfilesMenu.Items.Add(item);
        }
        ActivityFrame.BorderBrush = _outline;
        _copyTimer.Tick += (_, _) => ResetIdFeedback();
        _pulseTimer.Tick += (_, _) =>
        {
            _pulseTimer.Stop();
            _outline.BeginAnimation(SolidColorBrush.ColorProperty, null);
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SaruTerm", "WebView2");
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: cache);
            if (_closing.IsCancellationRequested) return;
            await Browser.EnsureCoreWebView2Async(environment);
            if (_closing.IsCancellationRequested) return;
            var web = Browser.CoreWebView2;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.AreBrowserAcceleratorKeysEnabled = false;
            web.Settings.IsZoomControlEnabled = false;
            web.Settings.IsStatusBarEnabled = false;
            web.Settings.IsBuiltInErrorPageEnabled = false;
            web.Settings.IsSwipeNavigationEnabled = false;
            web.Settings.AreDefaultScriptDialogsEnabled = false;
            web.Settings.IsGeneralAutofillEnabled = false;
            web.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            web.NewWindowRequested += (_, args) => args.Handled = true;
            web.DownloadStarting += (_, args) => args.Cancel = true;
            web.NavigationStarting += (_, args) => args.Cancel = args.Uri != Page || _started;
            web.NavigationCompleted += (_, args) =>
            {
                if (!args.IsSuccess && !_started) Fail("端末画面を開けませんでした。Web フォルダーを確認してください。");
            };
            web.ProcessFailed += (_, args) =>
            {
                if (args.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
                    or CoreWebView2ProcessFailedKind.RenderProcessExited)
                    Fail("表示プロセスが終了しました。ウィンドウを開き直してください。");
            };
            web.WebMessageReceived += OnWebMessage;
            web.SetVirtualHostNameToFolderMapping("saruterm.invalid", Path.Combine(AppContext.BaseDirectory, "Web"),
                CoreWebView2HostResourceAccessKind.Deny);
            web.Navigate(Page);
        }
        catch (Exception ex)
        {
            Fail($"端末画面を初期化できません。Microsoft Edge WebView2 Runtime を確認してください。\n{ex.Message}");
        }
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (e.Source != Page || _closing.IsCancellationRequested) return;
        var msg = JsonElement.Parse(e.WebMessageAsJson);
        string Text() => msg.GetProperty("text").GetString() ?? "";
        int Size(string name) => Math.Clamp(msg.GetProperty(name).GetInt32(), 1, 4096);
        switch (msg.GetProperty("type").GetString())
        {
            case "ready" when !_started:
                _started = true;
                StartShell(Size("cols"), Size("rows"));
                break;
            case "error": Fail(Text()); break;
            case "rendered": _rendered?.TrySetResult(); break;
            case "resize":
                int cols = Size("cols"), rows = Size("rows");
                Record("resize", new { cols, rows });
                _session?.Resize(cols, rows);
                break;
            case "input":
                string input = Text();
                if (_finished && input == "\r") Close();
                else if (!_finished && _session != null)
                {
                    // ConPTY doesn't reliably expose remote password prompts. Never log raw input.
                    Record("input", new
                    {
                        key = InputKind(input),
                        line = msg.TryGetProperty("line", out var line) ? line.GetString() : null
                    });
                    _session.Write(input);
                }
                break;
            case "action": Record("ui", new { action = Text() }); break;
            case "title": SetWindowTitle(Text()); break;
            case "selection": CopyMenu.IsEnabled = msg.GetProperty("selected").GetBoolean(); break;
            case "menu": OpenMenu(Text()); break;
            case "new": LaunchWindow(_profile); break;
            case "help": Dispatcher.InvokeAsync(() => ShowHelp(false)); break;
            case "unshare": SetSharing(ShareMode.Off); break;
            case "copy": Record("ui", new { action = "copy", ok = CopyText(Text()) }); break;
            case "paste": Dispatcher.InvokeAsync(Paste); break;
        }
    }

    private static string InputKind(string input) => input switch
    {
        "\r" or "\n" or "\r\n" => "enter", "\x03" => "ctrl+c", "\x04" => "ctrl+d",
        "\t" => "tab", "\x1b" => "escape", "\x7f" or "\b" => "backspace",
        "\x1b[A" => "up", "\x1b[B" => "down", "\x1b[C" => "right", "\x1b[D" => "left",
        _ => "data"
    };

    private void StartShell(int columns, int rows)
    {
        try
        {
            _session = ConPtySession.Start(_profile.Executable, _profile.ShellArguments(_directory),
                _directory ?? ShellProfile.DefaultDirectory, columns, rows,
                QueueOutput, code =>
                {
                    _tmux?.Stop("exit");
                    Record("shell.exit", new { code });
                    QueueOutput($"\r\n\x1b[90m[プロセスはコード {code} で終了しました。Enter で閉じます]\x1b[0m\r\n");
                    _output.Writer.TryComplete();
                }, _tmux?.Marker);
            Record("shell.start", new { pid = _session.ProcessId, cols = columns, rows });
            if (_recording) _tmux?.Start();
            EditMenu.IsEnabled = ViewMenu.IsEnabled = ToolsMenu.IsEnabled = true;
            Browser.Focus();
            Post(new { type = "focus" });
            PumpOutput();
        }
        catch (Exception ex)
        {
            Fail($"シェルを起動できません。\n{ex.Message}");
        }
    }

    // Bound queued output and wait for xterm to parse each batch. Even a fast
    // producer cannot fill the WebView message queue ahead of keyboard input.
    private void QueueOutput(string text)
    {
        if (_closing.IsCancellationRequested) return;
        lock (_log)
        {
            if (_recording) _log.Record("output", _tmux?.Interval is int tmuxInterval
                ? new { text, tmuxInterval } : new { text });
        }
        try { _output.Writer.WriteAsync(text, _closing.Token).AsTask().GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
    }

    private async void PumpOutput()
    {
        try
        {
            while (await _output.Reader.WaitToReadAsync(_closing.Token))
            {
                var batch = new StringBuilder();
                while (batch.Length < 65536 && _output.Reader.TryRead(out var chunk)) batch.Append(chunk);
                _rendered = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Post(new { type = "output", text = batch.ToString() });
                await _rendered.Task.WaitAsync(_closing.Token);
            }
            _finished = true;
            _tmux?.Stop("exit");
            SetSharing(ShareMode.Off);
            ToolsMenu.IsEnabled = PasteMenu.IsEnabled = false;
            SetWindowTitle("終了しました");
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
        catch (Exception ex) { Fail(ex.Message); }
    }

    private void Post(object message) => Browser.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(message));

    private void Paste()
    {
        try
        {
            var text = Clipboard.GetText();
            if (text.Length == 0) return;
            if ((text.Contains('\n') || text.Contains('\r') || text.Contains('\x1b')) &&
                MessageBox.Show(this, "改行または制御シーケンスを含むテキストです。コマンドが実行される可能性があります。貼り付けますか？",
                    "SaruTerm", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            Record("ui", new { action = "paste" });
            Post(new { type = "paste", text });
        }
        catch (System.Runtime.InteropServices.COMException) { System.Media.SystemSounds.Beep.Play(); }
    }

    private void Fail(string message)
    {
        if (_closing.IsCancellationRequested) return;
        Record("error", new { message });
        _tmux?.Stop("error");
        _closing.Cancel();
        SetSharing(ShareMode.Off);
        ToolsMenu.IsEnabled = EditMenu.IsEnabled = ViewMenu.IsEnabled = false;
        _session?.Dispose();
        Browser.Visibility = Visibility.Collapsed;
        ErrorMessage.Text = message;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closing.Cancel();
        SetSharing(ShareMode.Off);
        _pulseTimer.Stop();
        _copyTimer.Stop();
        _tmux?.Stop("closed");
        _session?.Dispose();
        lock (_log)
        {
            _log.Record("session.close", new { recording = _recording });
            _recording = false;
        }
        _tmux?.WaitForStop();
        _log.Dispose();
        Browser.Dispose();
    }

    internal string? LogPath => _log.FilePath;

    private void Record(string kind, object data)
    {
        // ConPTY output and exit events arrive on background threads. Keep each event
        // on the correct side of the pause, resume and close markers.
        lock (_log)
        {
            if (_recording) _log.Record(kind, data);
        }
    }

    private void LogFailed(Exception error)
    {
        Dispatcher.InvokeAsync(() =>
        {
            _tmux?.Stop("error");
            lock (_log) _recording = false;
            RecordLogMenu.IsEnabled = RecordLogMenu.IsChecked = false;
            SetWindowTitle(_titleDetail);
            LogNotice.Text = $"操作ログの保存を停止しました。{error.Message}";
            LogNotice.Visibility = Visibility.Visible;
        });
    }

    private void ToggleLog(object sender, RoutedEventArgs e)
    {
        lock (_log)
        {
            _recording = RecordLogMenu.IsChecked;
            if (!_recording) _tmux?.Stop("pause");
            _log.Record(_recording ? "recording.resume" : "recording.pause", new { });
            if (_recording && _session != null && !_finished && !_closing.IsCancellationRequested)
                _tmux?.Start();
        }
        // Resizing the terminal on resume makes ConPTY replay text from the paused session.
        SetWindowTitle(_titleDetail);
        Browser.Focus();
    }

    private void RefreshLogMenu(object sender, RoutedEventArgs e)
    {
        OpenLogMenu.IsEnabled = LogPath != null;
        OpenLogMenu.ToolTip = LogPath;
    }

    private void OpenLog(object sender, RoutedEventArgs e)
    {
        if (LogPath is not string path) return;
        Record("ui", new { action = "openLog" });
        try { Process.Start(LogViewerStartInfo(path))?.Dispose(); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "操作ログを開けません", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryString(uint flags, uint query, string extension, string? verb,
        IntPtr result, ref uint length);

    internal static ProcessStartInfo LogViewerStartInfo(string path)
    {
        // Ignore the generic Open With chooser registered for unknown extensions.
        const uint AssocFInitIgnoreUnknown = 0x400;
        const uint AssocStrExecutable = 2;
        uint length = 0;
        int result = AssocQueryString(AssocFInitIgnoreUnknown, AssocStrExecutable, Path.GetExtension(path),
            null, IntPtr.Zero, ref length);
        if (result >= 0 && length > 1)
            return new ProcessStartInfo(path) { UseShellExecute = true };

        return new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe")) { ArgumentList = { path } };
    }

    private void SetWindowTitle(string? detail = null)
    {
        _titleDetail = detail;
        string title = $"SaruTerm - {_profile.Label}";
        if (!_recording) title += RecordLogMenu.IsEnabled ? " [ログ一時停止中]" : " [ログ保存エラー]";
        if (!string.IsNullOrWhiteSpace(detail) && detail != _profile.Label &&
            !detail.Equals(_profile.Executable, StringComparison.OrdinalIgnoreCase))
            title += " - " + detail[..Math.Min(detail.Length, 140)];
        Title = title;
    }

    private void OpenMenu(string key)
    {
        // WebView2 owns the keyboard while the shell has focus.
        var menu = key switch
        {
            "f" => FileMenu, "e" => EditMenu, "v" => ViewMenu,
            "t" => ToolsMenu, "h" => HelpMenu, _ => null
        };
        if (menu?.IsEnabled != true) return;
        menu.Focus();
        menu.IsSubmenuOpen = true;
    }

    private void TerminalCommand(object sender, RoutedEventArgs e)
    {
        Browser.Focus();
        Post(new { type = (string)((MenuItem)sender).Tag });
    }

    private void PasteFromMenu(object sender, RoutedEventArgs e)
    {
        Browser.Focus();
        Paste();
    }

    private bool CopyText(string text)
    {
        try { SetClipboardText(text); return true; }
        catch (System.Runtime.InteropServices.COMException) { System.Media.SystemSounds.Beep.Play(); return false; }
    }

    private void CopyWindowId(object sender, RoutedEventArgs e)
    {
        if (_share == null) return;
        _copyTimer.Stop();
        bool ok = CopyText(_share.Id);
        Record("ui", new { action = "copyWindowId", id = _share.Id, ok });
        ShareId.Text = ok ? "コピー済み" : "コピー失敗";
        _copyTimer.Start();
        Browser.Focus();
    }

    private void ResetIdFeedback()
    {
        _copyTimer.Stop();
        ShareId.Text = _share?.ShortId ?? "";
    }

    private void ShowHelp(bool check)
    {
        Record("ui", new { action = check ? "checkUpdates" : "help" });
        var dialog = new HelpWindow(_profile, _directory, check) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            Record("ui", new { action = "updateRestart" });
            Close();
        }
        else Browser.Focus();
    }

    private void ShowAbout(object sender, RoutedEventArgs e) => ShowHelp(false);
    private void ShowUpdates(object sender, RoutedEventArgs e) => ShowHelp(true);

    private void ChangeSharing(object sender, RoutedEventArgs e)
    {
        SetSharing(sender == SharingControl ? ShareMode.Control :
                   sender == SharingRead ? ShareMode.Read : ShareMode.Off);
        Browser.Focus();
    }

    internal string? SharedId => _share?.Id;

    internal void SetSharing(ShareMode mode)
    {
        if (mode == ShareMode.Off)
        {
            if (_share != null) Record("sharing", new { id = _share.Id, mode = "off" });
            _share?.Dispose();
            _share = null;
        }
        else if (!_finished && !_closing.IsCancellationRequested && _session != null)
        {
            if (_share != null) _share.Mode = mode;
            else
            {
                _share = new WindowShare(mode, _profile.Label, ReadScreenAsync, _session.Write, Pulse, error =>
                {
                    SetSharing(ShareMode.Off);
                    MessageBox.Show(this, error.Message, "MCP 共有を停止しました", MessageBoxButton.OK, MessageBoxImage.Error);
                }, Record);
                _ = _share.ListenAsync();
            }
        }
        SharingOff.IsChecked = _share == null;
        SharingRead.IsChecked = _share?.Mode == ShareMode.Read;
        SharingControl.IsChecked = _share?.Mode == ShareMode.Control;
        CopyIdMenu.IsEnabled = _share != null;
        CopyIdButton.Visibility = _share == null ? Visibility.Collapsed : Visibility.Visible;
        ResetIdFeedback();
        if (_share != null)
        {
            var readOnly = _share.Mode == ShareMode.Read;
            Record("sharing", new { id = _share.Id, mode = readOnly ? "read" : "control" });
            CopyIdButton.Foreground = readOnly ? Brushes.DarkSlateBlue : Brushes.DarkGreen;
            ShareLabel.Text = readOnly ? "MCP 読み取り" : "MCP 読み書き";
        }
    }

    private async Task<string> ReadScreenAsync(int rows)
    {
        string json = await Browser.ExecuteScriptAsync($"readScreen({rows})");
        return JsonSerializer.Deserialize<string>(json) ?? throw new IOException("Terminal unavailable.");
    }

    private void Pulse()
    {
        if (!_pulseTimer.IsEnabled)
        {
            _outline.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(
                Color.FromRgb(255, 38, 48), Color.FromArgb(70, 255, 38, 48), TimeSpan.FromMilliseconds(260))
            {
                AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever
            });
        }
        _pulseTimer.Stop();
        _pulseTimer.Start();
    }

    private void LaunchWindow(ShellProfile profile)
    {
        Record("ui", new { action = "newWindow", shell = profile.Label });
        try { Process.Start(profile.NewWindowStartInfo(_directory))?.Dispose(); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "SaruTerm", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void NewWindow(object sender, RoutedEventArgs e) => LaunchWindow(_profile);
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
}
