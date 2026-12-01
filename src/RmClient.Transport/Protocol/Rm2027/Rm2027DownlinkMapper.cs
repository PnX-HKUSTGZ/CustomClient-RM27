using System;
using System.Collections.Generic;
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
                store.Bus.Publish(new TechCoreMotionUpdatedEvent(
                    (int)m.MaximumDifficultyLevel,
                    (int)m.BasicState,
                    (int)m.PutinState,
                    (int)m.MoveState,
                    (int)m.RotateState,
                    (int)m.EnemyCoreStatus,
                    (int)m.RemainTimeAll,
                    (int)m.RemainTimeStep));
                break;
            case RobotPerformanceSelectionSync m:
                store.Bus.Publish(new PerformanceSelectionUpdatedEvent(
                    (int)m.Shooter,
                    (int)m.Chassis,
                    (int)m.SentryControl));
                break;
            case RuneStatusSync m:
                store.SetModuleStatus("rune", m.RuneStatus == 1 || m.RuneStatus == 2);
                store.Bus.Publish(new RuneStatusUpdatedEvent(
                    (int)m.RuneStatus,
                    (int)m.ActivatedArms,
                    m.AverageRings));
                break;
            case SentryStatusSync m:
                store.Bus.Publish(new SentryStatusUpdatedEvent(
                    (int)m.PostureId,
                    m.IsWeakened,
                    m.IsPowered));
                break;
            case DartSelectTargetStatusSync m:
                store.Bus.Publish(new DartStatusUpdatedEvent((int)m.TargetId, m.Open != 0));
                break;
            case SentryCtrlResult m:
                store.AppendSystemEvent($"哨兵控制指令 #{m.CommandId} 回执：代码 {m.ResultCode}");
                store.Bus.Publish(new SentryControlResultEvent((int)m.CommandId, (int)m.ResultCode));
                break;
        }
    }

    private static void ApplyGameStatus(TerminalStore store, GameStatus m)
    {
        var state = store.State;
        var currentRound = m.HasCurrentRound ? (int)m.CurrentRound : state.RoundIndex;
        var totalRounds = m.HasTotalRounds ? (int)m.TotalRounds : state.TotalRounds;
        var currentStage = m.HasCurrentStage ? (int)m.CurrentStage : state.CurrentStage;
        var countdown = m.HasStageCountdownSec ? m.StageCountdownSec : state.RemainingSeconds;
        var elapsed = m.HasStageElapsedSec ? m.StageElapsedSec : state.StageElapsedSeconds;
        var isPaused = m.HasIsPaused ? m.IsPaused : state.MatchPaused;
        var gameResult = m.HasGameResult ? (int)m.GameResult : state.GameResult;
        var endReason = m.HasEndReason ? (int)m.EndReason : state.EndReason;

        store.UpdateClock(countdown, currentRound);
        store.UpdateMatchStage(currentRound, totalRounds, currentStage, elapsed, isPaused, gameResult, endReason);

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
            var maxHp = existing is not null && existing.MaxHealth > 0
                ? Math.Max(existing.MaxHealth, hp)
                : Math.Max(hp, 1);
            var online = side == allySide && robotId == store.State.ActiveRobotId
                ? (existing?.Online ?? hp > 0)
                : hp > 0;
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
        store.Bus.Publish(new SpecialMechanismUpdatedEvent(ids, times));
    }

    private static void ApplyEvent(TerminalStore store, Event m)
    {
        var eventId = m.HasEventId ? m.EventId : 0;
        var param = m.HasParam ? m.Param : string.Empty;
        var text = FormatEventText(eventId, param);
        store.SetRobotMessage(text);
        store.AppendSystemEvent(text);
    }

    private static void ApplyRobotInjuryStat(TerminalStore store, RobotInjuryStat m)
    {
        var summary = new RobotInjurySummary(
            (int)m.TotalDamage,
            (int)m.CollisionDamage,
            (int)m.SmallProjectileDamage,
            (int)m.LargeProjectileDamage,
            (int)m.DartSplashDamage,
            (int)m.ModuleOfflineDamage,
            (int)m.OfflineDamage,
            (int)m.PenaltyDamage,
            (int)m.ServerKillDamage,
            (int)m.KillerId);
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

        if (m.HasRobotId && Rm2027Ids.TryParseProtocolRobotId((int)m.RobotId, out var parsedSide, out var parsedId))
        {
            if (store.SelectRobot(parsedId, parsedSide))
            {
                side = parsedSide;
                robotId = parsedId;
            }
        }

        var robot = store.State.GetTeam(side).FindRobot(robotId);
        if (robot is null)
        {
            return;
        }

        var level = m.HasLevel ? (int)m.Level : robot.Level;
        var maxHealth = m.HasMaxHealth ? (int)m.MaxHealth : robot.MaxHealth;
        var heatLimit = m.HasMaxHeat ? m.MaxHeat : robot.HeatLimit;
        var cooldown = m.HasHeatCooldownRate ? m.HeatCooldownRate : robot.HeatCooldownRate;
        var powerLimit = m.HasMaxPower ? m.MaxPower : robot.PowerLimit;
        var bufferLimit = m.HasMaxBufferEnergy ? m.MaxBufferEnergy : robot.BufferEnergyLimit;
        var chassisLimit = m.HasMaxChassisEnergy ? m.MaxChassisEnergy : robot.ChassisEnergyLimit;

        store.UpdateRobotLimits(side, robotId, level, maxHealth, heatLimit, cooldown, powerLimit, bufferLimit, chassisLimit);

        if (m.HasConnectionState || m.HasAliveState)
        {
            var online = m.HasConnectionState ? m.ConnectionState == 1 : robot.Online;
            var health = m.HasAliveState && m.AliveState == 2 ? 0 : robot.Health;
            store.UpdateRobotHealth(side, robotId, health, maxHealth, online);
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
            var nextOnline = m.CurrentHealth > 0 ? true : robot.Online;
            store.UpdateRobotHealth(side, robotId, (int)m.CurrentHealth, maxHp, nextOnline);
        }

        // Note: RobotDynamicStatus.reserved (field 4) is reserved in RM2027 and must NOT be treated as chassis energy.
        var heat = m.HasCurrentHeat ? m.CurrentHeat : robot.Heat;
        store.UpdateRobotHeatAndPower(side, robotId, heat, robot.Power);

        if (m.HasCurrentBufferEnergy)
        {
            store.UpdateRobotEnergy(side, robotId, robot.ChassisEnergy, m.CurrentBufferEnergy);
        }

        if (m.HasRemainingAmmo || m.HasLastProjectileFireRate)
        {
            var ammo = m.HasRemainingAmmo ? (int)m.RemainingAmmo : robot.Ammo;
            var muzzleSpeed = m.HasLastProjectileFireRate ? m.LastProjectileFireRate : robot.MuzzleSpeed;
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
        if (m.HasPowerManager)
        {
            var online = m.PowerManager == 1;
            store.SetModuleStatus("power_manager", online);
            store.SetModuleStatus("chassis", online);
        }
        if (m.HasRfid)
        {
            store.SetModuleStatus("rfid", m.Rfid == 1);
        }
        if (m.HasLightStrip)
        {
            store.SetModuleStatus("light_strip", m.LightStrip == 1);
        }
        if (m.HasSmallShooter)
        {
            store.SetModuleStatus("small_shooter", m.SmallShooter == 1);
        }
        if (m.HasBigShooter)
        {
            store.SetModuleStatus("big_shooter", m.BigShooter == 1);
        }
        if (m.HasSmallShooter || m.HasBigShooter)
        {
            var hasOnline = (m.HasSmallShooter && m.SmallShooter == 1)
                            || (m.HasBigShooter && m.BigShooter == 1);
            var hasFault = (m.HasSmallShooter && m.SmallShooter == 2)
                           || (m.HasBigShooter && m.BigShooter == 2);
            store.SetModuleStatus("shooter", hasOnline && !hasFault);
        }
        if (m.HasUwb)
        {
            store.SetModuleStatus("uwb", m.Uwb == 1);
        }
        if (m.HasArmor)
        {
            store.SetModuleStatus("armor", m.Armor == 1);
        }
        if (m.HasVideoTransmission)
        {
            store.SetModuleStatus("video_transmission", m.VideoTransmission == 1);
        }
        if (m.HasCapacitor)
        {
            store.SetModuleStatus("capacitor", m.Capacitor == 1);
        }
        if (m.HasMainController)
        {
            var online = m.MainController == 1;
            store.SetModuleStatus("main_controller", online);
            store.SetModuleStatus("referee", online);
        }
        if (m.HasModular42Mm)
        {
            store.SetModuleStatus("modular_42mm", m.Modular42Mm == 1);
        }
    }

    private static void ApplyRobotPosition(TerminalStore store, RobotPosition m)
    {
        var side = store.State.ActiveTeam;
        var robotId = store.State.ActiveRobotId;

        if (m.HasRobotId && m.RobotId > 0 && Rm2027Ids.TryParseProtocolRobotId((int)m.RobotId, out var parsedSide, out var parsedId))
        {
            side = parsedSide;
            robotId = parsedId;
        }

        if (m.HasX || m.HasY)
        {
            var pos = Rm2027Ids.WorldMetersToNormalized(m.X, m.Y);
            store.UpdateRobotPosition(side, robotId, pos);
        }

        if (m.HasYaw)
        {
            store.UpdateRobotYaw(side, robotId, m.Yaw);
        }
    }

    private static void ApplyBuff(TerminalStore store, Buff m)
    {
        var side = store.State.ActiveTeam;
        var robotId = store.State.ActiveRobotId;
        if (m.HasRobotId && Rm2027Ids.TryParseProtocolRobotId((int)m.RobotId, out var parsedSide, out var parsedId))
        {
            side = parsedSide;
            robotId = parsedId;
        }

        store.Bus.Publish(new RobotBuffUpdatedEvent(
            side,
            robotId,
            (int)m.BuffType,
            m.BuffLevel,
            (int)m.BuffMaxTime,
            (int)m.BuffLeftTime));
    }

    private static void ApplyPenaltyInfo(TerminalStore store, PenaltyInfo m)
    {
        var text = $"判罚通知：类型 {m.PenaltyType}，时长 {m.PenaltyEffectSec}s（累计 {m.TotalPenaltyNum} 次）";
        store.SetRobotMessage(text);
        store.AppendSystemEvent(text);
        store.Bus.Publish(new PenaltyReceivedEvent(
            (int)m.PenaltyType,
            (int)m.PenaltyEffectSec,
            (int)m.TotalPenaltyNum));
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
        store.Bus.Publish(new RobotPathPlanReceivedEvent(
            (int)m.Intention,
            (int)m.StartPosX,
            (int)m.StartPosY,
            ox,
            oy,
            (int)m.SenderId));
    }

    private static void ApplyMapClickInfo(TerminalStore store, MapClickInfo m)
    {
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

            samples.Add(new RadarTargetSample(side, robotId, pos, entry.IsHighLight != 0, valid));
            if (valid)
            {
                store.UpdateRobotPosition(side, robotId, pos);
            }
        }

        store.Bus.Publish(new RadarPositionsUpdatedEvent(samples.ToArray()));
    }

    private static string FormatEventText(int eventId, string param)
    {
        var suffix = string.IsNullOrWhiteSpace(param) ? string.Empty : $"（{param}）";
        return eventId switch
        {
            1 => $"击杀事件{suffix}",
            2 => $"前哨站被摧毁{suffix}",
            3 => $"大能量机关灯臂变化{suffix}",
            4 => $"能量机关已激活{suffix}",
            5 => $"R 前哨阵地控制变更{suffix}",
            6 => $"B 前哨阵地控制变更{suffix}",
            7 => $"R 基地阵地控制变更{suffix}",
            8 => $"B 基地阵地控制变更{suffix}",
            9 => $"飞镖命中事件{suffix}",
            10 => $"飞镖闸门状态变化{suffix}",
            11 => $"基地受到攻击{suffix}",
            12 => $"前哨站停止旋转{suffix}",
            13 => $"基地护甲展开{suffix}",
            14 => $"重装战亡临时激活（强制退出缓冲期）{suffix}",
            15 => $"装配结果{suffix}",
            16 => $"重装成功安装模块化 42mm 发射机构{suffix}",
            _ => $"比赛事件 #{eventId}{suffix}",
        };
    }
}
