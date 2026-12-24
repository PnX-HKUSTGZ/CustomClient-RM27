using System;
using System.Collections.Generic;
using Google.Protobuf;
using RmClient.Core.State;
using RmClient.Transport.Protocol.Rm2027;
using RmClientDown;

namespace RmClient.Transport.MultiClient;

internal sealed class RelayTelemetrySnapshot
{
    public readonly record struct Sample(string Topic, byte[] Payload, long ReceivedAt);
    private sealed record Entry(IMessage? Merged, byte[]? Raw, long ReceivedAt, long Order);

    private sealed class RobotSnapshotState
    {
        public RobotStaticStatus? StaticStatus;
        public long StaticReceivedAt;
        public long StaticOrder;
        public long StaticMaxHealthOrder;

        public RobotDynamicStatus? DynamicStatus;
        public long DynamicReceivedAt;
        public long DynamicOrder;

        public int TrackedMaxHealth;
        public bool ReplayAliveAfterHealth;
    }

    private readonly Dictionary<(string Topic, uint Unit), Entry> _entries = new();
    private readonly Dictionary<uint, RobotSnapshotState> _robots = new();
    private uint _activeRobot;
    private TeamSide _activeTeam;
    private long _order;

    public RelayTelemetrySnapshot(uint initialActiveRobot = 3)
    {
        if (TryParseSupportedRobot(initialActiveRobot, out var side, out _))
        {
            _activeRobot = initialActiveRobot;
            _activeTeam = side;
        }
        else
        {
            _activeRobot = 3;
            _activeTeam = TeamSide.Red;
        }
    }

    public static bool IsCacheableTopic(string topic) => topic is
        Rm2027Topics.GameStatus
        or Rm2027Topics.GlobalUnitStatus
        or Rm2027Topics.GlobalLogisticsStatus
        or Rm2027Topics.GlobalSpecialMechanism
        or Rm2027Topics.RobotInjuryStat
        or Rm2027Topics.RobotRespawnStatus
        or Rm2027Topics.RobotStaticStatus
        or Rm2027Topics.RobotDynamicStatus
        or Rm2027Topics.RobotModuleStatus
        or Rm2027Topics.RobotPosition
        or Rm2027Topics.Buff
        or Rm2027Topics.RadarInfoToClient
        or Rm2027Topics.TechCoreMotionStateSync
        or Rm2027Topics.RobotPerformanceSelectionSync
        or Rm2027Topics.RuneStatusSync
        or Rm2027Topics.SentryStatusSync
        or Rm2027Topics.DartSelectTargetStatusSync;

