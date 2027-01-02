"""Writes LICENSES.txt for the Atmos headphone pack: what is in it, where its source is, and the
licence text of every crate linked into it.

    notices.py <output> <rust version> <target> <folder>:<package>:<tag>:<commit>...
"""
import json, os, re, subprocess, sys

out, rust, target = sys.argv[1:4]
crates = {}
heads = []
for spec in sys.argv[4:]:
    folder, package, tag, sha = spec.rsplit(":", 3)
    heads.append((package, tag, sha, open(os.path.join(folder, "LICENSE"), encoding="utf-8").read()))
    meta = json.loads(subprocess.check_output(
        ["cargo", "+" + rust, "metadata", "--locked", "--format-version", "1", "--filter-platform", target], cwd=folder))
    info = {p["id"]: p for p in meta["packages"]}
    deps = {n["id"]: n["deps"] for n in meta["resolve"]["nodes"]}
    todo, seen = [i for i, p in info.items() if p["name"] == package], set()
    if not todo:
        sys.exit("no package " + package)
    while todo:
        i = todo.pop()
        if i in seen:
            continue
        seen.add(i)
        # only what is linked in: not build scripts' or tests' dependencies
        todo += [d["pkg"] for d in deps[i] if any(k["kind"] is None for k in d["dep_kinds"])]
        p = info[i]
        texts = {}
        base = os.path.dirname(p["manifest_path"])
        for name in sorted(os.listdir(base)):
            if re.match(r"(licen[cs]e|copying|notice|unlicense)", name, re.I) and os.path.isfile(os.path.join(base, name)):
                texts[name] = open(os.path.join(base, name), encoding="utf-8", errors="replace").read().strip()
        crates[(p["name"], p["version"])] = (p["license"] or "see its licence file", p["repository"] or "", texts)

with open(out, "w", encoding="utf-8", newline="\n") as f:
    f.write("""Aura TV: optional Atmos headphone pack for Android (arm64)

liborender.so                 Omniphony, GPL-3.0-or-later, https://github.com/mgth/Omniphony
libharletty_dolby_bridge.so   harletty-bridge, GPL-3.0-or-later, https://github.com/harletty/harletty-bridge
libauraobjects.so             Aura TV's JNI layer, MIT, linked to liborender.so

The pack as a whole is distributed under the GNU General Public License, version 3 or later, without
any warranty. Its complete source, with the change made to Omniphony and the build script, is the
"-source.tar.xz" file next to the pack on
https://github.com/sunil2linus/Aura-TV/releases/tag/aura-objects-android-v1

Neither project is affiliated with Aura TV or with Dolby Laboratories. Dolby and Dolby Atmos are
trademarks of Dolby Laboratories.

Built from:
""")
    for package, tag, sha, _ in heads:
        f.write("  %s %s (%s)\n" % (package, tag, sha))
    f.write("\n\n==== GNU General Public License ====\n\n" + heads[0][3].strip() + "\n\n\n==== Crates linked in ====\n\n")
    for (name, version), (lic, repo, _) in sorted(crates.items()):
        f.write("%s %s, %s%s\n" % (name, version, lic, ", " + repo if repo else ""))
    shown = {heads[0][3].strip(): "GNU General Public License"}
    for (name, version), (_, _, texts) in sorted(crates.items()):
        for file, text in texts.items():
            if text in shown:
                f.write("\n\n==== %s %s, %s: same text as %s ====\n" % (name, version, file, shown[text]))
            else:
                shown[text] = "%s %s, %s" % (name, version, file)
                f.write("\n\n==== %s ====\n\n%s\n" % (shown[text], text))
    kemar = "renderer/src/binaural/data/saf_kemar.LICENSE"      # the built-in head measurements are data, not a crate
    for spec in sys.argv[4:]:
        path = os.path.join(spec.rsplit(":", 3)[0], kemar)
        if os.path.exists(path):
            f.write("\n\n==== KEMAR head measurements (saf_kemar) ====\n\n" + open(path, encoding="utf-8").read().strip() + "\n")
print(len(crates), "crates listed in", out)
