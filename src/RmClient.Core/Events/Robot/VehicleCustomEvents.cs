using RmClient.Core.State;

namespace RmClient.Core.Events.Robot;

public sealed record VehicleCustomStateUpdatedEvent(VehicleCustomState State) : IDomainEvent;

public sealed record AimOverlayFrameReceivedEvent(AimOverlayFrame Frame) : IDomainEvent;

public sealed record CustomGraphicPayloadReceivedEvent(byte[] Payload) : IDomainEvent;

public sealed record CustomSideChannelReceivedEvent(byte[] Payload) : IDomainEvent;
