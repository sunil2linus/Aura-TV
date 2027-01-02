"""The SDR scene meter: one reference model for the Android and the Windows shader.

sdr-meter-reference.json holds the scenes (rectangles on the meter's 16 x 8 grid, 8-bit values) with the level both
shaders must give. `--write` makes it again from the model below after a deliberate change.
tools/ui-qa/t-sdr-shaders.js runs Android's GLSL on it, windows/SelfTests.cs plays scenes through the shipped mpv."""
import json
import math
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
FILE = Path(__file__).with_name("sdr-meter-reference.json")
GAMMA, LUMA, BLACK, RISE, FALL = 2.4, (.2126, .7152, .0722), .0008, .15, .5


def smooth(a, b, x):
    t = min(1, max(0, (x - a) / (b - a)))
    return t * t * (3 - 2 * t)


def grid(scene):
    cells = [[(0, 0, 0)] * 16 for _ in range(8)]
    for x0, y0, x1, y1, *rgb in scene:
        for j in range(y0, y1):
            for i in range(x0, x1):
                cells[j][i] = rgb
    return [[sum(k * (v / 255) ** GAMMA for k, v in zip(LUMA, c)) for c in row] for row in cells]


class Meter:
    def __init__(self):
        self.pts = None

    def update(self, pts, y):
        if self.pts is not None and pts == self.pts:
            return self.level
        reset = self.pts is None or pts < self.pts or pts - self.pts > 1
        dt = 0 if reset else min(.1, pts - self.pts)
        if reset:
            self.level, self.target, self.cut, self.dark, self.rows, self.col0, self.col1 = .5, .5, 0, 0, 0, 0, 0
        grow = 1 if reset else dt
        ring = lambda cells: max(cells) < BLACK
        self.rows = min(1, self.rows + grow) if ring(y[0] + y[7]) else 0
        edge = [r[i] for r in y for i in (0, 15)]
        self.col0 = min(1, self.col0 + grow) if ring(edge) else 0
        self.col1 = min(1, self.col1 + grow) if ring(edge + [r[i] for r in y for i in (1, 14)]) else 0
        weight = total = bright = 0
        for j, row in enumerate(y):
            for i, v in enumerate(row):
                w = (1 - self.rows if j in (0, 7) else 1) * (1 - self.col0 if i in (0, 15) else 1 - self.col1 if i in (1, 14) else 1)
                weight += w
                total += w * min(v, .55)
                bright += w * smooth(.45, .80, v)
        target = min(1, max(0, .5 + 1.5 * (math.sqrt(total / weight) - .42426) + .35 * max(0, bright - 2) / weight))
        lit = max(map(max, y)) >= BLACK
        self.dark = 0 if lit or reset else min(.5, self.dark + dt)
        if not lit:
            target = .5 if reset or self.dark >= .5 else self.level
        self.cut = max(0, self.cut - dt)
        snap = lit and self.cut <= 0 and abs(target - self.target) > .18
        if reset or snap:
            self.level = target
        else:
            self.level += (target - self.level) * (1 - math.exp(-dt / (RISE if target > self.level else FALL)))
        if lit or reset:
            self.target = target
        if snap and not reset:
            self.cut = .5
        self.pts = pts
        return self.level


full = lambda *rgb: [[0, 0, 16, 8, *rgb]]
gray18 = round(255 * .18 ** (1 / 2.4))
low = full(28, 26, 24) + [[6, 3, 9, 6, 90, 70, 55]]
street = [[0, 0, 16, 4, 120, 130, 150], [0, 4, 16, 8, 90, 85, 70]]
STILLS = {
    "full black": full(0, 0, 0),
    "18 percent gray": full(gray18, gray18, gray18),
    "gray ramp": [[i, 0, i + 1, 8, i * 17, i * 17, i * 17] for i in range(16)],
    "low key": low,
    "snow": full(235, 238, 242) + [[7, 4, 9, 8, 60, 50, 45]],
    "neon": full(12, 8, 24) + [[2, 1, 5, 3, 255, 20, 200], [10, 4, 13, 6, 0, 230, 255]],
    "skin": full(70, 75, 80) + [[5, 2, 11, 8, 205, 155, 130]],
    "street": street,
    "street, 2.39:1 bars": [[0, 1, 16, 4, 120, 130, 150], [0, 4, 16, 7, 90, 85, 70]],
    "street, 4:3 bars": [[2, 0, 14, 4, 120, 130, 150], [2, 4, 14, 8, 90, 85, 70]],
    "one lamp in the dark": full(20, 20, 20) + [[8, 2, 9, 3, 255, 255, 255]],
}


def sequence(fps, length, scene):
    meter, out = Meter(), []
    for n in range(round(length * fps)):
        t = n / fps
        out.append((t, meter.update(t, grid(scene(t)))))
    return out