    public void Observe(string topic, byte[] payload, long receivedAt)
    {
        try
        {
            switch (topic)
            {
                case Rm2027Topics.GameStatus:
                    ObserveGameStatus(Parse(payload, GameStatus.Parser), receivedAt);
                    break;
                case Rm2027Topics.GlobalLogisticsStatus:
                    Merge(topic, Parse(payload, GlobalLogisticsStatus.Parser), receivedAt);
                    break;
                case Rm2027Topics.GlobalUnitStatus:
                    ObserveUnitStatus(Parse(payload, GlobalUnitStatus.Parser), receivedAt);
                    break;
                case Rm2027Topics.RobotStaticStatus:
                    ObserveStaticStatus(Parse(payload, RobotStaticStatus.Parser), receivedAt);
                    break;
                case Rm2027Topics.RobotDynamicStatus:
                    ObserveDynamicStatus(Parse(payload, RobotDynamicStatus.Parser), receivedAt);
                    break;
                case Rm2027Topics.RobotModuleStatus:
                    Merge(topic, Parse(payload, RobotModuleStatus.Parser), receivedAt);
                    break;
                case Rm2027Topics.RobotRespawnStatus:
                    Merge(topic, Parse(payload, RobotRespawnStatus.Parser), receivedAt);
                    break;
                case Rm2027Topics.RobotPosition:
                    ObservePosition(Parse(payload, RobotPosition.Parser), receivedAt);
                    break;
                case Rm2027Topics.Buff:
                    ObserveBuff(Parse(payload, Buff.Parser), receivedAt);
                    break;
                case Rm2027Topics.RuneStatusSync:
                {
                    var rune = Parse(payload, RuneStatusSync.Parser);
                    if (rune.HasAverageRings && !float.IsFinite(rune.AverageRings))
                    {
                        rune.ClearAverageRings();
                    }
                    Merge(topic, rune, receivedAt);
                    break;
                }
                case Rm2027Topics.TechCoreMotionStateSync:
                    Merge(topic, Parse(payload, TechCoreMotionStateSync.Parser), receivedAt);
                    break;
                case Rm2027Topics.RobotPerformanceSelectionSync:
                    Merge(topic, Parse(payload, RobotPerformanceSelectionSync.Parser), receivedAt);
                    break;
                case Rm2027Topics.SentryStatusSync:
                    Merge(topic, Parse(payload, SentryStatusSync.Parser), receivedAt);
                    break;
                case Rm2027Topics.DartSelectTargetStatusSync:
                    Merge(topic, Parse(payload, DartSelectTargetStatusSync.Parser), receivedAt);
                    break;
                case Rm2027Topics.RobotInjuryStat:
                    Merge(topic, Parse(payload, RobotInjuryStat.Parser), receivedAt);
                    break;
                default:
                    _entries[(topic, 0)] = new(null, (byte[])payload.Clone(), receivedAt, ++_order);
                    break;
            }
        }
        catch (InvalidProtocolBufferException)
        {
            // A malformed update must not replace the last valid state.
        }
    }

    public List<Sample> Capture()
    {
        var ordered = new List<(Sample Sample, long Order, int Pass)>(_entries.Count + 3);
        foreach (var (key, entry) in _entries)
        {
            ordered.Add((
                new Sample(key.Topic, entry.Raw ?? entry.Merged!.ToByteArray(), entry.ReceivedAt),
                entry.Order,
                Priority(key.Topic)));
        }

        if (_robots.TryGetValue(_activeRobot, out var activeState))
        {
            var replayMaxHealth = ComputeReplayMaxHealth(activeState);
            RobotStaticStatus? staticToEmit = activeState.StaticStatus?.Clone();
            var staticReceivedAt = activeState.StaticReceivedAt;
            var staticOrder = activeState.StaticOrder;

            if (activeState.TrackedMaxHealth > replayMaxHealth)
            {
                if (staticToEmit is null)
                {
                    staticToEmit = new RobotStaticStatus { MaxHealth = (uint)activeState.TrackedMaxHealth };
                    staticReceivedAt = activeState.DynamicReceivedAt != 0
                        ? activeState.DynamicReceivedAt
                        : (_entries.TryGetValue((Rm2027Topics.GlobalUnitStatus, 0), out var unitEntry) ? unitEntry.ReceivedAt : 0);
                    staticOrder = activeState.DynamicOrder;
                }
                else
                {
                    staticToEmit.MaxHealth = (uint)activeState.TrackedMaxHealth;
                }
            }

            if (staticToEmit is not null)
            {
                ordered.Add((
                    new Sample(Rm2027Topics.RobotStaticStatus, staticToEmit.ToByteArray(), staticReceivedAt),
                    staticOrder,
                    Priority(Rm2027Topics.RobotStaticStatus)));
            }

            if (activeState.DynamicStatus is not null)
            {
                ordered.Add((
                    new Sample(Rm2027Topics.RobotDynamicStatus, activeState.DynamicStatus.ToByteArray(), activeState.DynamicReceivedAt),
                    activeState.DynamicOrder,
                    Priority(Rm2027Topics.RobotDynamicStatus)));
            }

            // Static identity must replay first. Repeat only fields that supersede older HP samples.
            var clampMax = activeState.TrackedMaxHealth < replayMaxHealth
                && (activeState.TrackedMaxHealth == 0
                    || (activeState.StaticStatus is { HasMaxHealth: true }
                        && activeState.StaticMaxHealthOrder >= activeState.DynamicOrder));
            if (clampMax || activeState.ReplayAliveAfterHealth)
            {
                var trailing = new RobotStaticStatus();
                if (clampMax) trailing.MaxHealth = (uint)activeState.TrackedMaxHealth;
                if (activeState.ReplayAliveAfterHealth) trailing.AliveState = 1;
                ordered.Add((
                    new Sample(Rm2027Topics.RobotStaticStatus, trailing.ToByteArray(), activeState.StaticReceivedAt),
                    activeState.StaticOrder,
                    Priority(Rm2027Topics.RobotDynamicStatus) + 1));
            }
        }

        ordered.Sort((a, b) =>
        {
            var cmp = a.Pass.CompareTo(b.Pass);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });

        var samples = new List<Sample>(ordered.Count);
        foreach (var item in ordered)
        {
            samples.Add(item.Sample);
        }
        return samples;
    }

