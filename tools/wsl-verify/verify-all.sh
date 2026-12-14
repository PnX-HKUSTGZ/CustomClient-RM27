#!/usr/bin/env bash
# Master end-to-end verification script for Ubuntu 24.04 / WSL2.
# Stages:
#   1. Sync workspace to native ext4 & verify rm2027-comm-backend (run_integrated.sh)
#   2. Build & run pure C# unit tests (dotnet test RmClient.sln) on Linux
#   3. Run live C# <-> C++ MQTT E2E suite (E2eHarness)
#   4. Run Linux Godot 4.7.2 .NET headless import & C# --self-test
#   5. Run live WSLg/X11 Godot client against mock_match_server.py + rm_video_tx (--live-verify)
#   6. Verify two headless Godot clients, relay command acknowledgements and reconnect
set -uo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=env.sh
source "$HERE/env.sh"

SKIP_SETUP=0
SKIP_GUI=0
SKIP_BACKEND_INTEGRATED=0
VIDEO_DECODER="auto"

for arg in "$@"; do
    case "$arg" in
        --skip-setup) SKIP_SETUP=1 ;;
        --skip-gui) SKIP_GUI=1 ;;
        --skip-backend-integrated|--quick) SKIP_BACKEND_INTEGRATED=1 ;;
        --video-decoder=*) VIDEO_DECODER="${arg#--video-decoder=}" ;;
        --help|-h)
            cat <<'EOF'
Usage: verify-all.sh [--skip-setup] [--skip-gui] [--quick] [--skip-backend-integrated] [--video-decoder=auto|software|cuda|vaapi]
EOF
            exit 0
            ;;
        *)
            echo "Unknown option: $arg" >&2
            exit 1
            ;;
    esac
done

if [[ $SKIP_SETUP -eq 0 ]]; then
    if ! resolve_dotnet_bin >/dev/null 2>&1 || ! resolve_godot_bin >/dev/null 2>&1; then
        bash "$HERE/setup.sh"
    fi
fi

require_toolchain || exit 1
require_backend_binaries || exit 1

declare -a STAGE_NAMES=()
declare -a STAGE_RESULTS=()

record_stage() {
    STAGE_NAMES+=("$1")
    STAGE_RESULTS+=("$2")
}

# ---- Stage 1: Sync + Backend integrated check ----
echo ""
echo "================================================================"
echo "[Stage 1/6] Sync workspace & verify rm2027-comm-backend"
echo "================================================================"
if bash "$HERE/sync-workspace.sh"; then
    if [[ $SKIP_BACKEND_INTEGRATED -eq 1 ]]; then
        record_stage "1. Workspace Sync & Backend" "PASS (backend integrated skipped)"
    else
        if bash "$BACKEND_ROOT/tests/run_integrated.sh" 127.0.0.1 13436 13437; then
            record_stage "1. Workspace Sync & Backend" "PASS"
        else
            record_stage "1. Workspace Sync & Backend" "FAIL"
        fi
    fi
else
    record_stage "1. Workspace Sync & Backend" "FAIL"
fi

# ---- Stage 2: Linux .NET 8 build & unit tests ----
echo ""
echo "================================================================"
echo "[Stage 2/6] Linux .NET 8 build & unit tests"
echo "================================================================"
NUGET_CACHE="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
OFFLINE_NUGET="$OUT_DIR/offline-nuget.config"
cat > "$OFFLINE_NUGET" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local-cache" value="$NUGET_CACHE" />
  </packageSources>
</configuration>
EOF
restore_project() {
    local proj="$1"
    if "$DOTNET_BIN" restore "$proj" --configfile "$OFFLINE_NUGET" --verbosity minimal; then
        return 0
    fi
    echo "[warn] Offline NuGet restore failed for $proj; falling back to default restore."
    "$DOTNET_BIN" restore "$proj" --verbosity minimal
}
if restore_project "$LINUX_REPO_DIR/RmClient.sln" && \
   "$DOTNET_BIN" build "$LINUX_REPO_DIR/RmClient.sln" --no-restore --verbosity minimal && \
   "$DOTNET_BIN" test "$LINUX_REPO_DIR/RmClient.sln" --no-build --verbosity minimal; then
    record_stage "2. Linux .NET Build & Unit Tests" "PASS"
else
    record_stage "2. Linux .NET Build & Unit Tests" "FAIL"
fi

# ---- Stage 3: Live C# <-> C++ MQTT E2E ----
echo ""
echo "================================================================"
echo "[Stage 3/6] Live C# <-> C++ MQTT E2E"
echo "================================================================"
HARNESS_PROJ="$LINUX_REPO_DIR/tools/wsl-verify/E2eHarness/RmClient.WslVerify.E2eHarness.csproj"
if restore_project "$HARNESS_PROJ" && \
   "$DOTNET_BIN" build "$HARNESS_PROJ" --no-restore --verbosity minimal && \
   "$DOTNET_BIN" run --no-build --project "$HARNESS_PROJ" -- \
    --host 127.0.0.1 \
    --base-port 13510 \
    --backend-root "$BACKEND_ROOT" \
    --mock-server "$HERE/scripts/mock_match_server.py" \
    --out-dir "$OUT_DIR"; then
    record_stage "3. Live C# <-> C++ MQTT E2E" "PASS"
else
    record_stage "3. Live C# <-> C++ MQTT E2E" "FAIL"
fi

