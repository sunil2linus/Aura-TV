#!/usr/bin/env python3
"""Compile and execute all Android host JVM check suites (ProviderTraffic, Scraper, HdrEvidence, SdrFormat).

Expects compiled Android classes under android/app/build/intermediates/javac/release/compileReleaseJavaWithJavac/classes
(produced by `gradle -p android :app:compileReleaseJavaWithJavac` or `python3 tools/make-android.py`).
"""
import glob
import os
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]


def find_android_jar():
    candidates = []
    for env in ("ANDROID_HOME", "ANDROID_SDK_ROOT"):
        base = os.environ.get(env)
        if base:
            candidates.extend(sorted(glob.glob(os.path.join(base, "platforms", "android-*", "android.jar")), reverse=True))
    local_app = os.environ.get("LOCALAPPDATA")
    if local_app:
        candidates.extend(sorted(glob.glob(os.path.join(local_app, "Android", "Sdk", "platforms", "android-*", "android.jar")), reverse=True))
    home = Path.home()
    candidates.extend(sorted(glob.glob(str(home / "Android" / "Sdk" / "platforms" / "android-*" / "android.jar")), reverse=True))
    for p in candidates:
        if os.path.isfile(p):
            return p
    return ""


def find_gradle_jars():
    gradle_home = Path(os.environ.get("GRADLE_USER_HOME") or (Path.home() / ".gradle"))
    jars = []
    for pat in ("caches/*/transforms/**/classes.jar", "caches/transforms-*/**/classes.jar", "caches/modules-2/files-2.1/com.google.guava/**/*.jar"):
        jars.extend(str(p) for p in gradle_home.glob(pat) if p.is_file())
    seen, unique = set(), []
    for j in jars:
        if j not in seen:
            seen.add(j)
            unique.append(j)
    return unique


def main():
    app_classes = ROOT / "android" / "app" / "build" / "intermediates" / "javac" / "release" / "compileReleaseJavaWithJavac" / "classes"
    android_jar = find_android_jar()
    if not android_jar:
        sys.exit("android.jar not found (set ANDROID_HOME)")
    if not app_classes.is_dir():
        sys.exit("Compiled Android classes not found: " + str(app_classes))
    cp_parts = [str(app_classes), android_jar] + find_gradle_jars()
    cp = os.pathsep.join(cp_parts)
    checks = [
        ("tools/ProviderTrafficChecks.java", "com.knikt.apltv.ProviderTrafficChecks"),
        ("tools/ScraperChecks.java", "com.knikt.apltv.ScraperChecks"),
        ("tools/HdrEvidenceChecks.java", "com.knikt.apltv.HdrEvidenceChecks"),
        ("tools/SdrFormatChecks.java", "com.knikt.apltv.SdrFormatChecks"),
        ("tools/HdrFormatChecks.java", "com.knikt.apltv.HdrFormatChecks"),
        ("tools/InstallerChecks.java", "com.knikt.apltv.InstallerChecks"),
        ("tools/AndroidSoundstageChecks.java", "com.knikt.apltv.AndroidSoundstageChecks"),
        ("tools/AtmosTracksChecks.java", "com.knikt.apltv.AtmosTracksChecks"),
        ("tools/ObjectStreamChecks.java", "com.knikt.apltv.ObjectStreamChecks"),
        ("tools/AuraSurroundChecks.java", "com.knikt.apltv.AuraSurroundChecks"),
        ("tools/SurroundProcessorChecks.java", "com.knikt.apltv.SurroundProcessorChecks"),
    ]
    with tempfile.TemporaryDirectory() as out_dir:
        sources = [str(ROOT / src) for src, _ in checks] + [str(ROOT / "tools/android-stubs/android/util/SparseArray.java")]
        cmd = ["javac", "--release", "17", "-encoding", "UTF-8", "-cp", cp, "-d", out_dir] + sources
        r = subprocess.run(cmd, cwd=ROOT)
        if r.returncode != 0:
            sys.exit(r.returncode)
        run_cp = out_dir + os.pathsep + cp
        for _, cls in checks:
            print("Running", cls, flush=True)
            rr = subprocess.run(["java", "-cp", run_cp, cls], cwd=ROOT)
            if rr.returncode != 0:
                sys.exit(rr.returncode)
    print("All Android host JVM checks passed")


if __name__ == "__main__":
    main()
