"""Real-app Windows integration test harness for Aura TV.

Builds an isolated copy of windows/ + app/ in a temporary workspace (never touching the
user's real %LOCALAPPDATA%\\AuraTV profile or any running AuraTV.exe), generates a synthetic
colorbars .y4m video on the fly, runs native --self-test (51 assertions), then launches the
real instrumented AuraTV.exe with live WebView2 + live libmpv D3D11 + DWM transparency,
verifying every scenario programmatically and saving screenshots to tools/qa/results/.

Usage:
    python tools/qa/windows/run.py
    python tools/qa/windows/run.py --out path/to/output --keep-work
"""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time

ROOT = Path(__file__).resolve().parents[3]
HARNESS_DIR = Path(__file__).resolve().parent


def find_dotnet():
    found = shutil.which("dotnet")
    if found:
        return found
    default = Path(r"C:\Program Files\dotnet\dotnet.exe")
    if default.exists():
        return str(default)
    raise SystemExit("dotnet SDK not found in PATH or C:\\Program Files\\dotnet\\dotnet.exe")


def generate_colorbars_y4m(dest: Path, width: int = 320, height: int = 180, fps: int = 12, seconds: int = 10):
    """Generate a compact SMPTE-like YUV4MPEG2 (4:2:0) colorbars video with a moving white bar."""
    # 7 vertical bars in BT.709-like YCbCr: White, Yellow, Cyan, Green, Magenta, Red, Blue
    bars = [
        (235, 128, 128),  # White
        (210, 16, 146),   # Yellow
        (170, 166, 16),   # Cyan
        (145, 54, 34),    # Green
        (106, 202, 222),  # Magenta
        (81, 90, 240),    # Red
        (41, 240, 110),   # Blue
    ]
    cw, ch = width // 2, height // 2
    y_row = bytearray(width)
    u_row = bytearray(cw)
    v_row = bytearray(cw)
    for x in range(width):
        y_val, _, _ = bars[(x * len(bars)) // width]
        y_row[x] = y_val
    for cx in range(cw):
        _, u_val, v_val = bars[(cx * len(bars)) // cw]
        u_row[cx] = u_val
        v_row[cx] = v_val

    base_y = bytes(y_row) * height
    base_u = bytes(u_row) * ch
    base_v = bytes(v_row) * ch
    total_frames = fps * seconds

    with dest.open("wb") as f:
        f.write(f"YUV4MPEG2 W{width} H{height} F{fps}:1 Ip A1:1 C420mpeg2\n".encode("ascii"))
        for idx in range(total_frames):
            y_plane = bytearray(base_y)
            # Moving horizontal bright scan bar so every frame differs visually
            bar_y = (idx * 6) % max(1, height - 12)
            start = bar_y * width
            y_plane[start:start + 10 * width] = b"\xeb" * (10 * width)
            f.write(b"FRAME\n")
            f.write(y_plane)
            f.write(base_u)
            f.write(base_v)


def stage_isolated_project(work: Path):
    win_dst = work / "windows"
    app_dst = work / "app"
    shutil.copytree(ROOT / "windows", win_dst, ignore=shutil.ignore_patterns("bin", "obj"))
    shutil.copytree(ROOT / "app", app_dst, ignore=shutil.ignore_patterns("*.local.js"))

    # Patch C# sources in the isolated copy only: sandbox AppData, loopback helper, inject Smoke() hook
    for cs in win_dst.glob("*.cs"):
        text = cs.read_text(encoding="utf-8-sig")
        text = text.replace(
            "Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)",
            'Path.Combine(AppContext.BaseDirectory, "TestProfile")',
        )
        text = text.replace("IPAddress.Any", "IPAddress.Loopback")
        if cs.name == "AuraShell.cs":
            if "internal sealed class AuraShell" not in text:
                raise RuntimeError("Could not locate AuraShell class declaration for partial injection")
            text = text.replace("internal sealed class AuraShell", "internal sealed partial class AuraShell", 1)
            hook_target = "            await InitWebViewAsync();\n            LayoutStage();"
            hook_target_crlf = hook_target.replace("\n", "\r\n")
            if hook_target_crlf in text:
                text = text.replace(hook_target_crlf, hook_target_crlf + "\r\n            await Smoke();", 1)
            elif hook_target in text:
                text = text.replace(hook_target, hook_target + "\n            await Smoke();", 1)
            else:
                raise RuntimeError("Could not locate InitWebViewAsync hook point in AuraShell.cs")
        cs.write_text(text, encoding="utf-8")

    # Drop Smoke.cs partial class into the isolated project
    shutil.copyfile(HARNESS_DIR / "Smoke.cs", win_dst / "Smoke.cs")

    # Disable network update/crash popups in isolated app copy so they don't steal test focus
    app_js = app_dst / "js" / "app.js"
    app_text = app_js.read_text(encoding="utf-8")
    app_text = app_text.replace(
        "if (TV.crash) TV.crash.check(offers); else offers();",
        "/* isolated Windows QA harness: skip update/crash modal */",
    )
    app_js.write_text(app_text, encoding="utf-8")
    return win_dst


def run_harness(out_dir: Path, keep_work: bool, timeout_sec: int) -> int:
    if os.name != "nt":
        print("SKIP: Windows integration harness requires Windows.")
        return 0

    dotnet = find_dotnet()
    out_dir.mkdir(parents=True, exist_ok=True)
    work_ctx = None
    if keep_work:
        work = out_dir / "work"
        if work.exists():
            shutil.rmtree(work)
        work.mkdir(parents=True)
    else:
        work_ctx = tempfile.TemporaryDirectory(prefix="auratv-win-qa-", ignore_cleanup_errors=True)
        work = Path(work_ctx.name)

    try:
        t0 = time.monotonic()
        print(f"[1/4] Staging isolated Windows harness in {work}", flush=True)
        win_dst = stage_isolated_project(work)
        video_path = work / "test.y4m"
        generate_colorbars_y4m(video_path)

        print("[2/4] Building isolated AuraTV.exe (Release)", flush=True)
        build_log = out_dir / "build.log"
        with build_log.open("wb") as bf:
            rc = subprocess.run(
                [dotnet, "build", str(win_dst / "AuraTV.csproj"), "-c", "Release", "--nologo", "-v", "minimal"],
                cwd=work,
                stdout=bf,
                stderr=subprocess.STDOUT,
                timeout=180,
            ).returncode
        if rc != 0:
            print("FAIL: dotnet build failed. Log:")
            print(build_log.read_text(encoding="utf-8", errors="replace")[-2000:])
            return 1

        exe = win_dst / "bin" / "Release" / "net8.0-windows" / "AuraTV.exe"
        if not exe.exists():
            print(f"FAIL: Built executable not found at {exe}")
            return 1

        print("[3/4] Running native --self-test (51 assertions)", flush=True)
        st = subprocess.run([str(exe), "--self-test"], cwd=exe.parent, capture_output=True, text=True, timeout=60)
        (out_dir / "self-test.log").write_text(st.stdout + st.stderr, encoding="utf-8")
        if st.returncode != 0:
            print("FAIL: --self-test failed:")
            print(st.stdout + st.stderr)
            return 1
        print("  " + st.stdout.strip().splitlines()[-1], flush=True)

        print("[4/4] Launching real AuraTV.exe (WebView2 + libmpv D3D11 + real input)", flush=True)
        env = dict(os.environ)
        env["AURATV_QA_OUT"] = str(out_dir)
        env["AURATV_QA_VIDEO"] = str(video_path)
        proc = subprocess.run([str(exe)], cwd=exe.parent, env=env, capture_output=True, text=True, timeout=timeout_sec)
        if proc.stdout or proc.stderr:
            (out_dir / "app-stdio.log").write_text(proc.stdout + proc.stderr, encoding="utf-8")

        report_path = out_dir / "report.jsonl"
        if not report_path.exists():
            print(f"FAIL: {report_path} was not generated (exit code {proc.returncode}).")
            return 1

        steps = []
        for line in report_path.read_text(encoding="utf-8").splitlines():
            line = line.strip()
            if not line:
                continue
            steps.append(json.loads(line))

        required = [
            "mpv_available",
            "boot",
            "settings_nav_and_wheel",
            "search_native_input",
            "field_prompt_modal",
            "ctrl_k_shortcut",
            "fullscreen_enter",
            "home_shelves_mouse",
            "real_mpv_playback",
            "fullscreen_exit_and_mini_player",
            "zero_errors",
        ]
        by_name = {s["step"]: s for s in steps}
        failed = []
        print("\n--- Real Windows App Integration Results ---", flush=True)
        for s in steps:
            tag = "PASS" if s.get("passed") else "FAIL"
            print(f"  [{tag}] {s['step']}", flush=True)
            if not s.get("passed"):
                failed.append(s["step"])
                print("        detail:", json.dumps(s.get("detail"), ensure_ascii=False)[:600], flush=True)
        for req in required:
            if req not in by_name:
                print(f"  [FAIL] {req} (MISSING — harness exited early)", flush=True)
                failed.append(req)

        shots = sorted(p.name for p in out_dir.glob("*.png"))
        elapsed = round(time.monotonic() - t0, 1)
        passed_req = sum(1 for req in required if req in by_name and by_name[req].get("passed"))
        summary = {
            "passed": len(failed) == 0 and proc.returncode == 0,
            "elapsed_s": elapsed,
            "exit_code": proc.returncode,
            "steps_passed": passed_req,
            "steps_required": len(required),
            "steps_failed": failed,
            "screenshots": shots,
            "output_dir": str(out_dir),
        }
        (out_dir / "summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
        print(f"\nScreenshots ({len(shots)}): {', '.join(shots) or 'none (window not foreground)'}", flush=True)
        print(f"Artifacts: {out_dir}", flush=True)
        print(f"Result: {passed_req}/{len(required)} passed in {elapsed}s", flush=True)
        return 0 if summary["passed"] else 1
    finally:
        if work_ctx is not None:
            time.sleep(0.5)
            work_ctx.cleanup()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", help="Output directory for logs and screenshots")
    parser.add_argument("--keep-work", action="store_true", help="Keep temporary build workspace under output dir")
    parser.add_argument("--timeout", type=int, default=120, help="Max runtime in seconds for AuraTV.exe")
    args = parser.parse_args()
    out_dir = Path(args.out) if args.out else (
        ROOT / "tools" / "qa" / "results" / (time.strftime("%Y%m%d-%H%M%S") + "-windows")
    )
    sys.exit(run_harness(out_dir, args.keep_work, args.timeout))


if __name__ == "__main__":
    main()
