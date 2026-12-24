using System;
using System.Collections.Generic;

namespace RmClient.Core.State;

/// <summary>
/// UI-facing robot state slice. Positions use normalized arena coordinates, not protocol units.
/// </summary>
public sealed class RobotState
{
    public int Id { get; set; }
    public bool HasExperience => Id is 3 or 4 or 5;
    public string Title { get; set; } = string.Empty;
    public int Health { get; set; } = 225;
    public bool HasHealthSample { get; set; } = true;
    public bool IsDead => HasHealthSample && Health <= 0;
    public int MaxHealth { get; set; } = 225;
    public int Ammo { get; set; } = 150;
    public int Level { get; set; } = 1;
    public float Heat { get; set; } = 24f;
    public float HeatLimit { get; set; } = 240f;
    public float MuzzleSpeed { get; set; } = 29.5f;
    public float Power { get; set; } = 52f;
    public float PowerLimit { get; set; } = 80f;
    public float BufferEnergy { get; set; } = 40f;
    public float ChassisEnergy { get; set; } = 75f;
    public float ExpRatio { get; set; } = 0.65f;
    public NormalizedPoint MapPosition { get; set; } = NormalizedPoint.Zero;
    public bool HasPositionSample { get; set; }
    public float YawDegrees { get; set; }
    public float BufferEnergyLimit { get; set; } = 60f;
    public float ChassisEnergyLimit { get; set; } = 100f;
    public float HeatCooldownRate { get; set; }
    public int CurrentExperience { get; set; }
    public int ExperienceForUpgrade { get; set; }
    public int TotalProjectilesFired { get; set; }
    public bool Online { get; set; } = true;
    public int FieldState { get; set; }
    public int RobotType { get; set; }
    public int AliveState { get; set; }
    public bool IsInvincible { get; set; }
    public bool IsPenalized { get; set; }
    public int PenaltyType { get; set; }
    public double PenaltyExpiresAtUnixSeconds { get; set; }
    public List<RobotBuffEntry> Buffs { get; } = new();
}

public sealed class TeamState
{
    public const int OutpostFullHealth = 1500;

    public TeamSide Side { get; set; } = TeamSide.Red;
    public string Title { get; set; } = "红方";
    public int BaseHealth { get; set; } = 5000;
    public int BaseMaxHealth { get; set; } = 5000;
    public int OutpostHealth { get; set; } = OutpostFullHealth;
    public int BaseStatus { get; set; }
    public int BaseControlState { get; set; }
    public int OutpostControlState { get; set; }
    public bool OutpostSpinStopped { get; set; }
    public int TotalDamage { get; set; }
    public int TotalControlPoints { get; set; }
    public int Score { get; set; }
    public List<RobotState> Robots { get; } = new();

    public RobotState? FindRobot(int robotId)
    {
        foreach (var robot in Robots)
        {
            if (robot.Id == robotId)
            {
                return robot;
            }
        }
        return null;
    }

    public int AliveCount()
    {
        var count = 0;
        foreach (var robot in Robots)
        {
            if (robot.Online && robot.Health > 0)
            {
                count++;
            }
        }
        return count;
    }

    public int TotalHealth()
    {
        var total = 0;
        foreach (var robot in Robots)
        {
            total += Math.Max(robot.Health, 0);
        }
        return total;
    }
}

public sealed class MatchState
{
    public int RemainingSeconds { get; set; } = DemoScenario.DurationSeconds;
    public int RoundIndex { get; set; } = 1;
    public int TotalRounds { get; set; } = 1;
    public int CurrentStage { get; set; } = 4;
    public int StageElapsedSeconds { get; set; }
    public bool MatchPaused { get; set; }
    public int GameResult { get; set; } = 255;
    public int EndReason { get; set; } = 255;
    public int Credits { get; set; } = 650;
    public ulong TotalEconomyObtained { get; set; }
    public int? EnemyCredits { get; set; }
    public string EnemyCreditsSource { get; set; } = string.Empty;
    public int TechLevel { get; set; }
    public int EncryptionLevel { get; set; }
    public bool IsOutOfCombat { get; set; } = true;
    public int OutOfCombatCountdown { get; set; }
    public bool CanRemoteHeal { get; set; }
    public bool CanRemoteAmmo { get; set; }
    public bool IsPendingRespawn { get; set; }
    public int RespawnProgress { get; set; }
    public int RespawnTotal { get; set; }
    public bool CanFreeRespawn { get; set; }
    public int RespawnGoldCost { get; set; }
    public bool CanPayRespawn { get; set; }
    public RobotInjurySummary InjuryStat { get; set; } = RobotInjurySummary.Empty;
    public bool HasInjuryStat { get; set; }
    public TeamState Red { get; set; } = new() { Side = TeamSide.Red, Title = "红方" };
    public TeamState Blue { get; set; } = new() { Side = TeamSide.Blue, Title = "蓝方" };
    public TeamSide ActiveTeam { get; set; } = TeamSide.Red;
    public int ActiveRobotId { get; set; } = 3;
    public Dictionary<string, bool> Modules { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, ModuleConnectionState> ModuleStates { get; } = new(StringComparer.Ordinal);
    public bool SmallShooterFault { get; set; }
    public bool BigShooterFault { get; set; }
    public Dictionary<string, bool> StaleTopics { get; } = new(StringComparer.Ordinal);
    public List<string> Events { get; } = new();
    public List<string> DiagnosticLogs { get; } = new();
    public string RobotMessage { get; set; } = "就绪";
    public string ConnectionLabel { get; set; } = "未连接";
    public bool IsConnected { get; set; }
    public bool IsLiveMode { get; set; }
    public string VideoLabel { get; set; } = "图传 · 未启用";
    public VehicleCustomState VehicleCustom { get; set; } = VehicleCustomState.Empty;
    public TeamCoordinationState TeamCoordination { get; set; } = TeamCoordinationState.Empty;
    public List<SpecialMechanismEntry> SpecialMechanisms { get; } = new();
    public PenaltyState LastPenalty { get; set; } = PenaltyState.Empty;
    public bool HasPenalty { get; set; }
    public TechCoreMotionState TechCoreMotion { get; set; } = TechCoreMotionState.Empty;
    public PerformanceSelectionState PerformanceSelection { get; set; } = PerformanceSelectionState.Empty;
    public RuneState Rune { get; set; } = RuneState.Empty;
    public SentryState Sentry { get; set; } = SentryState.Empty;
    public RobotPathPlanState SentryPathPlan { get; set; } = RobotPathPlanState.Empty;
    public DartState Dart { get; set; } = DartState.Empty;
    public List<FloatingEventEntry> FloatingEvents { get; } = new();

    public TeamState GetTeam(TeamSide side) => side == TeamSide.Red ? Red : Blue;

    public TeamState? GetTeam(string? sideCode)
    {
        return DomainLabels.TryParseTeamSide(sideCode, out var side) ? GetTeam(side) : null;
    }

    public RobotState? GetActiveRobot()
    {
        return GetTeam(ActiveTeam).FindRobot(ActiveRobotId);
    }

    public int CountStaleTopics()
    {
        var count = 0;
        foreach (var pair in StaleTopics)
        {
            if (pair.Value)
            {
                count++;
            }
        }
        return count;
    }
}
