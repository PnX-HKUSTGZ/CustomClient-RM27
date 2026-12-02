using System;
using System.Collections.Generic;
using RmClient.Core.Events;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Events.Tactical;

namespace RmClient.Core.State;

/// <summary>
/// Owns domain state slices and publishes single-purpose events on every state mutation.
/// Completely decoupled from Godot scene nodes, network transports, and demo fixtures.
/// </summary>
public sealed class TerminalStore
{
    public const int MaxEvents = 50;
    public const double DefaultInvincibleWindowSeconds = 5.0;
    private const float FloatTolerance = 0.0001f;

    private readonly Func<MatchState> _initialStateFactory;
    private readonly Func<double> _clockSeconds;
    private readonly Dictionary<int, double> _enemyInvincibleUntil = new();

    public IEventBus Bus { get; }
    public MatchState State { get; private set; }

    public TerminalStore(
        IEventBus? eventBus = null,
        Func<MatchState>? initialStateFactory = null,
        Func<double>? clockSeconds = null)
    {
        Bus = eventBus ?? new EventBus();
        _initialStateFactory = initialStateFactory ?? DemoScenario.CreateInitialState;
        _clockSeconds = clockSeconds ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        State = _initialStateFactory();
    }

    public double NowUnixSeconds() => _clockSeconds();

    /// <summary>
    /// Selects an existing robot. Invalid selections leave the current selection intact.
    /// </summary>
    public bool SelectRobot(int robotId, TeamSide side = TeamSide.Red)
    {
        var team = State.GetTeam(side);
        if (team.FindRobot(robotId) is null)
        {
            return false;
        }
        if (State.ActiveRobotId == robotId && State.ActiveTeam == side)
        {
            return true;
        }

        State.ActiveRobotId = robotId;
        State.ActiveTeam = side;
        Bus.Publish(new ActiveRobotChangedEvent(side, robotId));
        return true;
    }

    public bool SelectRobot(int robotId, string? sideCode)
    {
        return DomainLabels.TryParseTeamSide(sideCode, out var side) && SelectRobot(robotId, side);
    }

    public void UpdateClock(int remainingSeconds, int? roundIndex = null)
    {
        var clampedSeconds = Math.Max(remainingSeconds, 0);
        var nextRound = roundIndex ?? State.RoundIndex;
        if (State.RemainingSeconds == clampedSeconds && State.RoundIndex == nextRound)
        {
            return;
        }
        State.RemainingSeconds = clampedSeconds;
        State.RoundIndex = nextRound;
        Bus.Publish(new MatchClockUpdatedEvent(State.RoundIndex, State.RemainingSeconds));
    }

    public void UpdateCredits(int credits)
    {
        if (State.Credits == credits)
        {
            return;
        }
        State.Credits = credits;
        Bus.Publish(new CreditsUpdatedEvent(credits));
    }

    public void UpdateRobotHealth(TeamSide side, int robotId, int health, int? maxHealth = null, bool? online = null)
    {
        var robot = State.GetTeam(side).FindRobot(robotId);
        if (robot is null)
        {
            return;
        }
        var nextMax = maxHealth ?? robot.MaxHealth;
        var nextOnline = online ?? robot.Online;
        if (robot.Health == health && robot.MaxHealth == nextMax && robot.Online == nextOnline)
        {
            return;
        }
        var prevHealth = robot.Health;
        robot.Health = health;
        robot.MaxHealth = nextMax;
        robot.Online = nextOnline;
        Bus.Publish(new RobotHealthUpdatedEvent(side, robotId, robot.Health, robot.MaxHealth, robot.Online));

        if (side != State.ActiveTeam && prevHealth <= 0 && health > 0 && robotId is >= 1 and <= 15)
        {
            var now = NowUnixSeconds();
            _enemyInvincibleUntil[robotId] = now + DefaultInvincibleWindowSeconds;
            RefreshEnemyInvincibleMask(now);
        }
    }

