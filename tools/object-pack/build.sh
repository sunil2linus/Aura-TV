#!/usr/bin/env bash
# Builds the optional Atmos headphone pack for Android (arm64) from pinned public sources.
#   tools/object-pack/build.sh <output folder>
# Needs git, rustup, python3 and ANDROID_NDK_HOME (r28c). CI runs it: .github/workflows/build-object-pack.yml
set -euo pipefail

PACK=aura-objects-android-arm64-v1
OMNIPHONY=https://github.com/mgth/Omniphony
OMNIPHONY_TAG=v0.8.0
OMNIPHONY_SHA=0fc72d78179354e673fa28eb218b68ce8663c5d3
HARLETTY=https://github.com/harletty/harletty-bridge
HARLETTY_TAG=v0.10.0
HARLETTY_SHA=e28d54b3171acbda13f27b343c120b48b12d9860
RUST=1.101.0
TARGET=aarch64-linux-android

here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../.." && pwd)"
mkdir -p "$1"
out="$(cd "$1" && pwd)"
work=/tmp/aura-object-pack          # a fixed path: the same sources give the same files
rm -rf "$work"; mkdir -p "$work"
trap 'rm -rf "$work"' EXIT

fetch() {  # url tag sha folder: a moved tag stops the build
  git clone -q --depth 1 --branch "$2" "$1" "$work/$4"
  test "$(git -C "$work/$4" rev-parse HEAD)" = "$3" || { echo "$4: $2 is not $3" >&2; exit 1; }
}
fetch "$OMNIPHONY" "$OMNIPHONY_TAG" "$OMNIPHONY_SHA" Omniphony
fetch "$HARLETTY" "$HARLETTY_TAG" "$HARLETTY_SHA" harletty-bridge
git -C "$work/Omniphony" apply "$here/omniphony-android.patch"
# The engine records its build time: the commit's date keeps rebuilds identical
export SOURCE_DATE_EPOCH="$(git -C "$work/Omniphony" show -s --format=%ct HEAD)"

rustup toolchain install "$RUST" --profile minimal --target "$TARGET"
bin="$ANDROID_NDK_HOME/toolchains/llvm/prebuilt/linux-x86_64/bin"
clang="$bin/${TARGET}29-clang"
export CC_aarch64_linux_android="$clang" AR_aarch64_linux_android="$bin/llvm-ar"
export CARGO_TARGET_AARCH64_LINUX_ANDROID_LINKER="$clang"
# 16 KB pages, as Android 15+ phones may use
flags="-C link-arg=-Wl,-z,max-page-size=16384 --remap-path-prefix=$work=/src --remap-path-prefix=${CARGO_HOME:-$HOME/.cargo}=/cargo"
export CARGO_TARGET_DIR="$work/target"
libs="$work/libs"
mkdir -p "$libs"

# Android finds an already loaded library by its soname only, and Rust sets none
(cd "$work/harletty-bridge" && RUSTFLAGS="$flags -C link-arg=-Wl,-soname,libharletty_dolby_bridge.so" \
  cargo "+$RUST" build --release --locked -p harletty-dolby-bridge --target "$TARGET")
"$bin/llvm-strip" --strip-unneeded -o "$libs/libharletty_dolby_bridge.so" "$work/target/$TARGET/release/libharletty_dolby_bridge.so"

# The engine loads this one bridge only (see the patch)
export AURA_PINNED_BRIDGE="$libs/libharletty_dolby_bridge.so"
(cd "$work/Omniphony/omniphony-renderer" && RUSTFLAGS="$flags -C link-arg=-Wl,-soname,liborender.so" \
  cargo "+$RUST" build --release --locked -p orender_ffi --target "$TARGET")
"$bin/llvm-strip" --strip-unneeded -o "$libs/liborender.so" "$work/target/$TARGET/release/liborender.so"

"$clang" -Wall -Werror -shared -fPIC -O2 \
  -Wl,-z,max-page-size=16384,-z,relro,-z,now,--no-undefined,-soname,libauraobjects.so,-rpath,'$ORIGIN' \
  -I"$work/Omniphony/omniphony-renderer/orender_ffi/include" "$root/android/app/src/main/cpp/aura_objects.c" \
  -L"$libs" -lorender -lm -o "$libs/libauraobjects.so"
"$bin/llvm-strip" --strip-unneeded "$libs/libauraobjects.so"

for lib in "$libs"/*.so; do   # what Android's loader needs, checked before anything is published
  "$bin/llvm-readelf" -lW "$lib" | awk -v f="$lib" '$1=="LOAD" && $NF!="0x4000" {print f ": not 16 KB aligned"; bad=1} END {exit bad}'
  "$bin/llvm-readelf" -d "$lib" | grep NEEDED
  "$bin/llvm-readelf" -d "$lib" | grep "SONAME.*\[$(basename "$lib")\]" > /dev/null
done
"$bin/llvm-readelf" -d "$libs/libauraobjects.so" | grep "NEEDED.*\[liborender.so\]" > /dev/null

python3 "$here/notices.py" "$libs/LICENSES.txt" "$RUST" "$TARGET" \
  "$work/harletty-bridge:harletty-dolby-bridge:$HARLETTY_TAG:$HARLETTY_SHA" \
  "$work/Omniphony/omniphony-renderer:orender_ffi:$OMNIPHONY_TAG:$OMNIPHONY_SHA"
python3 "$root/tools/make-object-pack.py" pack "$libs" "$out/$PACK.zip"

# The complete source that goes with these binaries (GPL-3.0, section 6): both projects with the
# patch applied, every crate they use, the JNI layer and this build.
src="$work/$PACK-source"
mkdir -p "$src/aura/tools" "$src/aura/android/app/src/main/cpp"
for p in Omniphony harletty-bridge; do
  git -C "$work/$p" ls-files -z | (cd "$work/$p" && tar --null -T - -cf -) | (mkdir -p "$src/$p" && tar -xf - -C "$src/$p")
done
(cd "$work/Omniphony/omniphony-renderer" && cargo "+$RUST" vendor --locked --quiet "$src/vendor/omniphony" > "$src/vendor-omniphony.toml")
(cd "$work/harletty-bridge" && cargo "+$RUST" vendor --locked --quiet "$src/vendor/harletty" > "$src/vendor-harletty.toml")
cp -r "$here" "$src/aura/tools/"
cp "$root/tools/make-object-pack.py" "$src/aura/tools/"
cp "$root/android/app/src/main/cpp/aura_objects.c" "$src/aura/android/app/src/main/cpp/"
cp "$root/LICENSE" "$src/aura/"
tar -C "$work" -cJf "$out/$PACK-source.tar.xz" "$PACK-source"
(cd "$out" && sha256sum "$PACK.zip" "$PACK-source.tar.xz" | tee "SHA256SUMS-$PACK.txt")
