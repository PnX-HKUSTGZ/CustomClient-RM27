# MQTT Transport

Implements the RM2027 V1.0.0 MQTT 3.1.1 client transport on top of `MQTTnet` 5.x.

Components:
- `MqttTransportOptions`: Broker host/port (`192.168.12.1:3333` default), client ID (`"3"`), radar wire format, keepalive, reconnect backoff, and uplink rate-limiting configuration.
- `IMqttClientAdapter` & `MqttNetClientAdapter`: Thin MQTTnet wrapper pinned to `MqttProtocolVersion.V311`, `CleanSession = true`, QoS 1 subscriptions and publishing.
- `TopicFreshnessTracker`: Per-topic reception timestamp monitor flagging stale periodic downlink topics while never timing out triggered topics.
- `Rm2027MqttTelemetrySource`: Implements `ITelemetrySource` and `ICommandTransport` with a single reconnect/resubscribe loop, bounded non-blocking outbound queue, rate limiting, and `IMainThreadDispatcher` marshaling.
