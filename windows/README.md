# Aura TV for Windows

Native Windows 10/11 desktop shell for Aura TV using **Microsoft Edge WebView2** (transparent DirectComposition overlay) + **`libmpv` (Direct3D11 hardware decoding & `libplacebo` HDR/Dolby Vision tone-mapping)**.

## Prerequisites
- Windows 10/11 (x64) with Microsoft Edge WebView2 Runtime (built into Windows 10/11)
- .NET 8 SDK (`winget install Microsoft.DotNet.SDK.8`)

## Build & Run
```powershell
# 1. Download libmpv (mpv-2.dll) once
powershell -ExecutionPolicy Bypass -File windows\fetch-mpv.ps1

# 2. Build & run
dotnet run --project windows\AuraTV.csproj -c Release
```

## Desktop Shortcuts
- `F11` or `Alt+Enter` — Toggle borderless fullscreen
- Double-click video — Toggle fullscreen
- `Space` — Play / Pause
- `Right-click` — Open quick menu (picture settings, subtitles, audio, versions, stream info)
- `Arrow keys` / `Enter` / `Esc` / `Backspace` / Mouse click & wheel — Navigate UI & player controls
- `Ctrl+M` — Toggle Always-on-Top Mini Player (Windows PiP)
