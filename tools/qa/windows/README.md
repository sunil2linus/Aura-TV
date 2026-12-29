# Aura TV Windows Integration Test Harness

Real end-to-end integration tests for the Windows desktop host (`windows/` + `app/`).

Instead of mocking WebView2 or guessing from static source inspection, this harness:
1. Copies `windows/` and `app/` into an isolated temporary workspace (redirecting `LocalApplicationData` to a sandboxed `TestProfile` and binding the helper server to `127.0.0.1`, so your real Aura TV profile and any running `AuraTV.exe` are untouched).
2. Generates a synthetic 10-second SMPTE colorbars `.y4m` video on the fly (no external `ffmpeg` or committed binary required).
3. Compiles the isolated `AuraTV.exe` (`Release`) and executes native `--self-test` (51 assertions).
4. Launches the real `AuraTV.exe` with live WebView2, live `libmpv` D3D11 hardware video, and the DWM transparent overlay.
5. Drives real desktop keyboard, mouse, and wheel inputs and asserts every scenario programmatically:
   - `mpv_available` & `boot` (`TV_BOOT_OK`, `TV.WINDOWS`, `#av` absent)
   - `settings_nav_and_wheel` (Settings click, right/left pane wheel, `#winBackBtn`, `settings.png`)
   - `search_native_input` (real typing, `Backspace` deletes without navigating home, `ArrowLeft`, `Ctrl+A` + `Backspace`, Clear `×`, Mouse Back)
   - `field_prompt_modal` (`TV.fieldPrompt` visible input box, focus, `Ctrl+A`, typing, Enter save, `prompt.png`)
   - `ctrl_k_shortcut` (`Ctrl+K` from Home opens Search)
   - `fullscreen_enter` (`#winFsBtn` syncs native fullscreen and `is-win-fs`)
   - `home_shelves_mouse` (horizontal/vertical wheel, card click, header non-overlap)
   - `real_mpv_playback` (live `libmpv` playback, advancing position, non-black video pixel verification through DWM transparency, `Space` play/pause, wheel volume ±5%, seek bar click, Stream Info popup, `#winBackBtn` dismiss popup then player while preserving fullscreen, `playing.png`)
   - `fullscreen_exit_and_mini_player` (`#winFsBtn` exit, `480×270` Mini Player + `fitStage` zoom, `#winFsBtn` inside viewport, restore, `mini.png`)
   - `zero_errors` (zero uncaught page `error` or `unhandledrejection` events)

## Running

```powershell
python tools/qa/windows/run.py
```

Or via the unified QA runner:

```powershell
python tools/qa/run.py windows
```

Logs (`report.jsonl`, `summary.json`, `self-test.log`, `build.log`) and captured screenshots (`settings.png`, `prompt.png`, `playing.png`, `mini.png`) are saved under `tools/qa/results/<timestamp>-windows/`.
