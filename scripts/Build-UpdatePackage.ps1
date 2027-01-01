#requires -Version 7.0
param([string]$OutputRoot = 'artifacts/release', [switch]$SkipPublish)
$ErrorActionPreference = 'Stop'
$env:PYTHONUTF8 = '1'
$env:PYTHONIOENCODING = 'utf-8'
$env:CI = 'true'
$root = Split-Path -Parent $PSScriptRoot
if (!$SkipPublish) { & "$PSScriptRoot/Publish.ps1" -OutputRoot $OutputRoot }

[xml]$project = Get-Content -LiteralPath "$root/src/SaruTerm/SaruTerm.csproj" -Raw
$version = $project.Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid release version.' }
$output = [IO.Path]::GetFullPath($OutputRoot, $root)
$payload = Join-Path $output "SaruTerm-$version-win-x64"
$name = "SaruTerm-$version-Update-x64.zip"
$package = Join-Path $output $name
$checksums = Join-Path $output "SaruTerm-$version-Update-SHA256SUMS.txt"
foreach ($required in 'SaruTerm.exe', 'SaruTerm.dll', 'SaruTerm.Mcp.exe', 'Web/index.html', 'Web/vendor/xterm.js') {
    if (!(Test-Path -LiteralPath (Join-Path $payload $required) -PathType Leaf)) {
        throw "Missing $required. Run scripts/Publish.ps1 first."
    }
}

$items = Get-ChildItem -LiteralPath $payload -Force -Recurse | Sort-Object FullName
if ($items | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }) {
    throw 'The publish directory contains links.'
}

# Root-level executables make the same archive usable as a portable distribution.
$temporary = "$package.$([guid]::NewGuid().ToString('N')).tmp"
$utf8 = [Text.UTF8Encoding]::new($false)
$manifest = [ordered]@{ Product = 'SaruTerm'; Version = $version; Files = [Collections.Generic.List[object]]::new() }
$zip = [IO.Compression.ZipFile]::Open($temporary, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in $items) {
        if ($file.PSIsContainer) { continue }
        $relative = [IO.Path]::GetRelativePath($payload, $file.FullName).Replace('\', '/')
        if ($relative -in 'Uninstall.exe', 'SaruTerm.install.ini', 'update-manifest.json' -or
            $relative.StartsWith('../') -or [IO.Path]::IsPathRooted($relative)) {
            throw "Invalid package entry $relative"
        }
        $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $manifest.Files.Add([ordered]@{ Path = $relative; Sha256 = $hash })
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $relative,
            [IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
    $entry = $zip.CreateEntry('update-manifest.json')
    $writer = [IO.StreamWriter]::new($entry.Open(), $utf8)
    try { $writer.Write(($manifest | ConvertTo-Json -Depth 5)) } finally { $writer.Dispose() }
} finally {
    $zip.Dispose()
}
[IO.File]::Move($temporary, $package, $true)
$hash = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText($checksums, "$hash  $name" + [char]10, $utf8)
Write-Output "$package  $hash"
