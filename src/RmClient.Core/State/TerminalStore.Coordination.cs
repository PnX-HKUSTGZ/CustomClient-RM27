using System;
using RmClient.Core.Events.Tactical;

namespace RmClient.Core.State;

public sealed partial class TerminalStore
{
    public void ApplyTacticalMacro(TacticalMacroSignal signal, double? nowUnixSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(signal);
        var now = nowUnixSeconds ?? NowUnixSeconds();
        var next = State.TeamCoordination.PruneExpired(now).WithMacro(signal);
        if (signal.Kind == TacticalMacroKind.FocusTarget && signal.EnemyId > 0)
        {
            var isSpin = signal.IsHighSpeedSpin || signal.Note.Contains("陀螺", StringComparison.Ordinal);
            next = next.MergeFocusLww(new TeamFocusTarget(
                signal.EnemyId,
                signal.Position,
                signal.SenderRobotId,
                signal.LogicalClock,
                signal.ExpiresAtUnixSeconds,
                isSpin));
        }

        if (next != State.TeamCoordination)
        {
            State.TeamCoordination = next;
            Bus.Publish(new TeamCoordinationUpdatedEvent(next));
        }
    }

    public void SetTeamFocus(TeamFocusTarget? focus)
    {
        var current = State.TeamCoordination;
        TeamCoordinationState next;
        if (focus is null)
        {
            if (current.ActiveFocus is null)
            {
                return;
            }
            next = current with { ActiveFocus = null };
        }
        else
        {
            next = current.MergeFocusLww(focus);
        }

        if (next != current)
        {
            State.TeamCoordination = next;
            Bus.Publish(new TeamCoordinationUpdatedEvent(next));
        }
    }

    public void UpdatePeerAimSummary(PeerAimSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        var next = State.TeamCoordination.WithPeerAim(summary);
        if (next != State.TeamCoordination)
        {
            State.TeamCoordination = next;
            Bus.Publish(new TeamCoordinationUpdatedEvent(next));
        }
    }

    public void RefreshEnemyInvincibleMask(double nowUnixSeconds)
    {
        var mask = _invincibilityTracker.ComputeActiveMaskAndPrune(nowUnixSeconds);
        var pruned = State.TeamCoordination.PruneExpired(nowUnixSeconds);
        var next = pruned.EnemyInvincibleMask == mask
            ? pruned
            : pruned with { EnemyInvincibleMask = mask };

        if (next != State.TeamCoordination)
        {
            State.TeamCoordination = next;
            Bus.Publish(new TeamCoordinationUpdatedEvent(next));
        }
    }

    public void ClearTeamCoordination()
    {
        _invincibilityTracker.Clear();
        if (State.TeamCoordination == TeamCoordinationState.Empty)
        {
            return;
        }
        State.TeamCoordination = TeamCoordinationState.Empty;
        Bus.Publish(new TeamCoordinationUpdatedEvent(TeamCoordinationState.Empty));
    }
}