    public void UpdateRobotAmmo(TeamSide side, int robotId, int ammo, float? muzzleSpeed = null)
    {
        var robot = State.GetTeam(side).FindRobot(robotId);
        if (robot is null)
        {
            return;
        }
        var nextSpeed = muzzleSpeed ?? robot.MuzzleSpeed;
        if (robot.Ammo == ammo && Math.Abs(robot.MuzzleSpeed - nextSpeed) < FloatTolerance)
        {
            return;
        }
        robot.Ammo = ammo;
        robot.MuzzleSpeed = nextSpeed;
        Bus.Publish(new RobotAmmoUpdatedEvent(side, robotId, robot.Ammo, robot.MuzzleSpeed));
    }

    public void UpdateRobotHeatAndPower(TeamSide side, int robotId, float heat, float power)
    {
        var robot = State.GetTeam(side).FindRobot(robotId);
        if (robot is null || !float.IsFinite(heat) || !float.IsFinite(power))
        {
            return;
        }
        var clampedHeat = MathF.Max(0f, heat);
        var clampedPower = MathF.Max(0f, power);
        if (Math.Abs(robot.Heat - clampedHeat) < FloatTolerance
            && Math.Abs(robot.Power - clampedPower) < FloatTolerance)
        {
            return;
        }
        robot.Heat = clampedHeat;
        robot.Power = clampedPower;
        Bus.Publish(new RobotHeatPowerUpdatedEvent(
            side,
            robotId,
            robot.Heat,
            robot.HeatLimit,
            robot.Power,
            robot.PowerLimit));
    }

    public void UpdateRobotEnergy(TeamSide side, int robotId, float chassisEnergy, float? bufferEnergy = null)
    {
        var robot = State.GetTeam(side).FindRobot(robotId);
        if (robot is null)
        {
            return;
        }
        var nextBuffer = bufferEnergy ?? robot.BufferEnergy;
        if (Math.Abs(robot.ChassisEnergy - chassisEnergy) < FloatTolerance
            && Math.Abs(robot.BufferEnergy - nextBuffer) < FloatTolerance)
        {
            return;
        }
        robot.ChassisEnergy = chassisEnergy;
        robot.BufferEnergy = nextBuffer;
        Bus.Publish(new RobotEnergyUpdatedEvent(side, robotId, robot.ChassisEnergy, robot.BufferEnergy));
    }

    public void UpdateRobotPosition(TeamSide side, int robotId, NormalizedPoint position)
    {
        var robot = State.GetTeam(side).FindRobot(robotId);
        if (robot is null || !position.IsInBounds)
        {
            return;
        }
        if (robot.MapPosition == position)
        {
            return;
        }
        robot.MapPosition = position;
        Bus.Publish(new RobotPositionUpdatedEvent(side, robotId, position));
    }

    public void UpdateBaseHealth(TeamSide side, int baseHealth, int baseMaxHealth, int outpostHealth)
    {
        var team = State.GetTeam(side);
        if (team.BaseHealth == baseHealth
            && team.BaseMaxHealth == baseMaxHealth
            && team.OutpostHealth == outpostHealth)
        {
            return;
        }
        team.BaseHealth = baseHealth;
        team.BaseMaxHealth = baseMaxHealth;
        team.OutpostHealth = outpostHealth;
        Bus.Publish(new BaseHealthUpdatedEvent(side, baseHealth, baseMaxHealth, outpostHealth));
    }

    public void UpdateTeamScore(TeamSide side, int score)
    {
        var team = State.GetTeam(side);
        if (team.Score == score)
        {
            return;
        }
        team.Score = score;
        Bus.Publish(new TeamScoreUpdatedEvent(side, score));
    }

    public void SetModuleStatus(string moduleKey, bool online)
    {
        if (string.IsNullOrWhiteSpace(moduleKey))
        {
            return;
        }
        if (State.Modules.TryGetValue(moduleKey, out var current) && current == online)
        {
            return;
        }
        State.Modules[moduleKey] = online;
        Bus.Publish(new ModuleStatusUpdatedEvent(moduleKey, online));
    }

    public void SetVideoStatus(string label, bool live, string error = "")
    {
        var currentLive = State.Modules.TryGetValue("video", out var existing) && existing;
        if (State.VideoLabel == label && currentLive == live && string.IsNullOrEmpty(error))
        {
            return;
        }
        State.VideoLabel = label;
        State.Modules["video"] = live;
        Bus.Publish(new VideoStatusUpdatedEvent(label, live, error));
        if (currentLive != live)
        {
            Bus.Publish(new ModuleStatusUpdatedEvent("video", live));
        }
    }

