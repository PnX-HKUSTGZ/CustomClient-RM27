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
    public const double DefaultInvincibleWindowSeconds = 5.0;
    private const float FloatTolerance = 0.0001f;

    private readonly Func<MatchState> _initialStateFactory;
    private readonly Func<double> _clockSeconds;
    private readonly RespawnInvincibilityTracker _invincibilityTracker = new();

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
        _invincibilityTracker.Clear();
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
}
