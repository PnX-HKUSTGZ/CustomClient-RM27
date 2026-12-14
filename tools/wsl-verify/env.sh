#!/usr/bin/env bash
# Common path and toolchain resolution for WSL2 / Ubuntu 24.04 verification scripts.

WSL_VERIFY_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$WSL_VERIFY_DIR/../.." && pwd)"
BACKEND_ROOT="${RM27_BACKEND_ROOT:-$REPO_ROOT/vendor/rm2027-comm-backend}"

if [[ -n "${RM27_KIT_DIR:-}" ]]; then
    KIT_DIR="$RM27_KIT_DIR"
elif [[ -d "/mnt/f/RM27-Ubuntu-Kit" ]]; then
    KIT_DIR="/mnt/f/RM27-Ubuntu-Kit"
elif [[ -d "$HOME/RM27-Ubuntu-Kit" ]]; then
    KIT_DIR="$HOME/RM27-Ubuntu-Kit"
else
    KIT_DIR="/mnt/f/RM27-Ubuntu-Kit"
fi

INSTALL_DIR="${RM27_INSTALL_DIR:-$HOME/.local/rm27}"
LINUX_WORK_DIR="${RM27_LINUX_WORK_DIR:-$HOME/.cache/rm27-wsl-verify}"
LINUX_REPO_DIR="$LINUX_WORK_DIR/repo"
OUT_DIR="$LINUX_WORK_DIR/out"

mkdir -p "$LINUX_WORK_DIR" "$LINUX_REPO_DIR" "$OUT_DIR"

if [[ -f "$INSTALL_DIR/env.sh" ]]; then
    # shellcheck source=/dev/null
    source "$INSTALL_DIR/env.sh"
fi

# Enable hardware-accelerated OpenGL over WSLg D3D12 when /dev/dxg and Mesa d3d12_dri are present.
if [[ "${RM27_FORCE_SW_GL:-0}" != "1" && -c /dev/dxg && -e /usr/lib/x86_64-linux-gnu/dri/d3d12_dri.so ]]; then
    export GALLIUM_DRIVER="${GALLIUM_DRIVER:-d3d12}"
    if [[ -d /usr/lib/wsl/lib ]]; then
        case ":${LD_LIBRARY_PATH:-}:" in
            *":/usr/lib/wsl/lib:"*) ;;
            *) export LD_LIBRARY_PATH="/usr/lib/wsl/lib${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}" ;;
        esac
    fi
    if [[ -z "${MESA_D3D12_DEFAULT_ADAPTER_NAME:-}" && -x /usr/lib/wsl/lib/nvidia-smi ]] && /usr/lib/wsl/lib/nvidia-smi -L >/dev/null 2>&1; then
        export MESA_D3D12_DEFAULT_ADAPTER_NAME="NVIDIA"
    fi
fi

resolve_godot_bin() {
    if [[ -n "${GODOT_LINUX_BIN:-}" && -x "$GODOT_LINUX_BIN" ]]; then
        echo "$GODOT_LINUX_BIN"
        return 0
    fi
    if [[ -x "$INSTALL_DIR/bin/godot-rm27" ]]; then
        readlink -f "$INSTALL_DIR/bin/godot-rm27"
        return 0
    fi
    return 1
}

resolve_dotnet_bin() {
    if [[ -n "${DOTNET_ROOT:-}" && -x "$DOTNET_ROOT/dotnet" ]]; then
        echo "$DOTNET_ROOT/dotnet"
        return 0
    fi
    if command -v dotnet >/dev/null 2>&1; then
        command -v dotnet
        return 0
    fi
    return 1
}

require_toolchain() {
    local dotnet_bin
    local godot_bin
    dotnet_bin="$(resolve_dotnet_bin || true)"
    godot_bin="$(resolve_godot_bin || true)"
    if [[ -z "$dotnet_bin" || -z "$godot_bin" ]]; then
        echo "Linux toolchain not installed yet. Run: bash \"$WSL_VERIFY_DIR/setup.sh\"" >&2
        return 1
    fi
    export DOTNET_BIN="$dotnet_bin"
    export GODOT_LINUX_BIN="$godot_bin"
}

require_backend_binaries() {
    local missing=0
    for name in rm_server rm_client rm_video_tx rm_video_rx librm2027c.so; do
        if [[ ! -e "$BACKEND_ROOT/build/$name" ]]; then
            echo "Missing backend build artifact: $BACKEND_ROOT/build/$name" >&2
            missing=1
        fi
    done
    if [[ $missing -ne 0 ]]; then
        echo "Run bash \"$WSL_VERIFY_DIR/setup.sh\" to build rm2027-comm-backend." >&2
        return 1
    fi
}