    private int ComputeReplayMaxHealth(RobotSnapshotState activeState)
    {
        var replayMaxHealth = 0;
        if (activeState.StaticStatus is { HasMaxHealth: true } staticStatus)
        {
            replayMaxHealth = (int)staticStatus.MaxHealth;
        }
        if (TryGetActiveGlobalUnitIndex(out var activeIdx)
            && _entries.TryGetValue((Rm2027Topics.GlobalUnitStatus, 0), out var unitEntry)
            && unitEntry.Merged is GlobalUnitStatus cachedUnits
            && activeIdx < cachedUnits.RobotHealth.Count)
        {
            var globalHp = (int)cachedUnits.RobotHealth[activeIdx];
            replayMaxHealth = replayMaxHealth > 0
                ? Math.Max(replayMaxHealth, globalHp)
                : Math.Max(globalHp, 1);
        }
        if (activeState.DynamicStatus is { HasCurrentHealth: true } dynamicStatus)
        {
            replayMaxHealth = Math.Max(replayMaxHealth, (int)dynamicStatus.CurrentHealth);
        }
        return replayMaxHealth;
    }

    private void ObserveGameStatus(GameStatus update, long receivedAt)
    {
        const string topic = Rm2027Topics.GameStatus;
        var previous = _entries.GetValueOrDefault((topic, 0u))?.Merged as GameStatus;
        var prevRound = previous is { HasCurrentRound: true } ? previous.CurrentRound : 1u;
        var prevStage = previous is { HasCurrentStage: true } ? previous.CurrentStage : 0u;
        var newRound = update.HasCurrentRound && update.CurrentRound != prevRound;
        if (newRound)
        {
            if (!update.HasCurrentStage) update.CurrentStage = 0;
            previous?.ClearGameResult();
            previous?.ClearEndReason();
        }

        Merge(topic, update, receivedAt);
        var merged = previous ?? update;
        if (merged.CurrentStage != 5)
        {
            merged.ClearGameResult();
            merged.ClearEndReason();
        }

        if (newRound || (prevStage >= 4 && merged.CurrentStage <= 1))
        {
            ClearRoundScopedEntries();
        }
    }

    private void ClearRoundScopedEntries()
    {
        _entries.Remove((Rm2027Topics.GlobalSpecialMechanism, 0));
        _entries.Remove((Rm2027Topics.RobotInjuryStat, 0));
        List<(string Topic, uint Unit)>? buffKeys = null;
        foreach (var key in _entries.Keys)
        {
            if (key.Topic == Rm2027Topics.Buff)
            {
                buffKeys ??= new List<(string, uint)>();
                buffKeys.Add(key);
            }
        }
        if (buffKeys is not null)
        {
            foreach (var key in buffKeys)
            {
                _entries.Remove(key);
            }
        }
    }

