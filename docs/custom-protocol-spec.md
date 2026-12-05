# Custom Data Stream & PNX-Bin v1 Protocol Specification

## 1. Overview & Downlink Demuxing (`CustomByteBlock`, `0x0310`)

RM2027 `CustomByteBlock` (`0x0310`) provides a raw downlink byte stream from the robot onboard computer / custom client transmitter (`<= 300 bytes` per frame at up to `50 Hz`, best-effort without retransmission).

`CustomByteBlockDemuxer` inspects the leading two bytes (`frame[0..1]`) to route each incoming block cleanly:

| Prefix Bytes | Stream Type | Consumer | Storage Policy |
| :--- | :--- | :--- | :--- |
| `0x50 0x58` (`"PX"`) | **PNX-Bin v1** private telemetry frame | `PnxBinCodec` -> `TerminalStore` / `IEventBus` | Hot/cold split: scalar sections enter `MatchState.VehicleCustom`; aim overlay frames emit `AimOverlayFrameReceivedEvent` directly without entering `MatchState`. |
| `0x50 0x56` (`"PV"`) | Reserved high-throughput side channel | `CustomSideChannelReceivedEvent` | Reserved bypass; never enters `TerminalStore` / `MatchState`. |
| Any other bytes | Official custom graphic drawing stream | `CustomGraphicPayloadReceivedEvent` -> `CustomProtocolRenderer` | Rendered incrementally on `CustomUiLayer` without touching `MatchState`. |

> Note: When `UserSettingsData.CustomStreamEnabled == false` (`PrivateProtocolEnabled = false`), `"PX"` packets are not decoded by PNX-Bin and fall through to `CustomGraphicPayloadReceivedEvent`.

---

## 2. PNX-Bin v1 Downlink Frame Format (Little-Endian)

Total frame length: `9 + payload_len <= 300` bytes (minimum `9` bytes when `payload_len == 0`).

### 2.1 Header & Trailer

| Offset | Size | Type | Field | Description |
| :--- | :--- | :--- | :--- | :--- |
| `0` | `2` | `uint16_t` | `magic` | `0x5850` little-endian (wire bytes `0x50, 0x58`, `"PX"`) |
| `2` | `1` | `uint8_t` | `version` | `0x01` (PNX-Bin v1) |
| `3` | `1` | `uint8_t` | `schema_id` | `0x00` Common, `0x01` Hero, `0x02` Engineer, `0x03` Infantry, `0x07` Sentry, `0x08` Dart |
| `4` | `1` | `uint8_t` | `flags` | `bit0 (0x01)` Common 12 B, `bit1 (0x02)` Aim Visual 10 B, `bit2 (0x04)` Vehicle-specific, `bit3 (0x08)` Aim MPC 8 B |
| `5` | `1` | `uint8_t` | `seq` | Monotonic wrapping sequence `0..255` |
| `6` | `2` | `uint16_t` | `payload_len` | Byte length `N` of `payload` (`0..291`) |
| `8` | `N` | `uint8_t[N]` | `payload` | Concatenated sections ordered strictly by `bit0`, `bit1`, `bit2`, `bit3` |
| `8 + N` | `1` | `uint8_t` | `crc8` | **CRC-8/MAXIM** over bytes `0 .. (8 + N - 1)` |

### 2.2 Payload Sections (Ordered by `flags` bit0 -> bit1 -> bit2 -> bit3)

> **2.0 s Private Stream Timeout Degradation**: Vehicle HUD widgets (`SuperCapCompassWidget`, `HeroLobWidget`, `InfantrySpinRuneWidget`, `SentryNavWidget`) automatically fall back to official referee telemetry and display `"私有流超时/未接入 · ..."` if no fresh `VehicleCustomStateUpdatedEvent` arrives within `2.0 s`.

#### A. Common Extension Section (`flags & 0x01`, `12` bytes)

