#!/usr/bin/env bash
# Compiles this project's replacement shaders into build/shaders (needs vkd3d-compiler, from vkd3d).
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
dotnet run --project "$ROOT/tools/ApocZ.ShaderBuild" -- "$ROOT/shaders" "$ROOT/build/shaders"
