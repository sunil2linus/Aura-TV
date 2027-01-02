"""Checks the iPhone and iPad picture controls (ios/AuraTV/SdrPicture.swift) against the reference tables that Android and
Windows use. Needs Swift (GitHub's Linux and Mac machines have it); on a Mac the Metal program runs too."""
import os, shutil, subprocess, sys, tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
read = lambda p: open(os.path.join(ROOT, p), encoding="utf-8").read()
# The constants of the curve, the same in Metal as in the checked Swift
metal = read("ios/AuraTV/SdrPictureMetal.swift")
for part in ("0.20 + 0.42 * smoothstep(0.28, 0.82, y)", "0.8 * s.brightness", "s.vibrance * 0.38 * smoothstep(0.012, 0.085, y)", "1.0 - 0.72 * skin"):
    assert part in metal, "the Metal curve differs: " + part
swiftc = shutil.which("swiftc")
if not swiftc:
    print("SKIP iOS picture controls (no Swift compiler)")
    sys.exit(0)
files = ["ios/AuraTV/SdrPicture.swift", "tools/ios-picture/Checks.swift"] + (["ios/AuraTV/SdrPictureMetal.swift"] if sys.platform == "darwin" else [])
with tempfile.TemporaryDirectory() as temp:
    program = os.path.join(temp, "picture")
    subprocess.check_call([swiftc, "-swift-version", "5", "-parse-as-library", "-O", "-o", program] + [os.path.join(ROOT, f) for f in files])
    sys.exit(subprocess.run([program, os.path.join(ROOT, "tools/sdr-reference.csv"), os.path.join(ROOT, "tools/sdr-color-reference.csv")], timeout=120).returncode)
