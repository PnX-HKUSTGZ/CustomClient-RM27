using RmClient.Core.State;

namespace RmClient.Core.Events.Tactical;

public sealed record TeamCoordinationUpdatedEvent(TeamCoordinationState State) : IDomainEvent;

public sealed record TacticalMacroReceivedEvent(TacticalMacroSignal Signal, bool IsLocalOrigin = false) : IDomainEvent;
