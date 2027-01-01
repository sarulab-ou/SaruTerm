#requires -Version 7.0
param([string]$OutputRoot = 'artifacts/release')
$ErrorActionPreference = 'Stop'
$env:PYTHONUTF8 = '1'
$env:PYTHONIOENCODING = 'utf-8'
$env:CI = 'true'
$root = Split-Path -Parent $PSScriptRoot
[xml]$project = Get-Content -LiteralPath "$root/src/SaruTerm/SaruTerm.csproj" -Raw
$version = $project.Project.PropertyGroup.Version
$output = [IO.Path]::GetFullPath($OutputRoot, $root)
$base = Join-Path $output "SaruTerm-$version"
$installer = "$base-Setup-x64.exe"
$package = "$base-Update-x64.zip"
$testRoot = Join-Path $root "artifacts/installer-smoke/$([guid]::NewGuid().ToString('N'))"
$destination = Join-Path $testRoot '端末 インストール試験'

function Confirm-Asset([string]$Path, [string]$Checksums) {
    $hash = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
    if ([IO.File]::ReadAllText($Checksums).TrimEnd() -cne "$hash  $([IO.Path]::GetFileName($Path))") {
        throw "Checksum mismatch for $Path"
    }
}
function Invoke-Silent([string]$File, [string]$Arguments, [int]$ExpectedExit = 0) {
    $info = [Diagnostics.ProcessStartInfo]::new($File)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WindowStyle = 'Hidden'
    $info.Arguments = $Arguments
    $process = [Diagnostics.Process]::Start($info)
    try {
        if (!$process.WaitForExit(90000)) { throw "Timed out waiting for $File" }
        if ($process.ExitCode -ne $ExpectedExit) { throw "Exit $($process.ExitCode) from $File, expected $ExpectedExit." }
    } finally { $process.Dispose() }
}

Confirm-Asset $installer "$base-SHA256SUMS.txt"
Confirm-Asset $package "$base-Update-SHA256SUMS.txt"
New-Item -ItemType Directory -Path $destination | Out-Null
# NSIS takes the entire unquoted remainder of the command line for /D= and _?=.
$arguments = "/S /NoIntegration /D=$destination"
$sentinel = Join-Path $destination 'keep.txt'
[IO.File]::WriteAllText($sentinel, 'unrelated')
Invoke-Silent $installer $arguments 2
if ([IO.File]::ReadAllText($sentinel) -ne 'unrelated' -or @(Get-ChildItem -LiteralPath $destination -Force).Count -ne 1) {
    throw 'Setup changed an unrelated, nonempty directory.'
}
Remove-Item -LiteralPath $sentinel
Invoke-Silent $installer $arguments
Write-Output 'PASS checksums, unrelated-directory protection and isolated installation'

$zip = [IO.Compression.ZipFile]::OpenRead($package)
try {
    $reader = [IO.StreamReader]::new($zip.GetEntry('update-manifest.json').Open())
    try { $manifest = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
    if ($manifest.Product -cne 'SaruTerm' -or $manifest.Version -cne $version -or
        $zip.Entries.Count -ne $manifest.Files.Count + 1) { throw 'Invalid update manifest.' }
    foreach ($required in 'SaruTerm.exe', 'SaruTerm.Mcp.exe', 'SaruTerm.dll', 'Web/index.html', 'Web/vendor/xterm.js') {
        if (!$zip.GetEntry($required)) { throw "Missing $required" }
    }
    foreach ($file in $manifest.Files) {
        $stream = $zip.GetEntry($file.Path).Open()
        try { $hash = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash } finally { $stream.Dispose() }
        $path = Join-Path $destination $file.Path
        if ($hash -ne $file.Sha256 -or (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $hash) {
            throw "Payload mismatch for $($file.Path)"
        }
    }
} finally { $zip.Dispose() }
Write-Output "PASS $($manifest.Files.Count) installed files match the ZIP and manifest"

$uninstaller = Join-Path $testRoot 'smoke-uninstall.exe'
Copy-Item -LiteralPath (Join-Path $destination 'Uninstall.exe') -Destination $uninstaller
foreach ($exe in 'SaruTerm.exe', 'SaruTerm.Mcp.exe') {
    $lock = [IO.File]::Open((Join-Path $destination $exe), 'Open', 'Read', 'None')
    try {
        Invoke-Silent $installer $arguments 2
        Invoke-Silent $uninstaller "/S _?=$destination" 2
    } finally { $lock.Dispose() }
}
Write-Output 'PASS locked terminal and MCP executable protections'

[IO.File]::WriteAllText($sentinel, 'user')
Invoke-Silent $installer $arguments
Invoke-Silent $uninstaller "/S _?=$destination"
if ([IO.File]::ReadAllText($sentinel) -ne 'user' -or @(Get-ChildItem -LiteralPath $destination -Force).Count -ne 1) {
    throw "Uninstall changed user files or left application files in $destination"
}
Remove-Item -LiteralPath $sentinel, $uninstaller
[IO.Directory]::Delete($destination)
[IO.Directory]::Delete($testRoot)
Write-Output 'PASS reinstall, uninstall and preservation of user files'
