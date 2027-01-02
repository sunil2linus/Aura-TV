# Device checks

Record the commit, installed package, device, OS, network and result for each
applicable item. Use a test profile and test accounts. Avoid publishing logs
with private titles, identifiers, addresses, playlists or credentials.

## Shield, Fire TV and Android TV

- [ ] Cold start, wake from extended sleep, navigate Home and compare single taps and holds in both directions. Check first-row motion, synopsis fade, hero rotation, focus and returning poster art. Repeat in Light Mode.
- [ ] Time a cold discovery pass with a known list. Record titles checked, hits, queue size, refusals and any buffering. Repeat during playback, pause, loading, idle detail and active remote use. Confirm playback stays smooth.
- [ ] Record hits, favorites, resume points and settings before an OTA. Verify them after restarting. On a test profile with limited space verify a rejected update leaves the working bundle usable.
- [ ] Open an older test package with two newer releases. One Update press should install the latest compatible build. Check cancellation and retry.
- [ ] Switch ExoPlayer and experimental playback. Check resume, subtitle timing, chapter preview, SDR/HDR, audio, cast drawer and Skip Intro visibility. Verify connection speed after playback.
- [ ] Atmos on headphones: install the pack under Settings > Audio & Subtitles, then play a TrueHD Atmos and a Dolby Digital Plus Atmos film on USB or Bluetooth headphones. Stream Info shows Headphone rendering with an object count. Plain Dolby Digital Plus and TrueHD films must not show it. Restart the app and check it stays installed. Over HDMI the encoded track must still reach the receiver.
- [ ] Aura Atmos On / Off: switch it in the Audio menu while a TrueHD Atmos film plays on headphones. The picture keeps playing, the sound returns within a second, and Stream Info changes its audio delivery line. Time the gap.
- [ ] BBC studio room (Android): install it under Settings > Audio & Subtitles, start a film, and change Acoustic Room in Atmos Soundstage. Play ten minutes of a 4K TrueHD Atmos remux on the Shield and read the log: xruns must not rise.
- [ ] SDR picture (1.5.0.196), ExoPlayer SDR engine: play the same 1080p SDR film with SDR Cinema Enhancement Off, Cinema and Projector. Off must look like the default player. Watch a dark scene, a bright cut and a slow fade for pumping. Stream Info shows SDR scene adaptation "Auto · running". On the Hisense also play a 4K SDR film Native and Supersampled and compare fine texture. On the Shield play 4K 50 or 60 fps SDR: quality reads High, and dropped frames must not rise.
- [ ] Atmos stability (1.5.0.197): on USB headphones play a TrueHD Atmos film with Headphone bass at +6 dB. Open Atmos Soundstage and leave it open through a quiet scene: it stays usable and the level does not jump. Let it play ten minutes and read the log: damaged must stay 0 on a good file, and no object_fallback line. Plug the headphones out and in again while the second audio track and a subtitle are on: both are still on afterwards. Over HDMI the encoded track must still reach the receiver.
- [ ] Aura Surround (1.5.0.198), headphones: make the two speaker films with `tools/make-surround-test.py`. Play each with Aura Surround On: every voice comes from the side it names, back and side from behind or beside you, Center from the middle, and the last tone in both ears. Then an ordinary DTS-HD MA or TrueHD 7.1 film: switch On and Off in the Audio menu (no interruption, similar loudness), seek ten times (nothing of the old place), bass +6 dB in a loud scene (no crackle). Unplug the headphones: the next sound is ordinary. Over HDMI, with Stereo PCM, on a stereo track and on an Atmos track with Aura Atmos, Stream Info must not name Aura Surround. Android 12 and newer: repeat once with the phone's own spatial audio on.
- [ ] HDR formats (1.5.0.199), ExoPlayer SDR engine, everything under HDR formats still Off: an HDR10 remux and a Dolby Vision Profile 7 remux must look as in 1.5.0.198. An HLG clip shows the device's own picture, and Stream Info says "Not converted: HLG to SDR is off in Settings".
- [ ] HLG to SDR (1.5.0.199): turn it on and play a 1080p and a 4K HLG clip for ten minutes each. Compare with the default player: faces, white clothes and sky must not be gray, neon or flat white, and dark scenes must not turn black. Stream Info says "HLG to SDR" and "1000 nits". Seek ten times and go back to an HDR10 film: no frame with wrong colors. Dropped frames under 0.5%.
- [ ] VP9 and AV1 HDR to SDR (1.5.0.199): the two rows appear only on a device with a 10-bit hardware decoder. The Shield has none, so they must be missing there (record as skipped: no decoder). On a phone or TV that lists them, play HDR10 and, with HLG to SDR on, HLG at 24 and 60 fps. Record device, decoder name, resolution and dropped frames for each. A wrong picture or the message "SDR conversion unavailable" is a failure of that combination only.
- [ ] Film Brightness Data (1.5.0.199): play a film whose Stream Info names MaxCLL and one that names the mastering screen, On and Off. On may only make highlights a little brighter. Look for lost detail in explosions, sun and lamps.
- [ ] Check Live TV, Guide and Sports. Test 2x2 Multiview, audio focus and decoder release. Test account sync, profiles, first-run phone pairing and sign-out on disposable accounts.
- [ ] Multiview (1.5.0.200), pending hardware: open four channels, swap the sound ten times, close and open ten times, then play a 4K film. No tile stays silent black, and the film starts as usual. On HDMI passthrough with Dolby channels only the chosen tile may be heard. Record the log line "decoders together".

## Android phones and tablets

