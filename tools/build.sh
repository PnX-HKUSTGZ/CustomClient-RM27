#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
case "$*" in
    --build-native)
        bash tools/build-native.sh
        cp build/native/linux/bin/librm_video.so src/RmClient.App/addons/rm_video/bin/
        ;;
    '') ;;
    *) echo 'Usage: build.sh [--build-native]' >&2; exit 2 ;;
esac
dotnet build RmClient.sln
(cd src/RmClient.Native/tests/godot_receiver && dotnet build RmUdpStreamer.sln)
