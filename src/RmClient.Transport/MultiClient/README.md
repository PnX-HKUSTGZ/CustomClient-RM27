# Multi-Client Coordination (M3: Single-Machine Primary-Replica)

Single-machine multi-client coordination over loopback (`127.0.0.1:<RelayPort>`) length-prefixed binary TCP (`RelayProtocol`):

- **Session Identity (`ClientSessionIdentity`)**: Generates a unique 8-char hex `InstanceId` per client process along with `RobotId`, `TeamSide`, and `ClientRole` (`Standalone` / `Primary` / `Secondary`).
- **Primary Loopback Relay (`LocalRelayServer`)**: Caches the latest validated MQTT downlink frame per topic and pushes an ordered snapshot (`GameStatus -> RobotStaticStatus -> GlobalUnitStatus -> RobotDynamicStatus -> others`) on `Hello` handshake for immediate first-frame alignment. Uses per-replica bounded `RelayOutboundQueue` (`64` control frames / `128` stream frames) so slow or terminated replicas cannot stall Primary ingestion or the Godot main thread.
- **Replica Proxy (`ReplicaTelemetrySource`)**: Connects with exponential backoff (`200 ms -> 2000 ms`), decodes mirrored downlink frames into `TerminalStore`, and forwards operator commands and `CustomControl` lease requests back to Primary.
- **Command Arbitration (`CommandArbiter`)**: Deduplicates high-value discrete actions (`PurchaseAmmo`, `RemoteExchange`, `RequestRespawn`, `SendDartCommand`) within a `1.5 s` window across Primary and Secondary, restricts 75 Hz `KeyboardMouseControl` to `PrimaryInstanceId`, and arbitrates 75 Hz `CustomControl` via an exclusive `3.0 s` TTL lease.
