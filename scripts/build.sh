#!/usr/bin/env bash
# Builds the runtime into dist/. Run scripts/build-natives.sh and scripts/build-shaders.sh first.
# SolutionDir is passed so FNA picks up FNA.Settings.props even when building a single project.
# Release matters for behaviour, not just speed: Debug FNA adds checks XNA never had (e.g. it throws on
# NaN effect parameters, which the engine produces harmlessly when the sun is straight overhead).
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
# Overwriting the files of a running game can crash it: refuse while one is running from dist/.
for pid in $(pgrep -x ApocZ-Native || true); do
  if [ "$(readlink "/proc/$pid/cwd" 2>/dev/null)" = "$ROOT/dist" ]; then
    echo "ApocZ-Native is running from dist/ (pid $pid); close it before building." >&2
    exit 1
  fi
done
dotnet build "$ROOT/src/ApocZ.Launcher" -c Release -o "$ROOT/dist" -p:SolutionDir="$ROOT/" "$@"
