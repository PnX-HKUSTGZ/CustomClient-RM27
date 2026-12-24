using RmClient.Core.State;

namespace RmClient.Core.Events.Tactical;

public sealed record MapMarkerSubmittedEvent(
    NormalizedPoint Position,
    MapMarkerKind Kind,
    int ReceiverId,
    int EnemyId = 0,
    int AsciiCode = 0) : IDomainEvent;

public sealed record RobotMessageUpdatedEvent(string Message) : IDomainEvent;

public sealed record SystemEventAppendedEvent(string Message) : IDomainEvent;

public sealed record RemoteMapMarkerReceivedEvent(
    NormalizedPoint Position,
    MapMarkerKind Kind,
    int EnemyId,
    int Mode,
    int MarkType,
    int AsciiCode) : IDomainEvent;

public sealed record RadarPositionsUpdatedEvent(RadarTargetSample[] Targets) : IDomainEvent;

public sealed record RobotPathPlanReceivedEvent(
    int Intention,
    int StartX,
    int StartY,
    int[] OffsetX,
    int[] OffsetY,
    int SenderId) : IDomainEvent;

public sealed record PenaltyReceivedEvent(
    int PenaltyType,
    int EffectSeconds,
    int TotalPenaltyCount) : IDomainEvent;

public sealed record SentryControlResultEvent(
    int CommandId,
    int ResultCode) : IDomainEvent;

public sealed record CustomByteBlockReceivedEvent(byte[] Data) : IDomainEvent;

public sealed record FloatingEventReceivedEvent(FloatingEventEntry Entry) : IDomainEvent;
