using System;
using RmClient.Core.State;

namespace RmClient.Core.Commands;

public readonly record struct CommandDispatchResult(bool Accepted, string Message);

/// <summary>
/// Outbound command transport boundary implemented by live links (e.g. MQTT).
/// </summary>
public interface ICommandTransport
{
    bool IsLive { get; }

    CommandDispatchResult PurchaseAmmo(int amount, int caliber);
    CommandDispatchResult RemoteExchange(RemoteExchangeKind kind);
    CommandDispatchResult SubmitMapMarker(NormalizedPoint position, MapMarkerKind kind, int receiverId, TeamSide activeTeam);
    CommandDispatchResult SubmitMapMarker(
        NormalizedPoint position, MapMarkerKind kind, int receiverId, TeamSide activeTeam, int enemyId, int ascii) =>
        SubmitMapMarker(position, kind, receiverId, activeTeam);

    /// <summary>
    /// Calls onAccepted when the transport accepts the marker. A replica waits for the primary's response.
    /// </summary>
    CommandDispatchResult SubmitMapMarker(
        NormalizedPoint position, MapMarkerKind kind, int receiverId, TeamSide activeTeam,
        int enemyId, int ascii, Action onAccepted)
    {
        var result = SubmitMapMarker(position, kind, receiverId, activeTeam, enemyId, ascii);
        if (result.Accepted)
        {
            onAccepted();
        }
        return result;
    }

    CommandDispatchResult TriggerRune();
    CommandDispatchResult RequestRespawn(bool paid);
    CommandDispatchResult SendAssembly(int operation, int difficulty);
    CommandDispatchResult SendPerformanceSelection(int shooter, int chassis, int sentryControl);
    CommandDispatchResult SendSentryControl(int commandId);
    CommandDispatchResult SendDartCommand(int targetId, bool open, bool launchConfirm);
    CommandDispatchResult SendKeyboardMouse(int mouseX, int mouseY, int mouseZ, bool leftDown, bool rightDown, uint keyboardValue, bool midDown);
    CommandDispatchResult SendCustomControl(byte[] data);
}