    private void ObserveBuff(Buff update, long receivedAt)
    {
        if (!update.HasBuffType)
        {
            return;
        }
        uint robotId;
        if (update.HasRobotId && update.RobotId > 0)
        {
            if (!TryParseSupportedRobot(update.RobotId, out _, out _))
            {
                return;
            }
            robotId = update.RobotId;
        }
        else
        {
            robotId = _activeRobot;
            update.RobotId = robotId;
        }

        var key = (Rm2027Topics.Buff, (robotId * 256u) + update.BuffType);
        var buffLevel = update.HasBuffLevel ? update.BuffLevel : 0;
        var maxTime = update.HasBuffMaxTime ? (int)update.BuffMaxTime : 0;
        var leftTime = update.HasBuffLeftTime ? (int)update.BuffLeftTime : 0;
        if (buffLevel == 0 || (maxTime > 0 && leftTime <= 0))
        {
            _entries.Remove(key);
            return;
        }
        _entries[key] = new(update, null, receivedAt, ++_order);
    }

    private void ObserveStaticStatus(RobotStaticStatus status, long receivedAt)
    {
        if (status.HasHeatCooldownRate && !float.IsFinite(status.HeatCooldownRate))
        {
            status.ClearHeatCooldownRate();
        }

        if (status.HasRobotId)
        {
            if (!TryParseSupportedRobot(status.RobotId, out var nextTeam, out _))
            {
                return;
            }

            if (status.RobotId != _activeRobot)
            {
                SwitchActiveRobot(status.RobotId, nextTeam);
            }
        }

        var robotState = GetOrCreateRobot(_activeRobot);
        if (robotState.StaticStatus is not null)
        {
            robotState.StaticStatus.MergeFrom(status);
        }
        else
        {
            robotState.StaticStatus = status;
        }

        var order = ++_order;
        robotState.StaticReceivedAt = receivedAt;
        robotState.StaticOrder = order;
        if (status.HasMaxHealth)
        {
            robotState.TrackedMaxHealth = (int)status.MaxHealth;
            robotState.StaticMaxHealthOrder = order;
        }

        if (status.HasAliveState && status.AliveState == 1)
        {
            robotState.ReplayAliveAfterHealth = robotState.DynamicStatus is { HasCurrentHealth: true, CurrentHealth: 0 }
                || (TryGetActiveGlobalUnitIndex(out var index)
                    && _entries.TryGetValue((Rm2027Topics.GlobalUnitStatus, 0), out var entry)
                    && entry.Merged is GlobalUnitStatus units
                    && index < units.RobotHealth.Count && units.RobotHealth[index] == 0);
        }
        if (status.HasAliveState && status.AliveState == 2)
        {
            robotState.ReplayAliveAfterHealth = false;
            robotState.DynamicStatus?.ClearCurrentHealth();
            if (TryGetActiveGlobalUnitIndex(out var activeIdx)
                && _entries.TryGetValue((Rm2027Topics.GlobalUnitStatus, 0), out var unitEntry)
                && unitEntry.Merged is GlobalUnitStatus cachedUnits
                && activeIdx < cachedUnits.RobotHealth.Count)
            {
                cachedUnits.RobotHealth[activeIdx] = 0;
            }
        }

        if (status.HasPerformanceSystemShooter || status.HasPerformanceSystemChassis)
        {
            if (_entries.TryGetValue((Rm2027Topics.RobotPerformanceSelectionSync, 0), out var perfEntry)
                && perfEntry.Merged is RobotPerformanceSelectionSync cachedPerf)
            {
                if (status.HasPerformanceSystemShooter) cachedPerf.ClearShooter();
                if (status.HasPerformanceSystemChassis) cachedPerf.ClearChassis();
            }
        }
    }

