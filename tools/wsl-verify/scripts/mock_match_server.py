#!/usr/bin/env python3
"""Stateful RM2027 referee simulator backed by rm2027-comm-backend (librm2027c.so).

Simulates realistic 1-10 Hz downlink telemetry, tracks all 9 uplink commands,
handles reactive match mutations (ammo purchases, map markers, rune, dart, etc.),
and optionally writes received uplinks to a JSONL log for automated verification.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import signal
import sys
import threading
import time
from pathlib import Path


def load_rm2027c(backend_root: str):
    py_dir = os.path.join(backend_root, "python")
    lib_path = os.path.join(backend_root, "build", "librm2027c.so")
    if "RM2027C_LIB" not in os.environ and os.path.exists(lib_path):
        os.environ["RM2027C_LIB"] = lib_path
    if py_dir not in sys.path:
        sys.path.insert(0, py_dir)
    import rm2027c as rm  # type: ignore
    return rm


class MatchSimState:
    def __init__(self):
        self.lock = threading.Lock()
        self.tick = 0
        self.countdown = 300
        self.elapsed = 120
        self.red_score = 140
        self.blue_score = 110
        self.credits = 650
        self.ammo = 140
        self.heat = 45.0
        self.health = 185
        self.rune_status = 1
        self.rune_arms = 2
        self.sentry_posture = 1
        self.dart_target = 1
        self.dart_open = 0
        self.shooter_level = 1
        self.chassis_level = 1
        self.sentry_mode = 0


def main() -> int:
    ap = argparse.ArgumentParser(description="RM2027 stateful mock referee server")
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--port", type=int, default=3333)
    ap.add_argument("--backend-root", default=None)
    ap.add_argument("--radar-format", choices=["nested", "flat"], default="nested")
    ap.add_argument("--duration", type=float, default=0.0, help="Seconds to run (0 = until SIGINT/SIGTERM)")
    ap.add_argument("--log-json", default=None, help="Optional JSONL path to record received uplinks")
    ap.add_argument("--with-penalty", action="store_true", help="Periodically emit PenaltyInfo events")
    ap.add_argument("--quiet", action="store_true")
    args = ap.parse_args()

    here = Path(__file__).resolve().parent
    default_backend = here.parent.parent.parent / "vendor" / "rm2027-comm-backend"
    backend_root = os.path.abspath(args.backend_root or str(default_backend))
    rm = load_rm2027c(backend_root)
    rm.set_radar_wire_format(args.radar_format)

    state = MatchSimState()
    stop_event = threading.Event()
    log_lock = threading.Lock()
    log_fp = None
    if args.log_json:
        os.makedirs(os.path.dirname(os.path.abspath(args.log_json)), exist_ok=True)
        log_fp = open(args.log_json, "w", encoding="utf-8")

    def handle_signal(_sig, _frame):
        stop_event.set()

    signal.signal(signal.SIGINT, handle_signal)
    signal.signal(signal.SIGTERM, handle_signal)

    srv = rm.Server(args.host, args.port)

    def on_uplink(name: str, data: dict, client_id: str):
        ts = time.time()
        if not args.quiet:
            print(f"[mock_server RX] client={client_id} topic={name} data={json.dumps(data, ensure_ascii=False)}", flush=True)
        if log_fp is not None:
            with log_lock:
                log_fp.write(json.dumps({
                    "ts": ts,
                    "client_id": client_id,
                    "topic": name,
                    "data": data,
                }, ensure_ascii=False) + "\n")
                log_fp.flush()

        outgoing = []
        with state.lock:
            if name == "CommonCommand":
                cmd_type = int(data.get("cmd_type", 0))
                param = int(data.get("param", 0))
                if cmd_type == 1 and param > 0 and state.credits >= param:
                    state.credits -= param
                    state.ammo += param
                elif cmd_type == 2 and param > 0 and state.credits >= param * 10:
                    state.credits -= param * 10
                    state.ammo += param
                elif cmd_type == 5 and state.credits >= 50:
                    state.credits -= 50
                    state.ammo += 50
                elif cmd_type == 6 and state.credits >= 50:
                    state.credits -= 50
                    state.health = min(200, state.health + 50)
            elif name == "RuneActivateCommand":
                state.rune_status = 2
                state.rune_arms = 5
            elif name == "DartCommand":
                state.dart_target = int(data.get("target_id", state.dart_target))
                state.dart_open = 1 if data.get("open", False) else 0
            elif name == "RobotPerformanceSelectionCommand":
                state.shooter_level = int(data.get("shooter", state.shooter_level))
                state.chassis_level = int(data.get("chassis", state.chassis_level))
                state.sentry_mode = int(data.get("sentry_control", state.sentry_mode))
            elif name == "SentryCtrlCommand":
                cmd_id = int(data.get("command_id", 1))
                outgoing.append(("SentryCtrlResult", {"command_id": cmd_id, "result_code": 0}))
            elif name == "MapClickCmd":
                outgoing.append(("MapClickInfo", {
                    "is_send_all": int(data.get("is_send_all", 2)),
                    "robot_id": data.get("robot_id", "AAAAAAAAAA=="),
                    "mode": int(data.get("mode", 1)),
                    "enemy_id": int(data.get("enemy_id", 0)),
                    "ascii": int(data.get("ascii", 0)),
                    "type": int(data.get("type", 1)),
                    "map_x": float(data.get("map_x", 14.0)),
                    "map_y": float(data.get("map_y", 7.5)),
                }))

        for out_topic, out_payload in outgoing:
            try:
                srv.send(out_topic, out_payload)
            except Exception as exc:
                print(f"[mock_server] failed to send {out_topic}: {exc}", flush=True)

    srv.on_message(on_uplink)
    srv.start()
    print(f"[mock_server] listening mqtt://{args.host}:{args.port} radar_format={rm.radar_wire_format()}", flush=True)

    start_time = time.monotonic()
    last_1hz = 0.0
    last_5hz = 0.0
    last_10hz = 0.0

    try:
        while not stop_event.is_set():
            now = time.monotonic()
            if args.duration > 0.0 and (now - start_time) >= args.duration:
                break

            with state.lock:
                if now - last_10hz >= 0.1:
                    last_10hz = now
                    phase = state.tick * 0.15
                    state.heat = max(0.0, min(220.0, 50.0 + 35.0 * math.sin(phase)))
                    combat_phase = state.tick % 20
                    is_out_of_combat = combat_phase < 10
                    out_of_combat_countdown = 0 if is_out_of_combat else (20 - combat_phase)
                    srv.send("RobotDynamicStatus", {
                        "current_health": state.health,
                        "current_heat": round(state.heat, 1),
                        "last_projectile_fire_rate": round(28.0 + 1.2 * math.cos(phase), 1),
                        "reserved": 0,
                        "current_buffer_energy": 56,
                        "current_experience": 140,
                        "experience_for_upgrade": 300,
                        "total_projectiles_fired": 64 + (state.tick // 5),
                        "remaining_ammo": state.ammo,
                        "is_out_of_combat": is_out_of_combat,
                        "out_of_combat_countdown": out_of_combat_countdown,
                        "can_remote_heal": is_out_of_combat,
                        "can_remote_ammo": is_out_of_combat,
                    })

                if now - last_5hz >= 0.2:
                    last_5hz = now
                    srv.send("GameStatus", {
                        "current_round": 1,
                        "total_rounds": 3,
                        "red_score": state.red_score,
                        "blue_score": state.blue_score,
                        "current_stage": 4,
                        "stage_countdown_sec": state.countdown,
                        "stage_elapsed_sec": state.elapsed,
                        "is_paused": False,
                        "game_result": 255,
                        "end_reason": 255,
                    })

                if now - last_1hz >= 1.0:
                    last_1hz = now
                    state.tick += 1
                    state.countdown = max(0, state.countdown - 1)
                    state.elapsed += 1
                    if state.tick % 5 == 0:
                        state.credits += 10
                    px = round(12.0 + 3.0 * math.cos(state.tick * 0.2), 2)
                    py = round(7.5 + 2.0 * math.sin(state.tick * 0.2), 2)

                    srv.send("GlobalUnitStatus", {
                        "base_health": 5000,
                        "base_status": 1,
                        "base_shield": 1,
                        "outpost_R_health": 1500,
                        "outpost_R_status": 1,
                        "enemy_base_health": 4650,
                        "enemy_base_status": 1,
                        "enemy_base_shield": 1,
                        "outpost_B_health": 1200,
                        "outpost_B_status": 1,
                        "robot_health": [450, state.health, 200, 600, 400, 190, 200, 580],
                        "robot_bullets": [240, state.ammo, 180, 300],
                        "total_damage_ally": 1820 + state.tick * 12,
                        "total_damage_enemy": 1490 + state.tick * 8,
                        "total_CP_ally": 32,
                        "total_CP_enemy": 28,
                    })
                    srv.send("GlobalLogisticsStatus", {
                        "remaining_economy": state.credits,
                        "total_economy_obtained": 1450 + state.tick * 5,
                        "tech_level": 2,
                        "encryption_level": 1,
                    })
                    srv.send("RobotStaticStatus", {
                        "connection_state": 1,
                        "field_state": 1,
                        "alive_state": 1,
                        "robot_id": 3,
                        "robot_type": 3,
                        "performance_system_shooter": state.shooter_level,
                        "performance_system_chassis": state.chassis_level,
                        "level": 2,
                        "max_health": 200,
                        "max_heat": 240,
                        "heat_cooldown_rate": 30.0,
                        "max_power": 80,
                        "max_buffer_energy": 60,
                        "max_chassis_energy": 20000,
                    })
                    srv.send("RobotModuleStatus", {
                        "power_manager": 1,
                        "rfid": 1,
                        "light_strip": 1,
                        "small_shooter": 1,
                        "big_shooter": 0,
                        "uwb": 1,
                        "armor": 1,
                        "video_transmission": 1,
                        "capacitor": 1,
                        "main_controller": 1,
                        "modular_42mm": 1,
                    })
                    srv.send("RobotPosition", {"x": px, "y": py, "z": 0.0, "yaw": round(state.tick * 0.25, 2), "robot_id": 3})
                    srv.send("RadarInfoToClient", {
                        "radar_single_robot_info": [
                            {"target_pos_x": 620, "target_pos_y": 480, "is_high_light": 0},
                            {"target_pos_x": 980 + (state.tick * 10) % 200, "target_pos_y": 760, "is_high_light": 1},
                            {"target_pos_x": 1150, "target_pos_y": 920, "is_high_light": 0},
                            {"target_pos_x": 1420, "target_pos_y": 650, "is_high_light": 1},
                            {"target_pos_x": 1950, "target_pos_y": 890, "is_high_light": 1},
                            {"target_pos_x": 2120, "target_pos_y": 540, "is_high_light": 0},
                            {"target_pos_x": 2310, "target_pos_y": 1040, "is_high_light": 1},
                            {"target_pos_x": 1760, "target_pos_y": 390, "is_high_light": 0},
                        ]
                    })
                    srv.send("RuneStatusSync", {
                        "rune_status": state.rune_status,
                        "activated_arms": state.rune_arms,
                        "average_rings": 6.5,
                    })
                    srv.send("SentryStatusSync", {
                        "posture_id": state.sentry_posture,
                        "is_weakened": False,
                        "is_powered": True,
                    })
                    srv.send("DartSelectTargetStatusSync", {
                        "target_id": state.dart_target,
                        "open": state.dart_open,
                    })
                    srv.send("RobotPerformanceSelectionSync", {
                        "shooter": state.shooter_level,
                        "chassis": state.chassis_level,
                        "sentry_control": state.sentry_mode,
                    })
                    srv.send("Buff", {
                        "robot_id": 3,
                        "buff_type": 2,
                        "buff_level": 25,
                        "buff_max_time": 30,
                        "buff_left_time": 30 - (state.tick % 30),
                    })
                    srv.send("Buff", {
                        "robot_id": 3,
                        "buff_type": 1,
                        "buff_level": 50,
                        "buff_max_time": 0,
                        "buff_left_time": 0,
                    })
                    if state.tick % 4 == 1:
                        srv.send("Event", {"event_id": 1, "param": f"sim_tick_{state.tick}"})
                    if state.tick % 6 == 3:
                        gate_param = "开启" if (state.tick // 6) % 2 == 0 else "关闭"
                        srv.send("Event", {"event_id": 10, "param": gate_param})
                    if state.tick % 10 == 5:
                        srv.send("Event", {"event_id": 12, "param": ""})
                    if args.with_penalty and state.tick % 8 == 4:
                        penalty_count = (state.tick // 8) + 1
                        srv.send("PenaltyInfo", {
                            "penalty_type": 1,
                            "penalty_effect_sec": 10,
                            "total_penalty_num": penalty_count,
                        })

            time.sleep(0.05)
    finally:
        srv.close()
        with log_lock:
            if log_fp is not None:
                log_fp.close()

    return 0


if __name__ == "__main__":
    sys.exit(main())
