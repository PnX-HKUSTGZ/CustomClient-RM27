using RmClient.Core.Settings;

namespace RmClient.Core.Events.Runtime;

public sealed record MultiClientTopologyChangedEvent(
    ClientRole Role,
    int ConnectedReplicas,
    string CustomControlOwnerId) : IDomainEvent;

public sealed record MultiClientControlLeaseChangedEvent(
    string StreamName,
    string OwnerInstanceId,
    bool IsLocalOwner) : IDomainEvent;