    private void ObserveDynamicStatus(RobotDynamicStatus update, long receivedAt)
    {
        if (update.HasCurrentHeat && !float.IsFinite(update.CurrentHeat))
        {
            update.ClearCurrentHeat();
        }
        if (update.HasLastProjectileFireRate && !float.IsFinite(update.LastProjectileFireRate))
        {
            update.ClearLastProjectileFireRate();
        }

        var robotState = GetOrCreateRobot(_activeRobot);
        if (robotState.DynamicStatus is not null)
        {
            robotState.DynamicStatus.MergeFrom(update);
        }
        else
        {
            robotState.DynamicStatus = update;
        }

        robotState.DynamicReceivedAt = receivedAt;
        robotState.DynamicOrder = ++_order;
        if (update.HasCurrentHealth)
        {
            robotState.ReplayAliveAfterHealth = false;
            robotState.TrackedMaxHealth = Math.Max(robotState.TrackedMaxHealth, (int)update.CurrentHealth);
        }
    }

    private void SwitchActiveRobot(uint nextRobotId, TeamSide nextTeam)
    {
        if (_robots.TryGetValue(_activeRobot, out var previousState) && previousState.DynamicStatus is not null)
        {
            // SelectRobot resets global combat flags while preserving per-robot telemetry.
            previousState.DynamicStatus.ClearIsOutOfCombat();
            previousState.DynamicStatus.ClearOutOfCombatCountdown();
            previousState.DynamicStatus.ClearCanRemoteHeal();
            previousState.DynamicStatus.ClearCanRemoteAmmo();
        }

        _entries.Remove((Rm2027Topics.RobotModuleStatus, 0));
        _entries.Remove((Rm2027Topics.RobotRespawnStatus, 0));
        _entries.Remove((Rm2027Topics.RobotInjuryStat, 0));
        _entries.Remove((Rm2027Topics.RobotPerformanceSelectionSync, 0));
        _entries.Remove((Rm2027Topics.SentryStatusSync, 0));
        _entries.Remove((Rm2027Topics.DartSelectTargetStatusSync, 0));

        if (nextTeam != _activeTeam)
        {
            _entries.Remove((Rm2027Topics.GlobalLogisticsStatus, 0));
            _entries.Remove((Rm2027Topics.GlobalSpecialMechanism, 0));
            _entries.Remove((Rm2027Topics.TechCoreMotionStateSync, 0));
            _entries.Remove((Rm2027Topics.RuneStatusSync, 0));
            _entries.Remove((Rm2027Topics.RadarInfoToClient, 0));
            if (_entries.TryGetValue((Rm2027Topics.GlobalUnitStatus, 0), out var unitEntry)
                && unitEntry.Merged is GlobalUnitStatus cachedUnits)
            {
                FlipGlobalUnitPerspective(cachedUnits);
            }
        }

        _activeRobot = nextRobotId;
        _activeTeam = nextTeam;
    }