    public void SetConnectionStatus(string label, bool connected)
    {
        if (State.ConnectionLabel == label && State.IsConnected == connected)
        {
            return;
        }
        State.ConnectionLabel = label;
        State.IsConnected = connected;
        Bus.Publish(new ConnectionStatusChangedEvent(label, connected));
    }

    public void SetRobotMessage(string message)
    {
        if (State.RobotMessage == message)
        {
            return;
        }
        State.RobotMessage = message;
        Bus.Publish(new RobotMessageUpdatedEvent(message));
    }

    public void AppendSystemEvent(string message)
    {
        var clean = message?.Trim() ?? string.Empty;
        if (clean.Length == 0)
        {
            return;
        }
        State.Events.Add(clean);
        while (State.Events.Count > MaxEvents)
        {
            State.Events.RemoveAt(0);
        }
        Bus.Publish(new SystemEventAppendedEvent(clean));
    }

    /// <summary>
    /// Replaces the state with a fresh baseline from the configured factory and notifies subscribers.
    /// </summary>
    public void ResetDemo()
    {
        LoadSnapshot(_initialStateFactory());
    }

    /// <summary>
    /// Replaces the entire state snapshot (e.g. switching between demo and live MQTT) and notifies subscribers.
    /// </summary>
    public void LoadSnapshot(MatchState snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _enemyInvincibleUntil.Clear();
        snapshot.TeamCoordination = TeamCoordinationState.Empty;
        State = snapshot;
        Bus.Publish(new DemoStateResetEvent());
    }

    public void UpdateMatchStage(
        int currentRound,
        int totalRounds,
        int currentStage,
        int stageElapsedSeconds,
        bool isPaused,
        int gameResult,
        int endReason)
    {
        if (State.RoundIndex == currentRound
            && State.TotalRounds == totalRounds
            && State.CurrentStage == currentStage
            && State.StageElapsedSeconds == stageElapsedSeconds
            && State.MatchPaused == isPaused
            && State.GameResult == gameResult
            && State.EndReason == endReason)
        {
            return;
        }

        State.RoundIndex = currentRound;
        State.TotalRounds = totalRounds;
        State.CurrentStage = currentStage;
        State.StageElapsedSeconds = stageElapsedSeconds;
        State.MatchPaused = isPaused;
        State.GameResult = gameResult;
        State.EndReason = endReason;
        Bus.Publish(new MatchStageUpdatedEvent(
            currentRound,
            totalRounds,
            currentStage,
            stageElapsedSeconds,
            isPaused,
            gameResult,
            endReason));
    }

    public void UpdateLogistics(int remainingEconomy, ulong totalEconomyObtained, int techLevel, int encryptionLevel)
    {
        var creditsChanged = State.Credits != remainingEconomy;
        var logisticsChanged = creditsChanged
                               || State.TotalEconomyObtained != totalEconomyObtained
                               || State.TechLevel != techLevel
                               || State.EncryptionLevel != encryptionLevel;
        if (!logisticsChanged)
        {
            return;
        }

        State.Credits = remainingEconomy;
        State.TotalEconomyObtained = totalEconomyObtained;
        State.TechLevel = techLevel;
        State.EncryptionLevel = encryptionLevel;

        if (creditsChanged)
        {
            Bus.Publish(new CreditsUpdatedEvent(remainingEconomy));
        }
        Bus.Publish(new LogisticsUpdatedEvent(remainingEconomy, totalEconomyObtained, techLevel, encryptionLevel));
    }

