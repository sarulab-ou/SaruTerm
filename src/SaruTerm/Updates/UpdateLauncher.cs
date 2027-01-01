using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SaruTerm.Updates;

internal static class UpdateLauncher
{
    internal static void Start(PreparedUpdate update, string profile, string? directory)
    {
        var info = StartInfo(update, AppContext.BaseDirectory, Environment.ProcessId, profile, directory);
        using var process = Process.Start(info) ?? throw new IOException("更新用プロセスを起動できませんでした。");
    }

    internal static ProcessStartInfo StartInfo(PreparedUpdate update, string installation, int processId,
        string profile, string? directory, bool showErrors = true)
    {
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installation));
        if (!Path.IsPathFullyQualified(installation) || Path.GetDirectoryName(target) is not string parent ||
            !File.Exists(Path.Combine(target, "SaruTerm.exe")))
            throw new ArgumentException("SaruTermの更新先を確認できません。");
        if (profile is not ("pwsh" or "powershell" or "cmd" or "wsl"))
            throw new ArgumentException("再起動時のシェルが無効です。");

        // Leave an implicit WSL directory unset so the distribution selects its home.
        string arguments = $"-p {profile}";
        if (profile != "wsl") directory ??= ShellProfile.DefaultDirectory;
        if (directory != null)
        {
            if (!Directory.Exists(directory)) throw new ArgumentException("再起動時の作業フォルダーが無効です。");
            // Escape trailing backslashes before the closing quote, including a drive root.
            directory = Path.GetFullPath(directory);
            string trailing = new('\\', directory.Length - directory.TrimEnd('\\').Length);
            arguments += $" -d \"{directory}{trailing}\"";
        }
        string transaction = Path.Combine(parent, ".SaruTerm-update-" + Guid.NewGuid().ToString("N"));
        byte[] request = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Target = target, Stage = update.StageDirectory, Transaction = transaction,
            ProcessId = processId, Arguments = arguments, ShowErrors = showErrors, update.Manifest
        });
        string path = Path.Combine(update.JobDirectory, "request.json");
        File.WriteAllBytes(path, request);

        // Only the script embedded in the currently running application is executed.
        using var resource = typeof(UpdateLauncher).Assembly.GetManifestResourceStream("SaruTerm.Updates.ApplyUpdate.ps1")
            ?? throw new InvalidOperationException("更新用のスクリプトが見つかりません。");
        using var reader = new StreamReader(resource);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Environment.SystemDirectory
        };
        start.Environment["SARUTERM_UPDATE_REQUEST"] = path;
        start.Environment["SARUTERM_UPDATE_DIGEST"] = Convert.ToHexString(SHA256.HashData(request));
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(reader.ReadToEnd())));
        Directory.CreateDirectory(transaction);
        return start;
    }
}
