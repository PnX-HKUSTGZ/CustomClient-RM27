using System;
using System.Collections.Generic;
using System.Globalization;
using Google.Protobuf;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Tactical;
using RmClient.Core.State;
using RmClientDown;

namespace RmClient.Transport.Protocol.Rm2027;

/// <summary>
/// Maps all 23 RM2027 V1.0.0 downlink protobuf messages into TerminalStore mutations and single-purpose domain events.
/// Must be invoked on the main thread (marshaled via IMainThreadDispatcher).
/// </summary>
public static class Rm2027DownlinkMapper
{
    public static void Apply(TerminalStore store, IMessage message)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(message);

        switch (message)
        {
            case GameStatus m:
                ApplyGameStatus(store, m);
                break;
            case GlobalUnitStatus m:
                ApplyGlobalUnitStatus(store, m);
                break;
            case GlobalLogisticsStatus m:
                ApplyGlobalLogisticsStatus(store, m);
                break;
            case GlobalSpecialMechanism m:
                ApplyGlobalSpecialMechanism(store, m);
                break;
            case Event m:
                ApplyEvent(store, m);
                break;
            case RobotInjuryStat m:
                ApplyRobotInjuryStat(store, m);
                break;
            case RobotRespawnStatus m:
                ApplyRobotRespawnStatus(store, m);
                break;
            case RobotStaticStatus m:
                ApplyRobotStaticStatus(store, m);
                break;
            case RobotDynamicStatus m:
                ApplyRobotDynamicStatus(store, m);
                break;
            case RobotModuleStatus m:
                ApplyRobotModuleStatus(store, m);
                break;
            case RobotPosition m:
                ApplyRobotPosition(store, m);
                break;
            case Buff m:
                ApplyBuff(store, m);
                break;
            case PenaltyInfo m:
                ApplyPenaltyInfo(store, m);
                break;
            case RobotPathPlanInfo m:
                ApplyRobotPathPlanInfo(store, m);
                break;
            case MapClickInfo m:
                ApplyMapClickInfo(store, m);
                break;
            case RadarInfoToClient m:
                ApplyRadarInfo(store, m);
                break;
            case CustomByteBlock m:
                store.Bus.Publish(new CustomByteBlockReceivedEvent(m.Data.ToByteArray()));
                break;
            case TechCoreMotionStateSync m:
            {
                var cur = store.State.TechCoreMotion;
                store.UpdateTechCoreMotion(
                    m.HasMaximumDifficultyLevel ? (int)m.MaximumDifficultyLevel : cur.MaxDifficultyLevel,
                    m.HasBasicState ? (int)m.BasicState : cur.BasicState,
                    m.HasPutinState ? (int)m.PutinState : cur.PutInState,
                    m.HasMoveState ? (int)m.MoveState : cur.MoveState,
                    m.HasRotateState ? (int)m.RotateState : cur.RotateState,
                    m.HasEnemyCoreStatus ? (int)m.EnemyCoreStatus : cur.EnemyCoreStatus,
                    m.HasRemainTimeAll ? (int)m.RemainTimeAll : cur.RemainTimeAllSeconds,
                    m.HasRemainTimeStep ? (int)m.RemainTimeStep : cur.RemainTimeStepSeconds);
                break;
            }
            case RobotPerformanceSelectionSync m:
            {
                var cur = store.State.PerformanceSelection;
                var isInfantry = store.State.ActiveRobotId is 3 or 4 or 5;
                var supportsShooterProfile = store.State.ActiveRobotId is 1 or 3 or 4 or 5;
                store.UpdatePerformanceSelection(
                    supportsShooterProfile && m.HasShooter ? (int)m.Shooter : cur.Shooter,
                    isInfantry && m.HasChassis ? (int)m.Chassis : cur.Chassis,
                    m.HasSentryControl ? (int)m.SentryControl : cur.SentryControl);
                break;
            }
            case RuneStatusSync m:
            {
                var cur = store.State.Rune;
                var avgRings = m.HasAverageRings && float.IsFinite(m.AverageRings) ? m.AverageRings : cur.AverageRings;
                store.UpdateRuneStatus(
                    m.HasRuneStatus ? (int)m.RuneStatus : cur.RuneStatus,
                    m.HasActivatedArms ? (int)m.ActivatedArms : cur.ActivatedArms,
                    avgRings);
                break;
            }
            case SentryStatusSync m:
            {
                var cur = store.State.Sentry;
                store.UpdateSentryStatus(
                    m.HasPostureId ? (int)m.PostureId : cur.PostureId,
                    m.HasIsWeakened ? m.IsWeakened : cur.IsWeakened,
                    m.HasIsPowered ? m.IsPowered : cur.IsPowered);
                break;
            }
            case DartSelectTargetStatusSync m:
            {
                var cur = store.State.Dart;
                store.UpdateDartStatus(
                    m.HasTargetId ? (int)m.TargetId : cur.TargetId,
                    m.HasOpen ? (int)m.Open : cur.GateState);
                break;
            }
            case SentryCtrlResult m:
                store.AppendSystemEvent($"哨兵控制指令 #{m.CommandId} 回执：{DomainLabels.FormatSentryResultCode((int)m.ResultCode)}");
                store.UpdateSentryControlResult((int)m.CommandId, (int)m.ResultCode);
                break;
        }
    }

    private static void ApplyGameStatus(TerminalStore store, GameStatus m)
    {
        var state = store.State;
        var currentRound = m.HasCurrentRound ? (int)m.CurrentRound : state.RoundIndex;
        var totalRounds = m.HasTotalRounds ? (int)m.TotalRounds : state.TotalRounds;
        var newRound = currentRound != state.RoundIndex;
        var currentStage = m.HasCurrentStage ? (int)m.CurrentStage : newRound ? 0 : state.CurrentStage;
        var countdown = m.HasStageCountdownSec ? m.StageCountdownSec : state.RemainingSeconds;
        var elapsed = m.HasStageElapsedSec ? m.StageElapsedSec : state.StageElapsedSeconds;
        var isPaused = m.HasIsPaused ? m.IsPaused : state.MatchPaused;
        var gameResult = m.HasGameResult ? (int)m.GameResult : newRound ? 255 : state.GameResult;
        var endReason = m.HasEndReason ? (int)m.EndReason : newRound ? 255 : state.EndReason;

        store.UpdateGameStatus(currentRound, totalRounds, currentStage, countdown, elapsed, isPaused, gameResult, endReason);

        if (m.HasRedScore)
        {
            store.UpdateTeamScore(TeamSide.Red, (int)m.RedScore);
        }
        if (m.HasBlueScore)
        {
            store.UpdateTeamScore(TeamSide.Blue, (int)m.BlueScore);
        }
    }

    private static void ApplyGlobalUnitStatus(TerminalStore store, GlobalUnitStatus m)
    {
        var allySide = store.State.ActiveTeam;
        var enemySide = Rm2027Ids.OpponentOf(allySide);

        // RM2027 §2.2.4 asymmetry: base fields are ally/enemy relative, while outpost_R_* and outpost_B_* are fixed Red/Blue field sides.
        var allyTeam = store.State.GetTeam(allySide);
        var enemyTeam = store.State.GetTeam(enemySide);

        var redOutpost = m.HasOutpostRHealth ? (int)m.OutpostRHealth : store.State.Red.OutpostHealth;
        var blueOutpost = m.HasOutpostBHealth ? (int)m.OutpostBHealth : store.State.Blue.OutpostHealth;
        var redOutpostCtrl = m.HasOutpostRStatus ? (int)m.OutpostRStatus : store.State.Red.OutpostControlState;
        var blueOutpostCtrl = m.HasOutpostBStatus ? (int)m.OutpostBStatus : store.State.Blue.OutpostControlState;

        var allyBaseHp = m.HasBaseHealth ? (int)m.BaseHealth : allyTeam.BaseHealth;
        var allyBaseMax = Math.Max(allyTeam.BaseMaxHealth, Math.Max(allyBaseHp, 5000));
        var allyOutpostHp = allySide == TeamSide.Red ? redOutpost : blueOutpost;
        store.UpdateBaseHealth(allySide, allyBaseHp, allyBaseMax, allyOutpostHp);

        var enemyBaseHp = m.HasEnemyBaseHealth ? (int)m.EnemyBaseHealth : enemyTeam.BaseHealth;
        var enemyBaseMax = Math.Max(enemyTeam.BaseMaxHealth, Math.Max(enemyBaseHp, 5000));
        var enemyOutpostHp = enemySide == TeamSide.Red ? redOutpost : blueOutpost;
        store.UpdateBaseHealth(enemySide, enemyBaseHp, enemyBaseMax, enemyOutpostHp);

        store.UpdateTeamCombatStats(
            allySide,
            m.HasBaseStatus ? (int)m.BaseStatus : allyTeam.BaseStatus,
            m.HasBaseShield ? (int)m.BaseShield : allyTeam.BaseControlState,
            allySide == TeamSide.Red ? redOutpostCtrl : blueOutpostCtrl,
            m.HasTotalDamageAlly ? (int)m.TotalDamageAlly : allyTeam.TotalDamage,
            m.HasTotalCPAlly ? (int)m.TotalCPAlly : allyTeam.TotalControlPoints);

        store.UpdateTeamCombatStats(
            enemySide,
            m.HasEnemyBaseStatus ? (int)m.EnemyBaseStatus : enemyTeam.BaseStatus,
            m.HasEnemyBaseShield ? (int)m.EnemyBaseShield : enemyTeam.BaseControlState,
            enemySide == TeamSide.Red ? redOutpostCtrl : blueOutpostCtrl,
            m.HasTotalDamageEnemy ? (int)m.TotalDamageEnemy : enemyTeam.TotalDamage,
            m.HasTotalCPEnemy ? (int)m.TotalCPEnemy : enemyTeam.TotalControlPoints);

        // robot_health order in RM2027: ally 1/3/4/7 (indices 0..3), enemy 1/3/4/7 (indices 4..7).
        for (var i = 0; i < m.RobotHealth.Count && i < 8; i++)
        {
            var side = i < 4 ? allySide : enemySide;
            var robotId = Rm2027Ids.GlobalUnitRobotOrder[i % 4];
            var hp = (int)m.RobotHealth[i];
            var existing = store.State.GetTeam(side).FindRobot(robotId);
            if (side == allySide && robotId == store.State.ActiveRobotId
                && existing is { AliveState: 2 } && hp > 0)
            {
                continue;
            }
            var maxHp = existing is not null && existing.MaxHealth > 0
                ? Math.Max(existing.MaxHealth, hp)
                : Math.Max(hp, 1);
            bool? online = side == allySide && robotId == store.State.ActiveRobotId
                ? null
                : (existing?.Online ?? false) || hp > 0;
            store.UpdateRobotHealth(side, robotId, hp, maxHp, online);
        }

        for (var i = 0; i < m.RobotBullets.Count && i < 4; i++)
        {
            var bullets = m.RobotBullets[i];
            if (bullets >= 0)
            {
                store.UpdateRobotAmmo(allySide, Rm2027Ids.GlobalUnitRobotOrder[i], bullets);
            }
        }
    }

    private static void ApplyGlobalLogisticsStatus(TerminalStore store, GlobalLogisticsStatus m)
    {
        var state = store.State;
        var remaining = m.HasRemainingEconomy ? (int)m.RemainingEconomy : state.Credits;
        var total = m.HasTotalEconomyObtained ? m.TotalEconomyObtained : state.TotalEconomyObtained;
        var tech = m.HasTechLevel ? (int)m.TechLevel : state.TechLevel;
        var encryption = m.HasEncryptionLevel ? (int)m.EncryptionLevel : state.EncryptionLevel;
        store.UpdateLogistics(remaining, total, tech, encryption);
    }

    private static void ApplyGlobalSpecialMechanism(TerminalStore store, GlobalSpecialMechanism m)
    {
        var ids = new int[m.MechanismId.Count];
        for (var i = 0; i < m.MechanismId.Count; i++)
        {
            ids[i] = (int)m.MechanismId[i];
        }
        var times = new int[m.MechanismTimeSec.Count];
        for (var i = 0; i < m.MechanismTimeSec.Count; i++)
        {
            // Keep sign: <0 opponent progressing, >0 ally progressing, 0 unchanged.
            times[i] = m.MechanismTimeSec[i];
        }
        store.UpdateSpecialMechanisms(ids, times);
    }

    private static void ApplyEvent(TerminalStore store, Event m)
    {
        var eventId = m.HasEventId ? m.EventId : 0;
        var param = m.HasParam ? m.Param.Trim() : string.Empty;
        if (eventId == 12)
        {
            var targetSide = param switch
            {
                "11" => TeamSide.Red,
                "111" => TeamSide.Blue,
                _ => Rm2027Ids.OpponentOf(store.State.ActiveTeam),
            };
            store.SetOutpostSpinStopped(targetSide, true);
        }
        var (text, tone) = DescribeEvent(eventId, param);
        store.SetRobotMessage(text);
        store.AppendSystemEvent(text);
        store.PushFloatingEvent(eventId, text, tone);
    }

    private static void ApplyRobotInjuryStat(TerminalStore store, RobotInjuryStat m)
    {
        var cur = store.State.InjuryStat;
        var summary = new RobotInjurySummary(
            m.HasTotalDamage ? (int)m.TotalDamage : cur.TotalDamage,
            m.HasCollisionDamage ? (int)m.CollisionDamage : cur.CollisionDamage,
            m.HasSmallProjectileDamage ? (int)m.SmallProjectileDamage : cur.SmallProjectileDamage,
            m.HasLargeProjectileDamage ? (int)m.LargeProjectileDamage : cur.LargeProjectileDamage,
            m.HasDartSplashDamage ? (int)m.DartSplashDamage : cur.DartSplashDamage,
            m.HasModuleOfflineDamage ? (int)m.ModuleOfflineDamage : cur.ModuleOfflineDamage,
            m.HasOfflineDamage ? (int)m.OfflineDamage : cur.OfflineDamage,
            m.HasPenaltyDamage ? (int)m.PenaltyDamage : cur.PenaltyDamage,
            m.HasServerKillDamage ? (int)m.ServerKillDamage : cur.ServerKillDamage,
            m.HasKillerId ? (int)m.KillerId : cur.KillerId);
        store.UpdateRobotInjuryStat(summary);
    }

    private static void ApplyRobotRespawnStatus(TerminalStore store, RobotRespawnStatus m)
    {
        var state = store.State;
        store.UpdateRobotRespawnStatus(
            m.HasIsPendingRespawn ? m.IsPendingRespawn : state.IsPendingRespawn,
            m.HasCurrentRespawnProgress ? (int)m.CurrentRespawnProgress : state.RespawnProgress,
            m.HasTotalRespawnProgress ? (int)m.TotalRespawnProgress : state.RespawnTotal,
            m.HasCanFreeRespawn ? m.CanFreeRespawn : state.CanFreeRespawn,
            m.HasGoldCostForRespawn ? (int)m.GoldCostForRespawn : state.RespawnGoldCost,
            m.HasCanPayForRespawn ? m.CanPayForRespawn : state.CanPayRespawn);
    }

    private static void ApplyRobotStaticStatus(TerminalStore store, RobotStaticStatus m)
    {
        var side = store.State.ActiveTeam;
        var robotId = store.State.ActiveRobotId;

        if (m.HasRobotId)
        {
            if (!Rm2027Ids.TryParseProtocolRobotId((int)m.RobotId, out var parsedSide, out var parsedId)
                || !store.SelectRobot(parsedId, parsedSide))
            {
                return;
            }
            side = parsedSide;
            robotId = parsedId;
        }

        var robot = store.State.GetTeam(side).FindRobot(robotId);
        if (robot is null)
        {
            return;
        }

        var level = m.HasLevel ? (int)m.Level : robot.Level;
        var maxHealth = m.HasMaxHealth ? (int)m.MaxHealth : robot.MaxHealth;
        var heatLimit = m.HasMaxHeat ? m.MaxHeat : robot.HeatLimit;
        var cooldown = m.HasHeatCooldownRate && float.IsFinite(m.HeatCooldownRate)
            ? m.HeatCooldownRate
            : robot.HeatCooldownRate;
        var powerLimit = m.HasMaxPower ? m.MaxPower : robot.PowerLimit;
        var bufferLimit = m.HasMaxBufferEnergy ? m.MaxBufferEnergy : robot.BufferEnergyLimit;
        var chassisLimit = m.HasMaxChassisEnergy ? m.MaxChassisEnergy : robot.ChassisEnergyLimit;

        store.UpdateRobotLimits(side, robotId, level, maxHealth, heatLimit, cooldown, powerLimit, bufferLimit, chassisLimit);

        if (m.HasFieldState || m.HasRobotType)
        {
            var fieldState = m.HasFieldState ? (int)m.FieldState : robot.FieldState;
            var robotType = m.HasRobotType ? (int)m.RobotType : robot.RobotType;
            store.UpdateRobotStaticMetadata(side, robotId, fieldState, robotType);
        }

        if (robotId is 1 or 3 or 4 or 5 && (m.HasPerformanceSystemShooter || m.HasPerformanceSystemChassis))
        {
            var perf = store.State.PerformanceSelection;
            var isInfantry = robotId is 3 or 4 or 5;
            store.UpdatePerformanceSelection(
                m.HasPerformanceSystemShooter ? (int)m.PerformanceSystemShooter : perf.Shooter,
                isInfantry && m.HasPerformanceSystemChassis ? (int)m.PerformanceSystemChassis : perf.Chassis,
                perf.SentryControl);
        }

        if (m.HasAliveState)
        {
            var aliveState = (int)m.AliveState;
            var nextInvincible = aliveState switch
            {
                1 when robot.AliveState == 2 => true,
                2 => false,
                _ => robot.IsInvincible,
            };
            store.UpdateRobotInvincibility(side, robotId, nextInvincible, aliveState);
        }

        if (m.HasConnectionState || m.HasAliveState)
        {
            var online = m.HasConnectionState ? m.ConnectionState == 1 : robot.Online;
            var dead = m.HasAliveState && m.AliveState == 2;
            var revived = m.HasAliveState && m.AliveState == 1 && robot.IsDead;
            store.UpdateRobotHealth(side, robotId, dead ? 0 : robot.Health, maxHealth, online,
                hasHealthSample: dead || (robot.HasHealthSample && !revived));
        }
    }

    private static void ApplyRobotDynamicStatus(TerminalStore store, RobotDynamicStatus m)
    {
        var side = store.State.ActiveTeam;
        var robotId = store.State.ActiveRobotId;
        var robot = store.State.GetTeam(side).FindRobot(robotId);
        if (robot is null)
        {
            return;
        }

        if (m.HasCurrentHealth)
        {
            var maxHp = Math.Max(robot.MaxHealth, (int)m.CurrentHealth);
            store.UpdateRobotHealth(side, robotId, (int)m.CurrentHealth, maxHp);
        }

        // Note: RobotDynamicStatus.reserved (field 4) is reserved in RM2027 and must NOT be treated as chassis energy.
        if (m.HasCurrentHeat && float.IsFinite(m.CurrentHeat))
        {
            store.UpdateRobotHeatAndPower(side, robotId, m.CurrentHeat, robot.Power);
        }

        if (m.HasCurrentBufferEnergy)
        {
            store.UpdateRobotEnergy(side, robotId, robot.ChassisEnergy, m.CurrentBufferEnergy);
        }

        if (m.HasRemainingAmmo || m.HasLastProjectileFireRate)
        {
            var ammo = m.HasRemainingAmmo ? (int)m.RemainingAmmo : robot.Ammo;
            var muzzleSpeed = m.HasLastProjectileFireRate && float.IsFinite(m.LastProjectileFireRate)
                ? m.LastProjectileFireRate
                : robot.MuzzleSpeed;
            store.UpdateRobotAmmo(side, robotId, ammo, muzzleSpeed);
        }

        if (m.HasCurrentExperience || m.HasExperienceForUpgrade || m.HasTotalProjectilesFired)
        {
            var exp = m.HasCurrentExperience ? (int)m.CurrentExperience : robot.CurrentExperience;
            var upgrade = m.HasExperienceForUpgrade ? (int)m.ExperienceForUpgrade : robot.ExperienceForUpgrade;
            var fired = m.HasTotalProjectilesFired ? (int)m.TotalProjectilesFired : robot.TotalProjectilesFired;
            store.UpdateRobotExperience(side, robotId, exp, upgrade, fired);
        }

        var state = store.State;
        store.UpdateRobotCombatState(
            m.HasIsOutOfCombat ? m.IsOutOfCombat : state.IsOutOfCombat,
            m.HasOutOfCombatCountdown ? (int)m.OutOfCombatCountdown : state.OutOfCombatCountdown,
            m.HasCanRemoteHeal ? m.CanRemoteHeal : state.CanRemoteHeal,
            m.HasCanRemoteAmmo ? m.CanRemoteAmmo : state.CanRemoteAmmo);
    }

    private static void ApplyRobotModuleStatus(TerminalStore store, RobotModuleStatus m)
    {
        var activeRobotId = store.State.ActiveRobotId;
        if (m.HasPowerManager)
        {
            var state = MapBinaryModuleState(m.PowerManager, "power_manager", activeRobotId);
            store.SetModuleState("power_manager", state);
            store.SetModuleState("chassis", state);
        }
        if (m.HasRfid)
        {
            store.SetModuleState("rfid", MapBinaryModuleState(m.Rfid, "rfid", activeRobotId));
        }
        if (m.HasLightStrip)
        {
            store.SetModuleState("light_strip", MapBinaryModuleState(m.LightStrip, "light_strip", activeRobotId));
        }
        store.UpdateShooterModules(
            m.HasSmallShooter ? (int)m.SmallShooter : null,
            m.HasBigShooter ? (int)m.BigShooter : null);
        if (m.HasUwb)
        {
            store.SetModuleState("uwb", MapFourStateModuleState(m.Uwb, "uwb", activeRobotId));
        }
        if (m.HasArmor)
        {
            store.SetModuleState("armor", MapBinaryModuleState(m.Armor, "armor", activeRobotId));
        }
        if (m.HasVideoTransmission)
        {
            store.SetModuleState("video_transmission", MapBinaryModuleState(m.VideoTransmission, "video_transmission", activeRobotId));
        }
        if (m.HasCapacitor)
        {
            store.SetModuleState("capacitor", MapBinaryModuleState(m.Capacitor, "capacitor", activeRobotId));
        }
        if (m.HasMainController)
        {
            var state = MapBinaryModuleState(m.MainController, "main_controller", activeRobotId);
            store.SetModuleState("main_controller", state);
            store.SetModuleState("referee", state);
        }
        if (m.HasModular42Mm)
        {
            store.SetModuleState("modular_42mm", MapBinaryModuleState(m.Modular42Mm, "modular_42mm", activeRobotId));
        }
    }

    private static ModuleConnectionState MapBinaryModuleState(uint raw, string key, int robotId) => raw switch
    {
        1 => ModuleConnectionState.Online,
        2 => ModuleConnectionState.Fault,
        _ => LiveScenario.IsModuleApplicableToRobot(key, robotId)
            ? ModuleConnectionState.Offline
            : ModuleConnectionState.NotApplicable,
    };

    private static ModuleConnectionState MapFourStateModuleState(uint raw, string key, int robotId) => raw switch
    {
        1 => ModuleConnectionState.Online,
        2 => ModuleConnectionState.Fault,
        3 => ModuleConnectionState.NonstandardOnline,
        _ => LiveScenario.IsModuleApplicableToRobot(key, robotId)
            ? ModuleConnectionState.Offline
            : ModuleConnectionState.NotApplicable,
    };

    private static void ApplyRobotPosition(TerminalStore store, RobotPosition m)
    {
        var side = store.State.ActiveTeam;
        var robotId = store.State.ActiveRobotId;

        if (m.HasRobotId && m.RobotId > 0)
        {
            if (!Rm2027Ids.TryParseProtocolRobotId((int)m.RobotId, out var parsedSide, out var parsedId))
            {
                return;
            }
            side = parsedSide;
            robotId = parsedId;
        }

        if ((m.HasX || m.HasY)
            && (!m.HasX || float.IsFinite(m.X))
            && (!m.HasY || float.IsFinite(m.Y)))
        {
            var existing = store.State.GetTeam(side).FindRobot(robotId)?.MapPosition ?? NormalizedPoint.Zero;
            var mapped = Rm2027Ids.WorldMetersToNormalized(m.X, m.Y);
            var pos = new NormalizedPoint(
                m.HasX ? mapped.X : existing.X,
                m.HasY ? mapped.Y : existing.Y);
            store.UpdateRobotPosition(side, robotId, pos);
        }

        if (m.HasYaw && float.IsFinite(m.Yaw))
        {
            store.UpdateRobotYaw(side, robotId, m.Yaw);
        }
    }

    private static void ApplyBuff(TerminalStore store, Buff m)
    {
        if (!m.HasBuffType)
        {
            return;
        }
        var side = store.State.ActiveTeam;
        var robotId = store.State.ActiveRobotId;
        if (m.HasRobotId && m.RobotId > 0)
        {
            if (!Rm2027Ids.TryParseProtocolRobotId((int)m.RobotId, out var parsedSide, out var parsedId))
            {
                return;
            }
            side = parsedSide;
            robotId = parsedId;
        }

        store.UpdateRobotBuff(
            side,
            robotId,
            (int)m.BuffType,
            m.HasBuffLevel ? m.BuffLevel : 0,
            m.HasBuffMaxTime ? (int)m.BuffMaxTime : 0,
            m.HasBuffLeftTime ? (int)m.BuffLeftTime : 0);
    }

    private static void ApplyPenaltyInfo(TerminalStore store, PenaltyInfo m)
    {
        var penaltyLabel = DomainLabels.FormatPenaltyType((int)m.PenaltyType);
        var text = $"判罚通知：{penaltyLabel}，时长 {m.PenaltyEffectSec}s（累计 {m.TotalPenaltyNum} 次）";
        store.SetRobotMessage(text);
        store.AppendSystemEvent(text);
        store.UpdatePenalty((int)m.PenaltyType, (int)m.PenaltyEffectSec, (int)m.TotalPenaltyNum);
    }

    private static void ApplyRobotPathPlanInfo(TerminalStore store, RobotPathPlanInfo m)
    {
        var ox = new int[m.OffsetX.Count];
        for (var i = 0; i < m.OffsetX.Count; i++)
        {
            ox[i] = m.OffsetX[i];
        }
        var oy = new int[m.OffsetY.Count];
        for (var i = 0; i < m.OffsetY.Count; i++)
        {
            oy[i] = m.OffsetY[i];
        }
        store.UpdateRobotPathPlan(
            (int)m.Intention,
            (int)m.StartPosX,
            (int)m.StartPosY,
            ox,
            oy,
            (int)m.SenderId);
    }

    private static void ApplyMapClickInfo(TerminalStore store, MapClickInfo m)
    {
        if (!float.IsFinite(m.MapX) || !float.IsFinite(m.MapY))
        {
            return;
        }
        if (m.HasIsSendAll && m.IsSendAll == 0 && m.RobotId.Length > 0)
        {
            var activeProtoId = (byte)Rm2027Ids.ToProtocolRobotId(store.State.ActiveTeam, store.State.ActiveRobotId);
            var targeted = false;
            var anyNonZero = false;
            foreach (var b in m.RobotId)
            {
                if (b != 0)
                {
                    anyNonZero = true;
                    if (b == activeProtoId)
                    {
                        targeted = true;
                        break;
                    }
                }
            }
            if (anyNonZero && !targeted)
            {
                return;
            }
        }
        var pos = Rm2027Ids.WorldMetersToNormalized(m.MapX, m.MapY);
        var kind = m.Mode switch
        {
            2 => MapMarkerKind.Defend,
            3 => MapMarkerKind.Alert,
            _ => MapMarkerKind.Attack,
        };
        store.Bus.Publish(new RemoteMapMarkerReceivedEvent(
            pos,
            kind,
            (int)m.EnemyId,
            (int)m.Mode,
            (int)m.Type,
            (int)m.Ascii));
    }

    private static void ApplyRadarInfo(TerminalStore store, RadarInfoToClient m)
    {
        var allySide = store.State.ActiveTeam;
        var enemySide = Rm2027Ids.OpponentOf(allySide);

        // RM2027 §2.2.19 order: opponent 1/3/4/7 (0..3), ally 1/3/4/7 (4..7), coordinates in cm.
        var samples = new List<RadarTargetSample>(m.RadarSingleRobotInfo.Count);
        for (var i = 0; i < m.RadarSingleRobotInfo.Count && i < 8; i++)
        {
            var entry = m.RadarSingleRobotInfo[i];
            var side = i < 4 ? enemySide : allySide;
            var robotId = Rm2027Ids.RadarRobotOrder[i % 4];
            var valid = entry.TargetPosX > 0 || entry.TargetPosY > 0;
            var pos = valid
                ? Rm2027Ids.RadarCentimetersToNormalized(entry.TargetPosX, entry.TargetPosY)
                : NormalizedPoint.Zero;

            samples.Add(new RadarTargetSample(side, robotId, pos, (int)entry.IsHighLight, valid));
            if (valid)
            {
                if (i < 4)
                {
                    store.UpdateRobotPosition(side, robotId, pos, isAuthoritative: false);
                }
                else if (robotId != store.State.ActiveRobotId
                    && store.State.GetTeam(side).FindRobot(robotId) is { HasPositionSample: false })
                {
                    store.UpdateRobotPosition(side, robotId, pos, isAuthoritative: false);
                }
            }
        }

        store.Bus.Publish(new RadarPositionsUpdatedEvent(samples.ToArray()));
    }

    private static (string Text, FloatingEventTone Tone) DescribeEvent(int eventId, string param)
    {
        // Event codes are absolute team colors, unlike GlobalUnitStatus control values.
        var control = (eventId, param) switch
        {
            (5 or 6, "1") or (8, "2") => ("红方临时控制", FloatingEventTone.Red),
            (5 or 6, "2") or (7, "1") => ("红方完全控制", FloatingEventTone.Red),
            (5 or 6, "3") or (7, "2") => ("蓝方临时控制", FloatingEventTone.Blue),
            (5 or 6, "4") or (8, "1") => ("蓝方完全控制", FloatingEventTone.Blue),
            _ => (string.Empty, FloatingEventTone.Neutral),
        };
        if (control.Item1.Length > 0)
        {
            var area = eventId switch { 5 => "R 前哨", 6 => "B 前哨", 7 => "R 基地", _ => "B 基地" };
            return ($"{area}阵地 · {control.Item1}", control.Item2);
        }

        if (eventId == 1)
        {
            return FormatKillEvent(param);
        }

        var suffix = param.Length == 0 ? string.Empty : $"（{param}）";
        var tone = eventId switch
        {
            2 or 9 or 11 or 14 => FloatingEventTone.Negative,
            4 or 16 => FloatingEventTone.Positive,
            15 when param == "0" => FloatingEventTone.Positive,
            15 when param is "1" or "2" or "3" or "4" or "5" or "6" or "7" or "8" => FloatingEventTone.Negative,
            _ => FloatingEventTone.Neutral,
        };
        var text = eventId switch
        {
            2 when param == "11" => "R 前哨被摧毁",
            2 when param == "111" => "B 前哨被摧毁",
            2 => $"前哨被摧毁{suffix}",
            3 => $"大能量机关灯臂变化{suffix}",
            4 => $"能量机关已激活{suffix}",
            5 => $"R 前哨阵地控制变更{suffix}",
            6 => $"B 前哨阵地控制变更{suffix}",
            7 => $"R 基地阵地控制变更{suffix}",
            8 => $"B 基地阵地控制变更{suffix}",
            9 => param switch
            {
                "1" => "飞镖命中前哨站",
                "2" => "飞镖命中固定目标",
                "3" => "飞镖命中随机固定目标",
                "4" => "飞镖命中随机移动目标",
                "5" => "飞镖命中基地末端移动目标",
                _ => $"飞镖命中事件{suffix}",
            },
            10 => param switch
            {
                "0" => "对方飞镖闸门：已关闭",
                "1" => "对方飞镖闸门：开启中",
                "2" => "对方飞镖闸门：已开启",
                _ => $"对方飞镖闸门状态变化{suffix}",
            },
            11 => $"基地受到攻击{suffix}",
            12 => $"对方前哨停止旋转{suffix}",
            13 => $"对方基地护甲展开{suffix}",
            14 => $"重装战亡临时激活（强制退出缓冲期）{suffix}",
            15 => param switch
            {
                "0" => "装配成功",
                "1" => "装配结束 · 已拔出",
                "2" => "装配超时",
                "3" => "装配结束 · 离开装配区过久",
                "4" => "装配结束 · 重装战亡",
                "5" => "装配结束 · 四级难度协作超时",
                "6" => "装配结束 · 主动退出",
                "7" => "装配结算时未检测到能量单元",
                "8" => "缓冲期到期 · 装配强制结束",
                _ => $"装配结果{suffix}",
            },
            16 => $"重装成功安装模块化 42mm 发射机构{suffix}",
            _ => $"比赛事件 #{eventId}{suffix}",
        };
        return (text, tone);
    }

    private static (string Text, FloatingEventTone Tone) FormatKillEvent(string param)
    {
        if (param.Length == 0)
        {
            return ("击杀事件", FloatingEventTone.Neutral);
        }
        if (int.TryParse(param, NumberStyles.Integer, CultureInfo.InvariantCulture, out var singleId))
        {
            return ($"击杀：{DomainLabels.FormatRobotProtocolId(singleId)}", ToneFromProtocolId(singleId));
        }
        var parts = param.Split(
            new[] { ",", ":", ";", "/", "->", " " },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var killerId)
            && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var victimId))
        {
            return (
                $"{DomainLabels.FormatRobotProtocolId(killerId)} 击杀 {DomainLabels.FormatRobotProtocolId(victimId)}",
                ToneFromProtocolId(killerId));
        }
        var inferredTone = InferKillToneFromText(param);
        var formatted = param.Contains("击杀", StringComparison.Ordinal) ? param : $"击杀：{param}";
        return (formatted, inferredTone);
    }

    private static FloatingEventTone ToneFromProtocolId(int protocolId) => protocolId switch
    {
        >= 1 and <= 11 => FloatingEventTone.Red,
        >= 101 and <= 111 => FloatingEventTone.Blue,
        _ => FloatingEventTone.Neutral,
    };

    private static FloatingEventTone InferKillToneFromText(string param)
    {
        var redIndex = FindFirstSideMarker(param, "红方", "red");
        var blueIndex = FindFirstSideMarker(param, "蓝方", "blue");
        if (redIndex >= 0 && (blueIndex < 0 || redIndex < blueIndex))
        {
            return FloatingEventTone.Red;
        }
        if (blueIndex >= 0 && (redIndex < 0 || blueIndex < redIndex))
        {
            return FloatingEventTone.Blue;
        }
        return FloatingEventTone.Neutral;
    }

    private static int FindFirstSideMarker(string text, string zhMarker, string enMarker)
    {
        var zhIdx = text.IndexOf(zhMarker, StringComparison.Ordinal);
        var enIdx = text.IndexOf(enMarker, StringComparison.OrdinalIgnoreCase);
        if (zhIdx < 0)
        {
            return enIdx;
        }
        return enIdx < 0 ? zhIdx : Math.Min(zhIdx, enIdx);
    }
}
