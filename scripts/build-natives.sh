#!/usr/bin/env bash
# Builds FNA's native libraries from the submodules into build/native/out.
# Linux only for now; on Windows use the prebuilt "fnalibs" from the FNA project.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
LIB="$ROOT/external/FNA/lib"
OUT="$ROOT/build/native/out"
mkdir -p "$OUT"
for lib in FNA3D FAudio; do
  cmake -S "$LIB/$lib" -B "$ROOT/build/native/$lib" -G Ninja -DCMAKE_BUILD_TYPE=Release -DBUILD_SDL3=ON
  cmake --build "$ROOT/build/native/$lib"
  cp -P "$ROOT/build/native/$lib"/lib$lib.so* "$OUT/"
done
# Theorafile ships a plain Makefile; build out of tree so the submodule stays clean.
rm -rf "$ROOT/build/native/Theorafile"
cp -r "$LIB/Theorafile" "$ROOT/build/native/Theorafile"
make -C "$ROOT/build/native/Theorafile" libtheorafile.so
cp "$ROOT/build/native/Theorafile/libtheorafile.so" "$OUT/"
echo "Native libraries in $OUT:"; ls "$OUT"
