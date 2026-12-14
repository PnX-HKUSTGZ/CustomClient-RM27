using System;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Tactical;

namespace RmClient.Core.State;

public sealed partial class TerminalStore
{
    public void ApplyTacticalMacro(TacticalMacroSignal signal, double? nowUnixSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(signal);
        var now = nowUnixSeconds ?? NowUnixSeconds();
        if (!double.IsFinite(now))
        {
            return;
        }
        if (!double.IsFinite(signal.ExpiresAtUnixSeconds) || signal.ExpiresAtUnixSeconds <= now)
        {
            RefreshEnemyInvincibleMask(now);
            return;
        }
        var mask = _invincibilityTracker.ComputeActiveMaskAndPrune(now);
        var pruned = State.TeamCoordination.PruneExpired(now);
        var next = (pruned.EnemyInvincibleMask == mask ? pruned : pruned with { EnemyInvincibleMask = mask })
            .WithMacro(signal);
        if (signal.Kind == TacticalMacroKind.FocusTarget && signal.EnemyId > 0)
        {
            next = next.MergeFocusLww(new TeamFocusTarget(
                signal.EnemyId,
                signal.Position,
                signal.SenderRobotId,
                signal.LogicalClock,
                signal.ExpiresAtUnixSeconds,
                signal.IsHighSpeedSpin));
        }

        if (next != State.TeamCoordination)
        {
            State.TeamCoordination = next;
            SyncEnemyRobotsInvincibility(mask);
            Bus.Publish(new TeamCoordinationUpdatedEvent(next));
        }
        else
        {
            SyncEnemyRobotsInvincibility(mask);
        }
    }

    public void UpdatePeerAimSummary(PeerAimSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        if (!double.IsFinite(summary.UpdatedUnixSeconds) || summary.UpdatedUnixSeconds <= 0.0 || !float.IsFinite(summary.TargetOmegaRadS))
        {
            return;
        }
        var next = State.TeamCoordination.PruneExpired(NowUnixSeconds()).WithPeerAim(summary);
        if (next != State.TeamCoordination)
        {
            State.TeamCoordination = next;
            Bus.Publish(new TeamCoordinationUpdatedEvent(next));
        }
    }

    public void RefreshEnemyInvincibleMask(double nowUnixSeconds)
    {
        if (!double.IsFinite(nowUnixSeconds))
        {
            return;
        }
        var mask = _invincibilityTracker.ComputeActiveMaskAndPrune(nowUnixSeconds);
        var pruned = State.TeamCoordination.PruneExpired(nowUnixSeconds);
        var next = pruned.EnemyInvincibleMask == mask
            ? pruned
            : pruned with { EnemyInvincibleMask = mask };

        var coordChanged = next != State.TeamCoordination;
        if (coordChanged)
        {
            State.TeamCoordination = next;
        }
        SyncEnemyRobotsInvincibility(mask);
        if (coordChanged)
        {
            Bus.Publish(new TeamCoordinationUpdatedEvent(next));
        }
    }

    private void SyncEnemyRobotsInvincibility(int mask)
    {
        var enemyTeam = State.GetTeam(State.ActiveTeam == TeamSide.Red ? TeamSide.Blue : TeamSide.Red);
        foreach (var robot in enemyTeam.Robots)
        {
            if (robot.Id is < 1 or > 15)
            {
                continue;
            }
            var shouldBeInvincible = (mask & (1 << robot.Id)) != 0;
            if (robot.IsInvincible != shouldBeInvincible)
            {
                robot.IsInvincible = shouldBeInvincible;
                Bus.Publish(new RobotInvincibilityUpdatedEvent(enemyTeam.Side, robot.Id, shouldBeInvincible, robot.AliveState));
            }
        }
    }
}
