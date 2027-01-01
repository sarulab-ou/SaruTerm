using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using SaruTerm.Updates;

namespace SaruTerm;

public partial class HelpWindow : Window
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly ShellProfile _profile;
    private readonly string? _directory;
    private UpdateRelease? _release;

    internal HelpWindow(ShellProfile profile, string? directory, bool check)
    {
        InitializeComponent();
        _profile = profile;
        _directory = directory;
        VersionLabel.Text = $"v{GitHubUpdater.CurrentVersion}  ·  Windows x64";
        Closed += (_, _) => _cancel.Cancel();
        if (check)
        {
            Title = "SaruTerm の更新";
            Updates.Visibility = Visibility.Visible;
            Status.Text = "GitHub で最新の正式版を確認しています…";
            Loaded += CheckForUpdate;
        }
        else
        {
            Guide.Visibility = CopyButton.Visibility = Visibility.Visible;
            string mcp = Path.Combine(AppContext.BaseDirectory, "SaruTerm.Mcp.exe");
            Command.Text = $"codex mcp add saruterm -- '{mcp.Replace("'", "''")}'";
            if (!File.Exists(mcp))
            {
                CopyButton.IsEnabled = false;
                Command.Text = "SaruTerm.Mcp.exe が見つかりません。配布用フォルダーを確認してください。";
            }
        }
    }

    private void CopyRegistration(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(Command.Text);
            CopyButton.Content = "コピーしました";
        }
        catch (System.Runtime.InteropServices.COMException) { Command.SelectAll(); Command.Focus(); }
    }

    private async void CheckForUpdate(object sender, RoutedEventArgs e)
    {
        try
        {
            using var updater = new GitHubUpdater();
            _release = await updater.CheckAsync(GitHubUpdater.CurrentVersion, _cancel.Token);
            if (_cancel.IsCancellationRequested) return;
            Progress.Visibility = Visibility.Collapsed;
            if (_release == null)
            {
                Status.Text = "すでに最新のバージョンです。";
                return;
            }
            Status.Text = $"v{_release.Version} が利用できます（{_release.Size / 1048576.0:F1} MB）。\n" +
                "更新すると、このシェルと実行中の処理が終了します。必要な作業を保存してください。更新後は同じ種類のシェルで自動的に再起動します。";
            UpdateButton.Visibility = Visibility.Visible;
        }
        catch (Exception ex) { ShowFailure(ex); }
    }

    // Each top-level terminal runs in its own process. A second installation
    // in a different directory (e.g. a portable copy) does not own these files.
    private static void CheckOtherWindows()
    {
        foreach (var process in Process.GetProcessesByName("SaruTerm"))
        {
            using (process)
            {
                if (process.Id == Environment.ProcessId) continue;
                try
                {
                    if (!string.Equals(process.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                catch (InvalidOperationException) { continue; } // exited while enumerating
                catch (System.ComponentModel.Win32Exception) { /* may be elevated */ }
                throw new IOException("他の SaruTerm ウィンドウを閉じてから、もう一度お試しください。");
            }
        }
    }

    private async void Download(object sender, RoutedEventArgs e)
    {
        if (_release == null) return;
        string? package = null;
        PreparedUpdate? prepared = null;
        bool launched = false;
        try
        {
            CheckOtherWindows();
            UpdateButton.IsEnabled = false;
            Progress.IsIndeterminate = false;
            Progress.Value = 0;
            Progress.Visibility = Visibility.Visible;
            Status.Text = $"v{_release.Version} をダウンロードしています…";
            using var updater = new GitHubUpdater();
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SaruTerm", "Updates");
            var progress = new Progress<int>(value => Progress.Value = value);
            package = await updater.DownloadAsync(_release, root, progress, _cancel.Token);
            _cancel.Token.ThrowIfCancellationRequested();
            Status.Text = "更新用 ZIP の内容を確認しています…";
            Progress.IsIndeterminate = true;
            prepared = await Task.Run(() => UpdatePackage.Prepare(package, _release.Version));
            _cancel.Token.ThrowIfCancellationRequested();
            File.Delete(package);
            package = null;
            CheckOtherWindows();
            UpdateLauncher.Start(prepared, _profile.Key, _directory);
            launched = true;
            DialogResult = true;
        }
        catch (Exception ex) { ShowFailure(ex); }
        finally
        {
            if (!launched)
            {
                try
                {
                    if (package != null) File.Delete(package);
                    if (prepared != null) Directory.Delete(prepared.JobDirectory, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private void ShowFailure(Exception error)
    {
        if (_cancel.IsCancellationRequested) return;
        Progress.Visibility = Visibility.Collapsed;
        UpdateButton.IsEnabled = true;
        Status.Text = error switch
        {
            HttpRequestException { StatusCode: HttpStatusCode.NotFound } when _release == null =>
                "GitHub に公開された正式版が見つかりません。公開後にもう一度ご確認ください。",
            OperationCanceledException => "通信がタイムアウトしました。",
            _ => $"更新できませんでした。\n{error.Message}"
        };
    }
}
