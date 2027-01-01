# Embedded in SaruTerm. No part of the release archive is interpreted as a script.
$ErrorActionPreference = 'Stop'
$requestPath = $env:SARUTERM_UPDATE_REQUEST
$bytes = [IO.File]::ReadAllBytes($requestPath)
$sha = [Security.Cryptography.SHA256]::Create()
try {
    if ([BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '') -ne $env:SARUTERM_UPDATE_DIGEST) {
        throw 'Update request has changed.'
    }
} finally { $sha.Dispose() }
$env:SARUTERM_UPDATE_REQUEST = $null
$env:SARUTERM_UPDATE_DIGEST = $null
$request = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
$target = $request.Target
$stage = $request.Stage
$job = [IO.Path]::GetDirectoryName($requestPath)
$transaction = $request.Transaction
$changes = New-Object 'System.Collections.Generic.List[object]'
$rollbackOk = $true
$canRestart = $false
$committed = $false

function Get-UpdatePath([string]$root, [string]$relative) {
    $path = [IO.Path]::GetFullPath([IO.Path]::Combine($root, $relative))
    if (-not $path.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid update path.' }
    # An existing junction in the installation must never redirect a file operation.
    $check = $path
    while ($check) {
        if (([IO.File]::Exists($check) -or [IO.Directory]::Exists($check)) -and
            ([IO.File]::GetAttributes($check) -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Linked update destinations are not supported.'
        }
        $check = [IO.Path]::GetDirectoryName($check)
    }
    return $path
}

function Start-SaruTerm {
    $start = New-Object System.Diagnostics.ProcessStartInfo
    $start.FileName = Get-UpdatePath $target 'SaruTerm.exe'
    $start.WorkingDirectory = $target
    $start.Arguments = $request.Arguments
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $app = [Diagnostics.Process]::Start($start)
    if ($null -eq $app) { throw 'Could not restart SaruTerm.' }
    $app.Dispose()
}

function Get-UpdateHash([string]$path) {
    $hash = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($path)
    try { return [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-', '') }
    finally { $stream.Dispose(); $hash.Dispose() }
}

try {
    $app = Get-Process -Id $request.ProcessId -ErrorAction SilentlyContinue
    if ($null -ne $app -and -not $app.WaitForExit(120000)) { throw 'Timed out waiting for SaruTerm to exit.' }
    if (-not [IO.File]::Exists((Get-UpdatePath $target 'SaruTerm.exe'))) { throw 'SaruTerm was not found.' }
    $canRestart = $true

    # Prepare every replacement on the target volume and verify against the
    # in-memory manifest passed from the existing, trusted application.
    $newRoot = [IO.Path]::Combine($transaction, 'new')
    $backupRoot = [IO.Path]::Combine($transaction, 'backup')
    foreach ($file in $request.Manifest.Files) {
        $source = Get-UpdatePath $stage $file.Path
        $null = Get-UpdatePath $target $file.Path
        $fresh = Get-UpdatePath $newRoot $file.Path
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($fresh)) | Out-Null
        [IO.File]::Copy($source, $fresh, $false)
        if ((Get-UpdateHash $fresh) -ne $file.Sha256) { throw 'Update file checksum mismatch.' }
    }
    foreach ($file in $request.Manifest.Files) {
        $destination = Get-UpdatePath $target $file.Path
        $backup = Get-UpdatePath $backupRoot $file.Path
        $fresh = Get-UpdatePath $newRoot $file.Path
        $change = [pscustomobject]@{Destination=$destination; Backup=$backup; OldMoved=$false; NewMoved=$false}
        $changes.Add($change)
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination)) | Out-Null
        if ([IO.File]::Exists($destination)) {
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($backup)) | Out-Null
            [IO.File]::Move($destination, $backup)
            $change.OldMoved = $true
        }
        [IO.File]::Move($fresh, $destination)
        $change.NewMoved = $true
    }
    Start-SaruTerm
    $committed = $true
    try {
        $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\SaruTerm'
        $installed = Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue
        if ($installed -and [IO.Path]::GetFullPath($installed.InstallLocation).TrimEnd('\') -eq $target) {
            Set-ItemProperty -LiteralPath $key -Name DisplayVersion -Value $request.Manifest.Version
        }
    } catch { }
} catch {
    $failure = $_.Exception.Message
    for ($i = $changes.Count - 1; $i -ge 0; $i--) {
        $change = $changes[$i]
        try {
            if ($change.NewMoved) { [IO.File]::Delete($change.Destination) }
            if ($change.OldMoved) { [IO.File]::Move($change.Backup, $change.Destination) }
        } catch { $rollbackOk = $false }
    }
    if ($rollbackOk -and $canRestart) {
        try { Start-SaruTerm } catch { $failure += [Environment]::NewLine + $_.Exception.Message }
    }
    $result = @{Success=$false; Error=$failure; RollbackSucceeded=$rollbackOk; ChangedFiles=$changes.Count; Backup=$transaction}
    try { $result | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $job 'result.json') -Encoding UTF8 } catch { }
    if ($request.ShowErrors) {
        Add-Type -AssemblyName System.Windows.Forms
        $message = '更新できませんでした。' + [Environment]::NewLine + $failure
        if (-not $rollbackOk) { $message += [Environment]::NewLine + '復旧用ファイル　' + $transaction }
        [System.Windows.Forms.MessageBox]::Show($message, 'SaruTerm 更新') | Out-Null
    }
} finally {
    # Recursive cleanup is restricted to the two freshly created payload trees.
    if ($rollbackOk) { try { [IO.Directory]::Delete($transaction, $true) } catch { } }
    try {
        [IO.Directory]::Delete($stage, $true)
        [IO.File]::Delete($requestPath)
        if ($committed) {
            [IO.Directory]::Delete($job)
            $parent = [IO.Path]::GetDirectoryName($job)
            if ([IO.Path]::GetFileName($parent) -match '^[0-9a-f]{32}$') { [IO.Directory]::Delete($parent) }
        }
    } catch { }
}
if (-not $committed) { exit 1 }
exit 0
