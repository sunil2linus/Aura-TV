"""Numerical regression checks for RgbToneMap's linear-light curve and soft gamut boundary."""
from math import isclose
from pathlib import Path

shader = (Path(__file__).resolve().parents[1] / "android/app/src/main/java/com/knikt/apltv/RgbToneMap.java").read_text(encoding="utf-8")
for fragment in ["203.0 * (1.0 - uWhite)", "1.0 + 0.46 * uAdaptive * scene", "over + 0.15", "36.0 * gray", "uMid * gray", "uGamma - 1.0"]:
    assert fragment in shader, "update the reference equations for shader changes"


def curve(nits, white, shadows, scene, mid=0, gamma=22):
    knee = 203 * (1 - white) / (white - .0203) * (1 + .46 * scene)
    gray = nits * (1 + knee * .0001) / (nits + knee)
    gray *= 1 + .85 * shadows * (1 - gray) / (1 + 36 * gray)**2
    gray *= 1 + .4 * mid * gray * (1 - gray)**2
    return gray * max(.00001, gray)**(gamma / 22 - 1)


for percent in (55, 60, 70, 75, 80, 85, 90):
    white = percent / 100
    assert isclose(curve(203, white, 0, 0), white)
    for recovery in range(4):
        for scene in (-.5, -.25, 0, .25, .5):
            values = [curve(10000 * (i / 4096)**4, white, recovery, scene) for i in range(4097)]
            assert values[0] == 0 and isclose(values[-1], 1)
            assert all(a < b for a, b in zip(values, values[1:]))
assert curve(4, .75, 3, 0) > curve(4, .75, 0, 0)
assert curve(40, .75, 0, -.5) > curve(40, .75, 0, .5)
# Exhaustive UI grid, including the two extreme scene gains. Test monotonicity
# in nits with extra sampling density near black. No brightness combination may
# create crushed zeroes, a lifted black floor, a reversal, or a clipped plateau.
cases = 0
for white in (.60, .70, .75, .80, .85, .90):
    for scene in (-.5, 0, .5):
        for shadows in range(4):
            for mid in range(-3, 4):
                for gamma in range(18, 26):
                    values = [curve(10000 * (i / 512)**4, white, shadows, scene, mid, gamma) for i in range(513)]
                    assert values[0] == 0 and isclose(values[-1], 1)
                    assert all(a < b for a, b in zip(values, values[1:]))
                    cases += 1
assert curve(.5, .75, 2, 0) > curve(.5, .75, 1, 0) > curve(.5, .75, 0, 0)
assert curve(40, .75, 0, 0, 1) > curve(40, .75, 0, 0) > curve(40, .75, 0, 0, -1)
assert curve(40, .75, 0, 0, 0, 21) > curve(40, .75, 0, 0) > curve(40, .75, 0, 0, 0, 23)
prev = 0
for i in range(100001):
    utilization = i / 1000
    over = max(0, utilization - .85)
    compressed = utilization * (1 - over**2 / ((over + .15) * max(.85, utilization)))
    assert prev <= compressed <= 1
    if utilization <= .85:
        assert utilization == compressed
    prev = compressed
print(cases,"control combinations, 140 monotone tone curves and 100,001 gamut samples passed")

# SDR contrast operates on linear RGB. The largest component bounds the
# available headroom, so saturated colors cannot be clipped by the lift.
assert "0.20 + 0.42 * headroom * smoothstep(0.28, 0.82, y)" in shader
assert "1.0 + contrast * (1.0 - peak) * lift" in shader
assert "blackTight" not in shader
for level in range(11):
    for room in (.65, 1, 1.25):
        for relative_y in (.0722, .2126, .7152, 1):
            previous = -1
            for step in range(4097):
                peak = step / 4096
                t = min(1, max(0, (relative_y * peak - .28) / .54))
                lift = .20 + .42 * room * t * t * (3 - 2 * t)
                mapped = peak * (1 + level / 10 * (1 - peak) * lift)
                assert peak <= mapped <= 1 and mapped > previous
                if level == 0 or step in (0, 4096):
                    assert mapped == peak
                previous = mapped
print("132 Android SDR ramps passed with black, white, monotonicity and brightness preserved")

# Projector lift scales the three linear channels together based on the
# brightest component. Test every slider step across the full 10-bit range.
assert "0.8 * brightness * (1.0 - max(lin.r, max(lin.g, lin.b)))" in shader
assert "float brightness = original ? 0.0 : uSdrBrightness" in shader
for level in range(11):
    last = -1
    for code in range(1024):
        peak = (code / 1023) ** 2.2
        output = peak * (1 + .8 * (level / 10) * (1 - peak))
        assert last < output <= 1 and output >= peak
        if level == 0 or code in (0, 1023):
            assert output == peak
        last = output
print("11 projector brightness curves passed")

# Both renderers and the fast Windows LUT must agree at neutral scene exposure.
windows = (Path(__file__).resolve().parents[1] / "windows/WindowsSdrShader.cs").read_text(encoding="utf-8")
for term in ["0.20 + 0.42 * headroom * smoothstep(0.28, 0.82, y)",
             "0.8 * brightness * (1.0 - max(lin.r, max(lin.g, lin.b)))",
             "clamp(1.0 - 0.45 * scene, 0.65, 1.25)"]:
    assert term in shader and term in windows
reference = Path(__file__).with_name("sdr-reference.csv").read_text().splitlines()[1:]
assert len(reference) == 24
for row in reference:
    gray, contrast, brightness, expected = map(float, row.split(","))
    t = min(1, max(0, (gray - .28) / .54))
    y = gray * (1 + contrast / 100 * (1 - gray) * (.20 + .42 * t * t * (3 - 2 * t)))
    y *= 1 + .8 * brightness / 100 * (1 - y)
    assert isclose(y, expected, abs_tol=1e-8), row
print("24 shared SDR reference levels passed")
