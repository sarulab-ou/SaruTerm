#requires -Version 7.0
param([string]$OutputRoot = 'artifacts/release', [switch]$SkipPublish)
$ErrorActionPreference = 'Stop'
$env:PYTHONUTF8 = '1'
$env:PYTHONIOENCODING = 'utf-8'
$env:CI = 'true'
$root = Split-Path -Parent $PSScriptRoot
$compiler = Join-Path $root '.tools/nsis-root/usr/bin/makensis'
if (!(Test-Path -LiteralPath $compiler)) { throw 'Run scripts/Install-InstallerTools.ps1 first.' }
if (!$SkipPublish) { & "$PSScriptRoot/Publish.ps1" -OutputRoot $OutputRoot }

# Validate the publish tree and build both artifacts from exactly the same payload.
& "$PSScriptRoot/Build-UpdatePackage.ps1" -OutputRoot $OutputRoot -SkipPublish
[xml]$project = Get-Content -LiteralPath "$root/src/SaruTerm/SaruTerm.csproj" -Raw
$version = $project.Project.PropertyGroup.Version
$output = [IO.Path]::GetFullPath($OutputRoot, $root)
$payload = Join-Path $output "SaruTerm-$version-win-x64"
$name = "SaruTerm-$version-Setup-x64.exe"
$installer = Join-Path $output $name
$checksums = Join-Path $output "SaruTerm-$version-SHA256SUMS.txt"
$manifest = Join-Path $output 'uninstall-files.nsh'
$utf8 = [Text.UTF8Encoding]::new($false)

# List known files at build time. Never recursively remove the installation folder.
$lines = foreach ($item in Get-ChildItem -LiteralPath $payload -Force -Recurse |
        Sort-Object PSIsContainer, @{ Expression = { $_.FullName.Length }; Descending = $true }) {
    $relative = [IO.Path]::GetRelativePath($payload, $item.FullName)
    if ($relative.StartsWith('..\') -or [IO.Path]::IsPathRooted($relative)) { throw "Invalid path $relative" }
    $command = if ($item.PSIsContainer) { 'RMDir' } else { 'Delete' }
    $command + ' "$INSTDIR\' + $relative.Replace('$', '$$') + '"'
}
[IO.File]::WriteAllLines($manifest, [string[]]$lines, $utf8)

function ConvertTo-WslPath([string]$Path) {
    if ($Path -notmatch '^([A-Za-z]):\\(.*)$') { throw 'A drive path is required for WSL.' }
    return '/mnt/' + $Matches[1].ToLowerInvariant() + '/' + $Matches[2].Replace('\', '/')
}
function ConvertTo-BashArgument([string]$Value) {
    return "'" + $Value.Replace("'", "'\''") + "'"
}
$arguments = @(
    '-V3', '-WX', '-INPUTCHARSET', 'UTF8'
    "-DPRODUCT_VERSION=$version"
    "-DPAYLOAD_DIR=$(ConvertTo-WslPath $payload)"
    "-DOUTPUT_FILE=$(ConvertTo-WslPath $installer)"
    "-DUNINSTALL_MANIFEST=$(ConvertTo-WslPath $manifest)"
    'installer/SaruTerm.nsi'
) | ForEach-Object { ConvertTo-BashArgument $_ }
$workingDirectory = ConvertTo-BashArgument (ConvertTo-WslPath $root)
$command = "cd $workingDirectory && NSISDIR=$workingDirectory/.tools/nsis-root/usr/share/nsis .tools/nsis-root/usr/bin/makensis " + ($arguments -join ' ')
& wsl.exe bash -lc $command
if ($LASTEXITCODE -ne 0) { throw 'NSIS compilation failed.' }
$hash = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText($checksums, "$hash  $name" + [char]10, $utf8)
Write-Output "$installer  $hash"
