using System;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Tactical;

namespace RmClient.Core.State;

public sealed partial class TerminalStore
{
    public void UpdateRobotHealth(TeamSide side, int robotId, int health, int? maxHealth = null,
        bool? online = null, bool hasHealthSample = true)
    {
        var robot = State.GetTeam(side).FindRobot(robotId);
        if (robot is null)
        {
            return;
        }
        var nextMax = maxHealth ?? robot.MaxHealth;
        var nextOnline = online ?? robot.Online;
        if (robot.Health == health && robot.MaxHealth == nextMax && robot.Online == nextOnline
            && robot.HasHealthSample == hasHealthSample)
        {
            return;
        }
        var wasDead = robot.IsDead;
        robot.HasHealthSample = hasHealthSample;
        var prevOnline = robot.Online;
        robot.Health = health;
        robot.MaxHealth = nextMax;
        robot.Online = nextOnline;
        Bus.Publish(new RobotHealthUpdatedEvent(side, robotId, robot.Health, robot.MaxHealth, robot.Online));

        if (side != State.ActiveTeam && robotId is >= 1 and <= 15)
        {
            if (prevOnline && nextOnline && wasDead && health > 0)
            {
                var now = NowUnixSeconds();
                _invincibilityTracker.TrackRespawn(robotId, now);
                RefreshEnemyInvincibleMask(now);
            }
            else if ((health <= 0 || !nextOnline) && _invincibilityTracker.Untrack(robotId))
            {
                RefreshEnemyInvincibleMask(NowUnixSeconds());
            }
        }
        else if (side == State.ActiveTeam)
        {
            if (prevOnline && nextOnline && wasDead && health > 0)
            {
                UpdateRobotInvincibility(side, robotId, isInvincible: true, aliveState: robot.AliveState == 2 ? 1 : robot.AliveState);
            }
            else if ((robot.IsDead || !nextOnline) && robot.IsInvincible)
            {
                UpdateRobotInvincibility(side, robotId, isInvincible: false, aliveState: robot.AliveState);
            }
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
        if (!float.IsFinite(nextSpeed))
        {
            return;
        }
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
        if (!float.IsFinite(chassisEnergy) || !float.IsFinite(nextBuffer))
        {
            return;
        }
        if (Math.Abs(robot.ChassisEnergy - chassisEnergy) < FloatTolerance
            && Math.Abs(robot.BufferEnergy - nextBuffer) < FloatTolerance)
        {
            return;
        }
        robot.ChassisEnergy = chassisEnergy;
        robot.BufferEnergy = nextBuffer;
        Bus.Publish(new RobotEnergyUpdatedEvent(side, robotId, robot.ChassisEnergy, robot.BufferEnergy));
    }

    public void UpdateRobotPosition(TeamSide side, int robotId, NormalizedPoint position, bool isAuthoritative = true)
    {
        var robot = State.GetTeam(side).FindRobot(robotId);
        if (robot is null || !position.IsInBounds)
        {
            return;
        }
        if (isAuthoritative)
        {
            robot.HasPositionSample = true;
        }
        if (robot.MapPosition == position)
        {
            return;
        }
        robot.MapPosition = position;
        Bus.Publish(new RobotPositionUpdatedEvent(side, robotId, position));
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
        if (robot is null
            || !float.IsFinite(heatLimit)
            || !float.IsFinite(heatCooldownRate)
            || !float.IsFinite(powerLimit)
            || !float.IsFinite(bufferEnergyLimit)
            || !float.IsFinite(chassisEnergyLimit))
        {
            return;
        }

        if (!robot.HasExperience && robot.Id != 1) level = robot.Level;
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

        var safeCurrent = robot.HasExperience ? Math.Max(0, currentExperience) : 0;
        var safeUpgrade = robot.HasExperience ? Math.Max(0, experienceForUpgrade) : 0;
        var safeFired = Math.Max(0, totalProjectilesFired);
        var totalForLevel = (long)safeCurrent + safeUpgrade;
        var ratio = totalForLevel > 0
            ? Math.Clamp((float)((double)safeCurrent / totalForLevel), 0f, 1f)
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

    public void UpdateRobotStaticMetadata(TeamSide side, int robotId, int fieldState, int robotType)
    {
        var robot = State.GetTeam(side).FindRobot(robotId);
        if (robot is null)
        {
            return;
        }
        if (robot.FieldState == fieldState && robot.RobotType == robotType)
        {
            return;
        }
        robot.FieldState = fieldState;
        robot.RobotType = robotType;
        Bus.Publish(new RobotStaticMetadataUpdatedEvent(side, robotId, fieldState, robotType));
    }

    public void UpdateRobotInvincibility(TeamSide side, int robotId, bool isInvincible, int aliveState)
    {
        var robot = State.GetTeam(side).FindRobot(robotId);
        if (robot is null)
        {
            return;
        }
        if (robot.IsInvincible == isInvincible && robot.AliveState == aliveState)
        {
            return;
        }
        robot.IsInvincible = isInvincible;
        robot.AliveState = aliveState;
        Bus.Publish(new RobotInvincibilityUpdatedEvent(side, robotId, isInvincible, aliveState));

        if (side != State.ActiveTeam && robotId is >= 1 and <= 15)
        {
            var now = NowUnixSeconds();
            if (isInvincible)
            {
                _invincibilityTracker.TrackRespawn(robotId, now);
            }
            else
            {
                _invincibilityTracker.Untrack(robotId);
            }
            RefreshEnemyInvincibleMask(now);
        }
        else if (side == State.ActiveTeam)
        {
            if (isInvincible)
            {
                var now = NowUnixSeconds();
                if (double.IsFinite(now))
                {
                    _allyInvincibleUntil[(side, robotId)] = now + DefaultInvincibleWindowSeconds;
                }
            }
            else
            {
                _allyInvincibleUntil.Remove((side, robotId));
            }
        }
    }

    public void UpdateRobotBuff(
        TeamSide side,
        int robotId,
        int buffType,
        int buffLevel,
        int maxTimeSeconds,
        int leftTimeSeconds)
    {
        var robot = State.GetTeam(side).FindRobot(robotId);
        if (robot is null)
        {
            return;
        }
        var existingIndex = robot.Buffs.FindIndex(b => b.BuffType == buffType);
        var isPermanent = maxTimeSeconds <= 0 && leftTimeSeconds <= 0;
        var shouldRemove = buffLevel == 0 || (maxTimeSeconds > 0 && leftTimeSeconds <= 0);
        var key = (side, robotId, buffType);
        if (shouldRemove)
        {
            _buffExpiresAt.Remove(key);
            if (existingIndex < 0)
            {
                return;
            }
            robot.Buffs.RemoveAt(existingIndex);
        }
        else
        {
            if (isPermanent)
            {
                _buffExpiresAt.Remove(key);
            }
            else
            {
                var now = NowUnixSeconds();
                if (double.IsFinite(now))
                {
                    _buffExpiresAt[key] = now + leftTimeSeconds;
                }
            }

            var entry = new RobotBuffEntry(buffType, buffLevel, maxTimeSeconds, leftTimeSeconds);
            if (existingIndex >= 0)
            {
                if (robot.Buffs[existingIndex] == entry)
                {
                    return;
                }
                robot.Buffs[existingIndex] = entry;
            }
            else
            {
                robot.Buffs.Add(entry);
            }
        }
        Bus.Publish(new RobotBuffUpdatedEvent(side, robotId, buffType, buffLevel, maxTimeSeconds, leftTimeSeconds));
    }

    public void UpdateTechCoreMotion(
        int maxDifficultyLevel,
        int basicState,
        int putInState,
        int moveState,
        int rotateState,
        int enemyCoreStatus,
        int remainTimeAllSeconds,
        int remainTimeStepSeconds)
    {
        var next = new TechCoreMotionState(
            maxDifficultyLevel,
            basicState,
            putInState,
            moveState,
            rotateState,
            enemyCoreStatus,
            remainTimeAllSeconds,
            remainTimeStepSeconds);
        if (State.TechCoreMotion == next)
        {
            return;
        }
        State.TechCoreMotion = next;
        Bus.Publish(new TechCoreMotionUpdatedEvent(
            maxDifficultyLevel,
            basicState,
            putInState,
            moveState,
            rotateState,
            enemyCoreStatus,
            remainTimeAllSeconds,
            remainTimeStepSeconds));
    }

    public void UpdatePerformanceSelection(int shooter, int chassis, int sentryControl)
    {
        var next = new PerformanceSelectionState(shooter, chassis, sentryControl);
        if (State.PerformanceSelection == next)
        {
            return;
        }
        State.PerformanceSelection = next;
        Bus.Publish(new PerformanceSelectionUpdatedEvent(shooter, chassis, sentryControl));
    }

    public void UpdateSentryStatus(int postureId, bool isWeakened, bool isPowered)
    {
        var next = State.Sentry with
        {
            PostureId = postureId,
            IsWeakened = isWeakened,
            IsPowered = isPowered,
        };
        if (State.Sentry == next)
        {
            return;
        }
        State.Sentry = next;
        Bus.Publish(new SentryStatusUpdatedEvent(postureId, isWeakened, isPowered));
    }

    public void UpdateSentryControlResult(int commandId, int resultCode)
    {
        var next = State.Sentry with
        {
            LastCommandId = commandId,
            LastResultCode = resultCode,
        };
        State.Sentry = next;
        Bus.Publish(new SentryControlResultEvent(commandId, resultCode));
    }

    public void UpdateDartStatus(int targetId, bool isOpen) =>
        UpdateDartStatus(targetId, isOpen ? 2 : 0);

    public void UpdateDartStatus(int targetId, int gateState)
    {
        var clampedGate = Math.Clamp(gateState, 0, 2);
        var next = new DartState(targetId, clampedGate);
        if (State.Dart == next)
        {
            return;
        }
        State.Dart = next;
        Bus.Publish(new DartStatusUpdatedEvent(targetId, next.IsOpen, clampedGate));
    }
}
