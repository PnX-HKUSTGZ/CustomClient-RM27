using System;
using RmClient.Core.Events.Robot;

namespace RmClient.Core.State;

public sealed partial class TerminalStore
{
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
            _invincibilityTracker.TrackRespawn(robotId, now);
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
}
