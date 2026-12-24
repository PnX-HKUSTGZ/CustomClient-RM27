using RmClient.Core.State;

namespace RmClient.Core.Events.Robot;

public sealed record ActiveRobotChangedEvent(TeamSide Team, int RobotId) : IDomainEvent;

public sealed record RobotHealthUpdatedEvent(
    TeamSide Team,
    int RobotId,
    int Health,
    int MaxHealth,
    bool Online) : IDomainEvent;

public sealed record RobotAmmoUpdatedEvent(
    TeamSide Team,
    int RobotId,
    int Ammo,
    float MuzzleSpeed) : IDomainEvent;

public sealed record RobotHeatPowerUpdatedEvent(
    TeamSide Team,
    int RobotId,
    float Heat,
    float HeatLimit,
    float Power,
    float PowerLimit) : IDomainEvent;

public sealed record RobotEnergyUpdatedEvent(
    TeamSide Team,
    int RobotId,
    float ChassisEnergy,
    float BufferEnergy) : IDomainEvent;

public sealed record RobotPositionUpdatedEvent(
    TeamSide Team,
    int RobotId,
    NormalizedPoint Position) : IDomainEvent;

public sealed record RobotLimitsUpdatedEvent(
    TeamSide Team,
    int RobotId,
    int Level,
    int MaxHealth,
    float HeatLimit,
    float HeatCooldownRate,
    float PowerLimit,
    float BufferEnergyLimit,
    float ChassisEnergyLimit) : IDomainEvent;

public sealed record RobotExperienceUpdatedEvent(
    TeamSide Team,
    int RobotId,
    int CurrentExperience,
    int ExperienceForUpgrade,
    float Ratio,
    int TotalProjectilesFired) : IDomainEvent;

public sealed record RobotCombatStateUpdatedEvent(
    bool IsOutOfCombat,
    int OutOfCombatCountdown,
    bool CanRemoteHeal,
    bool CanRemoteAmmo) : IDomainEvent;

public sealed record RobotRespawnStatusUpdatedEvent(
    bool IsPendingRespawn,
    int CurrentProgress,
    int TotalProgress,
    bool CanFreeRespawn,
    int GoldCost,
    bool CanPayRespawn) : IDomainEvent;

public sealed record RobotInjuryStatUpdatedEvent(RobotInjurySummary Summary) : IDomainEvent;

public sealed record RobotBuffUpdatedEvent(
    TeamSide Team,
    int RobotId,
    int BuffType,
    int BuffLevel,
    int MaxTimeSeconds,
    int LeftTimeSeconds) : IDomainEvent;

public sealed record SentryStatusUpdatedEvent(
    int PostureId,
    bool IsWeakened,
    bool IsPowered) : IDomainEvent;

public sealed record PerformanceSelectionUpdatedEvent(
    int Shooter,
    int Chassis,
    int SentryControl) : IDomainEvent;

public sealed record TechCoreMotionUpdatedEvent(
    int MaxDifficultyLevel,
    int BasicState,
    int PutInState,
    int MoveState,
    int RotateState,
    int EnemyCoreStatus,
    int RemainTimeAllSeconds,
    int RemainTimeStepSeconds) : IDomainEvent;

public sealed record DartStatusUpdatedEvent(
    int TargetId,
    bool IsOpen,
    int GateState = 0) : IDomainEvent;

public sealed record RobotYawUpdatedEvent(
    TeamSide Team,
    int RobotId,
    float YawDegrees) : IDomainEvent;

public sealed record RobotInvincibilityUpdatedEvent(
    TeamSide Team,
    int RobotId,
    bool IsInvincible,
    int AliveState) : IDomainEvent;

public sealed record RobotStaticMetadataUpdatedEvent(
    TeamSide Team,
    int RobotId,
    int FieldState,
    int RobotType) : IDomainEvent;

public sealed record RobotPenaltyClearedEvent(
    TeamSide Team,
    int RobotId,
    int PreviousPenaltyType) : IDomainEvent;
