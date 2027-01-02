"""The signed description of a Windows release (read by windows/UpdatePackage.cs). See windows/SIGNING.md.

    make   <package.zip> <version> <commit> <out.json>   describe the finished package
    sign   <manifest.json>                               writes <manifest.json>.sig with the key in AURA_UPDATE_SIGNING_KEY
    pinned                                               exit code 0 when this version trusts a key, 1 when it trusts none
    public <private-key.pem>                             the entry for windows/update-keys.json

The private key is only ever read from the environment or a file outside the repository, and never printed.
"""
import base64, hashlib, json, os, re, subprocess, sys, zipfile
from pathlib import Path

KEYS = Path(os.environ.get("AURA_UPDATE_KEYS") or Path(__file__).resolve().parents[1] / "windows" / "update-keys.json")


def openssl(*args, data=None):
    p = subprocess.run(["openssl", *args], input=data, capture_output=True)
    if p.returncode:
        sys.exit("openssl " + args[0] + " failed")      # its own message could quote the key file
    return p.stdout


def public_of(pem):
    return base64.b64encode(openssl("pkey", "-in", "/dev/stdin" if isinstance(pem, bytes) else pem, "-pubout", "-outform", "DER",
                                    data=pem if isinstance(pem, bytes) else None)).decode()


def pinned():
    return {k["spki"]: k["id"] for k in json.loads(KEYS.read_text(encoding="utf-8"))["keys"]}


def make(package, version, commit, out):
    if not re.fullmatch(r"\d+(\.\d+){3}", version):
        sys.exit("odd version " + version)
    body = Path(package).read_bytes()
    with zipfile.ZipFile(package) as z:
        files = [i for i in z.infolist() if not i.filename.replace("\\", "/").endswith("/")]
    manifest = {"schema": 1, "type": "aura-tv-windows-update", "platform": "windows", "arch": "x64", "version": version,
                "asset": "aura-tv-windows-x64-" + version + ".zip", "size": len(body), "sha256": hashlib.sha256(body).hexdigest(),
                "files": len(files), "expanded": sum(i.file_size for i in files), "commit": commit}
    Path(out).write_bytes((json.dumps(manifest, indent=1) + "\n").encode())


def sign(manifest):
    pem = (os.environ.get("AURA_UPDATE_SIGNING_KEY") or "").strip()
    if not pem:
        sys.exit("AURA_UPDATE_SIGNING_KEY is not set, and this version trusts only signed updates")
    pem = (pem + "\n").encode()
    key = pinned().get(public_of(pem))
    if not key:
        sys.exit("AURA_UPDATE_SIGNING_KEY is not one of the keys in windows/update-keys.json")
    sig = openssl("dgst", "-sha256", "-sign", "/dev/stdin", str(manifest), data=pem)
    Path(str(manifest) + ".sig").write_text(json.dumps({"signatures": [{"key": key, "sig": base64.b64encode(sig).decode()}]}) + "\n", encoding="utf-8")


if __name__ == "__main__":
    what, args = (sys.argv[1:2] or [""])[0], sys.argv[2:]
    if what == "make" and len(args) == 4: make(*args)
    elif what == "sign" and len(args) == 1: sign(*args)
    elif what == "pinned": sys.exit(0 if pinned() else 1)
    elif what == "public" and len(args) == 1: print(json.dumps({"id": "choose-a-name", "spki": public_of(args[0])}))
    else: sys.exit(__doc__)
