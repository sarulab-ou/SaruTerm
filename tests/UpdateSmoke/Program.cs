using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using SaruTerm;
using SaruTerm.Updates;

// Copies of this apphost stand in for a running MCP bridge and the old and new GUI.
if (args is ["--worker"])
{
    await Task.Delay(1200);
    return;
}
if (args is ["--mcp"])
{
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    while (!File.Exists(Path.Combine(Environment.CurrentDirectory, "stop"))) await Task.Delay(50, stop.Token);
    return;
}
if (args is ["-p", ..])
{
    File.WriteAllText("restart.tmp", JsonSerializer.Serialize(new { args, Environment.ProcessId }));
    File.Move("restart.tmp", "restart.json");
    return;
}

string root = Directory.CreateTempSubdirectory("SaruTerm 更新 it's & [test] ").FullName;
try
{
    await Smoke.CheckDownload(root);
    Smoke.CheckZip(root);
    await Smoke.Apply(root, "success", "wsl", null);
    await Smoke.Apply(root, "locked", "cmd", Path.GetPathRoot(root));
    await Smoke.Apply(root, "tampered", "wsl", root);
    if (args is [string package])
    {
        string copy = Path.Combine(root, "published.zip");
        File.Copy(package, copy);
        Smoke.VerifyPublished(copy);
    }
    if (args is ["--restart", string release])
    {
        string copy = Path.Combine(root, "published.zip");
        File.Copy(release, copy);
        await Smoke.RestartPublishedAsync(root, copy);
    }
    Console.WriteLine("Update smoke passed.");
}
finally
{
    Directory.Delete(root, recursive: true);
}

internal static class Smoke
{
    private static readonly Version Version = new(0, 10, 0);
    private const string Package = "SaruTerm-0.10.0-Update-x64.zip";
    private const string Checksums = "SaruTerm-0.10.0-Update-SHA256SUMS.txt";
    private const string Release = "https://github.com/sarulab-ou/SaruTerm/releases/download/v0.10.0/";
    private static readonly byte[] Payload = "synthetic download"u8.ToArray();
    private static readonly string Hash = Convert.ToHexString(SHA256.HashData(Payload));

    internal static void VerifyPublished(string copy)
    {
        var verified = UpdatePackage.Prepare(copy, GitHubUpdater.CurrentVersion);
        Console.WriteLine($"Verified v{verified.Manifest.Version} published ZIP ({verified.Manifest.Files.Length} files).");
    }

