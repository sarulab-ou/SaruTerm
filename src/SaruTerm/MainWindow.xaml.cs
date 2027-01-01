using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace SaruTerm;

public partial class MainWindow : Window
{
    private static readonly string Page = $"https://saruterm.invalid/index.html?build={Environment.OSVersion.Version.Build}";
    private readonly ShellProfile _profile;
    private readonly string _directory;
    private readonly CancellationTokenSource _closing = new();
    private readonly Channel<string> _output = Channel.CreateBounded<string>(64);
    private readonly DispatcherTimer _pulseTimer = new() { Interval = TimeSpan.FromMilliseconds(1650) };
    private readonly SolidColorBrush _outline = new(Colors.Transparent);
    private ConPtySession? _session;
    private WindowShare? _share;
    private TaskCompletionSource? _rendered;
    private bool _started;
    private bool _finished;

    internal MainWindow(ShellProfile profile, string directory)
    {
        InitializeComponent();
        _profile = profile;
        _directory = directory;
        ProfileLabel.Text = profile.Label;
        Title = $"{profile.Label}  —  SaruTerm";
        ActivityFrame.BorderBrush = _outline;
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
            case "resize": _session?.Resize(Size("cols"), Size("rows")); break;
            case "input":
                if (_finished && Text() == "\r") Close();
                else _session?.Write(Text());
                break;
            case "title":
                var title = Text();
                ShellTitle.Text = title.Length > 140 ? title[..140] : title;
                break;
            case "new": LaunchWindow(_profile); break;
            case "help": OpenHelp(HelpButton, new RoutedEventArgs()); break;
            case "unshare": SetSharing(ShareMode.Off); break;
            case "copy":
                try { Clipboard.SetText(Text()); }
                catch (System.Runtime.InteropServices.COMException) { System.Media.SystemSounds.Beep.Play(); }
                break;
            case "paste": Dispatcher.InvokeAsync(Paste); break;
        }
    }

    private void StartShell(int columns, int rows)
    {
        try
        {
            _session = ConPtySession.Start(_profile.Executable, _profile.Arguments, _directory, columns, rows,
                QueueOutput, code =>
                {
                    QueueOutput($"\r\n\x1b[90m[プロセスはコード {code} で終了しました。Enter で閉じます]\x1b[0m\r\n");
                    _output.Writer.TryComplete();
                });
            SharingButton.IsEnabled = true;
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
            SetSharing(ShareMode.Off);
            SharingButton.IsEnabled = false;
            ShellTitle.Text = "終了しました";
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
            Post(new { type = "paste", text });
        }
        catch (System.Runtime.InteropServices.COMException) { System.Media.SystemSounds.Beep.Play(); }
    }

    private void Fail(string message)
    {
        if (_closing.IsCancellationRequested) return;
        _closing.Cancel();
        SetSharing(ShareMode.Off);
        SharingButton.IsEnabled = FindButton.IsEnabled = false;
        _session?.Dispose();
        Browser.Visibility = Visibility.Collapsed;
        ErrorMessage.Text = message;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closing.Cancel();
        _share?.Dispose();
        _pulseTimer.Stop();
        _session?.Dispose();
        Browser.Dispose();
    }

    private void OpenProfiles(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        foreach (var profile in ShellProfile.All.Where(p => File.Exists(p.Executable)))
        {
            var item = new MenuItem { Header = profile.Label, IsChecked = profile == _profile };
            item.Click += (_, _) => LaunchWindow(profile);
            menu.Items.Add(item);
        }
        ShowMenu((Button)sender, menu);
    }

    private void OpenHelp(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        var update = new MenuItem { Header = "更新を確認…" };
        var about = new MenuItem { Header = "使い方・Codex との接続・バージョン情報" };
        void ShowHelp(bool check)
        {
            var dialog = new HelpWindow(_profile, _directory, check) { Owner = this };
            if (dialog.ShowDialog() == true) Close();
            else Browser.Focus();
        }
        update.Click += (_, _) => ShowHelp(true);
        about.Click += (_, _) => ShowHelp(false);
        menu.Items.Add(update);
        menu.Items.Add(about);
        ShowMenu((Button)sender, menu);
    }

    private void OpenSharing(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        void Option(ShareMode mode, string label)
        {
            var item = new MenuItem { Header = label, IsChecked = (_share?.Mode ?? ShareMode.Off) == mode };
            item.Click += (_, _) => SetSharing(mode);
            menu.Items.Add(item);
        }
        Option(ShareMode.Off, "オフ");
        Option(ShareMode.Read, "読み取りのみ");
        Option(ShareMode.Control, "読み書き（コマンド実行を許可）");
        menu.Items.Add(new MenuItem
        {
            Header = "同じ Windows ユーザーのアプリに\nこの端末の画面と履歴を共有します。" +
                     (_share == null ? "" : $"\nID  {_share.ShortId} …"),
            IsEnabled = false, FontSize = 12
        });
        ShowMenu((Button)sender, menu);
    }

    private void ShowMenu(Button button, ContextMenu menu)
    {
        button.ContextMenu = menu;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.VerticalOffset = 3;
        menu.Closed += (_, _) => Browser.Focus();
        // Give the programmatically created menu access to the window's styles.
        menu.Resources = Resources;
        menu.IsOpen = true;
    }

    internal string? SharedId => _share?.Id;

    internal void SetSharing(ShareMode mode)
    {
        if (mode == ShareMode.Off)
        {
            _share?.Dispose();
            _share = null;
            ShareDot.Fill = Brushes.DarkGray;
            ShareLabel.Text = "MCP オフ";
        }
        else if (!_finished && !_closing.IsCancellationRequested && _session != null)
        {
            ShareDot.Fill = mode == ShareMode.Read ? Brushes.LightSkyBlue : Brushes.MediumAquamarine;
            ShareLabel.Text = mode == ShareMode.Read ? "MCP 読み取り" : "MCP 操作可";
            if (_share != null) _share.Mode = mode;
            else
            {
                _share = new WindowShare(mode, _profile.Label, ReadScreenAsync, _session.Write, Pulse, error =>
                {
                    SetSharing(ShareMode.Off);
                    MessageBox.Show(this, error.Message, "MCP 共有を停止しました", MessageBoxButton.OK, MessageBoxImage.Error);
                });
                _ = _share.ListenAsync();
            }
        }
        SharingButton.ToolTip = _share == null ? "このウィンドウのMCP共有を設定" :
            $"共有中  {_share.ShortId} …  (Ctrl+Shift+M で停止)";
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
        var process = new ProcessStartInfo(Environment.ProcessPath!) { WorkingDirectory = _directory };
        process.ArgumentList.Add("-p");
        process.ArgumentList.Add(profile.Key);
        process.ArgumentList.Add("-d");
        process.ArgumentList.Add(_directory);
        try { Process.Start(process)?.Dispose(); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "SaruTerm", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        bool full = WindowState == WindowState.Maximized;
        MaxButton.Content = full ? "\uE923" : "\uE922";
        Frame.Margin = new Thickness(full ? SystemParameters.WindowResizeBorderThickness.Left : 0);
    }

    private void Find(object sender, RoutedEventArgs e) { Browser.Focus(); Post(new { type = "find" }); }
    private void NewWindow(object sender, RoutedEventArgs e) => LaunchWindow(_profile);
    private void Minimize(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void Maximize(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
}
