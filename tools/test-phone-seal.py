"""The Android phone pages, made as tools/make-android.py makes them: each encrypts its form, and the app's own class opens it."""
import base64
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
from phone_pages import protect_form

ROOT = Path(__file__).resolve().parents[1]
SEAL = (ROOT / "tools/ios-pairing/phone-seal.js").read_text(encoding="utf-8")
PAGES = """
global.APLTV_NO_START = true;
const {phonePage} = require(process.argv[1]);
process.stdout.write(JSON.stringify(['en-US', 'fr-FR', 'pl-PL', 'it-IT'].map(l => phonePage(l, 'TESTCODE', true))), () => process.exit(0));
"""
RUN = """
const vm = require('node:vm'), {webcrypto} = require('node:crypto');
const {pages, key, form} = JSON.parse(require('node:fs').readFileSync(0, 'utf8'));
process.stdout.write(JSON.stringify(pages.map(html => {
    const scripts = [...html.matchAll(/<script>([\\s\\S]*?)<\\/script>/g)].map(m => new vm.Script(m[1]));
    if (scripts.length !== 2) throw new Error('scripts: ' + scripts.length);
    let warned = '', cleaned = '';
    const context = {window: {}, crypto: webcrypto, TextEncoder, Uint8Array, atob, btoa,
        location: {hash: '#' + key, pathname: '/', search: '?k=TESTCODE'},
        history: {replaceState: (a, b, url) => { cleaned = url; }},
        document: {createElement: () => ({}), getElementById: () => ({before: p => { warned = p.textContent; }})}};
    scripts[0].runInNewContext(context);
    if (cleaned !== '/?k=TESTCODE' || !/trusted Wi-Fi/.test(warned)) throw new Error('page: ' + cleaned + warned);
    return JSON.parse(context.window.sealSubmission(form)).sealed;
})));
"""

key = base64.b64encode(os.urandom(32)).decode()
form = {"k": "TESTCODE", "type": "xtream", "pass": "test + / = é", "tbKey": "synthetic"}
raw = subprocess.check_output(["node", "-e", PAGES, str(ROOT / "app/service/service.js")], encoding="utf-8")
pages = [protect_form(t, "phone", SEAL) for t in json.loads(raw)]
assert not any("x.send(JSON.stringify(b))" in t for t in pages)
sealed = json.loads(subprocess.check_output(["node", "-e", RUN], input=json.dumps(dict(pages=pages, key=key, form=form)), encoding="utf-8"))
try:
    protect_form("<html>changed</html>", "phone", SEAL)
    raise AssertionError("an unexpected page must stop the build")
except SystemExit:
    pass
with tempfile.TemporaryDirectory() as out:
    subprocess.check_call(["javac", "-encoding", "UTF-8", "-d", out, str(ROOT / "android/app/src/main/java/com/knikt/apltv/PhoneSeal.java"),
                           str(ROOT / "tools/PhoneSealChecks.java")])
    text = json.dumps(form, separators=(",", ":"), ensure_ascii=False).encode("utf-8")
    subprocess.check_call(["java", "-cp", out, "com.knikt.apltv.PhoneSealChecks", key, base64.b64encode(text).decode()] + sealed)
