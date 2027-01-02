"""A release described and signed by tools/windows-update-manifest.py is accepted by the app's own check (C#), with a key
made for this test. Argument: the built portable.dll. Needs openssl and the .NET SDK (run by tools/qa/run.py unit)."""
import json, os, subprocess, sys, tempfile, zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
TOOL = [sys.executable, str(ROOT / "tools/windows-update-manifest.py")]
APP = ["dotnet", sys.argv[1], "--verify-update"]


def run(cmd, env=None):
    return subprocess.run(cmd, capture_output=True, text=True, env={**os.environ, **(env or {})})


with tempfile.TemporaryDirectory() as tmp:
    d = Path(tmp)
    for n in ("a", "b"):
        subprocess.run(["openssl", "genpkey", "-algorithm", "EC", "-pkeyopt", "ec_paramgen_curve:P-256", "-out", d / (n + ".pem")], check=True, capture_output=True)
    entry = json.loads(run([*TOOL, "public", str(d / "a.pem")]).stdout)
    (d / "keys.json").write_text(json.dumps({"keys": [{**entry, "id": "test"}]}))
    (d / "none.json").write_text('{"keys": []}')
    with zipfile.ZipFile(d / "p.zip", "w") as z:
        z.writestr("app/", ""); z.writestr("app/index.html", "page"); z.writestr("AuraTV.exe", "x" * 1000)
    m = d / "m.json"
    assert run([*TOOL, "make", str(d / "p.zip"), "1.5.0.196", "0" * 40, str(m)]).returncode == 0
    got = json.loads(m.read_text())
    assert (got["files"], got["expanded"]) == (2, 1004), got

    keys = {"AURA_UPDATE_KEYS": str(d / "keys.json")}
    assert run([*TOOL, "pinned"], keys).returncode == 0
    assert run([*TOOL, "pinned"], {"AURA_UPDATE_KEYS": str(d / "none.json")}).returncode == 1
    for env, why in (({"AURA_UPDATE_SIGNING_KEY": ""}, "is not set"), ({"AURA_UPDATE_SIGNING_KEY": (d / "b.pem").read_text()}, "is not one of"),
                     ({"AURA_UPDATE_SIGNING_KEY": "nonsense"}, "failed")):
        r = run([*TOOL, "sign", str(m)], {**keys, **env})
        assert r.returncode and why in r.stderr and "PRIVATE" not in r.stderr and not Path(str(m) + ".sig").exists(), r.stderr
    r = run([*TOOL, "sign", str(m)], {**keys, "AURA_UPDATE_SIGNING_KEY": (d / "a.pem").read_text()})
    assert r.returncode == 0 and not r.stdout, r.stderr

    check = [*APP, str(d / "keys.json"), str(m), str(m) + ".sig", "1.5.0.196", "1.5.0.195"]
    r = run(check)
    assert r.returncode == 0, r.stdout + r.stderr
    m.write_bytes(m.read_bytes() + b" ")
    r = run(check)
    assert r.returncode == 1, (r.returncode, r.stdout, r.stderr)
print("Windows release description and signature passed")