| Offset | Size | Type | Field | Unit / Semantics |
| :--- | :--- | :--- | :--- | :--- |
| `0` | `2` | `uint16_t` | `cap_voltage_mv` | Supercapacitor voltage in millivolts |
| `2` | `1` | `uint8_t` | `cap_energy_pct` | Supercapacitor remaining percentage (`0..100`) |
| `3` | `1` | `uint8_t` | `chassis_mode` | `0=Unknown, 1=Follow, 2=Spin, 3=Lob/Deploy, 4=Auto` |
| `4` | `2` | `int16_t` | `chassis_rel_yaw_cdeg` | Chassis yaw relative to gimbal (`0.01 deg`, signed) |
| `6` | `2` | `int16_t` | `gimbal_pitch_cdeg` | Gimbal pitch angle (`0.01 deg`, signed) |
| `8` | `4` | `uint32_t` | `status_bits` | Vehicle-defined bitfield |

#### B. Aim Visual Section (`flags & 0x02`, `10` bytes)

| Offset | Size | Type | Field | Unit / Semantics |
| :--- | :--- | :--- | :--- | :--- |
| `0` | `1` | `uint8_t` | `aim_state` | `0=Off/Lost, 1=Tracking, 2=Locked` |
| `1` | `1` | `uint8_t` | `target_id` | Locked target robot ID (`0` if unspecified) |
| `2` | `2` | `uint16_t` | `box_cx_norm` | Normalized center X (`0..10000` -> `0.0..1.0`) |
| `4` | `2` | `uint16_t` | `box_cy_norm` | Normalized center Y (`0..10000` -> `0.0..1.0`) |
| `6` | `1` | `uint8_t` | `box_w_norm` | Normalized box width (`0..255` -> `0.0..1.0`) |
| `7` | `1` | `uint8_t` | `box_h_norm` | Normalized box height (`0..255` -> `0.0..1.0`) |
| `8` | `2` | `uint16_t` | `distance_cm` | Target distance in centimeters |

#### C. Vehicle-Specific Section (`flags & 0x04`)

- **Hero (`schema_id = 0x01`, `12` bytes)**:
  - `lob_pitch_cdeg (int16)`, `fric_left_rpm (uint16)`, `fric_right_rpm (uint16)`, `feeder_jammed (uint8)`, `zoom_level (uint8)`, `ballistic_offset_x (int16)`, `ballistic_offset_y (int16)`
- **Engineer (`schema_id = 0x02`, `16` bytes)**:
  | Offset | Size | Type | Field | Unit / Semantics |
  | :--- | :--- | :--- | :--- | :--- |
  | `0` | `2` | `int16_t` | `joint1_cdeg` | Robotic arm joint 1 angle (`0.01 deg`) |
  | `2` | `2` | `int16_t` | `joint2_cdeg` | Robotic arm joint 2 angle (`0.01 deg`) |
  | `4` | `2` | `int16_t` | `joint3_cdeg` | Robotic arm joint 3 angle (`0.01 deg`) |
  | `6` | `2` | `int16_t` | `joint4_cdeg` | Robotic arm joint 4 angle (`0.01 deg`) |
  | `8` | `2` | `int16_t` | `joint5_cdeg` | Robotic arm joint 5 angle (`0.01 deg`) |
  | `10` | `2` | `int16_t` | `joint6_cdeg` | Robotic arm joint 6 angle (`0.01 deg`) |
  | `12` | `1` | `uint8_t` | `limit_alarm_bits` | Joint limit switch alarm bitmask |
  | `13` | `1` | `uint8_t` | `pump_vacuum_kpa` | Vacuum pump negative pressure (`kPa`) |
  | `14` | `1` | `uint8_t` | `ore_slot_bits` | Onboard ore storage slot occupancy bitmask |
  | `15` | `1` | `uint8_t` | `exchange_fsm_stage` | Exchange station FSM stage |
- **Infantry (`schema_id = 0x03`, `8` bytes)**:
  - `spin_rpm (int16)`, `rune_confidence (uint8)`, `shoot_freq_hz (uint8)`, `booster_temp_c (uint8)`, `reserved[3]`
- **Sentry (`schema_id = 0x07`, `12` bytes)**:
  - `nav_state (uint8)`, `nav_target_x_cm (uint16)`, `nav_target_y_cm (uint16)`, `sub_gimbal_locked (uint8)`, `decision_code (uint16)`, `reserved[4]`
