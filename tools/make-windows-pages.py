"""The helper pages of app/service/service.js for the Windows app, written to windows/pages (committed, so that building
the app needs no Node). Run it after changing editPage, EDIT_TEXT or ytPage. --check says whether they are up to date."""
import json
import os
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(ROOT, "windows", "pages")
LANGS = {"en": "en-US", "fr": "fr-FR", "es": "es-ES", "pl": "pl-PL", "it": "it-IT"}


def pages():
    js = ("global.APLTV_NO_START=true;var s=require(process.argv[1]),o={yt:s.ytPage(),edit:{}},l=JSON.parse(process.argv[2]);"
          "for(var k in l)o.edit[k]=s.editPage(l[k],'__APLTV_TOKEN__',true);"
          "process.stdout.write(JSON.stringify(o),function(){process.exit(0)});")
    made = json.loads(subprocess.check_output(["node", "-e", js, os.path.join(ROOT, "app", "service", "service.js"), json.dumps(LANGS)], encoding="utf-8"))
    texts, page = {}, None
    for lang, html in made["edit"].items():
        mark = 'var K="__APLTV_TOKEN__",L='
        if html.count(mark) != 1 or html.count("x.send(JSON.stringify(b))") != 1 or html.count("<div id=app></div><script>") != 1:
            sys.exit("editPage has changed: update tools/make-windows-pages.py. Refusing to write an unprotected page.")
        at = html.index(mark) + len(mark)
        text, end = json.JSONDecoder().raw_decode(html[at:])
        texts[lang] = text
        html = html[:at] + '"__APLTV_TEXT__"' + html[at + end:]
        # What the phone sends is encrypted with the key in the QR code, as on the setup page
        html = html.replace("<div id=app></div><script>", "<i id=go></i><div id=app></div><script src=seal></script><script>")
        html = html.replace("x.send(JSON.stringify(b))", "try{x.send(window.sealSubmission(b))}catch(e){$('send').disabled=false;"
                            "$('msg').textContent='Scan the QR code again.'}")
        if page not in (None, html):
            sys.exit("editPage differs between languages outside of its texts")
        page = html
    return {"yt.html": made["yt"], "edit.html": page, "edit-text.json": json.dumps(texts, ensure_ascii=False, indent=0) + "\n"}


stale = []
for name, text in pages().items():
    path = os.path.join(OUT, name)
    if "--check" in sys.argv:
        if not os.path.exists(path) or open(path, encoding="utf-8", newline="").read().replace("\r\n", "\n") != text:
            stale.append(name)
    else:
        os.makedirs(OUT, exist_ok=True)
        open(path, "w", encoding="utf-8", newline="\n").write(text)
if stale:
    sys.exit("windows/pages is out of date (" + ", ".join(stale) + "): run tools/make-windows-pages.py")
print("Windows helper pages " + ("are up to date" if "--check" in sys.argv else "written"))