# ---- Stage 4: Linux Godot 4.7.2 .NET headless import & self-test ----
echo ""
echo "================================================================"
echo "[Stage 4/6] Linux Godot headless import & C# --self-test"
echo "================================================================"
APP_DIR="$LINUX_REPO_DIR/src/RmClient.App"
if timeout 90 "$GODOT_LINUX_BIN" --headless --path "$APP_DIR" --import && \
   timeout 60 "$GODOT_LINUX_BIN" --headless --path "$APP_DIR" -- --static-demo --self-test; then
    record_stage "4. Linux Godot Headless SelfTest" "PASS"
else
    record_stage "4. Linux Godot Headless SelfTest" "FAIL"
fi

# ---- Stage 5: Live WSLg/X11 Godot + Mock Server + HEVC Video ----
echo ""
echo "================================================================"
echo "[Stage 5/6] Live Godot GUI + MQTT + HEVC Video E2E"
echo "================================================================"
if [[ $SKIP_GUI -eq 1 ]]; then
    record_stage "5. Live GUI + MQTT + HEVC Video" "SKIP (--skip-gui)"
elif [[ -z "${DISPLAY:-}" && -z "${WAYLAND_DISPLAY:-}" ]]; then
    echo "[skip] No DISPLAY or WAYLAND_DISPLAY available."
    record_stage "5. Live GUI + MQTT + HEVC Video" "SKIP (no display)"
else
    MQTT_PORT=13633
    VIDEO_PORT=13634
    UPLINK_LOG="$OUT_DIR/live_server_uplinks.jsonl"
    SERVER_LOG="$OUT_DIR/live_mock_server.log"
    VIDEO_TX_LOG="$OUT_DIR/live_video_tx.log"
    GODOT_LOG="$OUT_DIR/live_godot.log"
    rm -f "$UPLINK_LOG" "$SERVER_LOG" "$VIDEO_TX_LOG" "$GODOT_LOG"

    python3 "$HERE/scripts/mock_match_server.py" \
        --host 127.0.0.1 --port "$MQTT_PORT" \
        --backend-root "$BACKEND_ROOT" \
        --log-json "$UPLINK_LOG" \
        > "$SERVER_LOG" 2>&1 &
    MOCK_PID=$!

    "$BACKEND_ROOT/build/rm_video_tx" \
        --host 127.0.0.1 --port "$VIDEO_PORT" \
        --width 1280 --height 720 --fps 30 --bitrate 4000 --gop 15 --duration 25 \
        > "$VIDEO_TX_LOG" 2>&1 &
    VTX_PID=$!

    LIVE_CONFIG="$OUT_DIR/live_verify_settings.json"
    printf '{}\n' > "$LIVE_CONFIG"

    cleanup_live() {
        kill "$MOCK_PID" "$VTX_PID" 2>/dev/null || true
        sleep 0.5
        for pid in "$MOCK_PID" "$VTX_PID"; do
            if kill -0 "$pid" 2>/dev/null; then
                kill -9 "$pid" 2>/dev/null || true
            fi
        done
        wait "$MOCK_PID" "$VTX_PID" 2>/dev/null || true
        rm -f "$LIVE_CONFIG"
    }
    trap cleanup_live EXIT INT TERM

    sleep 1.0
    LIVE_RC=0
    if ! kill -0 "$MOCK_PID" 2>/dev/null; then
        echo "[FAIL] mock_match_server.py exited early:"
        cat "$SERVER_LOG" || true
        LIVE_RC=1
    fi
    if ! kill -0 "$VTX_PID" 2>/dev/null; then
        echo "[FAIL] rm_video_tx exited early:"
        cat "$VIDEO_TX_LOG" || true
        LIVE_RC=1
    fi

    if [[ $LIVE_RC -eq 0 ]]; then
        timeout 45 "$GODOT_LINUX_BIN" --path "$APP_DIR" -- \
            --config="$LIVE_CONFIG" --role=standalone \
            --mqtt --mqtt-host=127.0.0.1 --mqtt-port="$MQTT_PORT" --mqtt-client-id=3 \
            --video-port="$VIDEO_PORT" --video-decoder="$VIDEO_DECODER" \
            --live-verify=18 \
            > "$GODOT_LOG" 2>&1
        LIVE_RC=$?
        cat "$GODOT_LOG"
    fi

    cleanup_live
    trap - EXIT INT TERM

    if [[ $LIVE_RC -eq 0 ]] && grep -q "\[LiveVerify\] PASS" "$GODOT_LOG" && grep -q "MapClickCmd" "$UPLINK_LOG" 2>/dev/null; then
        echo "[ok] Verified Godot live MQTT + live HEVC video decode + server uplink log ($UPLINK_LOG)."
        record_stage "5. Live GUI + MQTT + HEVC Video" "PASS"
    else
        echo "[FAIL] Live GUI verification failed (rc=$LIVE_RC). Server log tail:"
        tail -n 20 "$SERVER_LOG" 2>/dev/null || true
        echo "Uplink log:"
        cat "$UPLINK_LOG" 2>/dev/null || true
        record_stage "5. Live GUI + MQTT + HEVC Video" "FAIL"
    fi
fi

echo "[Stage 6/6] Godot primary/secondary relay & reconnect"
if bash "$HERE/verify-relay.sh"; then
    record_stage "6. Godot Relay & Reconnect" "PASS"
else
    record_stage "6. Godot Relay & Reconnect" "FAIL"
fi

echo ""
echo "================================================================"
echo "Verification Summary"
echo "================================================================"
OVERALL_RC=0
for i in "${!STAGE_NAMES[@]}"; do
    printf "  %-36s : %s\n" "${STAGE_NAMES[$i]}" "${STAGE_RESULTS[$i]}"
    if [[ "${STAGE_RESULTS[$i]}" == FAIL* ]]; then
        OVERALL_RC=1
    fi
done
echo "================================================================"
exit $OVERALL_RC
