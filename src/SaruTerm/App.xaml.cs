using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;

namespace SaruTerm;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            var (profile, directory) = ShellProfile.Parse(e.Args);
            new MainWindow(profile, directory).Show();
        }
        catch (ArgumentException error)
        {
            MessageBox.Show(error.Message, "SaruTerm", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(1);
        }
    }
}

internal sealed record UserSettings(string? DefaultProfile = null, string? WslDistribution = null, bool TmuxLogging = true)
{
    public static UserSettings Load()
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SaruTerm", "settings.json");
        if (!File.Exists(path)) return new();
        try
        {
            var settings = JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(path), JsonSerializerOptions.Web);
            if (settings?.WslDistribution is string name &&
                (string.IsNullOrWhiteSpace(name) || name.StartsWith('-') ||
                 name.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '"' or '\\' or '/')))
                throw new JsonException("WSL のディストリビューション名が不正です。");
            return settings ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            MessageBox.Show($"設定を読み込めないため、初期設定で起動します。\n{path}\n{ex.Message}",
                "SaruTerm", MessageBoxButton.OK, MessageBoxImage.Warning);
            return new();
        }
    }
}

internal sealed record ShellProfile(string Key, string Label, string Executable, string Arguments)
{
    private static readonly UserSettings Settings = UserSettings.Load();
    public bool MonitorTmux => Key == "wsl" && Settings.TmuxLogging;
    public string? Distribution => Settings.WslDistribution;
    private static readonly string SystemDir = Environment.SystemDirectory;
    private static readonly string PowerShell7 = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"PowerShell\7\pwsh.exe");
    private static readonly string StorePowerShell = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps\pwsh.exe");

    public static readonly ShellProfile[] All =
    [
        new("pwsh", "PowerShell 7", File.Exists(PowerShell7) ? PowerShell7 : StorePowerShell, "-NoLogo"),
        new("powershell", "Windows PowerShell", Path.Combine(SystemDir, @"WindowsPowerShell\v1.0\powershell.exe"), "-NoLogo"),
        new("cmd", "コマンド プロンプト", Path.Combine(SystemDir, "cmd.exe"), ""),
        new("wsl", Settings.WslDistribution ?? "WSL", Path.Combine(SystemDir, "wsl.exe"),
            // wsl.exe treats extra quotes in this raw command line as part of the name.
            Settings.WslDistribution is string name ? $"--distribution {name}" : "")
    ];

    // The host process always needs a Windows working directory. Only a user
    // supplied -d should override WSL's Linux home, including in child windows.
    public static string DefaultDirectory { get; } = ResolveDefaultDirectory();

    private static string ResolveDefaultDirectory()
    {
        string directory = Environment.CurrentDirectory;
        if (Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory).Equals(directory, StringComparison.OrdinalIgnoreCase)
            || SystemDir.Equals(directory, StringComparison.OrdinalIgnoreCase))
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return directory;
    }

    public string ShellArguments(string? directory) =>
        Key == "wsl" && directory == null ? (Arguments + " --cd ~").TrimStart() : Arguments;

    public ProcessStartInfo NewWindowStartInfo(string? directory)
    {
        var process = new ProcessStartInfo(Environment.ProcessPath!) { WorkingDirectory = directory ?? DefaultDirectory };
        process.ArgumentList.Add("-p");
        process.ArgumentList.Add(Key);
        if (directory != null)
        {
            process.ArgumentList.Add("-d");
            process.ArgumentList.Add(directory);
        }
        return process;
    }

    public static (ShellProfile, string?) Parse(string[] args)
    {
        var profile = All.FirstOrDefault(p => p.Key == Settings.DefaultProfile && File.Exists(p.Executable))
                      ?? All.First(p => File.Exists(p.Executable));
        string? directory = null;
        for (int i = 0; i < args.Length; i += 2)
        {
            if (i + 1 >= args.Length || args[i] is not ("-p" or "-d"))
                throw new ArgumentException("SaruTerm.exe [-p powershell|pwsh|cmd|wsl] [-d フォルダー]");
            string value = args[i + 1];
            if (args[i] == "-d")
            {
                if (!Directory.Exists(value)) throw new ArgumentException($"フォルダーが見つかりません。\n{value}");
                directory = Path.GetFullPath(value);
            }
            else
            {
                profile = All.FirstOrDefault(p => p.Key == value && File.Exists(p.Executable))
                    ?? throw new ArgumentException($"利用できないシェルです。\n{value}");
            }
        }
        return (profile, directory);
    }
}
