#!/usr/bin/env python3
"""Test films for Aura Surround: a voice names every speaker while only that speaker plays.

    python3 tools/make-surround-test.py <folder>

Needs ffmpeg and espeak-ng. Writes aura-speakers-5.1.mkv (Dolby Digital Plus) and aura-speakers-7.1.mkv (FLAC), with a
plain picture, and the same sound as WAV files for tools/AuraSurroundChecks.java, which renders them for headphones.
"""
from pathlib import Path
import subprocess
import sys
import tempfile

NAMES = {"FL": "Front left", "FR": "Front right", "FC": "Center", "LFE": "", "BL": "Back left", "BR": "Back right", "SL": "Side left", "SR": "Side right"}
# Decoder order, and the walk around the listener
LAYOUTS = {"5.1": (["FL", "FR", "FC", "LFE", "SL", "SR"], ["FL", "FC", "FR", "SR", "SL", "LFE"]),
           "7.1": (["FL", "FR", "FC", "LFE", "BL", "BR", "SL", "SR"], ["FL", "FC", "FR", "SR", "BR", "BL", "SL", "LFE"])}
STEP = 2.5


def run(*args):
    subprocess.run([str(a) for a in args], check=True)


def main(folder):
    out = Path(folder)
    out.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory() as tmp:
        for name, text in NAMES.items():
            if text:
                run("espeak-ng", "-v", "en-us", "-s", "140", "-w", f"{tmp}/{name}.wav", text)
        for layout, (order, walk) in LAYOUTS.items():
            inputs, graph, total = [], [], STEP * len(walk)
            for i, name in enumerate(order):
                at = int(walk.index(name) * STEP * 1000)
                if name == "LFE":
                    inputs += ["-f", "lavfi", "-i", "sine=f=45:r=48000:d=1.5"]
                    graph.append(f"[{i}]volume=4,afade=d=0.1,afade=t=out:st=1.4:d=0.1,adelay={at},apad=whole_dur={total}[c{i}]")
                else:
                    inputs += ["-i", f"{tmp}/{name}.wav"]
                    graph.append(f"[{i}]aresample=48000,volume=0.8,adelay={at},apad=whole_dur={total}[c{i}]")
            lay = "5.1(side)" if layout == "5.1" else layout
            graph.append("".join(f"[c{i}]" for i in range(len(order))) +
                         f"join=inputs={len(order)}:channel_layout={lay}:map=" + "|".join(f"{i}.0-{n}" for i, n in enumerate(order)) + "[a]")
            wav = out / f"aura-speakers-{layout}.wav"
            run("ffmpeg", "-y", "-v", "error", *inputs, "-filter_complex", ";".join(graph), "-map", "[a]", "-t", total, "-c:a", "pcm_s16le", wav)
            sound = ["-c:a", "eac3", "-b:a", "768k"] if layout == "5.1" else ["-c:a", "flac"]
            run("ffmpeg", "-y", "-v", "error", "-f", "lavfi", "-i", f"color=c=0x202830:s=1280x720:r=24:d={total}", "-i", wav, "-c:v", "libx264", "-pix_fmt", "yuv420p",
                "-metadata", f"title=Aura speakers {layout}", *sound, "-shortest", out / f"aura-speakers-{layout}.mkv")


if __name__ == "__main__":
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    main(sys.argv[1])
