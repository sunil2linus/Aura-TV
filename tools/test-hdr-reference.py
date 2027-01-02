"""The HDR to SDR picture of RgbToneMap.java computed on the CPU, from the formulas of BT.2100 and ST 2084.
hdr-reference.csv is the shared expectation: t-hdr-shaders.js runs the real shader against it. --write remakes it."""
from math import exp, isclose, log
from pathlib import Path
import sys

shader = (Path(__file__).resolve().parents[1] / "android/app/src/main/java/com/knikt/apltv/RgbToneMap.java").read_text(encoding="utf-8")
A = .17883277
B = 1 - 4 * A
C = .5 - A * log(4 * A)
LUMA = (.2627, .6780, .0593)
TO_709 = ((1.660491, -.587641, -.072850), (-.124550, 1.132900, -.008350), (-.018151, -.100579, 1.118730))
for term in ("0.55991073", "0.17883277", "0.28466892", "1000.0 * scene * (ys > 1e-6 ? pow(ys, 0.2) : 0.0)", "203.0 / uPeak", "knee / uPeak"):
    assert term in shader, "update the reference for shader changes: " + term
assert isclose(B, .28466892, abs_tol=5e-9) and isclose(C, .55991073, abs_tol=5e-9)


def hlg_scene(e):
    return e * e / 3 if e <= .5 else (exp((e - C) / A) + B) / 12


def hlg(code):
    scene = [hlg_scene(v) for v in code]
    ys = sum(k * v for k, v in zip(LUMA, scene))
    return [1000 * ys ** .2 * v if ys else 0 for v in scene]


def pq(code):
    def one(v):
        p = v ** (32 / 2523)
        return 10000 * (max(p - 3424 / 4096, 0) / (2413 / 128 - 2392 / 128 * p)) ** (16384 / 2610)
    return [one(v) for v in code]


def pq_code(nits):
    p = (nits / 10000) ** (2610 / 16384)
    return ((3424 / 4096 + 2413 / 128 * p) / (1 + 2392 / 128 * p)) ** (2523 / 32)


def tone(light, white, peak):
    """Neutral trims, fixed scene, Rec.709 output with gamma 2.2."""
    y = sum(k * v for k, v in zip(LUMA, light))
    rgb = [sum(k * v for k, v in zip(row, light)) for row in TO_709]
    knee = 203 * (1 - white) / (white - 203 / peak)
    scale = (1 + knee / peak) / (y + knee)
    gray = min(1, max(0, y * scale))
    delta = [(v - y) * scale for v in rgb]
    hi, lo = max(1e-5, max(delta)), max(1e-5, -min(delta))
    use = max(hi / max(1e-6, 1 - gray), lo / max(1e-6, gray))
    over = max(0, use - .85)
    keep = 1 - over * over / ((over + .15) * max(.85, use))
    return [min(1, max(0, gray + d * keep)) ** (1 / 2.2) for d in delta]


# The two halves of the inverse OETF meet, and the whole curve rises.
assert isclose(.5 ** 2 / 3, (exp((.5 - C) / A) + B) / 12, abs_tol=1e-8)
ramp = [hlg([i / 4096] * 3)[0] for i in range(4097)]
assert ramp[0] == 0 and isclose(ramp[-1], 1000, abs_tol=1e-3) and all(a < b for a, b in zip(ramp, ramp[1:]))
# BT.2408: 75% HLG is 203 cd/m2, as 58% PQ is. Both land on the chosen paper white.
assert isclose(hlg([.75] * 3)[0], 203, abs_tol=.3) and isclose(pq([.5806] * 3)[0], 203, abs_tol=.3)
for white in (.55, .60, .75, .90):
    for light, peak in ((hlg([.75] * 3), 1000), ([203] * 3, 10000), ([203] * 3, 4000), ([203] * 3, 1000), ([203] * 3, 600)):
        assert isclose(tone(light, white, peak)[0], white ** (1 / 2.2), abs_tol=1e-3)
    for peak in (600, 1000, 4000, 10000):
        out = [tone([peak * (i / 1024) ** 4] * 3, white, peak)[0] for i in range(1025)]
        assert out[0] == 0 and isclose(out[-1], 1) and all(a < b for a, b in zip(out, out[1:])), (white, peak)
        # Above a level that the film declared too low: white, never folded back
        assert all(v == 1 for v in tone([peak * 2] * 3, white, peak))
# Read as PQ, HLG white would be 10,000 cd/m2 and mid gray far too dark: the two must never share a curve.
assert pq([.75] * 3)[0] > 4 * hlg([.75] * 3)[0] and pq([.38] * 3)[0] < hlg([.38] * 3)[0]

CODES = {"black": (0, 0, 0), "near black": (13, 13, 13), "gray 18%": (97, 97, 97), "breakpoint below": (127, 127, 127),
         "breakpoint above": (128, 128, 128), "diffuse white": (191, 191, 191), "highlight": (224, 224, 224), "peak": (255, 255, 255),
         "skin": (158, 138, 125), "dark skin": (100, 82, 72), "red": (191, 40, 20), "green": (60, 191, 40), "blue": (30, 40, 191),
         "pure red": (255, 0, 0), "pure green": (0, 255, 0), "pure blue": (0, 0, 255), "sunset": (240, 170, 60), "sky": (120, 150, 185)}
rows = []
for signal, peaks in (("hlg", (1000,)), ("pq", (1000, 4000, 10000))):
    for peak in peaks:
        for white in (.60, .75, .90):
            for name, code in CODES.items():
                light = (hlg if signal == "hlg" else pq)([v / 255 for v in code])
                rows.append(",".join([signal, name, *map(str, code), "%g" % white, str(peak), *("%.6f" % v for v in tone(light, white, peak))]))
text = "signal,name,r,g,b,white,peak,outR,outG,outB\n" + "\n".join(rows) + "\n"
file = Path(__file__).with_name("hdr-reference.csv")
if "--write" in sys.argv:
    file.write_text(text, encoding="utf-8", newline="")
assert file.read_text(encoding="utf-8") == text, "run test-hdr-reference.py --write"
print(len(rows), "HDR reference colors passed, HLG and PQ with peaks from 600 to 10,000 cd/m2")
