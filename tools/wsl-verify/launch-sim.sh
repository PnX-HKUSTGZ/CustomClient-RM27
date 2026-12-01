#!/usr/bin/env bash
# Interactive full-stack simulator launcher for WSLg / Ubuntu desktop.
# Modes:
#   sim       : mock_match_server.py + rm_video_tx + RmClient.App (single client)
#   sim-gui   : PyQt5 server control panel (run_server.py) + rm_video_tx + RmClient.App
#   sim-multi : mock_match_server.py + rm_video_tx + 2x RmClient.App (client 3 & client 103)
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=env.sh
source "$HERE/env.sh"

MODE="sim"
HOST="127.0.0.1"
MQTT_PORT=3333
VIDEO_PORT=3334
VIDEO_DECODER="auto"
VIDEO_RES="1280x720"
VIDEO_FPS=30
CLIENT_ID="3"
NO_SYNC=0

for arg in "$@"; do
    case "$arg" in
        --mode=*) MODE="${arg#--mode=}" ;;
        --host=*) HOST="${arg#--host=}" ;;
        --mqtt-port=*) MQTT_PORT="${arg#--mqtt-port=}" ;;
        --video-port=*) VIDEO_PORT="${arg#--video-port=}" ;;
        --video-decoder=*) VIDEO_DECODER="${arg#--video-decoder=}" ;;
        --video-fps=*) VIDEO_FPS="${arg#--video-fps=}" ;;
        --client-id=*) CLIENT_ID="${arg#--client-id=}" ;;
        --no-sync) NO_SYNC=1 ;;
        --help|-h)
            cat <<'EOF'
Usage: launch-sim.sh [options]
  --mode=sim|sim-gui|sim-multi   Simulation topology (default: sim)
  --host=127.0.0.1               MQTT bind/connect host
  --mqtt-port=3333               MQTT port
  --video-port=3334              UDP HEVC video port
  --video-decoder=auto           Video decoder: auto|software|cuda|vaapi
  --video-fps=30                 Synthetic video FPS
  --client-id=3                  Primary client ID
  --no-sync                      Skip incremental workspace sync before launch
EOF
            exit 0
            ;;
        *)
            echo "Unknown option: $arg" >&2
            exit 1
            ;;
    esac
done

require_toolchain
require_backend_binaries

if [[ $NO_SYNC -eq 0 ]]; then
    bash "$HERE/sync-workspace.sh"
fi

APP_DIR="$LINUX_REPO_DIR/src/RmClient.App"
if [[ ! -d "$APP_DIR/.godot" ]]; then
    "$GODOT_LINUX_BIN" --headless --path "$APP_DIR" --import
fi
"$DOTNET_BIN" build "$LINUX_REPO_DIR/RmClient.sln" --verbosity minimal

declare -a PIDS=()
cleanup() {
    for pid in "${PIDS[@]}"; do
        kill "$pid" 2>/dev/null || true
    done
    for pid in "${PIDS[@]}"; do
        wait "$pid" 2>/dev/null || true
    done
}
trap cleanup EXIT INT TERM

WIDTH="${VIDEO_RES%x*}"
HEIGHT="${VIDEO_RES#*x}"

case "$MODE" in
    sim|sim-multi)
        python3 "$HERE/scripts/mock_match_server.py" \
            --host "$HOST" --port "$MQTT_PORT" \
            --backend-root "$BACKEND_ROOT" \
            --log-json "$OUT_DIR/sim_uplinks.jsonl" &
        PIDS+=($!)
        ;;
    sim-gui)
        python3 "$BACKEND_ROOT/python/run_server.py" \
            --host "$HOST" --port "$MQTT_PORT" \
            --lib "$BACKEND_ROOT/build/librm2027c.so" &
        PIDS+=($!)
        ;;
    *)
        echo "Unsupported mode: $MODE" >&2
        exit 1
        ;;
esac

"$BACKEND_ROOT/build/rm_video_tx" \
    --host "$HOST" --port "$VIDEO_PORT" \
    --width "$WIDTH" --height "$HEIGHT" --fps "$VIDEO_FPS" \
    --bitrate 4000 --gop "$VIDEO_FPS" --duration 3600 &
PIDS+=($!)

sleep 1.0

if [[ "$MODE" == "sim-multi" ]]; then
    "$GODOT_LINUX_BIN" --path "$APP_DIR" -- \
        --mqtt --mqtt-host="$HOST" --mqtt-port="$MQTT_PORT" --mqtt-client-id=103 \
        --no-video &
    PIDS+=($!)
fi

"$GODOT_LINUX_BIN" --path "$APP_DIR" -- \
    --mqtt --mqtt-host="$HOST" --mqtt-port="$MQTT_PORT" --mqtt-client-id="$CLIENT_ID" \
    --video-port="$VIDEO_PORT" --video-decoder="$VIDEO_DECODER"
