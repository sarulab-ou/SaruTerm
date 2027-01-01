#requires -Version 7.0
param([string]$DefaultWsl, [string]$UpdateZip, [string]$TmuxWsl)
$ErrorActionPreference = 'Stop'
$env:PYTHONUTF8 = '1'
$env:PYTHONIOENCODING = 'utf-8'
$env:CI = 'true'
$root = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $root
try {
    & "$PSScriptRoot/Restore-Xterm.ps1"
    & dotnet build 'SaruTerm.slnx' -c Release --nologo -warnaserror
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    foreach ($test in 'ConPtySmoke', 'McpSmoke', 'WindowSmoke', 'UpdateSmoke') {
        $options = @()
        if ($test -eq 'UpdateSmoke' -and $UpdateZip) { $options += $UpdateZip }
        & dotnet run --project "tests/$test" -c Release --no-build -- @options
        if ($LASTEXITCODE -ne 0) { throw "$test failed." }
    }
    if ($DefaultWsl) {
        & dotnet run --project 'tests/WindowSmoke' -c Release --no-build -- --default-wsl $DefaultWsl
        if ($LASTEXITCODE -ne 0) { throw 'WSL default profile test failed.' }
    }
    if ($TmuxWsl) {
        & dotnet run --project 'tests/WindowSmoke' -c Release --no-build -- --tmux $TmuxWsl
        if ($LASTEXITCODE -ne 0) { throw 'WSL tmux logging test failed.' }
    }
} finally { Pop-Location }
