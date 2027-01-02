# Atmos headphone pack for Android

An optional download that renders Dolby Atmos tracks for headphones on 64-bit Android devices. The
public APK does not contain it. The app offers it under Settings > Audio & Subtitles.

| File | What it is | Licence |
| --- | --- | --- |
| liborender.so | [Omniphony](https://github.com/mgth/Omniphony) v0.8.0 with `omniphony-android.patch` | GPL-3.0-or-later |
| libharletty_dolby_bridge.so | [harletty-bridge](https://github.com/harletty/harletty-bridge) v0.10.0 | GPL-3.0-or-later |
| libauraobjects.so | `android/app/src/main/cpp/aura_objects.c` | MIT |
| LICENSES.txt | Licence texts of everything linked in, written by `notices.py` | |

`build.sh` builds the pack from those pinned commits and packs the complete source next to it, as the
GPL asks. The same sources give the same files. The workflow "Aura TV Atmos headphone pack" publishes
both on the release `aura-objects-android-v1`, once, and only when `ObjectAudioPack.java` already pins
the hashes of that build.

## A new version

1. Raise `v1` in `build.sh`, `notices.py`, `ObjectAudioPack.java` (`VERSION` and `URL`) and the workflow.
2. Push. The workflow builds the pack and prints its pins without publishing it.
3. Put those pins in `ObjectAudioPack.java` and push. The rebuild matches them and is published.
4. Merge the app after that release exists.

Never replace the files of a published version: installed apps would refuse them.
