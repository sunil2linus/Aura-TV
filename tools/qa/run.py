"""Run Aura TV checks from this checkout, independent of the current directory."""
import argparse
import json
import os
from pathlib import Path
import shutil
import socket
import subprocess
import sys
import tempfile
import time
from concurrent.futures import ThreadPoolExecutor

ROOT = Path(__file__).resolve().parents[2]
TOOLS = ROOT / "tools"


def suites(folder, pattern):
    # Include a tracked file missing from disk so the run reports a failure.
    files = set(folder.glob(pattern))
    if (ROOT / ".git").exists():
        tracked = subprocess.check_output(
            ["git", "ls-files", "--", (folder.relative_to(ROOT) / pattern).as_posix()],
            cwd=ROOT, text=True)
        files.update(ROOT / line for line in tracked.splitlines() if (ROOT / line).parent == folder)
    if not files:
        raise SystemExit(f"Missing {pattern} under {folder}")
    return sorted(files)


def run(name, commands):
    env = dict(os.environ, PYTHONUTF8="1", APP=str(ROOT / "app"))
    if os.name == "nt" and "QA_BROWSER" not in env:
        if any((Path(env[k]) / "Google/Chrome/Application/chrome.exe").exists()
               for k in ("PROGRAMFILES", "PROGRAMFILES(X86)", "LOCALAPPDATA") if k in env):
            env["QA_BROWSER"] = "chrome"
    if name.startswith("t-"):
        with socket.socket() as port:
            port.bind(("127.0.0.1", 0))
            env["QA_PORT"] = str(port.getsockname()[1])
    start = time.monotonic()
    log = output / (name + ".log")
    ok = True
    with log.open("wb") as stream:
        for cmd in commands:
            try:
                rc = subprocess.run(cmd, cwd=ROOT, env=env, stdout=stream,
                                    stderr=subprocess.STDOUT, timeout=180).returncode
                if rc:
                    ok = False
                    break
            except (OSError, subprocess.TimeoutExpired) as error:
                stream.write(str(error).encode())
                ok = False
                break
    text = log.read_text(encoding="utf-8", errors="replace")
    if name.startswith("t-") and ("[pageerror]" in text or any(
            line.startswith("FAIL") for line in text.splitlines())):
        ok = False
    seconds = round(time.monotonic() - start, 1)
    print("PASS" if ok else "FAIL", name, seconds, "s", flush=True)
    if ok and name == "discovery-sim":
        print(text.strip(), flush=True)
    if not ok:
        print(text[-1200:].encode("ascii", "replace").decode(), flush=True)
    return dict(name=name, passed=ok, seconds=seconds)


def collect(group, temp):
    jobs = []
    if group in ("unit", "all"):
        jobs.append(("check", [[sys.executable, "tools/check.py"]]))
        for pattern, exe in [("test-*.js", "node"), ("test-*.py", sys.executable)]:
            tests = suites(TOOLS, pattern)
            jobs.extend((p.name, [[exe, str(p)]]) for p in tests)
        jobs.append(("ProviderTrafficChecks", [
            ["javac", "-encoding", "UTF-8", "-d", temp,
             "android/app/src/main/java/com/knikt/apltv/ProviderTraffic.java",
             "tools/ProviderTrafficChecks.java"],
            ["java", "-cp", temp, "com.knikt.apltv.ProviderTrafficChecks"]]))
        jobs.append(("AccountKeyChecks", [
            ["javac", "-encoding", "UTF-8", "-d", temp + "/keys",
             "android/app/src/main/java/com/knikt/apltv/AccountKey.java", "tools/AccountKeyChecks.java"],
            ["java", "-cp", temp + "/keys", "com.knikt.apltv.AccountKeyChecks"]]))
        jobs.append(("object-stream", [
            ["javac", "-encoding", "UTF-8", "-d", temp + "/objects",
             "android/app/src/main/java/com/knikt/apltv/ObjectStream.java", "tools/ObjectStreamChecks.java"],
            ["java", "-cp", temp + "/objects", "com.knikt.apltv.ObjectStreamChecks"]]))
        # The Windows parts that need no Windows. GitHub's runners have the SDK.
        if shutil.which("dotnet"):
            app = temp + "/dotnet/bin/portable/debug/portable.dll"
            steps = [["dotnet", "build", "tools/qa/windows/portable/portable.csproj", "-v", "q", "--artifacts-path", temp + "/dotnet"], ["dotnet", app]]
            if os.name == "posix" and shutil.which("openssl"):
                steps.append([sys.executable, "tools/windows-update-signing-check.py", app])
            jobs.append(("windows-portable", steps))
        else:
            print("SKIP windows-portable (no .NET SDK)", flush=True)
    if group == "discovery":
        jobs.extend((name, [["node", "tools/" + name]]) for name in
                    ("test-discovery.js", "test-vod.js", "test-later-seasons.js", "test-p1-p5-boot-cache.js"))
    if group in ("discovery", "all"):
        jobs.append(("discovery-sim", [["node", "tools/qa/discovery-sim.js", "app/js/stremio.js", "330"]]))
    if group in ("all", "ios"):
        jobs.append(("ios-pairing", [[sys.executable, "tools/qa/ios-helper.py"]]))
    if group in ("all", "browser"):
        tests = suites(TOOLS / "ui-qa", "t-*.js")
        jobs.extend((p.name, [["node", str(p)]]) for p in tests)
    if group == "windows":
        jobs.append(("windows-integration", [[sys.executable, "tools/qa/windows/run.py"]]))
    return jobs


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("group", choices=["unit", "browser", "ios", "discovery", "windows", "all"], nargs="?", default="all")
    parser.add_argument("--jobs", type=int, choices=range(1, 5), default=1)
    parser.add_argument("--match", default="", help="only run names containing this string")
    parser.add_argument("--list", action="store_true")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as temp:
        jobs = [(name, cmd) for name, cmd in collect(args.group, temp) if args.match in name]
        if not jobs:
            parser.error("No matching tests")
        if args.list:
            print(*[name for name, _ in jobs], sep="\n")
            sys.exit()
        output = TOOLS / "qa" / "results" / (time.strftime("%Y%m%d-%H%M%S") + "-" + str(os.getpid()))
        output.mkdir(parents=True)
        print(len(jobs), "checks. Logs in", output, flush=True)
        with ThreadPoolExecutor(max_workers=args.jobs) as pool:
            results = list(pool.map(lambda job: run(*job), jobs))
        (output / "report.json").write_text(json.dumps(results, indent=2), encoding="utf-8")
        failures = [r["name"] for r in results if not r["passed"]]
        print(len(results) - len(failures), "passed,", len(failures), "failed", *failures)
        sys.exit(bool(failures))
