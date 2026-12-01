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
| `4` | `1` | `uint8_t` | `flags` | `bit0 (0x01)` Common 12 B, `bit1 (0x02)` Aim Visual 10 B, `bit2 (0x04)` Vehicle-specific |
| `5` | `1` | `uint8_t` | `seq` | Monotonic wrapping sequence `0..255` |
| `6` | `2` | `uint16_t` | `payload_len` | Byte length `N` of `payload` (`0..291`) |
| `8` | `N` | `uint8_t[N]` | `payload` | Concatenated sections ordered strictly by `bit0`, `bit1`, `bit2` |
| `8 + N` | `1` | `uint8_t` | `crc8` | **CRC-8/MAXIM** over bytes `0 .. (8 + N - 1)` |

### 2.2 Payload Sections (Ordered by `flags` bit0 -> bit1 -> bit2)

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
| `2` | `2` | `uint16_t` | `box_cx_norm` | Normalized center X (`0..65535` -> `0.0..1.0`) |
| `4` | `2` | `uint16_t` | `box_cy_norm` | Normalized center Y (`0..65535` -> `0.0..1.0`) |
| `6` | `1` | `uint8_t` | `box_w_norm` | Normalized box width (`0..255` -> `0.0..1.0`) |
| `7` | `1` | `uint8_t` | `box_h_norm` | Normalized box height (`0..255` -> `0.0..1.0`) |
| `8` | `2` | `uint16_t` | `distance_cm` | Target distance in centimeters |

#### C. Vehicle-Specific Section (`flags & 0x04`)

- **Hero (`schema_id = 0x01`, `12` bytes)**:
  - `lob_pitch_cdeg (int16)`, `fric_left_rpm (uint16)`, `fric_right_rpm (uint16)`, `feeder_jammed (uint8)`, `zoom_level (uint8)`, `ballistic_offset_x (int16)`, `ballistic_offset_y (int16)`
- **Engineer (`schema_id = 0x02`, `16` bytes)**:
  - `reserved[16]`
- **Infantry (`schema_id = 0x03`, `8` bytes)**:
  - `spin_rpm (int16)`, `rune_confidence (uint8)`, `shoot_freq_hz (uint8)`, `booster_temp_c (uint8)`, `reserved[3]`
- **Sentry (`schema_id = 0x07`, `12` bytes)**:
  - `nav_state (uint8)`, `nav_target_x_cm (uint16)`, `nav_target_y_cm (uint16)`, `sub_gimbal_locked (uint8)`, `decision_code (uint16)`, `reserved[4]`
- **Dart (`schema_id = 0x08`, `8` bytes)**:
  - `reserved[8]`

---

## 3. PNX-Bin v1 Uplink Format (`CustomControl`, `0x0302`)

Total frame length: `5 + payload_len <= 60` bytes (`payload_len <= 55`, up to `75 Hz`).

| Offset | Size | Type | Field | Description |
| :--- | :--- | :--- | :--- | :--- |
| `0` | `1` | `uint8_t` | `magic` | `0xA5` |
| `1` | `1` | `uint8_t` | `schema_id` | Target command schema ID |
| `2` | `1` | `uint8_t` | `seq` | Monotonic wrapping sequence `0..255` |
| `3` | `1` | `uint8_t` | `payload_len` | `0..55` |
| `4` | `N` | `uint8_t[N]` | `payload` | Peripheral / operator custom payload |
| `4 + N` | `1` | `uint8_t` | `crc8` | **CRC-8/MAXIM** over bytes `0 .. (4 + N - 1)` |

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
    PNX_SCHEMA_COMMON   = 0x00,
    PNX_SCHEMA_HERO     = 0x01,
    PNX_SCHEMA_ENGINEER = 0x02,
    PNX_SCHEMA_INFANTRY = 0x03,
    PNX_SCHEMA_SENTRY   = 0x07,
    PNX_SCHEMA_DART     = 0x08,
};

enum pnx_flags {
    PNX_FLAG_COMMON  = 1u << 0,
    PNX_FLAG_AIM     = 1u << 1,
    PNX_FLAG_VEHICLE = 1u << 2,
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
    uint16_t box_cx_norm;
    uint16_t box_cy_norm;
    uint8_t  box_w_norm;
    uint8_t  box_h_norm;
    uint16_t distance_cm;
} pnx_aim_visual_t;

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
    uint8_t reserved[16];
} pnx_engineer_ext_t;

typedef struct __attribute__((packed)) {
    uint8_t reserved[8];
} pnx_dart_ext_t;

typedef struct __attribute__((packed)) {
    uint8_t magic;       /* 0xA5 */
    uint8_t schema_id;
    uint8_t seq;
    uint8_t payload_len; /* <= 55 */
} pnx_uplink_header_t;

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