    private static void FlipGlobalUnitPerspective(GlobalUnitStatus units)
    {
        SwapOptionalUInt32(
            units.HasBaseHealth, units.BaseHealth, v => units.BaseHealth = v, units.ClearBaseHealth,
            units.HasEnemyBaseHealth, units.EnemyBaseHealth, v => units.EnemyBaseHealth = v, units.ClearEnemyBaseHealth);
        SwapOptionalUInt32(
            units.HasBaseStatus, units.BaseStatus, v => units.BaseStatus = v, units.ClearBaseStatus,
            units.HasEnemyBaseStatus, units.EnemyBaseStatus, v => units.EnemyBaseStatus = v, units.ClearEnemyBaseStatus);
        SwapOptionalUInt32(
            units.HasBaseShield, units.BaseShield, v => units.BaseShield = v, units.ClearBaseShield,
            units.HasEnemyBaseShield, units.EnemyBaseShield, v => units.EnemyBaseShield = v, units.ClearEnemyBaseShield);
        SwapOptionalUInt32(
            units.HasTotalDamageAlly, units.TotalDamageAlly, v => units.TotalDamageAlly = v, units.ClearTotalDamageAlly,
            units.HasTotalDamageEnemy, units.TotalDamageEnemy, v => units.TotalDamageEnemy = v, units.ClearTotalDamageEnemy);
        SwapOptionalUInt32(
            units.HasTotalCPAlly, units.TotalCPAlly, v => units.TotalCPAlly = v, units.ClearTotalCPAlly,
            units.HasTotalCPEnemy, units.TotalCPEnemy, v => units.TotalCPEnemy = v, units.ClearTotalCPEnemy);

        // RM2027 §2.2.4: outpost_R_status / outpost_B_status are fixed field sides whose 1..4 values are ally/enemy relative (1<->4, 2<->3).
        if (units.HasOutpostRStatus)
        {
            units.OutpostRStatus = MirrorOutpostControlStatus(units.OutpostRStatus);
        }
        if (units.HasOutpostBStatus)
        {
            units.OutpostBStatus = MirrorOutpostControlStatus(units.OutpostBStatus);
        }

        // Ally bullets belong to the previous active team and do not describe the new active team.
        units.RobotBullets.Clear();

        if (units.RobotHealth.Count > 4)
        {
            var oldCount = units.RobotHealth.Count;
            var oldAlly = new uint[4];
            for (var i = 0; i < 4; i++)
            {
                oldAlly[i] = units.RobotHealth[i];
            }
            var oldEnemyCount = Math.Min(4, oldCount - 4);
            var oldEnemy = new uint[oldEnemyCount];
            for (var i = 0; i < oldEnemyCount; i++)
            {
                oldEnemy[i] = units.RobotHealth[4 + i];
            }

            units.RobotHealth.Clear();
            for (var i = 0; i < 4; i++)
            {
                units.RobotHealth.Add(i < oldEnemyCount ? oldEnemy[i] : 0u);
            }
            for (var i = 0; i < 4; i++)
            {
                units.RobotHealth.Add(oldAlly[i]);
            }
        }
        else
        {
            units.RobotHealth.Clear();
        }
    }

    private static uint MirrorOutpostControlStatus(uint status) => status is >= 1 and <= 4 ? 5u - status : status;

    private static void SwapOptionalUInt32(
        bool hasA, uint valA, Action<uint> setA, Action clearA,
        bool hasB, uint valB, Action<uint> setB, Action clearB)
    {
        if (hasB) setA(valB);
        else clearA();

        if (hasA) setB(valA);
        else clearB();
    }

    private RobotSnapshotState GetOrCreateRobot(uint protocolRobotId)
    {
        if (!_robots.TryGetValue(protocolRobotId, out var state))
        {
            state = new RobotSnapshotState();
            _robots[protocolRobotId] = state;
        }
        return state;
    }

    private static int Priority(string topic) => topic switch
    {
        Rm2027Topics.GameStatus => 0,
        Rm2027Topics.RobotStaticStatus => 1,
        Rm2027Topics.GlobalUnitStatus => 2,
        Rm2027Topics.RobotDynamicStatus => 3,
        _ => 5,
    };

    private static T Parse<T>(byte[] payload, MessageParser<T> parser) where T : class, IMessage<T> =>
        parser.WithDiscardUnknownFields(true).ParseFrom(payload);

    private static bool TryParseSupportedRobot(uint value, out TeamSide side, out int localId) =>
        Rm2027Ids.TryParseProtocolRobotId((int)value, out side, out localId)
        && LiveScenario.IsSupportedLiveRobotId(localId);

    private void Merge<T>(string topic, T update, long receivedAt, uint unit = 0) where T : class, IMessage<T>
    {
        var key = (topic, unit);
        if (_entries.TryGetValue(key, out var entry) && entry.Merged is T current)
        {
            current.MergeFrom(update);
            update = current;
        }
        _entries[key] = new(update, null, receivedAt, ++_order);
    }

