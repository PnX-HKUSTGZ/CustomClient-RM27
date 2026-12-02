using System;
using RmClient.Core.Settings;
using RmClient.Core.State;

namespace RmClient.Transport.MultiClient;

public sealed record ClientSessionIdentity(
    string InstanceId,
    string RobotId,
    TeamSide Team,
    ClientRole Role)
{
    public static ClientSessionIdentity Create(string robotId, TeamSide team, ClientRole role)
    {
        var safeRobotId = string.IsNullOrWhiteSpace(robotId) ? "3" : robotId.Trim();
        var instanceId = Guid.NewGuid().ToString("N")[..8];
        return new ClientSessionIdentity(instanceId, safeRobotId, team, role);
    }
}

public enum RelayCommandKind : byte
{
    PurchaseAmmo = 1,
    RemoteExchange = 2,
    SubmitMapMarker = 3,
    TriggerRune = 4,
    RequestRespawn = 5,
    SendAssembly = 6,
    SendPerformanceSelection = 7,
    SendSentryControl = 8,
    SendDartCommand = 9,
    SendKeyboardMouse = 10,
    SendCustomControl = 11,
}

public sealed record CommandEnvelope(
    string CorrelationId,
    string IdempotencyKey,
    string SenderInstanceId,
    RelayCommandKind Kind,
    byte[] Payload,
    long SentAtUnixMs);
