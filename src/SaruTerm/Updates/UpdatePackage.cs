using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SaruTerm.Updates;

internal sealed record UpdateFile(string Path, string Sha256);
internal sealed record UpdateManifest(string Product, string Version, UpdateFile[] Files);
internal sealed record PreparedUpdate(string JobDirectory, string StageDirectory, UpdateManifest Manifest);

internal static class UpdatePackage
{
    internal const string ManifestName = "update-manifest.json";
    private const long MaximumExpandedSize = 1024L * 1024 * 1024;
    private static readonly string[] Required = ["SaruTerm.exe", "SaruTerm.dll", "SaruTerm.Mcp.exe", "Web/index.html"];
    private static readonly string[] Reserved = ["Uninstall.exe", "SaruTerm.install.ini", ManifestName];

    internal static PreparedUpdate Prepare(string package, Version expectedVersion)
    {
        string job = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(package))!, "apply-" + Guid.NewGuid().ToString("N"));
        string stage = Path.Combine(job, "staged");
        Directory.CreateDirectory(stage);
        try
        {
            using var zip = ZipFile.OpenRead(package);
            if (zip.Entries.Count > 2000 || zip.Entries.Any(e => e.Length > MaximumExpandedSize) ||
                zip.Entries.Sum(e => e.Length) > MaximumExpandedSize)
                throw new InvalidDataException("更新ZIPが大きすぎます。");
            var entry = zip.GetEntry(ManifestName) ?? throw new InvalidDataException("更新ファイル一覧がありません。");
            if (entry.Length > 1024 * 1024) throw new InvalidDataException("更新ファイル一覧が大きすぎます。");
            UpdateManifest manifest;
            using (var stream = entry.Open())
                manifest = JsonSerializer.Deserialize<UpdateManifest>(stream, new JsonSerializerOptions { AllowDuplicateProperties = false })
                    ?? throw new InvalidDataException("更新ファイル一覧が不正です。");
            if (manifest.Product != "SaruTerm" || manifest.Version != expectedVersion.ToString() || manifest.Files is not { Length: > 0 })
                throw new InvalidDataException("SaruTermの更新パッケージまたはバージョンが一致しません。");
            if (zip.Entries.Count != manifest.Files.Length + 1)
                throw new InvalidDataException("ZIPのファイル数が一覧と一致しません。");

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var buffer = new byte[81920];
            foreach (var file in manifest.Files)
            {
                if (file == null || Reserved.Contains(file.Path, StringComparer.OrdinalIgnoreCase) || !seen.Add(file.Path))
                    throw new InvalidDataException("更新ファイル一覧に予約名または重複があります。");
                string target = SafePath(stage, file.Path);
                var payload = zip.GetEntry(file.Path) ?? throw new InvalidDataException("更新ファイルが不足しています。");
                if ((payload.ExternalAttributes & 0x400) != 0 || ((payload.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                    throw new InvalidDataException("リンクを含むZIPは更新に利用できません。");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var input = payload.Open();
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                int count;
                while ((count = input.Read(buffer)) != 0)
                {
                    if (output.Position + count > payload.Length)
                        throw new InvalidDataException("展開サイズが一致しません。");
                    output.Write(buffer, 0, count);
                    hash.AppendData(buffer, 0, count);
                }
                if (output.Position != payload.Length ||
                    !Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("展開した更新ファイルのSHA-256が一致しません。");
            }
            if (!Required.All(seen.Contains)) throw new InvalidDataException("更新ZIPに必要なファイルがありません。");
            return new(job, stage, manifest);
        }
        catch
        {
            // This fresh directory contains only files created by this preparation.
            Directory.Delete(job, recursive: true);
            throw;
        }
    }

    private static string SafePath(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) ||
            relative.Split('/').Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                Regex.IsMatch(part, @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³]) *(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
            throw new InvalidDataException("更新ファイルのパスが不正です。");
        string full = Path.GetFullPath(Path.Combine(root, relative));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新先の外側を参照しています。");
        return full;
    }
}