- **Dart (`schema_id = 0x08`, `8` bytes)**:
  | Offset | Size | Type | Field | Unit / Semantics |
  | :--- | :--- | :--- | :--- | :--- |
  | `0` | `2` | `uint16_t` | `tension_pos_mm` | Elastic tension actuator position (`mm`) |
  | `2` | `1` | `uint8_t` | `dart_remaining` | Remaining darts in magazine (`0..4`) |
  | `3` | `2` | `int16_t` | `guide_offset_px` | Vision guide light lateral pixel offset (`px`, signed) |
  | `5` | `1` | `uint8_t` | `gate_state` | Dart launch gate state (`0=Closed, 1=Opening, 2=Open, 3=Error`) |
  | `6` | `2` | `uint8_t[2]` | `reserved` | Reserved (`0x00, 0x00`) |

#### D. Aim MPC Extension Section (`flags & 0x08`, `8` bytes)

| Offset | Size | Type | Field | Unit / Semantics |
| :--- | :--- | :--- | :--- | :--- |
| `0` | `2` | `uint16_t` | `pred_x_norm` | Predicted hit X (`0..10000` -> `0.0..1.0`) |
| `2` | `2` | `uint16_t` | `pred_y_norm` | Predicted hit Y (`0..10000` -> `0.0..1.0`) |
| `4` | `2` | `int16_t` | `target_omega_crad_s` | Target spin angular velocity (`0.01 rad/s`, e.g. `ekf_x[7] * 100`) |
| `6` | `1` | `uint8_t` | `tracker_meta` | `low4`: `0=Lost,1=Detecting,2=Tracking,3=TempLost,4=Switching,5=BuffTrack,6=BuffRecover`; `high4`: `lock_id (0..3, 0xF=none)` |
| `7` | `1` | `uint8_t` | `fire_flags` | `bit0=control`, `bit1=fire`, `bit2=high_speed_mode`, `bit3=buff_cooldown` |

---

## 3. PNX-Bin v1 Uplink Format (`CustomControl`, `0x0302`)

Total frame length: `5 + payload_len <= 60` bytes (`payload_len <= 55`, up to `75 Hz`).

| Offset | Size | Type | Field | Description |
| :--- | :--- | :--- | :--- | :--- |
| `0` | `1` | `uint8_t` | `magic` | `0xA5` |
| `1` | `1` | `uint8_t` | `schema_id` | Target command schema ID (`0x00` peripheral, `0x10` tactical focus/invincible uplink) |
| `2` | `1` | `uint8_t` | `seq` | Monotonic wrapping sequence `0..255` |
| `3` | `1` | `uint8_t` | `payload_len` | `0..55` |
| `4` | `N` | `uint8_t[N]` | `payload` | Peripheral / operator custom payload |
| `4 + N` | `1` | `uint8_t` | `crc8` | **CRC-8/MAXIM** over bytes `0 .. (4 + N - 1)` |

### 3.1 Tactical Focus & Invincible Mask Uplink (`schema_id = 0x10`, `10` bytes, `10 Hz` / On-Change)

Sent via `CustomControl` (`0x0302`) by `InputUplinkBridge` whenever live transport is connected (even outside combat focus when tactical state changes).

| Offset | Size | Type | Field | Unit / Semantics |
| :--- | :--- | :--- | :--- | :--- |
| `0` | `1` | `uint8_t` | `focus_target_id` | Team focus target RM2027 Robot ID (`0 = none`, `1..15`) |
| `1` | `1` | `uint8_t` | `focus_policy` | `0 = Off`, `1 = BoostPriority`, `2 = StrictOnly` |
| `2` | `2` | `uint16_t` | `invincible_mask` | Enemy respawn invincibility bitmask (`bit N = 1 << robot_id`, `robot_id in 1..15`, default `5.0 s` window on `0 -> >0` HP transition) |
| `4` | `1` | `uint8_t` | `aim_mode_hint` | Optional aim mode hint (`0 = auto/default`) |
| `5` | `1` | `uint8_t` | `focus_ttl_ds` | Remaining focus TTL in `0.1 s` units (`0..255`, i.e. `0.0..25.5 s`) |
| `6` | `2` | `uint16_t` | `tactical_flags` | `bit0 = focus target is high-speed spin`; others reserved (`0`) |
| `8` | `2` | `uint8_t[2]` | `reserved` | Reserved (`0x00, 0x00`) |