def at(seq, t):
    return min(seq, key=lambda s: abs(s[0] - t))[1]


g = lambda v: full(v, v, v)
MOVES = {  # scene by time, seconds to check
    "hard cut up": (lambda t: g(60) if t < 1 else g(200), 2.5, (.5, 1.1, 2)),
    "hard cut down": (lambda t: g(200) if t < 1 else g(40), 2.5, (.5, 1.1, 2)),
    "exposure ramp": (lambda t: g(round(80 + 80 * min(1, max(0, t - .5)))), 4, (.5, 1, 1.5, 3.5)),
    "fade to black": (lambda t: g(round(max(0, 120 - 240 * max(0, t - .5)))), 4, (.5, 3.9)),
    "bars appear": (lambda t: street if t < .5 else STILLS["street, 2.39:1 bars"], 4, (.4, 3.9)),
}


def build():
    return {"stills": [{"name": n, "scene": s, "level": round(Meter().update(0, grid(s)), 5)} for n, s in STILLS.items()],
            "moves": [{"name": n, "fps": fps, "checks": [[t, round(at(sequence(fps, length, scene), t), 5)] for t in times],
                       "frames": [[round(k / fps, 6), scene(k / fps)] for k in range(round(length * fps))] if fps == 24 else []}
                      for n, (scene, length, times) in MOVES.items() for fps in (24, 30, 60)]}


if "--write" in sys.argv:
    data = build()
    FILE.write_text("{\n" + ",\n".join('"%s": [\n%s\n]' % (k, ",\n".join(json.dumps(x, separators=(",", ":")) for x in v))
                                        for k, v in data.items()) + "\n}\n", encoding="utf-8")
assert json.loads(FILE.read_text(encoding="utf-8")) == json.loads(json.dumps(build())), "run test-sdr-meter.py --write"

level = {s["name"]: s["level"] for s in build()["stills"]}
assert abs(level["18 percent gray"] - .5) < .005, "18% gray is neutral"
assert level["full black"] == .5, "black without history is neutral"
assert level["low key"] < level["neon"] < level["street"] < level["gray ramp"] < level["snow"], "levels follow the light"
for bars in ("street, 2.39:1 bars", "street, 4:3 bars"):
    assert abs(level[bars] - level["street"]) < .005, "black bars do not count"
lamp, without = level["one lamp in the dark"], Meter().update(0, grid(g(20)))
assert lamp - without < .18, "one small light does not count as a bright scene"

headroom = lambda v: min(1.25, max(.65, 1 - .45 * (v - .5)))
for name, (scene, length, times) in MOVES.items():
    runs = [sequence(fps, length, scene) for fps in (24, 30, 60)]
    for t in times:
        values = [at(r, t) for r in runs]
        assert max(values) - min(values) < .03, (name, t, values)
    steps = [abs(headroom(b[1]) - headroom(a[1])) for r in runs for a, b in zip(r, r[1:])]
    if name == "exposure ramp":
        assert max(steps) < .01, "no visible step in a smooth change"
        for r in runs:
            assert all(a[1] <= b[1] + 1e-9 for a, b in zip(r, r[1:])), "a rising scene never pumps"
cut = sequence(24, 2.5, MOVES["hard cut up"][0])
assert abs(at(cut, 1) - at(cut, 2)) < .001, "a cut is followed on its first frame"
fade = sequence(24, 4, MOVES["fade to black"][0])
assert abs(fade[-1][1] - .5) < .02, "black eases back to neutral"
hold = Meter()
first = hold.update(1, grid(g(60)))
assert hold.update(1, grid(g(70))) == first, "a paused frame holds"
assert hold.update(5, grid(g(200))) == Meter().update(0, grid(g(200))), "a seek starts again"

# Both shaders carry the constants of this model.
android = (ROOT / "android/app/src/main/java/com/knikt/apltv/SdrSceneMeter.java").read_text(encoding="utf-8")
windows = (ROOT / "windows/WindowsSdrShader.cs").read_text(encoding="utf-8")
windows = windows[windows.index("string BuildSceneMeter("):]
flat = lambda s: re.sub(r"\s+", " ", s)
for term in ("0.0008", "min(v, 0.55)", "smoothstep(0.45, 0.80, v)", "0.5 + 1.5 * (sqrt(sum / weight) - 0.42426)",
             "0.35 * max(0.0, bright - 2.0) / weight", "> 0.18"):
    assert term in flat(android) and term in flat(windows), term
assert "RISE = 0.15, FALL = 0.5" in android and "? 0.15 : 0.5" in windows
print(f"SDR scene meter: {len(level)} scenes and {len(MOVES)} sequences at 24, 30 and 60 fps passed")
