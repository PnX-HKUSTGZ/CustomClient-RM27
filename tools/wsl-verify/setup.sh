#!/usr/bin/env bash
# Sets up Linux .NET 8 + Godot 4.7.2 .NET via F:\RM27-Ubuntu-Kit, validates/builds rm2027-comm-backend,
# syncs the workspace to ext4, restores NuGet packages, and caches NuGet packages back to F:\RM27-Ubuntu-Kit.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=env.sh
source "$HERE/env.sh"

KIT_INSTALL="$KIT_DIR/install-ubuntu-env.sh"
if [[ ! -f "$KIT_INSTALL" ]]; then
    echo "Ubuntu kit installer not found at: $KIT_INSTALL" >&2
    exit 1
fi

echo "=== [1/4] Installing Linux .NET 8 & Godot 4.7.2 .NET from $KIT_DIR ==="
bash "$KIT_INSTALL" "$@"

# Reload generated env.sh
if [[ -f "$INSTALL_DIR/env.sh" ]]; then
    # shellcheck source=/dev/null
    source "$INSTALL_DIR/env.sh"
fi
require_toolchain

echo "=== [2/4] Checking rm2027-comm-backend Linux build ==="
NEED_BACKEND_BUILD=0
for bin in rm_server rm_client rm_video_tx rm_video_rx librm2027c.so; do
    if [[ ! -e "$BACKEND_ROOT/build/$bin" ]]; then
        NEED_BACKEND_BUILD=1
    fi
done
if [[ $NEED_BACKEND_BUILD -eq 0 ]]; then
    if ! "$BACKEND_ROOT/build/rm_server" --help >/dev/null 2>&1 || ! "$BACKEND_ROOT/build/rm_video_tx" --help >/dev/null 2>&1; then
        echo "[warn] Existing backend binaries failed smoke check; rebuilding..."
        NEED_BACKEND_BUILD=1
    fi
fi

if [[ $NEED_BACKEND_BUILD -eq 1 ]]; then
    echo "Building rm2027-comm-backend with $(nproc) jobs..."
    (cd "$BACKEND_ROOT" && bash build.sh -j"$(nproc)")
else
    echo "[ok] rm2027-comm-backend binaries verified at $BACKEND_ROOT/build"
fi

echo "=== [3/4] Syncing workspace & restoring Linux NuGet packages ==="
bash "$HERE/sync-workspace.sh"
"$DOTNET_BIN" restore "$LINUX_REPO_DIR/RmClient.sln"
"$DOTNET_BIN" restore "$LINUX_REPO_DIR/tools/wsl-verify/E2eHarness/RmClient.WslVerify.E2eHarness.csproj"

echo "=== [4/4] Saving NuGet packages back to reusable cache ($KIT_DIR/nuget-cache) ==="
bash "$KIT_INSTALL" --save-nuget

echo "=== Setup complete ==="
