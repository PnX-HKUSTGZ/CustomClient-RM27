#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
git submodule update --init -- src/RmClient.Native/third_party/godot-cpp
ffmpeg=$(python3 tools/native/prepare.py)
cmake --preset linux -DFFMPEG_ROOT:PATH="$ffmpeg"
cmake --build --preset linux --parallel "${CMAKE_BUILD_PARALLEL_LEVEL:-$(nproc)}"
