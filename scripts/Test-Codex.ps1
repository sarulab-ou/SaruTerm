#requires -Version 7.0
# Local Codex compatibility check. No model turn, login or edits to the real Codex home.
param([string]$OutputRoot = 'artifacts/release')
$ErrorActionPreference = 'Stop'
$env:PYTHONUTF8 = '1'
$env:PYTHONIOENCODING = 'utf-8'
$env:CI = 'true'
$root = Split-Path -Parent $PSScriptRoot
[xml]$project = Get-Content -LiteralPath "$root/src/SaruTerm/SaruTerm.csproj" -Raw
$version = $project.Project.PropertyGroup.Version
$output = [IO.Path]::GetFullPath($OutputRoot, $root)
$exe = Join-Path $output "SaruTerm-$version-win-x64/SaruTerm.Mcp.exe"
if (!(Test-Path -LiteralPath $exe)) { throw 'Run scripts/Publish.ps1 first.' }
$codex = (Get-Command codex.exe).Source
$homePath = Join-Path $root ('artifacts/codex-test-' + [guid]::NewGuid().ToString('N'))
$oldHome = $env:CODEX_HOME

function Invoke-LocalRequest([int]$Id, [string]$Method, [hashtable]$Parameters) {
    $message = @{method=$Method; id=$Id; params=$Parameters} | ConvertTo-Json -Compress -Depth 10
    $child.StandardInput.WriteLine($message)
    do {
        $line = $child.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(25)).GetAwaiter().GetResult()
        if ($null -eq $line) { throw 'Codex app-server closed its stream.' }
        $reply = ConvertFrom-Json -InputObject $line -Depth 60
    } until ($reply.id -eq $Id)
    if ($reply.error) { throw $reply.error.message }
    return $reply.result
}

try {
    $env:CODEX_HOME = (New-Item -ItemType Directory -Path $homePath).FullName
    & $codex mcp add saruterm -- $exe
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath "$homePath/config.toml")) { throw 'Isolated registration failed.' }
    $start = [Diagnostics.ProcessStartInfo]::new($codex, 'app-server --stdio')
    $start.RedirectStandardInput = $start.RedirectStandardOutput = $start.RedirectStandardError = $true
    $start.CreateNoWindow = $true
    $start.UseShellExecute = $false
    $start.WorkingDirectory = $homePath
    $child = [Diagnostics.Process]::Start($start)
    $null = $child.StandardError.ReadToEndAsync()
    try {
        $null = Invoke-LocalRequest 1 'initialize' @{clientInfo=@{name='saruterm_test'; title='SaruTerm test'; version=$version}}
        $child.StandardInput.WriteLine('{"method":"initialized","params":{}}')
        $result = Invoke-LocalRequest 2 'mcpServerStatus/list' @{serverName='saruterm'; detail='toolsAndAuthOnly'}
        $server = $result.data | Where-Object name -eq 'saruterm'
        if ($server.toolsError) { throw $server.toolsError }
        foreach ($name in 'saruterm_list','saruterm_read','saruterm_send','saruterm_key') {
            if (!$server.tools.$name) { throw "Missing MCP tool: $name" }
        }
        $session = Invoke-LocalRequest 3 'thread/start' @{ephemeral=$true}
        $call = Invoke-LocalRequest 4 'mcpServer/tool/call' @{
            threadId=$session.thread.id; server='saruterm'; tool='saruterm_list'; arguments=@{}
        }
        if ($call.isError -or !$call.content[0].text) { throw 'saruterm_list failed.' }
        Write-Host 'PASS Codex app-server, MCP tool discovery and saruterm_list.'
    } finally {
        $child.StandardInput.Close()
        if (!$child.WaitForExit(5000)) { $child.Kill($true) }
        $child.Dispose()
    }
} finally { $env:CODEX_HOME = $oldHome }
