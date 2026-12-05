#!/usr/bin/env bash
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$HERE/env.sh"
require_toolchain
require_backend_binaries

APP_DIR="$LINUX_REPO_DIR/src/RmClient.App"
MQTT_PORT=13733
RELAY_PORT=13735
RUN_DIR="$(mktemp -d "$OUT_DIR/relay-XXXXXX")"
UPLINK_LOG="$RUN_DIR/uplinks.jsonl"
MOCK_PID=
PRIMARY_PID=
SECONDARY_PID=

cleanup() {
    local pid
    for pid in "$SECONDARY_PID" "$PRIMARY_PID" "$MOCK_PID"; do
        [[ -z "$pid" ]] || kill "$pid" 2>/dev/null || true
    done
    for pid in "$SECONDARY_PID" "$PRIMARY_PID" "$MOCK_PID"; do
        [[ -z "$pid" ]] || wait "$pid" 2>/dev/null || true
    done
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

wait_for_log() {
    local pattern="$1" log="$2" pid="$3" deadline=$((SECONDS + 15))
    while (( SECONDS < deadline )) && kill -0 "$pid" 2>/dev/null; do
        if grep -Fq -- "$pattern" "$log"; then return 0; fi
        sleep 0.1
    done
    printf '[FAIL] Expected %s in %s\n' "$pattern" "$log" >&2
    if [[ -f "$log" ]]; then tail -n 20 "$log" >&2; fi
    return 1
}

start_primary() {
    timeout --kill-after=3 60 "$GODOT_LINUX_BIN" --headless --path "$APP_DIR" -- \
        --config="$RUN_DIR/primary.json" --role=primary --relay-port="$RELAY_PORT" \
        --mqtt --mqtt-host=127.0.0.1 --mqtt-port="$MQTT_PORT" --mqtt-client-id=3 --no-video \
        > "$RUN_DIR/$1.log" 2>&1 &
    PRIMARY_PID=$!
}

printf '{}\n' > "$RUN_DIR/primary.json"
printf '{}\n' > "$RUN_DIR/secondary.json"
printf 'Relay verification logs: %s\n' "$RUN_DIR"
python3 "$HERE/scripts/mock_match_server.py" --host 127.0.0.1 --port "$MQTT_PORT" \
    --backend-root "$BACKEND_ROOT" --log-json "$UPLINK_LOG" --duration 60 > "$RUN_DIR/broker.log" 2>&1 &
MOCK_PID=$!
wait_for_log "listening mqtt://127.0.0.1:$MQTT_PORT" "$RUN_DIR/broker.log" "$MOCK_PID"

start_primary primary
SECONDARY_LOG="$RUN_DIR/secondary.log"
timeout --kill-after=3 50 "$GODOT_LINUX_BIN" --headless --path "$APP_DIR" -- \
    --config="$RUN_DIR/secondary.json" --role=secondary --relay-host=127.0.0.1 --relay-port="$RELAY_PORT" \
    --mqtt-client-id=3 --no-video --relay-verify > "$SECONDARY_LOG" 2>&1 &
SECONDARY_PID=$!
wait_for_log '[RelayVerify] FIRST_ACK' "$SECONDARY_LOG" "$SECONDARY_PID"
printf '[ok] Secondary received first publish acknowledgement. Stopping primary.\n'
kill "$PRIMARY_PID"
wait "$PRIMARY_PID" 2>/dev/null || true
PRIMARY_PID=
wait_for_log '[RelayVerify] DISCONNECTED' "$SECONDARY_LOG" "$SECONDARY_PID"
printf '[ok] Same secondary detected disconnect. Restarting primary.\n'
start_primary primary-restart
if ! wait "$SECONDARY_PID"; then
    SECONDARY_PID=
    tail -n 20 "$SECONDARY_LOG" >&2
    exit 1
fi
SECONDARY_PID=
grep -Fq '[RelayVerify] PASS' "$SECONDARY_LOG"

python3 -I - "$UPLINK_LOG" <<'PY'
import json
import sys

with open(sys.argv[1], encoding="utf-8") as log:
    markers = []
    for line in log:
        event = json.loads(line)
        if event["topic"] == "MapClickCmd":
            data = event["data"]
            markers.append((event["client_id"], data["map_x"], data["map_y"]))
expected = [("3", 7.0, 7.5), ("3", 21.0, 7.5)]
if markers != expected:
    sys.exit(f"[FAIL] Broker expected two ordered markers from the primary: {expected}; got {markers}")
print(f"[ok] Broker received both markers from primary ClientID 3: {markers}")
PY
