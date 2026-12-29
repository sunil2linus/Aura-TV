# Downloads the latest 64-bit libmpv (libmpv-2.dll -> libs/mpv-2.dll) for Aura TV Windows.
$ErrorActionPreference = "Stop"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$libsDir = Join-Path $scriptDir "libs"
$destDll = Join-Path $libsDir "mpv-2.dll"

if (Test-Path $destDll) {
    Write-Host "mpv-2.dll already present at $destDll"
    exit 0
}

New-Item -ItemType Directory -Force -Path $libsDir | Out-Null
$tmpDir = Join-Path ([System.IO.Path]::GetTempPath()) ("aura-mpv-" + [System.Guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null

try {
    Write-Host "Querying latest shinchiro/mpv-winbuild-cmake release..."
    $headers = @{ "User-Agent" = "AuraTV-Windows-Build" }
    $rel = Invoke-RestMethod -Uri "https://api.github.com/repos/shinchiro/mpv-winbuild-cmake/releases/latest" -Headers $headers
    $asset = $rel.assets | Where-Object { $_.name -match "^mpv-dev-x86_64-\d{8}-git-[a-f0-9]+\.7z$" } | Select-Object -First 1
    if (-not $asset) {
        $asset = $rel.assets | Where-Object { $_.name -match "^mpv-dev-x86_64-v3-.*\.7z$" } | Select-Object -First 1
    }
    if (-not $asset) { throw "Could not find mpv-dev-x86_64 .7z asset in latest release." }

    $archive = Join-Path $tmpDir $asset.name
    Write-Host "Downloading $($asset.name)..."
    Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $archive -UseBasicParsing

    Write-Host "Extracting libmpv-2.dll..."
    $sevenZ = Get-Command 7z -ErrorAction SilentlyContinue
    if (-not $sevenZ -and (Test-Path "C:\Program Files\7-Zip\7z.exe")) { $sevenZ = "C:\Program Files\7-Zip\7z.exe" }
    if ($sevenZ) {
        & $sevenZ e -y "-o$tmpDir" $archive "libmpv-2.dll" | Out-Null
    } else {
        tar -xf $archive -C $tmpDir "libmpv-2.dll"
    }

    $found = Get-ChildItem -Path $tmpDir -Recurse -Filter "libmpv-2.dll" | Select-Object -First 1
    if (-not $found) { throw "libmpv-2.dll was not found inside $($asset.name)" }
    Copy-Item -Path $found.FullName -Destination $destDll -Force
    Write-Host "Installed mpv-2.dll ($((Get-Item $destDll).Length) bytes) -> $destDll"
} finally {
    Remove-Item -Recurse -Force $tmpDir -ErrorAction SilentlyContinue
}
