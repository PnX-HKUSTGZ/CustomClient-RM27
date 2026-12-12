using System;
using RmClient.Core.State;

namespace RmClient.Transport.Protocol.Rm2027;

/// <summary>
/// RM2027 Appendix II robot ID conversions and arena coordinate normalization helpers.
/// Arena size: 28.0 m x 15.0 m (2800 cm x 1500 cm).
/// </summary>
public static class Rm2027Ids
{
    public const float ArenaLengthMeters = 28.0f;
    public const float ArenaWidthMeters = 15.0f;
    public const float ArenaLengthCentimeters = 2800.0f;
    public const float ArenaWidthCentimeters = 1500.0f;

    /// <summary>
    /// Official robot order per side in GlobalUnitStatus and RadarInfoToClient: 1 (Heavy), 3 (Infantry), 4 (Infantry), 7 (Sentry).
    /// Note: ID 2/102 is reserved in RM2027.
    /// </summary>
    public static readonly System.Collections.Generic.IReadOnlyList<int> GlobalUnitRobotOrder = new[] { 1, 3, 4, 7 };

    public static System.Collections.Generic.IReadOnlyList<int> RadarRobotOrder => GlobalUnitRobotOrder;

    public static bool IsReservedRobotId(int protocolOrLocalId) => protocolOrLocalId is 2 or 102;

    public static bool TryParseProtocolRobotId(int protocolId, out TeamSide side, out int localRobotId)
    {
        if (IsReservedRobotId(protocolId))
        {
            side = default;
            localRobotId = 0;
            return false;
        }
        if (protocolId is >= 1 and <= 11)
        {
            side = TeamSide.Red;
            localRobotId = protocolId;
            return true;
        }
        if (protocolId is >= 101 and <= 111)
        {
            side = TeamSide.Blue;
            localRobotId = protocolId - 100;
            return true;
        }
        side = default;
        localRobotId = 0;
        return false;
    }

    public static bool TryParseClientId(string? clientId, out TeamSide side, out int localRobotId) =>
        LiveScenario.TryParseClientId(clientId, out side, out localRobotId);

    public static int ToProtocolRobotId(TeamSide side, int localRobotId)
    {
        if (side is not (TeamSide.Red or TeamSide.Blue)
            || localRobotId <= 0 || localRobotId is > 11 and < 100 || IsReservedRobotId(localRobotId))
        {
            return 0;
        }
        if (localRobotId >= 100)
        {
            return TryParseProtocolRobotId(localRobotId, out var parsedSide, out _) && parsedSide == side
                ? localRobotId
                : 0;
        }
        return side == TeamSide.Blue ? localRobotId + 100 : localRobotId;
    }

    public static TeamSide OpponentOf(TeamSide side) => side == TeamSide.Red ? TeamSide.Blue : TeamSide.Red;

    public static NormalizedPoint WorldMetersToNormalized(float xMeters, float yMeters)
    {
        if (!float.IsFinite(xMeters) || !float.IsFinite(yMeters))
        {
            return NormalizedPoint.Zero;
        }
        var nx = Math.Clamp(xMeters / ArenaLengthMeters, 0f, 1f);
        var ny = Math.Clamp(1f - (yMeters / ArenaWidthMeters), 0f, 1f);
        return new NormalizedPoint(nx, ny);
    }

    public static NormalizedPoint RadarCentimetersToNormalized(uint xCm, uint yCm)
    {
        var nx = Math.Clamp(xCm / ArenaLengthCentimeters, 0f, 1f);
        var ny = Math.Clamp(1f - (yCm / ArenaWidthCentimeters), 0f, 1f);
        return new NormalizedPoint(nx, ny);
    }

    public static (float XMeters, float YMeters) NormalizedToWorldMeters(NormalizedPoint point)
    {
        var cx = Math.Clamp(point.X, 0f, 1f);
        var cy = Math.Clamp(point.Y, 0f, 1f);
        return (cx * ArenaLengthMeters, (1f - cy) * ArenaWidthMeters);
    }
}
