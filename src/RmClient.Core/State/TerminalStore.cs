using System;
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
public sealed partial class TerminalStore
{
    public const int MaxEvents = 50;
    public const int MaxDiagnosticLogs = 100;
    public const int MaxFloatingEvents = 12;
    public const double DefaultInvincibleWindowSeconds = 5.0;
    private const float FloatTolerance = 0.0001f;

    private readonly Func<MatchState> _initialStateFactory;
    private readonly Func<double> _clockSeconds;
    private readonly RespawnInvincibilityTracker _invincibilityTracker = new();
    private string _lastVideoError = string.Empty;
    private bool _smallShooterFault;
    private bool _bigShooterFault;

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
            if (State.IsLiveMode && LiveScenario.IsSupportedLiveRobotId(robotId))
            {
                if (State.Red.FindRobot(robotId) is null)
                {
                    State.Red.Robots.Add(LiveScenario.CreateOfflineRobot(robotId));
                }
                if (State.Blue.FindRobot(robotId) is null)
                {
                    State.Blue.Robots.Add(LiveScenario.CreateOfflineRobot(robotId));
                }
            }
            else
            {
                return false;
            }
        }
        if (State.ActiveRobotId == robotId && State.ActiveTeam == side)
        {
            return true;
        }

        var teamChanged = State.ActiveTeam != side;
        var previousRobot = State.GetActiveRobot();
        if (previousRobot is not null)
        {
            previousRobot.IsPenalized = false;
        }

        if (teamChanged)
        {
            foreach (var teamState in new[] { State.Red, State.Blue })
            {
                foreach (var r in teamState.Robots)
                {
                    if (r.IsInvincible)
                    {
                        r.IsInvincible = false;
                        Bus.Publish(new RobotInvincibilityUpdatedEvent(teamState.Side, r.Id, false, r.AliveState));
                    }
                }
            }
            _invincibilityTracker.Clear();
            if (!State.TeamCoordination.IsEmptyState)
            {
                State.TeamCoordination = TeamCoordinationState.Empty;
                Bus.Publish(new TeamCoordinationUpdatedEvent(TeamCoordinationState.Empty));
            }
        }

        State.ActiveRobotId = robotId;
        State.ActiveTeam = side;

        var wasPendingRespawn = State.IsPendingRespawn;
        var hadInjuryStat = State.HasInjuryStat;
        var combatChanged = State.IsOutOfCombat != !State.IsLiveMode
            || State.OutOfCombatCountdown != 0
            || State.CanRemoteHeal
            || State.CanRemoteAmmo;
        State.IsPendingRespawn = false;
        State.RespawnProgress = 0;
        State.RespawnTotal = 0;
        State.CanFreeRespawn = false;
        State.RespawnGoldCost = 0;
        State.CanPayRespawn = false;
        State.HasPenalty = false;
        State.LastPenalty = PenaltyState.Empty;
        State.HasInjuryStat = false;
        State.InjuryStat = RobotInjurySummary.Empty;
        State.IsOutOfCombat = !State.IsLiveMode;
        State.OutOfCombatCountdown = 0;
        State.CanRemoteHeal = false;
        State.CanRemoteAmmo = false;
        _smallShooterFault = false;
        _bigShooterFault = false;
        UpdateVehicleCustomState(VehicleCustomState.Empty);

        if (wasPendingRespawn)
        {
            Bus.Publish(new RobotRespawnStatusUpdatedEvent(false, 0, 0, false, 0, false));
        }
        if (combatChanged)
        {
            Bus.Publish(new RobotCombatStateUpdatedEvent(State.IsOutOfCombat, 0, false, false));
        }
        if (hadInjuryStat)
        {
            Bus.Publish(new RobotInjuryStatUpdatedEvent(RobotInjurySummary.Empty));
        }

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

    public void UpdateEnemyCredits(int? enemyCredits, string source = "")
    {
        var normalizedSource = source?.Trim() ?? string.Empty;
        if (State.EnemyCredits == enemyCredits
            && string.Equals(State.EnemyCreditsSource, normalizedSource, StringComparison.Ordinal))
        {
            return;
        }
        State.EnemyCredits = enemyCredits;
        State.EnemyCreditsSource = normalizedSource;
        Bus.Publish(new EnemyCreditsUpdatedEvent(enemyCredits, normalizedSource));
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

    public void UpdateShooterModules(int? smallShooterState, int? bigShooterState)
    {
        if (smallShooterState.HasValue)
        {
            SetModuleStatus("small_shooter", smallShooterState.Value == 1);
            _smallShooterFault = smallShooterState.Value == 2;
        }
        if (bigShooterState.HasValue)
        {
            SetModuleStatus("big_shooter", bigShooterState.Value == 1);
            _bigShooterFault = bigShooterState.Value == 2;
        }
        if (smallShooterState.HasValue || bigShooterState.HasValue)
        {
            var smallOnline = State.Modules.TryGetValue("small_shooter", out var s) && s;
            var bigOnline = State.Modules.TryGetValue("big_shooter", out var b) && b;
            SetModuleStatus("shooter", (smallOnline || bigOnline) && !_smallShooterFault && !_bigShooterFault);
        }
    }

    public void SetVideoStatus(string label, bool live, string error = "")
    {
        var normalizedLabel = label ?? string.Empty;
        var normalizedError = error ?? string.Empty;
        var currentLive = State.Modules.TryGetValue("video", out var existing) && existing;
        if (State.VideoLabel == normalizedLabel && currentLive == live && string.Equals(_lastVideoError, normalizedError, StringComparison.Ordinal))
        {
            return;
        }
        _lastVideoError = normalizedError;
        State.VideoLabel = normalizedLabel;
        State.Modules["video"] = live;
        Bus.Publish(new VideoStatusUpdatedEvent(normalizedLabel, live, normalizedError));
        if (currentLive != live)
        {
            Bus.Publish(new ModuleStatusUpdatedEvent("video", live));
        }
    }

    public void SetConnectionStatus(string label, bool connected)
    {
        var normalizedLabel = label ?? string.Empty;
        if (State.ConnectionLabel == normalizedLabel && State.IsConnected == connected)
        {
            return;
        }
        State.ConnectionLabel = normalizedLabel;
        State.IsConnected = connected;
        Bus.Publish(new ConnectionStatusChangedEvent(normalizedLabel, connected));
    }

    public void SetRobotMessage(string message)
    {
        var normalizedMessage = message ?? string.Empty;
        if (State.RobotMessage == normalizedMessage)
        {
            return;
        }
        State.RobotMessage = normalizedMessage;
        Bus.Publish(new RobotMessageUpdatedEvent(normalizedMessage));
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

    public void AppendDiagnosticLog(string message)
    {
        var clean = message?.Trim() ?? string.Empty;
        if (clean.Length == 0)
        {
            return;
        }
        State.DiagnosticLogs.Add(clean);
        while (State.DiagnosticLogs.Count > MaxDiagnosticLogs)
        {
            State.DiagnosticLogs.RemoveAt(0);
        }
        Bus.Publish(new DiagnosticLogAppendedEvent(clean));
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
        var previousCoordination = State.TeamCoordination;
        _invincibilityTracker.Clear();
        _lastVideoError = string.Empty;
        _smallShooterFault = false;
        _bigShooterFault = false;
        snapshot.TeamCoordination = TeamCoordinationState.Empty;
        State = snapshot;
        Bus.Publish(new DemoStateResetEvent());
        if (!previousCoordination.IsEmptyState)
        {
            Bus.Publish(new TeamCoordinationUpdatedEvent(TeamCoordinationState.Empty));
        }
    }

    public void UpdateGameStatus(
        int currentRound,
        int totalRounds,
        int currentStage,
        int remainingSeconds,
        int stageElapsedSeconds,
        bool isPaused,
        int gameResult,
        int endReason)
    {
        // RM2027 §2.2.3 only defines the result and reason during settlement.
        if (currentStage != 5 || gameResult is < 0 or > 2) gameResult = 255;
        if (currentStage != 5 || endReason is < 1 or > 7) endReason = 255;
        var clampedSeconds = Math.Max(remainingSeconds, 0);
        var clockChanged = State.RemainingSeconds != clampedSeconds || State.RoundIndex != currentRound;
        var stageChanged = State.RoundIndex != currentRound
            || State.TotalRounds != totalRounds
            || State.CurrentStage != currentStage
            || State.StageElapsedSeconds != stageElapsedSeconds
            || State.MatchPaused != isPaused
            || State.GameResult != gameResult
            || State.EndReason != endReason;

        if (!clockChanged && !stageChanged)
        {
            return;
        }

        State.RemainingSeconds = clampedSeconds;
        State.RoundIndex = currentRound;
        State.TotalRounds = totalRounds;
        State.CurrentStage = currentStage;
        State.StageElapsedSeconds = stageElapsedSeconds;
        State.MatchPaused = isPaused;
        State.GameResult = gameResult;
        State.EndReason = endReason;

        if (clockChanged)
        {
            Bus.Publish(new MatchClockUpdatedEvent(currentRound, clampedSeconds));
        }
        if (stageChanged)
        {
            Bus.Publish(new MatchStageUpdatedEvent(
                currentRound,
                totalRounds,
                currentStage,
                stageElapsedSeconds,
                isPaused,
                gameResult,
                endReason));
        }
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
        UpdateGameStatus(currentRound, totalRounds, currentStage, State.RemainingSeconds,
            stageElapsedSeconds, isPaused, gameResult, endReason);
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

    public void UpdateSpecialMechanisms(int[] ids, int[] timeSeconds)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(timeSeconds);
        var count = Math.Min(ids.Length, timeSeconds.Length);
        var unchanged = State.SpecialMechanisms.Count == count;
        if (unchanged)
        {
            for (var i = 0; i < count; i++)
            {
                if (State.SpecialMechanisms[i].MechanismId != ids[i]
                    || State.SpecialMechanisms[i].TimeSeconds != timeSeconds[i])
                {
                    unchanged = false;
                    break;
                }
            }
        }
        if (unchanged)
        {
            return;
        }

        State.SpecialMechanisms.Clear();
        var publishedIds = new int[count];
        var publishedTimes = new int[count];
        for (var i = 0; i < count; i++)
        {
            State.SpecialMechanisms.Add(new SpecialMechanismEntry(ids[i], timeSeconds[i]));
            publishedIds[i] = ids[i];
            publishedTimes[i] = timeSeconds[i];
        }
        Bus.Publish(new SpecialMechanismUpdatedEvent(publishedIds, publishedTimes));
    }

    public void UpdatePenalty(int penaltyType, int effectSeconds, int totalPenaltyCount)
    {
        var next = new PenaltyState(penaltyType, Math.Max(0, effectSeconds), Math.Max(0, totalPenaltyCount));
        if (State.HasPenalty && State.LastPenalty == next)
        {
            return;
        }
        State.LastPenalty = next;
        State.HasPenalty = true;
        var activeRobot = State.GetActiveRobot();
        if (activeRobot is not null)
        {
            activeRobot.IsPenalized = penaltyType > 0 && (effectSeconds > 0 || penaltyType == 3);
        }
        Bus.Publish(new PenaltyReceivedEvent(next.PenaltyType, next.EffectSeconds, next.TotalPenaltyCount));
    }

    public void UpdateRuneStatus(int runeStatus, int activatedArms, float averageRings)
    {
        if (!float.IsFinite(averageRings))
        {
            return;
        }
        var next = new RuneState(runeStatus, activatedArms, averageRings);
        var active = runeStatus == 2 || runeStatus == 3;
        var runeChanged = State.Rune.RuneStatus != next.RuneStatus
            || State.Rune.ActivatedArms != next.ActivatedArms
            || Math.Abs(State.Rune.AverageRings - next.AverageRings) >= FloatTolerance;
        if (runeChanged)
        {
            State.Rune = next;
        }
        SetModuleStatus("rune", active);
        if (!runeChanged)
        {
            return;
        }
        Bus.Publish(new RuneStatusUpdatedEvent(runeStatus, activatedArms, averageRings));
    }

    public void UpdateRobotPathPlan(
        int intention,
        int startX,
        int startY,
        int[] offsetX,
        int[] offsetY,
        int senderId)
    {
        ArgumentNullException.ThrowIfNull(offsetX);
        ArgumentNullException.ThrowIfNull(offsetY);
        var count = Math.Min(offsetX.Length, offsetY.Length);
        var cur = State.SentryPathPlan;
        if (cur.Intention == intention
            && cur.StartX == startX
            && cur.StartY == startY
            && cur.SenderId == senderId
            && cur.OffsetX.AsSpan().SequenceEqual(offsetX.AsSpan(0, count))
            && cur.OffsetY.AsSpan().SequenceEqual(offsetY.AsSpan(0, count)))
        {
            return;
        }
        var copiedX = offsetX.AsSpan(0, count).ToArray();
        var copiedY = offsetY.AsSpan(0, count).ToArray();
        State.SentryPathPlan = new RobotPathPlanState(intention, startX, startY, copiedX, copiedY, senderId);
        Bus.Publish(new RobotPathPlanReceivedEvent(
            intention,
            startX,
            startY,
            copiedX.AsSpan().ToArray(),
            copiedY.AsSpan().ToArray(),
            senderId));
    }

    public void PushFloatingEvent(int eventId, string text, FloatingEventTone tone)
    {
        var clean = text?.Trim() ?? string.Empty;
        if (clean.Length == 0)
        {
            return;
        }
        var entry = new FloatingEventEntry(eventId, clean, tone, NowUnixSeconds());
        State.FloatingEvents.Add(entry);
        while (State.FloatingEvents.Count > MaxFloatingEvents)
        {
            State.FloatingEvents.RemoveAt(0);
        }
        Bus.Publish(new FloatingEventReceivedEvent(entry));
    }
}
