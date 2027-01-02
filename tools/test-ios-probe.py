"""Runs ios/AuraTV/MediaProbe.swift against a server that behaves in every way a link can. Needs Swift (GitHub's Linux
and Mac machines have it); elsewhere it says so and checks nothing."""
import http.server
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import urllib.parse

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
MP4 = b"\0\0\0\x20ftypisom" + b"\0" * 4096
MASTER = '#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=9000000,CODECS="%s"\nvideo/1.m3u8\n'
seen = {}


class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def answer(self, status, body, mime="application/octet-stream", **headers):
        self.send_response(status)
        self.send_header("Content-Type", mime)
        self.send_header("Content-Length", str(len(body)))
        for k, v in headers.items():
            self.send_header(k.replace("_", "-"), v)
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        path, _, query = self.path.partition("?")
        seen.setdefault(path, []).append({k.lower(): v for k, v in self.headers.items()})
        try:
            self.reply(path, query)
        except (BrokenPipeError, ConnectionResetError):
            seen.setdefault("closed", []).append(path)

    def reply(self, path, query):
        text = "text/plain"
        if path == "/partial":
            self.answer(206, MP4, Content_Range="bytes 0-%d/900000000" % (len(MP4) - 1))
        elif path in ("/endless", "/noise"):
            self.send_response(200)
            self.send_header("Content-Length", "900000000")
            self.end_headers()
            self.wfile.write(MP4 if path == "/endless" else b"\x01" * 4096)
            for _ in range(20000):
                self.wfile.write(b"\x01" * 16384)
        elif path == "/mkv":
            self.answer(200, b"\x1a\x45\xdf\xa3" + b"\0" * 2000)
        elif path == "/forbidden":
            self.answer(403, MP4)
        elif path == "/middle":
            self.answer(206, MP4, Content_Range="bytes 500-5000/900000000")
        elif path == "/slow":
            time.sleep(4)
            self.answer(200, MP4)
        elif path == "/trickle":
            self.send_response(200)
            self.end_headers()
            for _ in range(60):
                self.wfile.write(b"\0")
                time.sleep(0.1)
        elif path == "/loop":
            self.answer(302, b"", Location="/loop")
        elif path == "/moved":
            self.answer(302, b"", Location="/partial")
        elif path == "/away":
            self.answer(302, b"", Location=urllib.parse.parse_qs(query)["to"][0] + "/elsewhere")
        elif path == "/elsewhere":
            self.answer(200, MP4)
        elif path == "/master":
            self.answer(200, (MASTER % "hvc1.2.4.L153,ec-3").encode(), text)
        elif path == "/master-aac":
            self.answer(200, (MASTER % "avc1.640028,mp4a.40.2").encode(), text)
        elif path == "/master-av1":
            self.answer(200, (MASTER % "av01.0.08M.10,ec-3").encode(), text)
        elif path == "/huge":
            self.answer(200, (MASTER % "avc1.640028,ec-3").encode() + b"#EXT-X-SESSION-DATA:DATA-ID=\"x\"\n" * 9000, text)
        elif path == "/media":
            self.answer(200, b"#EXTM3U\n#EXTINF:4,\n1.ts\n", text)
        elif path == "/broken":
            self.answer(200, b"<html>#EXTM3U ec-3 #EXT-X-STREAM-INF</html>", text)
        else:
            self.answer(404, b"")


swiftc = shutil.which("swiftc")
if not swiftc:
    print("SKIP iOS media probe (no Swift compiler)")
    sys.exit(0)
servers = [http.server.ThreadingHTTPServer((host, 0), Handler) for host in ("127.0.0.1", "127.0.0.2")]
for server in servers:
    server.daemon_threads = True
    threading.Thread(target=server.serve_forever, daemon=True).start()
home, away = ("http://%s:%d" % server.server_address for server in servers)
with tempfile.TemporaryDirectory() as temp:
    program = os.path.join(temp, "probe")
    subprocess.check_call([swiftc, "-swift-version", "5", "-parse-as-library", "-o", program,
                           os.path.join(ROOT, "ios/AuraTV/MediaProbe.swift"), os.path.join(ROOT, "tools/ios-probe/Probe.swift")])
    env = {k: v for k, v in os.environ.items() if k.lower() not in ("http_proxy", "https_proxy", "all_proxy")}
    code = subprocess.run([program, home, away], env=env, timeout=90).returncode
assert code == 0, "the probe's checks failed"
mine, theirs = seen["/partial"][0], seen["/elsewhere"][0]
assert mine.get("cookie") == "mac=secret" and mine.get("range") == "bytes=0-65535", "the link's own server gets its headers"
assert "cookie" not in theirs and "authorization" not in theirs and theirs.get("user-agent") == "Player/1", "another server gets no account headers: %s" % theirs
assert len(seen["/endless"]) == 1, "one look is one request"
print("iOS media probe: headers and requests passed")
