using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SaruTerm.Updates;

internal sealed record UpdateRelease(Version Version, string PackageName, Uri PackageUrl, long Size,
    Uri ChecksumsUrl, string? Digest);

internal sealed class GitHubUpdater : IDisposable
{
    internal const string Repository = "sarulab-ou/SaruTerm";
    private const long MaximumPackageSize = 256L * 1024 * 1024;
    private readonly HttpClient _client;

    internal static Version CurrentVersion => new(typeof(GitHubUpdater).Assembly.GetName().Version!.ToString(3));

    internal GitHubUpdater(HttpMessageHandler? handler = null)
    {
        _client = handler is null ? new HttpClient() : new HttpClient(handler);
        _client.Timeout = TimeSpan.FromMinutes(5);
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("SaruTerm-Updater/" + CurrentVersion);
        _client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
    }

    internal async Task<UpdateRelease?> CheckAsync(Version current, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var metadata = await ReadLimitedAsync(new Uri($"https://api.github.com/repos/{Repository}/releases/latest"),
            1024 * 1024, timeout.Token);
        using var json = JsonDocument.Parse(metadata);
        var release = json.RootElement;
        string tag = release.GetProperty("tag_name").GetString() ?? "";
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean() ||
            !tag.StartsWith('v') || !Version.TryParse(tag.AsSpan(1), out var version) ||
            version.Build < 0 || version.Revision >= 0 || tag != "v" + version)
            throw new InvalidDataException("正式版のリリース情報を確認できません。");
        if (version <= current) return null;

        string packageName = $"SaruTerm-{version}-Update-x64.zip";
        string checksumsName = $"SaruTerm-{version}-Update-SHA256SUMS.txt";
        Uri Asset(string name, out JsonElement asset)
        {
            var assets = release.GetProperty("assets").EnumerateArray().Where(a =>
                a.GetProperty("name").GetString() == name && a.GetProperty("state").GetString() == "uploaded").ToArray();
            if (assets.Length != 1) throw new InvalidDataException("更新用の配布ファイルが揃っていません。");
            asset = assets[0];
            string expected = $"https://github.com/{Repository}/releases/download/{tag}/{name}";
            if (asset.GetProperty("browser_download_url").GetString() != expected)
                throw new InvalidDataException("配布元のURLが一致しません。");
            return new(expected);
        }
        Uri packageUrl = Asset(packageName, out var package);
        Uri checksumsUrl = Asset(checksumsName, out _);
        long size = package.GetProperty("size").GetInt64();
        if (size <= 0 || size > MaximumPackageSize)
            throw new InvalidDataException("更新ファイルのサイズが不正です。");
        string? digest = package.TryGetProperty("digest", out var hash) ? hash.GetString() : null;
        return new(version, packageName, packageUrl, size, checksumsUrl, digest);
    }

    internal async Task<string> DownloadAsync(UpdateRelease release, string root, IProgress<int>? progress,
        CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        token = timeout.Token;
        var checksums = await ReadLimitedAsync(release.ChecksumsUrl, 16384, token);
        string manifest = Encoding.UTF8.GetString(checksums).Trim();
        var match = Regex.Match(manifest, @"\A([a-fA-F0-9]{64})  " + Regex.Escape(release.PackageName) + @"\z");
        if (!match.Success) throw new InvalidDataException("チェックサム一覧の形式が不正です。");
        string expected = match.Groups[1].Value;
        if (release.Digest != null && !release.Digest.Equals("sha256:" + expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("GitHubのチェックサムと配布ファイルの一覧が一致しません。");

        string folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
        string destination = Path.Combine(folder, release.PackageName);
        string partial = destination + ".download";
        Directory.CreateDirectory(folder);
        try
        {
            using var response = await _client.GetAsync(release.PackageUrl, HttpCompletionOption.ResponseHeadersRead, token);
            CheckResponse(response);
            if (response.Content.Headers.ContentLength is long length && length != release.Size)
                throw new InvalidDataException("ダウンロードサイズが一致しません。");
            await using var input = await response.Content.ReadAsStreamAsync(token);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                byte[] buffer = new byte[81920];
                long total = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, token)) != 0)
                {
                    total += count;
                    if (total > release.Size || total > MaximumPackageSize)
                        throw new InvalidDataException("ダウンロードサイズが上限を超えました。");
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                    hash.AppendData(buffer, 0, count);
                    progress?.Report((int)(total * 100 / release.Size));
                }
                if (total != release.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("更新ファイルのSHA-256が一致しません。更新を中止しました。");
            }
            token.ThrowIfCancellationRequested();
            File.Move(partial, destination);
            return destination;
        }
        catch
        {
            File.Delete(partial);
            Directory.Delete(folder);
            throw;
        }
    }

    private static void CheckResponse(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("HTTPSで配布ファイルを取得できませんでした。");
    }

    private async Task<byte[]> ReadLimitedAsync(Uri uri, int limit, CancellationToken token)
    {
        using var response = await _client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
        CheckResponse(response);
        await using var input = await response.Content.ReadAsStreamAsync(token);
        using var output = new MemoryStream();
        byte[] buffer = new byte[8192];
        int count;
        while ((count = await input.ReadAsync(buffer, token)) != 0)
        {
            if (output.Length + count > limit) throw new InvalidDataException("リリース情報が大きすぎます。");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    public void Dispose() => _client.Dispose();
}