- [ ] Navigate away from a detail sheet using each bottom tab. Check back, side swipe, focus after rotation, paste, and a single-row swipe versus a fling.
- [ ] Check seek thumb against elapsed time and progress, drag and rotate, chapter text and preview. Test PiP entry, return and permission denial.
- [ ] With Picture-in-Picture allowed in Android and enabled by default under Playback & Video, play a full-screen movie and swipe Home without tapping PiP. Verify that the floating video advances, pause/resume works, and expansion restores playback. Repeat with both playback engines and with Live TV in the channel browser and full screen. Check portrait and landscape. Only the video should fill the floating window.
- [ ] Start another media app, then play a movie or channel in Aura. Check that only Aura is audible. Expand PiP and verify continuous playback. Start the other app during PiP and confirm Aura pauses without retrying. Resume Aura, tap the system × in PiP and check that sound stops and audio focus is released, including while buffering.
- [ ] Swipe Home when paused, after closing a video, during Multiview and with Android PiP permission denied. Confirm no automatic window appears. Turn Picture-in-Picture off and restart the app. Check that Home leaves no floating window. Turn it back on and repeat. Neither player should have a PiP button.
- [ ] Check foreground service progress on Wi-Fi, blocked background data on cellular and recovery on returning to Wi-Fi.
- [ ] Multiview (1.5.0.200), pending hardware, on a tablet and a foldable: two channels upright and sideways, tap the other one, stop one, turn the device, fold it. Folding must leave the channel with sound playing full screen with a message. On an ordinary phone "Watch in Multiview" must be missing. Repeat in split screen, and with one channel that does not exist.

## Windows

- [ ] SDR picture (1.5.0.196): compare Aura SDR with mpv default on an SDR film in Stream Info, enhancement Off. Both must have the same brightness in Rec.709. Then Cinema for ten minutes: no flicker, and Stream Info keeps the quality it started with. Repeat with HDR10 and Dolby Vision, which must look as they did in 1.5.0.195.
- [ ] Atmos stability (1.5.0.197): on USB headphones play a TrueHD Atmos film with Headphone bass at +6 dB through loud and quiet scenes. The bass level must not change between them, and Stream Info keeps "+6 dB at 90 Hz". Switch to an ordinary 7.1 TrueHD track: no bass line, no Soundstage. Play to speakers and unplug the headphones during a film: no headphone sound or bass on the speakers.
- [ ] Aura Surround (1.5.0.198): with Windows spatial sound Off, play both speaker films and an ordinary 7.1 film on USB headphones, as in the Android list. Turn Windows spatial sound on during the film: the video opens again at the same place and Stream Info no longer names Aura Surround. An Atmos film with the headphone pack keeps Aura Atmos. Change the audio track from 7.1 to 5.1 to stereo and back.
- [ ] Mini-Player (1.5.0.200), pending hardware: with the button and with Ctrl+M, from a normal, a maximized and a full screen window, and on a second monitor. Esc and the button bring back the same place and size. Unplug the second monitor while it is small.
- [ ] Helper features (1.5.0.200), pending hardware: TV Guide, IMDb ratings, subtitles from SubSource, editing on the phone, pausing a channel, and the log by QR code. Disconnect the network during each: the rest of the app goes on.
- [ ] Auto Sync (1.5.0.200), pending hardware: shift a subtitle by 2 seconds in an episode with much talking and run Auto Sync. With passthrough on it says that it cannot listen.
- [ ] Multiview (1.5.0.200), pending hardware: two channels, swap ten times, minimize and return, drag the window small, open the Mini-Player. Record GPU decoder use before and after in Task Manager: it returns to where it was.

## iPhone and iPad

- [ ] Check safe areas, tap sizes, portrait and landscape. Check iPad split view. Repeat detail navigation, seeking and phone setup.
- [ ] Check KSPlayer startup, resume, subtitle timing, Live TV timeshift cleanup and controls. Verify unavailable PiP stays hidden.
- [ ] Links without a file name (1.5.0.200), pending hardware: an MP4 and an HLS film with Dolby Digital Plus behind a link without an extension. They open in Apple's player, and Stream Info names it. An MKV link starts as quickly as before.
- [ ] Picture-in-picture (1.5.0.200), pending hardware, in Apple's player and in the FFmpeg player: leave the app, pause and resume in the window, lock the device, return. The film goes on at the same second. FFmpeg subtitles are not in the window.
- [ ] Interruptions (1.5.0.200), pending hardware: pause a film, take a call, hang up: it stays paused. The same while playing: it goes on. Pull out the headphones: it pauses before the speaker is heard. Repeat with AirPods, Bluetooth, AirPlay and HDMI.
- [ ] Sound delay (1.5.0.200), pending hardware: set 100 ms in an Apple player film: Stream Info says why that player was left. Back at 0 the next film uses it again.
- [ ] Multiview (1.5.0.200), pending hardware, iPad: two channels upright, sideways, in Split View at half and a third, and after leaving the app. Record heat and battery over 20 minutes.
- [ ] SDR picture controls (1.5.0.200), pending hardware, off by default: with them off a film looks as before. On, compare an SDR MKV film at 1080p and 4K with the same brightness of the screen: no flicker, black stays black, and the sound stays in step. Stream Info shows the milliseconds. An HDR film, Low Power Mode, picture-in-picture and a hot device each show the film's own picture and the reason.

## Tizen and webOS

- [ ] Check cold boot, OTA fallback, quota handling, Guide focus after refresh and smooth navigation with a low-memory catalog.

The original local hardware scripts can modify app storage or deploy builds.
Review their flags before any device run. These items are manual and a
desktop suite pass does not certify them.
