#!/usr/bin/env bash
# Builds the portable release zips into build/package/:
#   ApocZ-Native-<version>-windows-x64.zip and ApocZ-Native-<version>-linux-x64.zip
# Each is self-contained (.NET included) and carries FNA's prebuilt native libraries (fnalibs), so players need
# nothing installed. Put the fnalibs first: x64 DLLs + D3D12/ in build/native/win-x64, lib64 in build/native/linux-x64.
# Run scripts/build-shaders.sh first. Usage: scripts/package.sh [version]   (default: the date, e.g. 2026.12.04)
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
VERSION="${1:-$(date +%Y.%m.%d)}"
# Every file in the zips gets this time (the last commit's, or SOURCE_DATE_EPOCH), not the build machine's clock.
EPOCH="${SOURCE_DATE_EPOCH:-$(git -C "$ROOT" log -1 --format=%ct 2>/dev/null || date +%s)}"
OUT="$ROOT/build/package"
need() { [ -e "$1" ] || { echo "missing $1 (see the comment at the top of this script)" >&2; exit 1; }; }
need "$ROOT/build/native/win-x64/FNA3D.dll"; need "$ROOT/build/native/win-x64/D3D12"
need "$ROOT/build/native/linux-x64/libFNA3D.so.0"; need "$ROOT/build/native/linux-x64/libSDL3.so.0"
rm -rf "$OUT"; mkdir -p "$OUT"
for target in win-x64:windows-x64 linux-x64:linux-x64; do
  rid="${target%%:*}"; name="ApocZ-Native-$VERSION-${target##*:}"; dir="$OUT/$name"
  dotnet publish "$ROOT/src/ApocZ.Launcher" -c Release -r "$rid" --self-contained -o "$dir" \
    -p:SolutionDir="$ROOT/" -p:DebugType=none -p:GenerateDocumentationFile=false \
    -p:Deterministic=true -p:PathMap="$ROOT=/_" > "$OUT/$name.log"
  # Licences of everything bundled.
  lic="$dir/licenses"; mkdir -p "$lic"
  F="$ROOT/external/FNA"
  cp "$F/licenses/LICENSE" "$lic/FNA.txt"; cp "$F/licenses/lzxdecoder.LICENSE" "$lic/FNA-lzxdecoder.txt"; cp "$F/licenses/monoxna.LICENSE" "$lic/FNA-monoxna.txt"
  cp "$F/lib/FNA3D/LICENSE" "$lic/FNA3D.txt"; cp "$F/lib/FNA3D/MojoShader/LICENSE.txt" "$lic/MojoShader.txt"
  cp "$F/lib/FAudio/LICENSE" "$lic/FAudio.txt"; cp "$F/lib/SDL3-CS/LICENSE" "$lic/SDL3-CS.txt"
  for l in "$F/lib/Theorafile/licenses/"*; do cp "$l" "$lic/Theorafile-$(basename "${l%.LICENSE}").txt"; done
  cp "$ROOT/licenses/"* "$lic/"
  if [ "$rid" = win-x64 ] && [ ! -f "$lic/D3D12-AgilitySDK.txt" ]; then
    echo "warning: licenses/D3D12-AgilitySDK.txt is missing; the Windows zip ships D3D12Core.dll without its licence" >&2
  fi
  cp "$ROOT/README.md" "$dir/"
  [ -f "$ROOT/LICENSE" ] && cp "$ROOT/LICENSE" "$dir/"
  rm -f "$dir"/*.pdb
  # No owner or user ids (-X) and fixed timestamps, so the zip carries nothing about the machine that built it.
  find "$dir" -exec touch -h -d "@$EPOCH" {} +
  # Zip stores local clock time: in UTC, so the zip doesn't reveal the build machine's time zone either.
  (cd "$OUT" && find "$name" | LC_ALL=C sort | TZ=UTC zip -qXy "$name.zip" -@)
  echo "$OUT/$name.zip ($(du -h "$OUT/$name.zip" | cut -f1))"
done
