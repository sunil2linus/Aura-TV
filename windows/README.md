# Aura TV for Windows

Native Windows 10/11 desktop app for Aura TV using **Microsoft Edge WebView2** (transparent DWM DirectComposition overlay) + **`libmpv` (Direct3D11 hardware decoding & `libplacebo` HDR/Dolby Vision tone-mapping)**.

## Features
- **Hardware Video Engine (`libmpv` D3D11)**: 4K HEVC/AV1/H.264 hardware decode, `libplacebo` dynamic HDR/Dolby Vision tone-mapping (`bt.2446a`), live picture tuning, subtitle/audio track & delay control.
- **Native On-Device Torrent Scrapers & Debrid**: Parallel Knaben, TPB, EZTV, Torrentio, Comet, TorrentsDB, Torz, and custom MediaFusion scraping with strict movie/series boundary filters, Real-Debrid & TorBox instant-cache + season-pack resolution, and DPAPI-encrypted key storage.
- **Checked In-App Updates**: Downloads one exact version, checks its size, SHA-256, contents and web files, and puts the previous version back if the new one does not start. It replaces itself only when the release is signed by a key it trusts ([SIGNING.md](SIGNING.md)). Until a key is set up, and in folders Windows protects, it leaves the checked ZIP in Downloads for you to unpack. Web updates stay automatic.
- **Desktop Polish**: Native app icon, remembered window size/position across sessions, DPI-aware 16:9 stage scaling, and desktop media/keyboard/mouse shortcuts.
- **Helper services** (from 1.5.0.200): TV guides, IMDb ratings, SubSource and SubRip/ASS subtitles, pausing and rewinding channels, playlist editing on a phone and the diagnostic log by QR code. Each one fails by itself when its service is away
- **Multiview**: two channels side by side, one with sound. The other has an mpv of its own without sound (`WindowsTile.cs`)
- **Trakt**: signing in works with a code on your phone. The build needs the repository secret `TRAKT_CLIENT_ID` (the public id of the Trakt app)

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
- `Ctrl+M` — Toggle Always-on-Top Mini Player (Windows PiP), as the button at the top right does; `Esc` leaves it
- `Space` or `MediaPlayPause` — Play / Pause
- `M` (in player) — Mute / Unmute | Mouse wheel in player — Volume ±5%
- Top-left Back, `Alt+Left` or Mouse Back — Go back one level. In playback the first press closes an open menu, then Back returns to browsing.
- Mouse wheel — Move vertically in the active view or scroll the Settings pane under the pointer. Shift+wheel or horizontal trackpad scroll moves through the row under the pointer.
- `Right-click` — Open quick menu (picture tuning, subtitles, audio, versions, stream info)
- `Arrow keys` / `Enter` / `Esc` / Mouse click & wheel — Navigate UI & player controls


## Automatic audio output

New profiles follow the selected Windows endpoint. Saved manual modes and device choices take precedence. Automatic probes the digital endpoint for each supported encoded format. Headphones can use the installed object pack for movies when Windows spatial sound is off. Other endpoints use shared PCM. When the endpoint changes during automatic playback, Aura reopens the stream at the last known position after two matching observations. Live streams rejoin live.

Stream Info lists the source, selected processing, active device, output format and delivery separately. A bitstream means the player sent encoded audio. Check the soundbar display to confirm what it decoded.

## Atmos objects on headphones (Windows, experimental)

1. In **Settings → Audio & Subtitles**, select **Atmos headphone pack** to download about 66 MB from the upstream GitHub releases.
2. Choose **Windows Audio Output → Atmos objects · Headphones (Experimental)**, then choose the headset under **Audio Output Device**.
3. Turn Windows Spatial sound off for that device while using this mode. The renderer applies headphone processing itself. Restart playback after switching modes.
4. Select a TrueHD Atmos or Dolby Digital Plus JOC track. In **Stream Info**, look for **Headphone rendering** and a measured object count. WASAPI receives the rendered stereo pair. The Source audio row retains the original channel layout when available.

The optional engine renders the decoded audio objects to headphones using Omniphony. It does not send the original metadata to Dolby Access. To return to Windows virtualization, select Windows Spatial Sound in Aura and re-enable the desired spatial format in Windows. Live TV uses the standard player.

During a movie, open **Audio → Atmos Soundstage** to adjust the room model and bass, compare with saved values or cancel with Back. This panel requires a measured object stream in Automatic or manual Objects mode. Width changes the simulated distance and early reflections. Ambience adds reverb. For a wider room with cleaner dialogue, try 80% width and 20% ambience, then compare against Wide Theater at 80% and 60%. The default remains Cinema at 50% and 40%. Stream Info shows the chosen stage. Live OSC updates are sent over loopback without an acknowledgement from the renderer.

Use **Atmos headphone bass** to choose flat (default) or +1 to +6 dB at 90 Hz. The same low shelf is applied independently to both ears after object rendering. Input gain is reduced by the selected amount for headroom. Compare at matched loudness. This filter stays off for regular PCM and passthrough.

The pack installs in `%LOCALAPPDATA%\AuraTV\ObjectAudio`. Its sources and release assets are [Omniphony libmpv v0.8.0](https://github.com/mgth/Omniphony/releases/tag/mpv-v0.8.0), [mpv-omniphony](https://github.com/mgth/mpv-omniphony) and [Harletty Bridge v0.10.0](https://github.com/harletty/harletty-bridge/releases/tag/v0.10.0). These optional GPL-3.0-or-later components are fetched separately from their publishers. The installer verifies the two archive hashes and the extracted DLL set. It never changes the Windows sound settings.

After installing the pack, run a muted integration check against a local file with an Atmos default audio track. The check switches from object rendering to standard shared PCM and back, verifies the renderer's object count and checks the WASAPI channel layout.

```powershell
dotnet AuraTV.dll --self-test-atmos "C:\Media\Atmos-test.mkv"
```