    // Opt-in only. Apply a locally built release in isolation and verify that
    // the helper actually starts its GUI without any installer interaction.
    internal static async Task RestartPublishedAsync(string root, string copy)
    {
        var update = UpdatePackage.Prepare(copy, GitHubUpdater.CurrentVersion);
        string target = Directory.CreateDirectory(Path.Combine(root, "portable")).FullName;
        string exe = Path.Combine(target, "SaruTerm.exe");
        File.Copy(Environment.ProcessPath!, exe);
        var (profile, directory) = ShellProfile.Parse([]);
        using var worker = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--worker")
            { UseShellExecute = false, CreateNoWindow = true })!;
        var start = UpdateLauncher.StartInfo(update, target, worker.Id, profile.Key, directory, showErrors: false);
        start.Environment["SARUTERM_LOG_ROOT"] = Path.Combine(root, "logs");
        using var helper = Process.Start(start)!;
        await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90));
        Check(helper.ExitCode == 0, "Release replacement failed.");
        Process? app = null;
        try
        {
            for (int i = 0; i < 120; i++)
            {
                if (app == null)
                {
                    foreach (var instance in Process.GetProcessesByName("SaruTerm"))
                    {
                        try
                        {
                            if (string.Equals(instance.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase))
                            {
                                app = instance;
                                break;
                            }
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                        instance.Dispose();
                    }
                }
                app?.Refresh();
                if (app?.MainWindowTitle.StartsWith($"SaruTerm - {profile.Label}", StringComparison.Ordinal) == true) break;
                await Task.Delay(100);
            }
            Check(app != null && app.MainWindowTitle.StartsWith($"SaruTerm - {profile.Label}", StringComparison.Ordinal),
                "The released GUI did not restart with the selected shell.");
            await Task.Delay(1500);
            Check(!app!.HasExited, "The restarted application exited unexpectedly.");
            Console.WriteLine($"Verified v{update.Manifest.Version} ZIP ({update.Manifest.Files.Length} files) and GUI restart: {app.MainWindowTitle}");
        }
        finally
        {
            if (app != null)
            {
                if (!app.HasExited) app.CloseMainWindow();
                await app.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                app.Dispose();
            }
        }
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static async Task<T> Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T expected) { return expected; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class Fixture(string fault = "") : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string url = request.RequestUri!.AbsoluteUri;
            var response = new HttpResponseMessage(fault == "404" ? HttpStatusCode.NotFound : HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = url switch
                {
                    "https://api.github.com/repos/sarulab-ou/SaruTerm/releases/latest" => new StringContent(JsonSerializer.Serialize(new
                    {
                        tag_name = "v0.10.0", draft = false, prerelease = fault == "preview",
                        assets = new object[]
                        {
                            new { name = Package, state = "uploaded", size = Payload.Length, digest = "sha256:" + Hash,
                                browser_download_url = fault == "foreign" ? "https://example.org/" + Package : Release + Package },
                            new { name = Checksums, state = "uploaded", browser_download_url = Release + Checksums }
                        }
                    })),
                    Release + Checksums => new StringContent(Hash + "  " + (fault == "name" ? "other.zip" : Package) + "\n"),
                    Release + Package => new ByteArrayContent(fault == "bad" ? new byte[Payload.Length] : Payload),
                    _ => throw new InvalidOperationException(url)
                }
            };
            return Task.FromResult(response);
        }
    }

    internal static async Task CheckDownload(string root)
    {
        using var github = new GitHubUpdater(new Fixture());
        var release = await github.CheckAsync(new Version(0, 9, 9), default) ?? throw new Exception("Missing release.");
        Check(release.Version == Version && await github.CheckAsync(Version, default) == null &&
            await github.CheckAsync(new Version(1, 0, 0), default) == null, "Version comparison");
        string verified = await github.DownloadAsync(release, root, null, default);
        Check(File.ReadAllBytes(verified).SequenceEqual(Payload), "Download");
        using var missing = new GitHubUpdater(new Fixture("404"));
        var http = await Reject<HttpRequestException>(() => missing.CheckAsync(Version, default));
        Check(http.StatusCode == HttpStatusCode.NotFound, "404 status");
        foreach (string failure in new[] { "preview", "foreign" })
        {
            using var rejected = new GitHubUpdater(new Fixture(failure));
            await Reject<InvalidDataException>(() => rejected.CheckAsync(new Version(0, 1, 0), default));
        }
        string failures = Directory.CreateDirectory(Path.Combine(root, "failed")).FullName;
        foreach (string failure in new[] { "name", "bad" })
        {
            using var rejected = new GitHubUpdater(new Fixture(failure));
            await Reject<InvalidDataException>(() => rejected.DownloadAsync(release, failures, null, default));
        }
        await Reject<InvalidDataException>(() => github.DownloadAsync(release with { Digest = "sha256:bad" }, failures, null, default));
        await Reject<InvalidDataException>(() => github.DownloadAsync(release with { Size = 1 }, failures, null, default));
        await Reject<OperationCanceledException>(() => github.DownloadAsync(release, failures, null, new CancellationToken(true)));
        Check(!Directory.EnumerateFileSystemEntries(failures).Any(), "Incomplete download retained");
        Console.WriteLine("Verified release selection, URL checks, status, size, SHA-256, cancellation and cleanup.");
    }

    private static string Zip(string root, string path = "Web/index.html", bool badHash = false)
    {
        string zip = Path.Combine(root, Guid.NewGuid().ToString("N") + ".zip");
        using var archive = ZipFile.Open(zip, ZipArchiveMode.Create);
        var files = new List<UpdateFile>();
        foreach (string name in new[] { "SaruTerm.exe", path, "SaruTerm.Mcp.exe", "SaruTerm.dll" })
        {
            byte[] data = name.EndsWith(".exe") ? File.ReadAllBytes(Environment.ProcessPath!) : "new"u8.ToArray();
            using var output = archive.CreateEntry(name).Open();
            output.Write(data);
            files.Add(new UpdateFile(name, badHash ? "bad" : Convert.ToHexString(SHA256.HashData(data))));
        }
        using var manifest = archive.CreateEntry(UpdatePackage.ManifestName).Open();
        JsonSerializer.Serialize(manifest, new UpdateManifest("SaruTerm", Version.ToString(), files.ToArray()));
        return zip;
    }

    internal static void CheckZip(string root)
    {
        static void BadZip(string path, Version expected)
        {
            try { UpdatePackage.Prepare(path, expected); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException($"Unexpectedly accepted {path}");
        }
        foreach (string path in new[] { "../x", "Web\\x", "C:/x", "/x", "NUL.txt", "x:ads", "x./y",
            "Uninstall.exe", "SaruTerm.install.ini", "SARUTERM.DLL", "missing-index.html" })
            BadZip(Zip(root, path), Version);
        BadZip(Zip(root, badHash: true), Version);
        BadZip(Zip(root), new Version(9, 0, 0));
        Check(!Directory.EnumerateDirectories(root, "apply-*").Any(), "Invalid stages retained");
        Console.WriteLine("Verified ZIP paths, required files, version, duplicate and checksum rejection.");
    }

    internal static async Task Apply(string root, string scenario, string profile, string? work)
    {
        bool success = scenario == "success";
        string zip = Zip(root);
        var update = UpdatePackage.Prepare(zip, Version);
        string target = Directory.CreateDirectory(Path.Combine(root, scenario)).FullName;
        string PathIn(string name) => Path.Combine(target, name);
        string exe = PathIn("SaruTerm.exe");
        string mcp = PathIn("SaruTerm.Mcp.exe");
        foreach (string file in Directory.EnumerateFiles(AppContext.BaseDirectory, "UpdateSmoke.*"))
            File.Copy(file, PathIn(Path.GetFileName(file)));
        File.Copy(Environment.ProcessPath!, exe);
        using (var output = File.Open(exe, FileMode.Append)) output.WriteByte(0);
        File.Copy(exe, mcp);
        File.WriteAllText(PathIn("SaruTerm.dll"), "old");
        File.WriteAllText(PathIn("user.txt"), "preserve");
        File.WriteAllText(PathIn("Uninstall.exe"), "preserve");
        if (scenario == "tampered") File.WriteAllText(Path.Combine(update.StageDirectory, "SaruTerm.dll"), "corrupt");
        using var locked = scenario == "locked" ? File.Open(PathIn("SaruTerm.dll"), FileMode.Open, FileAccess.Read, FileShare.None) : null;
        using var active = Process.Start(new ProcessStartInfo(mcp, "--mcp")
            { WorkingDirectory = target, UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            using var worker = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--worker")
                { UseShellExecute = false, CreateNoWindow = true })!;
            var start = UpdateLauncher.StartInfo(update, target, worker.Id, profile, work, showErrors: false);
            Check(start.CreateNoWindow && !start.UseShellExecute, "Visible helper");
            using var helper = Process.Start(start)!;
            await Task.Delay(200);
            Check(new FileInfo(exe).Length > new FileInfo(Environment.ProcessPath!).Length, "Changed a running GUI");
            await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25));
            locked?.Dispose();
            Check(!active.HasExited, "Running bridge exited unexpectedly");
            if (!success)
            {
                string result = File.ReadAllText(Path.Combine(update.JobDirectory, "result.json"));
                var failed = JsonElement.Parse(result);
                Check(failed.GetProperty("RollbackSucceeded").GetBoolean() &&
                    failed.GetProperty("ChangedFiles").GetInt32() == (scenario == "locked" ? 4 : 0), result);
            }
            Check((helper.ExitCode == 0) == success, $"Helper {scenario} exited {helper.ExitCode}");
            Check(File.ReadAllText(PathIn("SaruTerm.dll")) == (success ? "new" : "old"), "DLL replacement");
            Check(File.Exists(PathIn("Web/index.html")) == success, "New web asset");
            foreach (string binary in new[] { exe, mcp })
                Check(new FileInfo(binary).Length == new FileInfo(Environment.ProcessPath!).Length + (success ? 0 : 1), "Executable replacement");
            Check(File.ReadAllText(PathIn("user.txt")) == "preserve" && File.ReadAllText(PathIn("Uninstall.exe")) == "preserve" &&
                File.Exists(zip), "Unrelated file overwritten");
            for (int i = 0; i < 50 && !File.Exists(PathIn("restart.json")); i++) await Task.Delay(100);
            var restarted = JsonElement.Parse(File.ReadAllText(PathIn("restart.json")));
            string[] expected = work == null ? ["-p", "wsl"] : ["-p", profile, "-d", work];
            Check(restarted.GetProperty("args").Deserialize<string[]>()!.SequenceEqual(expected), "Restart arguments");
            try
            {
                using var process = Process.GetProcessById(restarted.GetProperty("ProcessId").GetInt32());
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (ArgumentException) { } // The restarted test process already exited.
            Console.WriteLine($"Verified hidden helper, active bridge, restart and {scenario} scenario.");
        }
        finally
        {
            File.WriteAllText(PathIn("stop"), "");
            await active.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
