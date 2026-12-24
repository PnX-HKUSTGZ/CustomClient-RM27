using RmClient.Core.State;

namespace RmClient.Core.Events.Match;

public sealed record MatchClockUpdatedEvent(int RoundIndex, int RemainingSeconds) : IDomainEvent;

public sealed record TeamScoreUpdatedEvent(TeamSide Side, int Score) : IDomainEvent;

public sealed record BaseHealthUpdatedEvent(
    TeamSide Side,
    int BaseHealth,
    int BaseMaxHealth,
    int OutpostHealth) : IDomainEvent;

public sealed record CreditsUpdatedEvent(int Credits) : IDomainEvent;

public sealed record EnemyCreditsUpdatedEvent(int? EnemyCredits, string Source = "") : IDomainEvent;

/// <summary>
/// Published whenever TerminalStore replaces its full MatchState snapshot
/// (both demo resets and live/replica session switches).
/// </summary>
public sealed record DemoStateResetEvent() : IDomainEvent;

public sealed record MatchStageUpdatedEvent(
    int CurrentRound,
    int TotalRounds,
    int CurrentStage,
    int StageElapsedSeconds,
    bool IsPaused,
    int GameResult,
    int EndReason) : IDomainEvent;

public sealed record LogisticsUpdatedEvent(
    int RemainingEconomy,
    ulong TotalEconomyObtained,
    int TechLevel,
    int EncryptionLevel) : IDomainEvent;

public sealed record SpecialMechanismUpdatedEvent(
    int[] MechanismIds,
    int[] MechanismTimeSeconds) : IDomainEvent;

public sealed record RuneStatusUpdatedEvent(
    int RuneStatus,
    int ActivatedArms,
    float AverageRings) : IDomainEvent;

public sealed record TeamCombatStatsUpdatedEvent(
    TeamSide Side,
    int BaseStatus,
    int BaseControlState,
    int OutpostControlState,
    int TotalDamage,
    int TotalControlPoints) : IDomainEvent;

public sealed record OutpostSpinStoppedEvent(TeamSide Side, bool Stopped) : IDomainEvent;
