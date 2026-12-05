using System;
using System.Collections.Generic;

namespace RmClient.Core.State;

/// <summary>
/// Tracks enemy post-respawn invincibility windows and computes the active bitmask.
/// </summary>
public sealed class RespawnInvincibilityTracker
{
    private readonly double _windowSeconds;
    private readonly Dictionary<int, double> _untilUnixSeconds = new();

    public RespawnInvincibilityTracker(double windowSeconds = TerminalStore.DefaultInvincibleWindowSeconds)
    {
        _windowSeconds = Math.Max(0.0, windowSeconds);
    }

    public void TrackRespawn(int robotId, double nowUnixSeconds)
    {
        if (robotId is < 1 or > 15)
        {
            return;
        }
        _untilUnixSeconds[robotId] = nowUnixSeconds + _windowSeconds;
    }

    public ushort ComputeActiveMaskAndPrune(double nowUnixSeconds)
    {
        if (_untilUnixSeconds.Count == 0)
        {
            return 0;
        }

        ushort mask = 0;
        List<int>? expired = null;
        foreach (var pair in _untilUnixSeconds)
        {
            if (pair.Value <= nowUnixSeconds)
            {
                expired ??= new List<int>();
                expired.Add(pair.Key);
            }
            else
            {
                mask |= TeamCoordinationState.RobotIdToMaskBit(pair.Key);
            }
        }

        if (expired is not null)
        {
            foreach (var id in expired)
            {
                _untilUnixSeconds.Remove(id);
            }
        }

        return mask;
    }

    public void Clear()
    {
        _untilUnixSeconds.Clear();
    }
}