    private void ObservePosition(RobotPosition update, long receivedAt)
    {
        if ((update.HasX && !float.IsFinite(update.X)) || (update.HasY && !float.IsFinite(update.Y)))
        {
            update.ClearX();
            update.ClearY();
        }
        if (update.HasYaw && !float.IsFinite(update.Yaw))
        {
            update.ClearYaw();
        }
        if (!update.HasX && !update.HasY && !update.HasYaw)
        {
            return;
        }

        uint unit;
        if (update.HasRobotId && update.RobotId > 0)
        {
            if (!TryParseSupportedRobot(update.RobotId, out _, out _))
            {
                return;
            }
            unit = update.RobotId;
        }
        else
        {
            unit = _activeRobot;
        }

        update.RobotId = unit;
        Merge(Rm2027Topics.RobotPosition, update, receivedAt, unit);
    }

    private bool TryGetActiveGlobalUnitIndex(out int index)
    {
        index = -1;
        if (!TryParseSupportedRobot(_activeRobot, out _, out var localId))
        {
            return false;
        }
        for (var i = 0; i < Rm2027Ids.GlobalUnitRobotOrder.Count; i++)
        {
            if (Rm2027Ids.GlobalUnitRobotOrder[i] == localId)
            {
                index = i;
                return true;
            }
        }
        return false;
    }

    private void ObserveUnitStatus(GlobalUnitStatus update, long receivedAt)
    {
        var key = (Rm2027Topics.GlobalUnitStatus, 0u);
        if (!_entries.TryGetValue(key, out var entry) || entry.Merged is not GlobalUnitStatus current)
        {
            current = new GlobalUnitStatus();
        }

        var enemySide = Rm2027Ids.OpponentOf(_activeTeam);
        var healthCount = Math.Min(8, update.RobotHealth.Count);
        var skipActiveIndex = -1;
        for (var i = 0; i < healthCount; i++)
        {
            var side = i < 4 ? _activeTeam : enemySide;
            var localId = Rm2027Ids.GlobalUnitRobotOrder[i % 4];
            var protoId = (uint)Rm2027Ids.ToProtocolRobotId(side, localId);
            var hp = (int)update.RobotHealth[i];
            var robotState = GetOrCreateRobot(protoId);
            if (protoId == _activeRobot
                && robotState.StaticStatus is { HasAliveState: true, AliveState: 2 }
                && hp > 0)
            {
                skipActiveIndex = i;
                continue;
            }
            robotState.ReplayAliveAfterHealth = false;
            robotState.TrackedMaxHealth = robotState.TrackedMaxHealth > 0
                ? Math.Max(robotState.TrackedMaxHealth, hp)
                : Math.Max(hp, 1);
            robotState.DynamicStatus?.ClearCurrentHealth();
        }

        var bulletsCount = Math.Min(4, update.RobotBullets.Count);
        for (var i = 0; i < bulletsCount; i++)
        {
            if (update.RobotBullets[i] >= 0)
            {
                var localId = Rm2027Ids.GlobalUnitRobotOrder[i];
                var protoId = (uint)Rm2027Ids.ToProtocolRobotId(_activeTeam, localId);
                if (_robots.TryGetValue(protoId, out var robotState))
                {
                    robotState.DynamicStatus?.ClearRemainingAmmo();
                }
            }
        }

        // These repeated fields are indexed slots, not protobuf append-only lists.
        for (var i = 0; i < healthCount; i++)
        {
            var slotVal = i == skipActiveIndex ? 0u : update.RobotHealth[i];
            if (i == current.RobotHealth.Count) current.RobotHealth.Add(slotVal);
            else if (i != skipActiveIndex) current.RobotHealth[i] = slotVal;
        }
        for (var i = 0; i < bulletsCount; i++)
        {
            if (i == current.RobotBullets.Count) current.RobotBullets.Add(update.RobotBullets[i]);
            else if (update.RobotBullets[i] >= 0) current.RobotBullets[i] = update.RobotBullets[i];
        }
        update.RobotHealth.Clear();
        update.RobotBullets.Clear();
        current.MergeFrom(update);
        _entries[key] = new(current, null, receivedAt, ++_order);
    }
}
