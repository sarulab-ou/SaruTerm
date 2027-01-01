#requires -Version 7.0
param([string]$OutputRoot = 'artifacts/release')
$ErrorActionPreference = 'Stop'
$env:PYTHONUTF8 = '1'
$env:PYTHONIOENCODING = 'utf-8'
$env:CI = 'true'
$root = Split-Path -Parent $PSScriptRoot

function Invoke-SaruPublish([string]$project, [string]$destination, [string[]]$properties) {
    & dotnet publish $project -c Release -r win-x64 --self-contained true -o $destination --nologo '-p:DebugType=None' '-p:DebugSymbols=false' @properties
    if ($LASTEXITCODE -ne 0) { throw "Publishing failed: $project" }
}

Push-Location -LiteralPath $root
try {
    & "$PSScriptRoot/Restore-Xterm.ps1"
    [xml]$project = Get-Content -Raw -LiteralPath 'src/SaruTerm/SaruTerm.csproj'
    $version = $project.Project.PropertyGroup.Version
    $output = [IO.Path]::GetFullPath($OutputRoot, $root)
    $payload = Join-Path $output "SaruTerm-$version-win-x64"
    $bridge = Join-Path $root "artifacts/mcp-$version"
    Invoke-SaruPublish 'src/SaruTerm/SaruTerm.csproj' $payload @('-p:PublishDocumentationFiles=false')
    Invoke-SaruPublish 'src/SaruTerm.Mcp/SaruTerm.Mcp.csproj' $bridge @(
        "-p:Version=$version", '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:EnableCompressionInSingleFile=true'
    )
    Copy-Item -LiteralPath (Join-Path $bridge 'SaruTerm.Mcp.exe') -Destination $payload -Force
    Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination $payload -Force
    $docs = New-Item -ItemType Directory -Path (Join-Path $payload 'docs') -Force
    foreach ($name in 'development.md', 'tmux-log-format.md', 'sarujl-tmux-prompt.md') {
        Copy-Item -LiteralPath (Join-Path $root "docs/$name") -Destination $docs.FullName -Force
    }
    $samples = New-Item -ItemType Directory -Path (Join-Path $docs.FullName 'samples') -Force
    Copy-Item -LiteralPath (Join-Path $root 'docs/samples/tmux.jsonl') -Destination $samples.FullName -Force
    $folders = (Get-Content -Raw -LiteralPath 'src/SaruTerm/obj/project.assets.json' | ConvertFrom-Json -AsHashtable).packageFolders.Keys
    $runtime = Get-Content -Raw -LiteralPath (Join-Path $payload 'SaruTerm.runtimeconfig.json') | ConvertFrom-Json
    foreach ($framework in $runtime.runtimeOptions.includedFrameworks) {
        $relative = "$($framework.name.ToLowerInvariant()).runtime.win-x64/$($framework.version)"
        $package = $folders | ForEach-Object { Join-Path $_ $relative } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
        if (!$package) { throw "Runtime package not found: $relative" }
        foreach ($notice in Get-ChildItem -LiteralPath $package -File | Where-Object Name -in @('LICENSE','LICENSE.TXT','THIRD-PARTY-NOTICES.TXT')) {
            Copy-Item -LiteralPath $notice.FullName -Destination (Join-Path $payload "$($framework.name)-$($notice.BaseName).txt") -Force
        }
    }
    foreach ($required in @('SaruTerm.exe', 'SaruTerm.dll', 'SaruTerm.Mcp.exe', 'Web/index.html', 'Web/vendor/xterm.js',
                           'WebView2-LICENSE.txt', 'WebView2-NOTICE.txt', 'WebView2Loader.dll')) {
        if (!(Test-Path -LiteralPath (Join-Path $payload $required))) { throw "Missing file: $required" }
    }
    Write-Host "Published $payload"
} finally { Pop-Location }
