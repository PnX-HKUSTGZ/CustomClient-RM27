#!/usr/bin/env bash
# Interactive full-stack simulator launcher for WSLg / Ubuntu desktop.
# Modes:
#   sim       : mock_match_server.py + rm_video_tx + RmClient.App (single client)
#   sim-gui   : PyQt5 server control panel (run_server.py) + rm_video_tx + RmClient.App
#   sim-multi : mock referee + HEVC sender + Godot primary and loopback replica
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=env.sh
source "$HERE/env.sh"

MODE="sim"
HOST="127.0.0.1"
MQTT_PORT=3333
VIDEO_PORT=3334
RELAY_PORT=13333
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
        --relay-port=*) RELAY_PORT="${arg#--relay-port=}" ;;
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
  --relay-port=13333             Local relay port (sim-multi only)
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
PROFILE_DIR=""
cleanup() {
    for pid in "${PIDS[@]}"; do
        kill "$pid" 2>/dev/null || true
    done
    for pid in "${PIDS[@]}"; do
        wait "$pid" 2>/dev/null || true
    done
    if [[ -n "$PROFILE_DIR" && -d "$PROFILE_DIR" ]]; then
        rm -rf "$PROFILE_DIR"
    fi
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

PRIMARY_ARGS=(--role=standalone)
if [[ "$MODE" == "sim-multi" ]]; then
    PROFILE_DIR="$(mktemp -d "$OUT_DIR/sim-multi-XXXXXX")"
    printf '{}\n' > "$PROFILE_DIR/primary.json"
    printf '{}\n' > "$PROFILE_DIR/secondary.json"
    PRIMARY_ARGS=(--role=primary --config="$PROFILE_DIR/primary.json" --relay-port="$RELAY_PORT")
    printf 'Primary MQTT ClientID=%s; secondary via relay 127.0.0.1:%s\n' "$CLIENT_ID" "$RELAY_PORT"
    "$GODOT_LINUX_BIN" --path "$APP_DIR" -- \
        --role=secondary --config="$PROFILE_DIR/secondary.json" --mqtt-client-id="$CLIENT_ID" \
        --relay-host=127.0.0.1 --relay-port="$RELAY_PORT" --no-video &
    PIDS+=($!)
fi

"$GODOT_LINUX_BIN" --path "$APP_DIR" -- \
    "${PRIMARY_ARGS[@]}" --mqtt --mqtt-host="$HOST" --mqtt-port="$MQTT_PORT" --mqtt-client-id="$CLIENT_ID" \
    --video-port="$VIDEO_PORT" --video-decoder="$VIDEO_DECODER"
