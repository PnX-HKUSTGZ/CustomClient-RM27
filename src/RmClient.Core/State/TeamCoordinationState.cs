using System;
using System.Collections.Generic;

namespace RmClient.Core.State;

public enum TacticalMacroKind : byte
{
    None = 0,
    FocusTarget = (byte)'F',
    NeedEconomy = (byte)'E',
    EnemyLowOrEmpty = (byte)'L',
    NeedSupport = (byte)'H',
}

public static class TacticalMacroKinds
{
    public static bool TryFromAscii(int ascii, out TacticalMacroKind kind)
    {
        switch (ascii)
        {
            case (int)TacticalMacroKind.FocusTarget:
                kind = TacticalMacroKind.FocusTarget;
                return true;
            case (int)TacticalMacroKind.NeedEconomy:
                kind = TacticalMacroKind.NeedEconomy;
                return true;
            case (int)TacticalMacroKind.EnemyLowOrEmpty:
                kind = TacticalMacroKind.EnemyLowOrEmpty;
                return true;
            case (int)TacticalMacroKind.NeedSupport:
                kind = TacticalMacroKind.NeedSupport;
                return true;
            default:
                kind = TacticalMacroKind.None;
                return false;
        }
    }

    public static string ToDisplayLabel(TacticalMacroKind kind) => kind switch
    {
        TacticalMacroKind.FocusTarget => "集火",
        TacticalMacroKind.NeedEconomy => "求经济",
        TacticalMacroKind.EnemyLowOrEmpty => "残血/空弹",
        TacticalMacroKind.NeedSupport => "求支援",
        _ => "未知",
    };
}

public sealed record TacticalMacroSignal(
    TacticalMacroKind Kind,
    int SenderRobotId,
    int EnemyId,
    NormalizedPoint Position,
    long LogicalClock,
    double ExpiresAtUnixSeconds,
    string Note,
    bool IsHighSpeedSpin = false);

public sealed record PeerAimSummary(
    int RobotId,
    byte LockedEnemyId,
    float TargetOmegaRadS,
    bool IsFiring,
    double UpdatedUnixSeconds);

public sealed record TeamFocusTarget(
    int EnemyId,
    NormalizedPoint Position,
    int SenderRobotId,
    long LogicalClock,
    double ExpiresAtUnixSeconds,
    bool IsHighSpeedSpin);