### 3.2 `auto-aim-27` `ArmorName` <-> RM2027 Robot ID Mapping

| `auto-aim-27` `ArmorName` | Enum Value | RM2027 Robot ID | Role |
| :--- | :---: | :---: | :--- |
| `one` | `0` | `1` | Hero |
| `two` | `1` | `2` | Engineer |
| `three` | `2` | `3` | Standard Infantry 3 |
| `four` | `3` | `4` | Standard Infantry 4 |
| `five` | `4` | `5` | Standard Infantry 5 |
| `sentry` | `5` | `7` | Sentry |
| `outpost` | `6` | `10` | Outpost |
| `base` | `7` | `11` | Base |

---

## 4. C / C++ Reference Definitions (`__attribute__((packed))`)

```c
#pragma once
#include <stdint.h>
#include <stddef.h>

#ifdef __cplusplus
extern "C" {
#endif

#define PNX_BIN_DOWNLINK_MAGIC   0x5850u /* bytes: 0x50, 0x58 ("PX") */
#define PNX_BIN_UPLINK_MAGIC     0xA5u
#define PNX_BIN_VERSION          0x01u
#define PNX_BIN_MAX_DOWNLINK     300u
#define PNX_BIN_MAX_UPLINK       60u
#define PNX_BIN_MAX_UP_PAYLOAD   55u

enum pnx_schema_id {
    PNX_SCHEMA_COMMON           = 0x00,
    PNX_SCHEMA_HERO             = 0x01,
    PNX_SCHEMA_ENGINEER         = 0x02,
    PNX_SCHEMA_INFANTRY         = 0x03,
    PNX_SCHEMA_SENTRY           = 0x07,
    PNX_SCHEMA_DART             = 0x08,
    PNX_SCHEMA_TACTICAL_UPLINK  = 0x10,
};

enum pnx_flags {
    PNX_FLAG_COMMON  = 1u << 0,
    PNX_FLAG_AIM     = 1u << 1,
    PNX_FLAG_VEHICLE = 1u << 2,
    PNX_FLAG_AIM_MPC = 1u << 3,
};

enum pnx_focus_policy {
    PNX_FOCUS_OFF            = 0,
    PNX_FOCUS_BOOST_PRIORITY = 1,
    PNX_FOCUS_STRICT_ONLY    = 2,
};

typedef struct __attribute__((packed)) {
    uint16_t magic;
    uint8_t  version;
    uint8_t  schema_id;
    uint8_t  flags;
    uint8_t  seq;
    uint16_t payload_len;
} pnx_downlink_header_t;

typedef struct __attribute__((packed)) {
    uint16_t cap_voltage_mv;
    uint8_t  cap_energy_pct;
    uint8_t  chassis_mode;
    int16_t  chassis_rel_yaw_cdeg;
    int16_t  gimbal_pitch_cdeg;
    uint32_t status_bits;
} pnx_common_ext_t;

typedef struct __attribute__((packed)) {
    uint8_t  aim_state;
    uint8_t  target_id;
    uint16_t box_cx_norm; /* 0..10000 -> 0.0..1.0 */
    uint16_t box_cy_norm; /* 0..10000 -> 0.0..1.0 */
    uint8_t  box_w_norm;
    uint8_t  box_h_norm;
    uint16_t distance_cm;
} pnx_aim_visual_t;

typedef struct __attribute__((packed)) {
    uint16_t pred_x_norm;         /* 0..10000 -> 0.0..1.0 */
    uint16_t pred_y_norm;         /* 0..10000 -> 0.0..1.0 */
    int16_t  target_omega_crad_s; /* 0.01 rad/s (ekf_x[7] * 100) */
    uint8_t  tracker_meta;        /* low4: tracker state, high4: lock_id (0..3, 0xF=none) */
    uint8_t  fire_flags;          /* bit0=control, bit1=fire, bit2=high_speed_mode, bit3=buff_cooldown */
} pnx_aim_mpc_t;

typedef struct __attribute__((packed)) {
    int16_t  lob_pitch_cdeg;
    uint16_t fric_left_rpm;
    uint16_t fric_right_rpm;
    uint8_t  feeder_jammed;
    uint8_t  zoom_level;
    int16_t  ballistic_offset_x;
    int16_t  ballistic_offset_y;
} pnx_hero_ext_t;

typedef struct __attribute__((packed)) {
    int16_t spin_rpm;
    uint8_t rune_confidence;
    uint8_t shoot_freq_hz;
    uint8_t booster_temp_c;
    uint8_t reserved[3];
} pnx_infantry_ext_t;

typedef struct __attribute__((packed)) {
    uint8_t  nav_state;
    uint16_t nav_target_x_cm;
    uint16_t nav_target_y_cm;
    uint8_t  sub_gimbal_locked;
    uint16_t decision_code;
    uint8_t  reserved[4];
} pnx_sentry_ext_t;

typedef struct __attribute__((packed)) {
    int16_t joint1_cdeg;
    int16_t joint2_cdeg;
    int16_t joint3_cdeg;
    int16_t joint4_cdeg;
    int16_t joint5_cdeg;
    int16_t joint6_cdeg;
    uint8_t limit_alarm_bits;
    uint8_t pump_vacuum_kpa;
    uint8_t ore_slot_bits;
    uint8_t exchange_fsm_stage;
} pnx_engineer_ext_t;

typedef struct __attribute__((packed)) {
    uint16_t tension_pos_mm;
    uint8_t  dart_remaining;
    int16_t  guide_offset_px;
    uint8_t  gate_state;
    uint8_t  reserved[2];
} pnx_dart_ext_t;

typedef struct __attribute__((packed)) {
    uint8_t magic;       /* 0xA5 */
    uint8_t schema_id;
    uint8_t seq;
    uint8_t payload_len; /* <= 55 */
} pnx_uplink_header_t;

/*
 * Integration note for auto-aim-27 Decider:
 * - On receiving CustomControl (0x0302) with magic=0xA5 and schema_id=PNX_SCHEMA_TACTICAL_UPLINK:
 *   1. Validate length (15 bytes total) and CRC-8/MAXIM.
 *   2. Map invincible_mask bit N (1u << robot_id) via Section 3.2 ArmorName <-> Robot ID table
 *      to suppress firing / target selection against recently respawned invincible enemies.
 *   3. When focus_target_id > 0 and focus_ttl_ds > 0, apply focus_policy (BoostPriority or StrictOnly)
 *      toward the mapped ArmorName in Decider target scoring.
 */
typedef struct __attribute__((packed)) {
    uint8_t  focus_target_id;
    uint8_t  focus_policy;
    uint16_t invincible_mask;
    uint8_t  aim_mode_hint;
    uint8_t  focus_ttl_ds;
    uint16_t tactical_flags;
    uint8_t  reserved[2];
} pnx_tactical_uplink_t;

static inline uint8_t pnx_crc8_maxim(const uint8_t *data, size_t len) {
    uint8_t crc = 0x00u;
    for (size_t i = 0; i < len; ++i) {
        crc ^= data[i];
        for (int b = 0; b < 8; ++b) {
            crc = (crc & 0x01u) ? (uint8_t)((crc >> 1) ^ 0x8Cu) : (uint8_t)(crc >> 1);
        }
    }
    return crc;
}

#ifdef __cplusplus
}
#endif
```

