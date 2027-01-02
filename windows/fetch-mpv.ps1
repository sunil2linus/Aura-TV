# Pinned to the tested v184 Windows player. Update URL and both SHA-256 values together.
$archiveUrl = "https://github.com/shinchiro/mpv-winbuild-cmake/releases/download/20261210/mpv-dev-x86_64-20261210-git-afd386480c.7z"
$archiveHash = "9f7cb0c52e4e1297aa5ab2e33fe59273b81646a8d93b9361042d8d4c875d3af5"
$dllHash = "0cdea144d82472c0fa7b74e6184d30cbea123d2bcad9f4f8dec9bded4fccb62a"
$ErrorActionPreference = "Stop"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$libsDir = Join-Path $scriptDir "libs"
$destDll = Join-Path $libsDir "mpv-2.dll"

if ((Test-Path -LiteralPath $destDll) -and (Get-FileHash -LiteralPath $destDll -Algorithm SHA256).Hash -eq $dllHash) {
    Write-Host "mpv-2.dll already present at $destDll"
    exit 0
}

New-Item -ItemType Directory -Force -Path $libsDir | Out-Null
$tmpDir = Join-Path ([System.IO.Path]::GetTempPath()) ("aura-mpv-" + [System.Guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null

try {
    $archive = Join-Path $tmpDir "mpv.7z"
    Write-Host "Downloading pinned mpv afd386480c..."
    Invoke-WebRequest -Uri $archiveUrl -OutFile $archive -UseBasicParsing
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $archiveHash) {
        throw "Unexpected mpv archive. Check the pinned release and SHA-256."
    }
    Write-Host "Extracting libmpv-2.dll..."
    $sevenZ = Get-Command 7z -ErrorAction SilentlyContinue
    if (-not $sevenZ -and (Test-Path "C:\Program Files\7-Zip\7z.exe")) { $sevenZ = "C:\Program Files\7-Zip\7z.exe" }
    if ($sevenZ) {
        & $sevenZ e -y "-o$tmpDir" $archive "libmpv-2.dll" | Out-Null
    } else {
        tar -xf $archive -C $tmpDir "libmpv-2.dll"
    }

    $found = Get-ChildItem -Path $tmpDir -Recurse -Filter "libmpv-2.dll" | Select-Object -First 1
    if (-not $found) { throw "libmpv-2.dll was not found inside $archiveUrl" }
    if ((Get-FileHash -LiteralPath $found.FullName -Algorithm SHA256).Hash -ne $dllHash) {
        throw "Unexpected libmpv-2.dll SHA-256."
    }
    Copy-Item -LiteralPath $found.FullName -Destination $destDll -Force
    Write-Host "Installed mpv-2.dll ($((Get-Item $destDll).Length) bytes) -> $destDll"
} finally {
    $tmpDir = (Resolve-Path -LiteralPath $tmpDir).ProviderPath
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\','/')
    if ((Split-Path -Parent $tmpDir) -eq $tempRoot -and (Split-Path -Leaf $tmpDir) -match '^aura-mpv-[0-9a-f]{8}$') {
        Remove-Item -LiteralPath $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
