# Restore the browser builds without requiring Node or executing npm scripts.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$vendor = Join-Path $root 'src\SaruTerm\Web\vendor'
$cache = Join-Path $root 'artifacts\xterm'

# SHA-512 integrity values from the npm registry. The SHA-256 values below are
# for individual files so an intact installation works offline without a cache.
$packages = @(
    @{
        Name = 'xterm'
        Version = '6.0.0'
        Integrity = 'TQwDdQGtwwDt+2cgKDLn0IRaSxYu1tSUjgKarSDkUM0ZNiSRXFpjxEsvc/Zgc5kq5omJ+V0a8/kIM2WD3sMOYg=='
        Files = @{
            'lib/xterm.js' = '14903579FF54664CD72F8E8699E6961A6272C21863EC1C3B118CDC8AF5D4A972'
            'css/xterm.css' = '854A7C0FB70E8B1A083C16797AB827299FB18744F5AD34F227B48337E33293C6'
            'LICENSE' = 'B569F629D00F2626A8100DF2A1798210535621E42164DFD426A6FE5AAC7B0CCD'
        }
    }
    @{
        Name = 'addon-fit'
        Version = '0.11.0'
        Integrity = 'jYcgT6xtVYhnhgxh3QgYDnnNMYTcf8ElbxxFzX0IZo+vabQqSPAjC3c1wJrKB5E19VwQei89QCiZZP86DCPF7g=='
        Files = @{
            'lib/addon-fit.js' = 'BA3EA256CE0620A0992A197D6C9BAEA64823FC93D8DA07A9E366CA9943C18527'
            'LICENSE' = 'E256F01188AF527E4D06D21D06FBF785AE9C50D4B328BF03CBE0BA7F0AA4228F'
        }
    }
    @{
        Name = 'addon-search'
        Version = '0.16.0'
        Integrity = '9OeuBFu0/uZJPu+9AHKY6g/w0Czyb/Ut0A5t79I4ULoU4IfU5BEpPFVGQxP4zTTMdfZEYkVIRYbHBX1xWwjeSA=='
        Files = @{
            'lib/addon-search.js' = '7BC1B8C7B3549411F6F6F779524C4DED6CA621FD80D64B40A70AE7C78AEFBF55'
            'LICENSE' = '689CEB10716BD7A87A804C14951D7C2B818CBD60AAB83D540902470CE3B13444'
        }
    }
)

function Test-XtermHash($path, $hash, $algorithm = 'SHA256') {
    return ((Test-Path -LiteralPath $path -PathType Leaf) -and
        (Get-FileHash -LiteralPath $path -Algorithm $algorithm).Hash -eq $hash)
}

foreach ($package in $packages) {
    $name = $package.Name
    $stem = "$name-$($package.Version)"
    $missing = @{}
    foreach ($file in $package.Files.Keys) {
        $leaf = if ($file -eq 'LICENSE') { "$name.LICENSE.txt" } else { Split-Path $file -Leaf }
        $target = Join-Path $vendor $leaf
        if (!(Test-XtermHash $target $package.Files[$file])) { $missing[$file] = $target }
    }
    if ($missing.Count -eq 0) { continue }

    $archive = Join-Path $cache "$stem.tgz"
    $stage = Join-Path $cache $stem
    New-Item -ItemType Directory -Force -Path $stage, $vendor | Out-Null
    $sha512 = [BitConverter]::ToString([Convert]::FromBase64String($package.Integrity)).Replace('-', '')
    if (!(Test-XtermHash $archive $sha512 'SHA512')) {
        $url = "https://registry.npmjs.org/@xterm/$name/-/$stem.tgz"
        curl.exe --fail --silent --show-error --max-time 60 --output $archive $url
        if ($LASTEXITCODE -ne 0) { throw "Download failed for $url" }
        if (!(Test-XtermHash $archive $sha512 'SHA512')) { throw "Integrity check failed for $archive" }
    }

    $entries = @($missing.Keys | ForEach-Object { "package/$_" })
    tar.exe -xf $archive -C $stage @entries
    if ($LASTEXITCODE -ne 0) { throw "Extraction failed for $archive" }
    foreach ($file in $missing.Keys) {
        $source = Join-Path $stage "package/$file"
        if (!(Test-XtermHash $source $package.Files[$file])) { throw "Invalid file in $stem ($file)" }
        Copy-Item -LiteralPath $source -Destination $missing[$file] -Force
    }
    Write-Host "Restored @xterm/$stem"
}