    public void UpdateTeamCombatStats(
        TeamSide side,
        int baseStatus,
        int baseControlState,
        int outpostControlState,
        int totalDamage,
        int totalControlPoints)
    {
        var team = State.GetTeam(side);
        if (team.BaseStatus == baseStatus
            && team.BaseControlState == baseControlState
            && team.OutpostControlState == outpostControlState
            && team.TotalDamage == totalDamage
            && team.TotalControlPoints == totalControlPoints)
        {
            return;
        }

        team.BaseStatus = baseStatus;
        team.BaseControlState = baseControlState;
        team.OutpostControlState = outpostControlState;
        team.TotalDamage = totalDamage;
        team.TotalControlPoints = totalControlPoints;
        Bus.Publish(new TeamCombatStatsUpdatedEvent(
            side,
            baseStatus,
            baseControlState,
            outpostControlState,
            totalDamage,
            totalControlPoints));
    }

    public void UpdateRobotLimits(
        TeamSide side,
        int robotId,
        int level,
        int maxHealth,
        float heatLimit,
        float heatCooldownRate,
        float powerLimit,
        float bufferEnergyLimit,
        float chassisEnergyLimit)
    {
        var robot = State.GetTeam(side).FindRobot(robotId);
        if (robot is null)
        {
            return;
        }

        if (robot.Level == level
            && robot.MaxHealth == maxHealth
            && Math.Abs(robot.HeatLimit - heatLimit) < FloatTolerance
            && Math.Abs(robot.HeatCooldownRate - heatCooldownRate) < FloatTolerance
            && Math.Abs(robot.PowerLimit - powerLimit) < FloatTolerance
            && Math.Abs(robot.BufferEnergyLimit - bufferEnergyLimit) < FloatTolerance
            && Math.Abs(robot.ChassisEnergyLimit - chassisEnergyLimit) < FloatTolerance)
        {
            return;
        }

        var healthChanged = robot.MaxHealth != maxHealth;
        robot.Level = level;
        robot.MaxHealth = maxHealth;
        robot.HeatLimit = heatLimit;
        robot.HeatCooldownRate = heatCooldownRate;
        robot.PowerLimit = powerLimit;
        robot.BufferEnergyLimit = bufferEnergyLimit;
        robot.ChassisEnergyLimit = chassisEnergyLimit;

        Bus.Publish(new RobotLimitsUpdatedEvent(
            side,
            robotId,
            level,
            maxHealth,
            heatLimit,
            heatCooldownRate,
            powerLimit,
            bufferEnergyLimit,
            chassisEnergyLimit));

        if (healthChanged)
        {
            Bus.Publish(new RobotHealthUpdatedEvent(side, robotId, robot.Health, robot.MaxHealth, robot.Online));
        }
    }

    public void UpdateRobotExperience(
        TeamSide side,
        int robotId,
        int currentExperience,
        int experienceForUpgrade,
        int totalProjectilesFired)
    {
        var robot = State.GetTeam(side).FindRobot(robotId);
        if (robot is null)
        {
            return;
        }

        var safeCurrent = Math.Max(0, currentExperience);
        var safeUpgrade = Math.Max(0, experienceForUpgrade);
        var safeFired = Math.Max(0, totalProjectilesFired);
        var ratio = safeUpgrade > 0
            ? Math.Clamp((float)safeCurrent / safeUpgrade, 0f, 1f)
            : 0f;

        if (robot.CurrentExperience == safeCurrent
            && robot.ExperienceForUpgrade == safeUpgrade
            && Math.Abs(robot.ExpRatio - ratio) < FloatTolerance
            && robot.TotalProjectilesFired == safeFired)
        {
            return;
        }

        robot.CurrentExperience = safeCurrent;
        robot.ExperienceForUpgrade = safeUpgrade;
        robot.ExpRatio = ratio;
        robot.TotalProjectilesFired = safeFired;
        Bus.Publish(new RobotExperienceUpdatedEvent(
            side,
            robotId,
            safeCurrent,
            safeUpgrade,
            ratio,
            safeFired));
    }

    public void UpdateRobotCombatState(
        bool isOutOfCombat,
        int outOfCombatCountdown,
        bool canRemoteHeal,
        bool canRemoteAmmo)
    {
        if (State.IsOutOfCombat == isOutOfCombat
            && State.OutOfCombatCountdown == outOfCombatCountdown
            && State.CanRemoteHeal == canRemoteHeal
            && State.CanRemoteAmmo == canRemoteAmmo)
        {
            return;
        }

        State.IsOutOfCombat = isOutOfCombat;
        State.OutOfCombatCountdown = outOfCombatCountdown;
        State.CanRemoteHeal = canRemoteHeal;
        State.CanRemoteAmmo = canRemoteAmmo;
        Bus.Publish(new RobotCombatStateUpdatedEvent(isOutOfCombat, outOfCombatCountdown, canRemoteHeal, canRemoteAmmo));
    }

