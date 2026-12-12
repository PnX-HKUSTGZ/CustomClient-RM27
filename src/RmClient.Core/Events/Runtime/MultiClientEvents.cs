using RmClient.Core.Settings;

namespace RmClient.Core.Events.Runtime;

public enum RelayRuntimeState
{
    Stopped = 0,
    Listening = 1,
    Failed = 2,
}

public sealed record MultiClientTopologyChangedEvent(
    ClientRole Role,
    int ConnectedReplicas,
    string CustomControlOwnerId,
    RelayRuntimeState RelayState = RelayRuntimeState.Stopped,
    string ListenEndpoint = "",
    string RelayError = "") : IDomainEvent;

public sealed record MultiClientControlLeaseChangedEvent(
    string StreamName,
    string OwnerInstanceId,
    bool IsLocalOwner) : IDomainEvent;