public sealed record TeamCoordinationState(
    long LogicalClock,
    TeamFocusTarget? ActiveFocus,
    ushort EnemyInvincibleMask,
    IReadOnlyList<TacticalMacroSignal> RecentMacros,
    IReadOnlyDictionary<int, PeerAimSummary> PeerAims)
{
    public const double PeerAimTtlSeconds = 2.0;

    public static readonly TeamCoordinationState Empty = new(
        LogicalClock: 0,
        ActiveFocus: null,
        EnemyInvincibleMask: 0,
        RecentMacros: Array.Empty<TacticalMacroSignal>(),
        PeerAims: new System.Collections.ObjectModel.ReadOnlyDictionary<int, PeerAimSummary>(
            new Dictionary<int, PeerAimSummary>()));

    public bool IsEmptyState =>
        LogicalClock == 0
        && ActiveFocus is null
        && EnemyInvincibleMask == 0
        && RecentMacros.Count == 0
        && PeerAims.Count == 0;

    public static ushort RobotIdToMaskBit(int robotId) =>
        robotId is >= 1 and <= 15 ? (ushort)(1 << robotId) : (ushort)0;

    public bool IsEnemyInvincible(int robotId)
    {
        var bit = RobotIdToMaskBit(robotId);
        return bit != 0 && (EnemyInvincibleMask & bit) != 0;
    }

    public TeamCoordinationState MergeFocusLww(TeamFocusTarget incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        var nextClock = Math.Max(LogicalClock, incoming.LogicalClock);
        if (ActiveFocus is not null)
        {
            if (incoming.LogicalClock < ActiveFocus.LogicalClock)
            {
                return this;
            }
            if (incoming.LogicalClock == ActiveFocus.LogicalClock && incoming.SenderRobotId < ActiveFocus.SenderRobotId)
            {
                return this;
            }
        }
        return this with
        {
            LogicalClock = nextClock,
            ActiveFocus = incoming,
        };
    }

    public TeamCoordinationState PruneExpired(double nowUnixSeconds)
    {
        if (!double.IsFinite(nowUnixSeconds))
        {
            return this;
        }

        var nextFocus = ActiveFocus;
        var changed = false;
        if (nextFocus is not null && (!double.IsFinite(nextFocus.ExpiresAtUnixSeconds) || nextFocus.ExpiresAtUnixSeconds <= nowUnixSeconds))
        {
            nextFocus = null;
            changed = true;
        }

        var nextMacros = RecentMacros;
        if (RecentMacros.Count > 0)
        {
            var expiredFound = false;
            for (var i = 0; i < RecentMacros.Count; i++)
            {
                var exp = RecentMacros[i].ExpiresAtUnixSeconds;
                if (!double.IsFinite(exp) || exp <= nowUnixSeconds)
                {
                    expiredFound = true;
                    break;
                }
            }
            if (expiredFound)
            {
                var filtered = new List<TacticalMacroSignal>(RecentMacros.Count);
                for (var i = 0; i < RecentMacros.Count; i++)
                {
                    var exp = RecentMacros[i].ExpiresAtUnixSeconds;
                    if (double.IsFinite(exp) && exp > nowUnixSeconds)
                    {
                        filtered.Add(RecentMacros[i]);
                    }
                }
                nextMacros = filtered;
                changed = true;
            }
        }

        var nextPeers = PeerAims;
        if (PeerAims.Count > 0)
        {
            var peerExpired = false;
            foreach (var pair in PeerAims)
            {
                var updated = pair.Value.UpdatedUnixSeconds;
                if (!double.IsFinite(updated) || updated <= 0.0 || updated > nowUnixSeconds + PeerAimTtlSeconds || (nowUnixSeconds - updated) > PeerAimTtlSeconds)
                {
                    peerExpired = true;
                    break;
                }
            }
            if (peerExpired)
            {
                var filteredPeers = new Dictionary<int, PeerAimSummary>();
                foreach (var pair in PeerAims)
                {
                    var updated = pair.Value.UpdatedUnixSeconds;
                    if (double.IsFinite(updated) && updated > 0.0 && updated <= nowUnixSeconds + PeerAimTtlSeconds && (nowUnixSeconds - updated) <= PeerAimTtlSeconds)
                    {
                        filteredPeers[pair.Key] = pair.Value;
                    }
                }
                nextPeers = filteredPeers;
                changed = true;
            }
        }

        return changed
            ? this with
            {
                ActiveFocus = nextFocus,
                RecentMacros = nextMacros,
                PeerAims = nextPeers,
            }
            : this;
    }

    public TeamCoordinationState WithMacro(TacticalMacroSignal signal, int maxCount = 16)
    {
        ArgumentNullException.ThrowIfNull(signal);
        var limit = Math.Max(1, maxCount);
        var list = new List<TacticalMacroSignal>(Math.Min(RecentMacros.Count + 1, limit));
        var start = Math.Max(0, RecentMacros.Count - (limit - 1));
        for (var i = start; i < RecentMacros.Count; i++)
        {
            list.Add(RecentMacros[i]);
        }
        list.Add(signal);
        return this with
        {
            LogicalClock = Math.Max(LogicalClock, signal.LogicalClock),
            RecentMacros = list,
        };
    }

    public TeamCoordinationState WithPeerAim(PeerAimSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        if (PeerAims.TryGetValue(summary.RobotId, out var existing) && existing == summary)
        {
            return this;
        }
        var copy = new Dictionary<int, PeerAimSummary>(PeerAims.Count + 1);
        foreach (var pair in PeerAims)
        {
            copy[pair.Key] = pair.Value;
        }
        copy[summary.RobotId] = summary;
        return this with { PeerAims = copy };
    }
}

public sealed record TacticalUplinkPayload(
    byte FocusTargetId,
    byte FocusPolicy,
    ushort InvincibleMask,
    byte AimModeHint,
    byte FocusTtlDs,
    ushort TacticalFlags)
{
    public const byte PolicyOff = 0;
    public const byte PolicyBoostPriority = 1;
    public const byte PolicyStrictOnly = 2;
}
