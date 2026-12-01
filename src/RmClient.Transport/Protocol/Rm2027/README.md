# RM2027 Protocol Codecs & Event Mappers

Implements RM2027 V1.0.0 Protobuf serialization/deserialization, pre-send constraint validation,
and bidirectional mapping with `RmClient.Core` domain state and `IEventBus` events.

Components:
- `Rm2027Topics`: All 32 MQTT topic names (9 uplink + 23 downlink) and official frequency / stale timeout table.
- `Rm2027Ids`: Appendix II robot ID conversions (Red 1..99 / Blue 101..199; 2/102 reserved) and 28m × 15m arena normalization.
- `Rm2027Validator`: Pre-send constraint checks (`CustomControl` ≤ 60B, `CustomByteBlock` ≤ 300B, `MapClick*` 7B `robot_id`, `CommonCommand` 17mm ×10, etc.).
- `Rm2027Codec`: Protobuf encoding/decoding including `RadarInfoToClient` dual wire format (`nested` / `flat`).
- `Rm2027DownlinkMapper`: Applies all 23 downlink messages to `TerminalStore` and `IEventBus`, respecting `GlobalUnitStatus` R/B outpost asymmetry and ignoring `RobotDynamicStatus.reserved`.
- `Rm2027UplinkBuilder`: Builds validated uplink protobuf commands from `ICommandTransport` calls.
