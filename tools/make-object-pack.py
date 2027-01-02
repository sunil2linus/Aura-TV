"""The optional Atmos headphone pack for Android: packs the built libraries, or pins a published pack.

    make-object-pack.py pack <folder> <pack.zip>   the files of tools/object-pack/build.sh, in the app's order
    make-object-pack.py pins <pack.zip>            prints the sizes and hashes for ObjectAudioPack.java
    make-object-pack.py check <pack.zip>           fails unless the app would accept this pack
"""
import hashlib, re, sys, zipfile
from pathlib import Path

NAMES = ("liborender.so", "libharletty_dolby_bridge.so", "libauraobjects.so", "LICENSES.txt")
JAVA = Path(__file__).resolve().parents[1] / "android/app/src/main/java/com/knikt/apltv/ObjectAudioPack.java"


def pins(path):
    with zipfile.ZipFile(path) as z:
        if tuple(z.namelist()) != NAMES:
            sys.exit("unexpected files: " + ", ".join(z.namelist()))
        data = [z.read(n) for n in NAMES]
    return [len(d) for d in data], [hashlib.sha256(d).hexdigest().upper() for d in data], path.stat().st_size


if len(sys.argv) == 4 and sys.argv[1] == "pack":
    with zipfile.ZipFile(sys.argv[3], "x", zipfile.ZIP_DEFLATED, compresslevel=9) as out:
        for name in NAMES:
            info = zipfile.ZipInfo(name)      # a fixed date: the same files give the same pack
            info.compress_type = zipfile.ZIP_DEFLATED
            out.writestr(info, (Path(sys.argv[2]) / name).read_bytes())
    print("packed", sys.argv[3], Path(sys.argv[3]).stat().st_size, "bytes")
elif len(sys.argv) == 3 and sys.argv[1] in ("pins", "check"):
    sizes, hashes, total = pins(Path(sys.argv[2]))
    if sys.argv[1] == "pins":
        print("DOWNLOAD_BYTES =", total)
        print("SIZES = {", ", ".join(map(str, sizes)), "}")
        print("HASHES = {\n    " + ",\n    ".join('"%s"' % h for h in hashes) + "\n}")
    else:
        text = JAVA.read_text(encoding="utf-8")
        want = [int(n) for n in re.search(r"SIZES = \{([^}]*)\}", text).group(1).split(",")]
        size = int(re.search(r"DOWNLOAD_BYTES = (\d+)", text).group(1))
        if re.findall(r'"([A-F0-9]{64})"', text) != hashes or want != sizes or size != total:
            sys.exit("this pack is not the one pinned in ObjectAudioPack.java")
        print("the app accepts this pack")
else:
    sys.exit(__doc__)
