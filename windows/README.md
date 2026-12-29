# Aura TV for Windows

Native Windows 10/11 desktop app for Aura TV using **Microsoft Edge WebView2** (transparent DWM DirectComposition overlay) + **`libmpv` (Direct3D11 hardware decoding & `libplacebo` HDR/Dolby Vision tone-mapping)**.

## Features
- **Hardware Video Engine (`libmpv` D3D11)**: 4K HEVC/AV1/H.264 hardware decode, `libplacebo` dynamic HDR/Dolby Vision tone-mapping (`bt.2446a`), live picture tuning, subtitle/audio track & delay control.
- **Native On-Device Torrent Scrapers & Debrid**: Parallel Knaben, TPB, EZTV, Torrentio, Comet, TorrentsDB, Torz, and custom MediaFusion scraping with strict movie/series boundary filters, Real-Debrid & TorBox instant-cache + season-pack resolution, and DPAPI-encrypted key storage.
- **Seamless In-App Auto-Updater**: Downloads `aura-tv-windows-x64.zip` with a live progress bar, validates archive integrity, swaps files in place, and relaunches automatically (plus instant web OTA updates for UI releases).
- **Desktop Polish**: Native app icon, remembered window size/position across sessions, DPI-aware 16:9 stage scaling, and desktop media/keyboard/mouse shortcuts.

## Prerequisites
- Windows 10/11 (x64) with Microsoft Edge WebView2 Runtime (built into Windows 10/11)
- .NET 8 SDK (`winget install Microsoft.DotNet.SDK.8`)

## Build, Test & Run
```powershell
# 1. Download libmpv (mpv-2.dll) once
powershell -ExecutionPolicy Bypass -File windows\fetch-mpv.ps1

# 2. Build & run built-in self-tests
dotnet build windows\AuraTV.csproj -c Release
windows\bin\Release\net8.0-windows\AuraTV.exe --self-test

# 3. Launch Aura TV
windows\bin\Release\net8.0-windows\AuraTV.exe
```

## Desktop Shortcuts
- Top-right **Fullscreen button**, `F11`, `Alt+Enter`, or `F` during playback — Toggle app fullscreen. Opening and closing a video retains the window mode.
- `Ctrl+F` or `Ctrl+K` — Jump to Search (native text box with Backspace, `Ctrl+A`, `Ctrl+C`, `Ctrl+V`, `Delete`, clear button)
- `Ctrl+M` — Toggle Always-on-Top Mini Player (Windows PiP)
- `Space` or `MediaPlayPause` — Play / Pause
- `M` (in player) — Mute / Unmute | Mouse wheel in player — Volume ±5%
- Top-left Back, `Alt+Left` or Mouse Back — Go back one level. In playback the first press closes an open menu, then Back returns to browsing.
- Mouse wheel — Move vertically in the active view or scroll the Settings pane under the pointer. Shift+wheel or horizontal trackpad scroll moves through the row under the pointer.
- `Right-click` — Open quick menu (picture tuning, subtitles, audio, versions, stream info)
- `Arrow keys` / `Enter` / `Esc` / Mouse click & wheel — Navigate UI & player controls