---

## 5. MultiClient v1 Single-Machine Relay & M4 Cross-Vehicle Coordination

### 5.1 Single-Machine MultiClient v1 Loopback Relay (`127.0.0.1:13333`)

Primary (`ClientRole.Primary`) hosts `LocalRelayServer` on `127.0.0.1:13333` (configurable via `relay_host`/`relay_port`) for Secondary (`ClientRole.Secondary`) display/co-pilot clients on the same host.

- **TCP Framing (`RelayProtocol`)**: `[int32 big-endian body_len (1..65536)][uint8 msg_type][byte[body_len - 1] payload]`
  - `0x01 Hello`, `0x02 DownlinkFrame`, `0x03 CommandRequest`, `0x04 CommandResponse`, `0x05 LeaseRequest`, `0x06 LeaseNotice`, `0x07 Ping`, `0x08 Pong`, `0x09 CommandQueued`, `0x0A SnapshotAge`.
- **First-frame snapshot**: `Hello` and `DownlinkFrame` keep their original wire layout. For an aged periodic sample, a `SnapshotAge` metadata frame (same encoding as a downlink body, with the topic, zero payload length and a trailing big-endian `int32` age in milliseconds) immediately precedes the matching `DownlinkFrame`. Legacy replicas skip the unknown metadata frame; new replicas also accept inline ages from intermediate builds. Periodic topics that carry deltas retain prior optional fields unless explicitly overwritten. Unit health and ammunition arrays are merged by slot, and positions are kept by robot ID. Game and robot identity data precede dependent robot updates.
- **Graphic state**: The snapshot clears old official custom graphics and restores the current figures by layer and name, including the latest character text. Past notifications, deleted graphics and private telemetry are not replayed.
- **Backpressure isolation**: The initial snapshot is written before live traffic, outside the bounded queues. After that, replaceable telemetry uses a 128-frame drop-oldest queue. Control responses and persistent graphic changes use a 64-frame reliable queue; overflow disconnects the slow replica so it can resynchronize.
- **Command Publication**: Relayed discrete commands expire after 2 s, checked by Primary on receipt and again before MQTT publication. `CommandQueued` is an intermediate notice. The final `CommandResponse` uses the same correlation ID and reports MQTT publication success or failure. This response describes the MQTT publication stage.
- **Command Arbitration (`CommandArbiter`)**:
  - The loopback relay binds each replica ID to one live connection. Duplicate IDs and the reserved primary ID are rejected at registration. Command and lease IDs must match the registered connection; only the registered owner can release its lease on disconnect. This is connection isolation, not OS-user authentication.
  - Discrete high-value actions (`PurchaseAmmo`, `RemoteExchange`, `RequestRespawn`, `SendDartCommand`) enforce a **`1.5 s`** idempotency deduplication window across Primary and forwarded Secondary commands.
  - `CustomControl` (`0x0302`) uses exclusive ownership with a **`3.0 s`** TTL lease (`LeaseRequest` / `LeaseNotice`), while `KeyboardMouseControl` (`75 Hz`) remains exclusively bound to `PrimaryInstanceId`.
  - `SubmitMapMarker` relay payload supports both legacy `14 B` (`x[4], y[4], kind[1], receiverId[4], team[1]`) and M4 extended `18 B` (appending big-endian `uint16 enemyId`, `uint16 ascii`).