    public void UpdateRobotRespawnStatus(
        bool isPendingRespawn,
        int currentProgress,
        int totalProgress,
        bool canFreeRespawn,
        int goldCost,
        bool canPayRespawn)
    {
        if (State.IsPendingRespawn == isPendingRespawn
            && State.RespawnProgress == currentProgress
            && State.RespawnTotal == totalProgress
            && State.CanFreeRespawn == canFreeRespawn
            && State.RespawnGoldCost == goldCost
            && State.CanPayRespawn == canPayRespawn)
        {
            return;
        }

        State.IsPendingRespawn = isPendingRespawn;
        State.RespawnProgress = currentProgress;
        State.RespawnTotal = totalProgress;
        State.CanFreeRespawn = canFreeRespawn;
        State.RespawnGoldCost = goldCost;
        State.CanPayRespawn = canPayRespawn;
        Bus.Publish(new RobotRespawnStatusUpdatedEvent(
            isPendingRespawn,
            currentProgress,
            totalProgress,
            canFreeRespawn,
            goldCost,
            canPayRespawn));
    }

    public void UpdateRobotInjuryStat(RobotInjurySummary summary)
    {
        if (State.HasInjuryStat && State.InjuryStat == summary)
        {
            return;
        }

        State.InjuryStat = summary;
        State.HasInjuryStat = true;
        Bus.Publish(new RobotInjuryStatUpdatedEvent(summary));
    }

    public void UpdateRobotYaw(TeamSide side, int robotId, float yawDegrees)
    {
        var robot = State.GetTeam(side).FindRobot(robotId);
        if (robot is null || !float.IsFinite(yawDegrees))
        {
            return;
        }

        if (Math.Abs(robot.YawDegrees - yawDegrees) < FloatTolerance)
        {
            return;
        }

        robot.YawDegrees = yawDegrees;
        Bus.Publish(new RobotYawUpdatedEvent(side, robotId, yawDegrees));
    }

    public void SetTopicStaleness(string topic, bool isStale)
    {
        if (string.IsNullOrWhiteSpace(topic))
        {
            return;
        }

        if (State.StaleTopics.TryGetValue(topic, out var current) && current == isStale)
        {
            return;
        }

        State.StaleTopics[topic] = isStale;
        Bus.Publish(new TelemetryTopicStalenessChangedEvent(topic, isStale));
    }

    public void UpdateVehicleCustomState(VehicleCustomState nextState)
    {
        ArgumentNullException.ThrowIfNull(nextState);
        if (State.VehicleCustom == nextState)
        {
            return;
        }

        State.VehicleCustom = nextState;
        Bus.Publish(new VehicleCustomStateUpdatedEvent(nextState));
    }

    public void ApplyTacticalMacro(TacticalMacroSignal signal, double? nowUnixSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(signal);
        var now = nowUnixSeconds ?? NowUnixSeconds();
        var next = State.TeamCoordination.PruneExpired(now).WithMacro(signal);
        if (signal.Kind == TacticalMacroKind.FocusTarget && signal.EnemyId > 0)
        {
            var isSpin = signal.Note.Contains("陀螺", StringComparison.Ordinal);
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
        ushort mask = 0;
        if (_enemyInvincibleUntil.Count > 0)
        {
            List<int>? expired = null;
            foreach (var pair in _enemyInvincibleUntil)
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
                    _enemyInvincibleUntil.Remove(id);
                }
            }
        }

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
        _enemyInvincibleUntil.Clear();
        if (State.TeamCoordination == TeamCoordinationState.Empty)
        {
            return;
        }
        State.TeamCoordination = TeamCoordinationState.Empty;
        Bus.Publish(new TeamCoordinationUpdatedEvent(TeamCoordinationState.Empty));
    }
}
