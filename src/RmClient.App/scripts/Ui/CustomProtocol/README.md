# Official Custom UI Protocol Renderer

`0x0310` (`CustomByteBlock`) serves as the shared downlink byte bus. `CustomByteBlockDemuxer` splits out `"PX"` (PNX-Bin v1 private telemetry) and `"PV"` (reserved side channel), and forwards non-private graphic drawing packets via `CustomGraphicPayloadReceivedEvent` exclusively to `CustomProtocolRenderer` in this folder.

`0x0311` (`CustomGraphicData` / regular graphic link) remains an independent standard link channel.