### 5.2 M4 Cross-Vehicle Tactical Coordination (`TeamSyncMode`)

Default configuration is **`TeamSyncMode.Off`**, which opens **zero** additional network listeners or ports.

| Mode (`team_sync_mode`) | Transport | Competition Legality | Capabilities |
| :--- | :--- | :--- | :--- |
| `off` (`TeamSyncMode.Off`) | None | 100% Compliant | Local state & `0x0302 schema=0x10` robot uplink only (e.g. local F7 focus & enemy respawn invincibility mask). |
| `map_click` (`TeamSyncMode.MapClickMacro`) | `MapClickCoordinationTransport` over official `MapClickCmd`/`MapClickInfo` | **100% Competition Compliant** (zero extra ports) | Encodes tactical macros in `MapClickCmd.ascii` & `MapClickCmd.enemy_id`: `'F'` FocusTarget (`Attack`), `'E'` NeedEconomy (`Alert`), `'B'` EnemyLowOrEmpty (`Attack`), `'H'` NeedSupport (`Defend`); `ascii == 0` preserves native map markers. |
| `lan_hub` (`TeamSyncMode.LanHub`) | `LanHubCoordinationTransport` (`System.Net.Sockets` TCP, default `127.0.0.1:13334`) | Training ground / LAN only (disabled by default) | Length-prefixed TCP `[int32 BE body_len][uint8 type: 0x01=Macro, 0x02=PeerAim][payload]` with per-client bounded `Channel<byte[]>` (`64`, `DropOldest`), syncing LWW tactical macros (`10.0 s` TTL) and `PeerAimSummary` (`2.0 s` TTL). |
