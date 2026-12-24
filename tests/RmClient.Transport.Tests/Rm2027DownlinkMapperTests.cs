using Google.Protobuf;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Tactical;
using RmClient.Core.State;
using RmClient.Transport.Protocol.Rm2027;
using RmClientDown;
using Xunit;

namespace RmClient.Transport.Tests;

public sealed class Rm2027DownlinkMapperTests
{
    [Theory]
    [InlineData(1, "3,104", "红方 3号 步兵 击杀 蓝方 4号 步兵", FloatingEventTone.Red)]
    [InlineData(1, "101:3", "蓝方 1号 重装 击杀 红方 3号 步兵", FloatingEventTone.Blue)]
    [InlineData(1, "103", "击杀：蓝方 3号 步兵", FloatingEventTone.Blue)]
    [InlineData(1, "蓝方 1号 击杀 红方 3号", "蓝方 1号 击杀 红方 3号", FloatingEventTone.Blue)]
    [InlineData(1, "Red 3 killed Blue 4", "击杀：Red 3 killed Blue 4", FloatingEventTone.Red)]
    [InlineData(1, "", "击杀事件", FloatingEventTone.Neutral)]
    [InlineData(5, "4", "R 前哨阵地 · 蓝方完全控制", FloatingEventTone.Blue)]
    [InlineData(6, "1", "B 前哨阵地 · 红方临时控制", FloatingEventTone.Red)]
    [InlineData(7, "2", "R 基地阵地 · 蓝方临时控制", FloatingEventTone.Blue)]
    [InlineData(8, "2", "B 基地阵地 · 红方临时控制", FloatingEventTone.Red)]
    [InlineData(9, "1", "飞镖命中前哨站", FloatingEventTone.Negative)]
    [InlineData(9, "2", "飞镖命中固定目标", FloatingEventTone.Negative)]
    [InlineData(9, "3", "飞镖命中随机固定目标", FloatingEventTone.Negative)]
    [InlineData(9, "4", "飞镖命中随机移动目标", FloatingEventTone.Negative)]
    [InlineData(9, "5", "飞镖命中基地末端移动目标", FloatingEventTone.Negative)]
    [InlineData(9, "custom", "飞镖命中事件（custom）", FloatingEventTone.Negative)]
    [InlineData(10, "0", "对方飞镖闸门：已关闭", FloatingEventTone.Neutral)]
    [InlineData(10, "1", "对方飞镖闸门：开启中", FloatingEventTone.Neutral)]
    [InlineData(10, "2", "对方飞镖闸门：已开启", FloatingEventTone.Neutral)]
    [InlineData(10, "异常", "对方飞镖闸门状态变化（异常）", FloatingEventTone.Neutral)]
    [InlineData(15, "0", "装配成功", FloatingEventTone.Positive)]
    [InlineData(15, "2", "装配超时", FloatingEventTone.Negative)]
    [InlineData(15, "99", "装配结果（99）", FloatingEventTone.Neutral)]
    public void EventBannerUsesTheControllerAndActualOutcome(int id, string param, string text, FloatingEventTone tone)
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Blue));
        Rm2027DownlinkMapper.Apply(store, new Event { EventId = id, Param = param });
        var entry = Assert.Single(store.State.FloatingEvents);
        Assert.Equal(text, entry.Text);
        Assert.Equal(tone, entry.Tone);
    }

    [Fact]
    public void RadarRetainsInvalidZeroSamplesInEventForGhostClearing()
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        RadarPositionsUpdatedEvent? latest = null;
        using var sub = store.Bus.Subscribe<RadarPositionsUpdatedEvent>(e => latest = e);

        var frameWithEnemy = new RadarInfoToClient();
        for (var i = 0; i < 8; i++)
        {
            frameWithEnemy.RadarSingleRobotInfo.Add(new RadarInfoToClient.Types.RadarSingleRobotInfo
            {
                TargetPosX = i == 0 ? 1400u : 0u,
                TargetPosY = i == 0 ? 750u : 0u,
                IsHighLight = i == 0 ? 2u : 0u,
            });
        }
        Rm2027DownlinkMapper.Apply(store, frameWithEnemy);
        Assert.NotNull(latest);
        Assert.Equal(8, latest!.Targets.Length);
        Assert.True(latest.Targets[0].IsValid);
        Assert.All(latest.Targets[1..], sample =>
        {
            Assert.False(sample.IsValid);
            Assert.Equal(NormalizedPoint.Zero, sample.Position);
        });

        // Enemy disappears (0, 0): RadarPositionsUpdatedEvent must still include invalid entry so ArenaMap clears ghost.
        var frameLost = new RadarInfoToClient();
        for (var i = 0; i < 8; i++)
        {
            frameLost.RadarSingleRobotInfo.Add(new RadarInfoToClient.Types.RadarSingleRobotInfo
            {
                TargetPosX = 0u,
                TargetPosY = 0u,
                IsHighLight = 0u,
            });
        }
        Rm2027DownlinkMapper.Apply(store, frameLost);
        Assert.Equal(8, latest.Targets.Length);
        Assert.Equal(TeamSide.Blue, latest.Targets[0].Team);
        Assert.Equal(1, latest.Targets[0].RobotId);
        Assert.False(latest.Targets[0].IsValid);
        Assert.Equal(NormalizedPoint.Zero, latest.Targets[0].Position);
    }

    [Fact]
    public void UnknownHealthIsDistinctFromAnExplicitZero()
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState());
        var robot = store.State.GetActiveRobot()!;
        Assert.False(robot.IsDead);
        Rm2027DownlinkMapper.Apply(store, new RobotStaticStatus { ConnectionState = 1, AliveState = 1 });
        Assert.False(robot.HasHealthSample);
        var changes = 0;
        using var sub = store.Bus.Subscribe<RobotHealthUpdatedEvent>(_ => changes++);
        Rm2027DownlinkMapper.Apply(store, new RobotDynamicStatus { CurrentHealth = 0 });
        Assert.True(robot.IsDead);
        Assert.Equal(1, changes);
        Rm2027DownlinkMapper.Apply(store, new RobotStaticStatus { AliveState = 1 });
        Assert.False(robot.IsDead);
        Rm2027DownlinkMapper.Apply(store, new RobotStaticStatus { AliveState = 2 });
        Assert.True(robot.IsDead);
        Rm2027DownlinkMapper.Apply(store, new RobotDynamicStatus { CurrentHealth = 150 });
        Assert.False(robot.IsDead);
        Assert.True(robot.HasHealthSample);
    }

    [Fact]
    public void HeavyIgnoresExperienceAndChassisSelectionButSyncsShooterProfile()
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Blue, 1));
        Rm2027DownlinkMapper.Apply(store, new RobotPerformanceSelectionSync { Shooter = 2, Chassis = 1 });
        Rm2027DownlinkMapper.Apply(store, new RobotDynamicStatus { CurrentExperience = 20, ExperienceForUpgrade = 80 });
        var robot = store.State.GetActiveRobot()!;
        Assert.Equal(0, robot.CurrentExperience);
        Assert.Equal(0, robot.ExperienceForUpgrade);
        Assert.Equal(new PerformanceSelectionState(Shooter: 2, Chassis: 0, SentryControl: 0), store.State.PerformanceSelection);
    }

    [Fact]
    public void GlobalUnitStatusRespectsBaseRelativeAndOutpostAbsoluteAsymmetryForBlueTeam()
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Blue, 3));

        var msg = new GlobalUnitStatus
        {
            BaseHealth = 4100,
            BaseStatus = 1,
            BaseShield = 2,
            EnemyBaseHealth = 4800,
            EnemyBaseStatus = 0,
            EnemyBaseShield = 1,
            OutpostRHealth = 900,
            OutpostRStatus = 3,
            OutpostBHealth = 1400,
            OutpostBStatus = 1,
            TotalDamageAlly = 1234,
            TotalDamageEnemy = 567,
            TotalCPAlly = 45,
            TotalCPEnemy = 22,
        };
        // Ally (Blue) 1,3,4,7 then Enemy (Red) 1,3,4,7
        msg.RobotHealth.AddRange(new uint[] { 300, 180, 190, 350, 290, 150, 160, 380 });
        msg.RobotBullets.AddRange(new[] { 10, 120, 80, 300 });

        Rm2027DownlinkMapper.Apply(store, msg);

        // Blue (ally) gets BaseHealth=4100 and OutpostB=1400.
        Assert.Equal(4100, store.State.Blue.BaseHealth);
        Assert.Equal(1400, store.State.Blue.OutpostHealth);
        Assert.Equal(2, store.State.Blue.BaseControlState);
        Assert.Equal(1, store.State.Blue.OutpostControlState);
        Assert.Equal(45, store.State.Blue.TotalControlPoints);

        // Red (enemy) gets EnemyBaseHealth=4800 and OutpostR=900.
        Assert.Equal(4800, store.State.Red.BaseHealth);
        Assert.Equal(900, store.State.Red.OutpostHealth);
        Assert.Equal(1, store.State.Red.BaseControlState);
        Assert.Equal(3, store.State.Red.OutpostControlState);
        Assert.Equal(22, store.State.Red.TotalControlPoints);

        Assert.Equal(180, store.State.Blue.FindRobot(3)!.Health);
        Assert.Equal(120, store.State.Blue.FindRobot(3)!.Ammo);
        Assert.Equal(150, store.State.Red.FindRobot(3)!.Health);
    }

    [Fact]
    public void HealthUpdatesPreserveExplicitActiveRobotConnectionState()
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        var global = new GlobalUnitStatus();
        global.RobotHealth.AddRange(new uint[] { 300, 125 });

        Rm2027DownlinkMapper.Apply(store, new RobotStaticStatus { RobotId = 3, ConnectionState = 0 });
        Rm2027DownlinkMapper.Apply(store, global);
        Assert.Equal(125, store.State.GetActiveRobot()!.Health);
        Assert.False(store.State.GetActiveRobot()!.Online);
        Assert.True(store.State.Red.FindRobot(1)!.Online);

        Rm2027DownlinkMapper.Apply(store, new RobotDynamicStatus { CurrentHealth = 120 });
        Assert.False(store.State.GetActiveRobot()!.Online);
        Rm2027DownlinkMapper.Apply(store, new RobotStaticStatus { RobotId = 3, ConnectionState = 1 });
        Rm2027DownlinkMapper.Apply(store, new RobotDynamicStatus { CurrentHealth = 0 });
        Assert.True(store.State.GetActiveRobot()!.Online);
    }

    [Fact]
    public void DynamicStatusIgnoresReservedField4AndMapsModuleAndInjuryStats()
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3));

        Rm2027DownlinkMapper.Apply(store, new RobotStaticStatus
        {
            ConnectionState = 1,
            AliveState = 1,
            RobotId = 104, // Blue 4
            Level = 3,
            MaxHealth = 325,
            MaxHeat = 280,
            HeatCooldownRate = 40f,
            MaxPower = 100,
            MaxBufferEnergy = 60,
            MaxChassisEnergy = 100,
        });

        Assert.Equal(TeamSide.Blue, store.State.ActiveTeam);
        Assert.Equal(4, store.State.ActiveRobotId);

        var robotBefore = store.State.GetActiveRobot()!;
        robotBefore.ChassisEnergy = 88f;

        Rm2027DownlinkMapper.Apply(store, new RobotDynamicStatus
        {
            CurrentHealth = 260,
            CurrentHeat = 95f,
            LastProjectileFireRate = 28.4f,
            Reserved = 12, // Must NOT overwrite ChassisEnergy!
            CurrentBufferEnergy = 45,
            CurrentExperience = 50,
            ExperienceForUpgrade = 100,
            RemainingAmmo = 210,
            IsOutOfCombat = false,
            OutOfCombatCountdown = 4,
            CanRemoteHeal = true,
            CanRemoteAmmo = true,
        });

        var robot = store.State.GetActiveRobot()!;
        Assert.Equal(260, robot.Health);
        Assert.Equal(88f, robot.ChassisEnergy);
        Assert.Equal(45f, robot.BufferEnergy);
        Assert.Equal(210, robot.Ammo);
        Assert.Equal(1f / 3f, robot.ExpRatio, 3);
        Assert.False(store.State.IsOutOfCombat);
        Assert.Equal(4, store.State.OutOfCombatCountdown);

        Rm2027DownlinkMapper.Apply(store, new RobotModuleStatus
        {
            PowerManager = 1,
            Rfid = 1,
            SmallShooter = 1,
            BigShooter = 0,
            Uwb = 1,
            MainController = 1,
            Modular42Mm = 1,
        });

        Assert.True(store.State.Modules["power_manager"]);
        Assert.True(store.State.Modules["chassis"]);
        Assert.True(store.State.Modules["rfid"]);
        Assert.True(store.State.Modules["small_shooter"]);
        Assert.False(store.State.Modules["big_shooter"]);
        // Infantry with small_shooter=1 and big_shooter=0 (not applicable) reports shooter=true.
        Assert.True(store.State.Modules["shooter"]);
        Assert.True(store.State.Modules["modular_42mm"]);

        // Explicit fault (2) on big_shooter flips aggregated shooter offline without polluting Modules.
        Rm2027DownlinkMapper.Apply(store, new RobotModuleStatus { SmallShooter = 1, BigShooter = 2 });
        Assert.False(store.State.Modules["shooter"]);
        Assert.False(store.State.Modules.ContainsKey("small_shooter_fault"));
        Assert.False(store.State.Modules.ContainsKey("big_shooter_fault"));

        // Partial dynamic update without experience fields preserves existing CurrentExperience & ExperienceForUpgrade.
        Rm2027DownlinkMapper.Apply(store, new RobotDynamicStatus { CurrentHealth = 240 });
        Assert.Equal(50, store.State.GetActiveRobot()!.CurrentExperience);
        Assert.Equal(100, store.State.GetActiveRobot()!.ExperienceForUpgrade);

        // GlobalUnitStatus with 0 HP keeps active robot online when connection_state was online.
        var globalZero = new GlobalUnitStatus();
        globalZero.RobotHealth.AddRange(new uint[] { 300, 180, 0, 350, 290, 150, 160, 380 });
        Rm2027DownlinkMapper.Apply(store, globalZero);
        Assert.Equal(0, store.State.GetActiveRobot()!.Health);
        Assert.True(store.State.GetActiveRobot()!.Online);

        Rm2027DownlinkMapper.Apply(store, new RobotInjuryStat
        {
            TotalDamage = 150,
            SmallProjectileDamage = 100,
            LargeProjectileDamage = 50,
            KillerId = 1,
        });

        Assert.True(store.State.HasInjuryStat);
        Assert.Equal(150, store.State.InjuryStat.TotalDamage);
        Assert.Equal(1, store.State.InjuryStat.KillerId);
    }

    [Fact]
    public void EventMechanismRadarAndTacticalMessagesEmitExpectedEvents()
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        SpecialMechanismUpdatedEvent? mechEvent = null;
        RadarPositionsUpdatedEvent? radarEvent = null;
        RemoteMapMarkerReceivedEvent? mapEvent = null;
        SentryControlResultEvent? sentryResult = null;
        CustomByteBlockReceivedEvent? customBytes = null;

        using var s1 = store.Bus.Subscribe<SpecialMechanismUpdatedEvent>(e => mechEvent = e);
        using var s2 = store.Bus.Subscribe<RadarPositionsUpdatedEvent>(e => radarEvent = e);
        using var s3 = store.Bus.Subscribe<RemoteMapMarkerReceivedEvent>(e => mapEvent = e);
        using var s4 = store.Bus.Subscribe<SentryControlResultEvent>(e => sentryResult = e);
        using var s5 = store.Bus.Subscribe<CustomByteBlockReceivedEvent>(e => customBytes = e);

        Rm2027DownlinkMapper.Apply(store, new Event { EventId = 16, Param = "1" });
        Assert.Contains("模块化 42mm", store.State.Events[^1]);

        Rm2027DownlinkMapper.Apply(store, new GlobalSpecialMechanism
        {
            MechanismId = { 3, 5 },
            MechanismTimeSec = { -12, 8 },
        });
        Assert.NotNull(mechEvent);
        Assert.Equal(new[] { -12, 8 }, mechEvent!.MechanismTimeSeconds);

        var radar = new RadarInfoToClient();
        for (uint i = 0; i < 8; i++)
        {
            radar.RadarSingleRobotInfo.Add(new RadarInfoToClient.Types.RadarSingleRobotInfo
            {
                TargetPosX = i == 0 ? 1400u : 0u,
                TargetPosY = i == 0 ? 750u : 0u,
                IsHighLight = i == 0 ? 1u : 0u,
            });
        }
        Rm2027DownlinkMapper.Apply(store, radar);
        Assert.NotNull(radarEvent);
        Assert.Equal(TeamSide.Blue, radarEvent!.Targets[0].Team);
        Assert.Equal(1, radarEvent.Targets[0].RobotId);
        Assert.True(radarEvent.Targets[0].IsValid);
        Assert.Equal(0.5f, store.State.Blue.FindRobot(1)!.MapPosition.X, 3);
        Assert.Equal(0.5f, store.State.Blue.FindRobot(1)!.MapPosition.Y, 3);

        Rm2027DownlinkMapper.Apply(store, new MapClickInfo { Mode = 3, Type = 1, MapX = 7f, MapY = 7.5f, EnemyId = 104 });
        Assert.NotNull(mapEvent);
        Assert.Equal(MapMarkerKind.Alert, mapEvent!.Kind);
        Assert.Equal(0.25f, mapEvent.Position.X, 3);

        Rm2027DownlinkMapper.Apply(store, new SentryCtrlResult { CommandId = 7, ResultCode = 0 });
        Assert.NotNull(sentryResult);
        Assert.Equal(7, sentryResult!.CommandId);

        Rm2027DownlinkMapper.Apply(store, new CustomByteBlock { Data = ByteString.CopyFrom(new byte[] { 0xAA, 0xBB }) });
        Assert.NotNull(customBytes);
        Assert.Equal(new byte[] { 0xAA, 0xBB }, customBytes!.Data);

        Rm2027DownlinkMapper.Apply(store, new Buff { RobotId = 3, BuffType = 2, BuffLevel = 1, BuffMaxTime = 30, BuffLeftTime = 12 });
        Assert.Single(store.State.GetActiveRobot()!.Buffs);

        Rm2027DownlinkMapper.Apply(store, new PenaltyInfo { PenaltyType = 1, PenaltyEffectSec = 5, TotalPenaltyNum = 1 });
        Assert.True(store.State.HasPenalty);

        Rm2027DownlinkMapper.Apply(store, new TechCoreMotionStateSync { MaximumDifficultyLevel = 3, BasicState = 2, RemainTimeAll = 30 });
        Assert.Equal(3, store.State.TechCoreMotion.MaxDifficultyLevel);

        Rm2027DownlinkMapper.Apply(store, new RobotPerformanceSelectionSync { Shooter = 1, Chassis = 2, SentryControl = 1 });
        Assert.Equal(2, store.State.PerformanceSelection.Chassis);

        Rm2027DownlinkMapper.Apply(store, new RuneStatusSync { RuneStatus = 2, ActivatedArms = 4, AverageRings = 9.2f });
        Assert.Equal(4, store.State.Rune.ActivatedArms);

        Rm2027DownlinkMapper.Apply(store, new SentryStatusSync { PostureId = 2, IsWeakened = false, IsPowered = true });
        Assert.Equal(2, store.State.Sentry.PostureId);

        Rm2027DownlinkMapper.Apply(store, new DartSelectTargetStatusSync { TargetId = 1, Open = 1 });
        Assert.True(store.State.Dart.IsOpen);

        Rm2027DownlinkMapper.Apply(store, new RobotPathPlanInfo { Intention = 1, StartPosX = 10, StartPosY = 20, OffsetX = { 5 }, OffsetY = { 5 }, SenderId = 7 });
        Assert.Equal(7, store.State.SentryPathPlan.SenderId);
        Assert.NotEmpty(store.State.FloatingEvents);
    }

    [Fact]
    public void PositionIgnoresInvalidRobotIdPreservesPartialAxisAndStaticUpdatesAliveState()
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3));

        Rm2027DownlinkMapper.Apply(store, new RobotStaticStatus
        {
            RobotId = 3,
            ConnectionState = 1,
            AliveState = 1,
            PerformanceSystemShooter = 2,
            PerformanceSystemChassis = 1,
        });
        Assert.Equal(1, store.State.GetActiveRobot()!.AliveState);
        Assert.Equal(2, store.State.PerformanceSelection.Shooter);
        Assert.Equal(1, store.State.PerformanceSelection.Chassis);

        Rm2027DownlinkMapper.Apply(store, new RobotPosition { RobotId = 3, X = 14f, Y = 7.5f });
        var before = store.State.GetActiveRobot()!.MapPosition;
        Assert.Equal(0.5f, before.X, 3);
        Assert.Equal(0.5f, before.Y, 3);

        // Invalid RobotId must be ignored without overwriting active robot position.
        Rm2027DownlinkMapper.Apply(store, new RobotPosition { RobotId = 200, X = 0f, Y = 0f });
        Assert.Equal(before, store.State.GetActiveRobot()!.MapPosition);

        // Partial X-only update preserves existing Y.
        Rm2027DownlinkMapper.Apply(store, new RobotPosition { RobotId = 3, X = 7f });
        Assert.Equal(0.25f, store.State.GetActiveRobot()!.MapPosition.X, 3);
        Assert.Equal(0.5f, store.State.GetActiveRobot()!.MapPosition.Y, 3);

        // Non-finite position must be ignored rather than mapped to (0, 0).
        Rm2027DownlinkMapper.Apply(store, new RobotPosition { RobotId = 3, X = float.NaN, Y = 1f });
        Assert.Equal(0.25f, store.State.GetActiveRobot()!.MapPosition.X, 3);

        // Partial small_shooter=0 preserves shooter aggregate online when big_shooter is online.
        Rm2027DownlinkMapper.Apply(store, new RobotModuleStatus { BigShooter = 1 });
        Assert.True(store.State.Modules["shooter"]);
        Rm2027DownlinkMapper.Apply(store, new RobotModuleStatus { SmallShooter = 0 });
        Assert.True(store.State.Modules["shooter"]);

        // DartSelectTargetStatusSync preserves 3-state GateState (0=Closed, 1=Opening, 2=Opened).
        Rm2027DownlinkMapper.Apply(store, new DartSelectTargetStatusSync { TargetId = 2, Open = 1 });
        Assert.Equal(1, store.State.Dart.GateState);
        Assert.True(store.State.Dart.IsOpen);
        Rm2027DownlinkMapper.Apply(store, new DartSelectTargetStatusSync { TargetId = 2, Open = 2 });
        Assert.Equal(2, store.State.Dart.GateState);
        Assert.True(store.State.Dart.IsOpen);

        // Invalid or reserved (2 / 102) RobotStaticStatus.RobotId does not overwrite active robot.
        Rm2027DownlinkMapper.Apply(store, new RobotStaticStatus { RobotId = 200, RobotType = 1 });
        Rm2027DownlinkMapper.Apply(store, new RobotStaticStatus { RobotId = 2, RobotType = 2 });
        Rm2027DownlinkMapper.Apply(store, new RobotStaticStatus { RobotId = 102, RobotType = 2 });
        Assert.Equal(3, store.State.ActiveRobotId);
        Assert.Equal(TeamSide.Red, store.State.ActiveTeam);

        // MapClickInfo with NaN coordinates is ignored.
        var markerEvents = 0;
        using var sub = store.Bus.Subscribe<RmClient.Core.Events.Tactical.RemoteMapMarkerReceivedEvent>(_ => markerEvents++);
        Rm2027DownlinkMapper.Apply(store, new MapClickInfo { MapX = float.NaN, MapY = 5f, Mode = 4, Ascii = 'F' });
        Assert.Equal(0, markerEvents);

        // Non-infantry/non-heavy RobotStaticStatus must not overwrite Infantry PerformanceSelection (§2.2.24).
        Rm2027DownlinkMapper.Apply(store, new RobotStaticStatus
        {
            RobotId = 6,
            ConnectionState = 1,
            AliveState = 1,
            PerformanceSystemShooter = 0,
            PerformanceSystemChassis = 0,
        });
        Assert.Equal(2, store.State.PerformanceSelection.Shooter);
        Assert.Equal(1, store.State.PerformanceSelection.Chassis);

        // Non-infantry/non-heavy RobotPerformanceSelectionSync still updates SentryControl while ignoring Shooter/Chassis.
        Rm2027DownlinkMapper.Apply(store, new RobotPerformanceSelectionSync
        {
            Shooter = 1,
            Chassis = 2,
            SentryControl = 1,
        });
        Assert.Equal(2, store.State.PerformanceSelection.Shooter);
        Assert.Equal(1, store.State.PerformanceSelection.Chassis);
        Assert.Equal(1, store.State.PerformanceSelection.SentryControl);

        // RobotPosition with NaN X still preserves valid Yaw.
        Rm2027DownlinkMapper.Apply(store, new RobotPosition { RobotId = 6, X = float.NaN, Yaw = 123.5f });
        Assert.Equal(123.5f, store.State.Red.FindRobot(6)!.YawDegrees, 2);
    }

    [Fact]
    public void StaticStatusMapsMetadataReviveInvincibilityAndBlocksLaggingGlobalHpWhenDead()
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 1));
        Rm2027DownlinkMapper.Apply(store, new RobotStaticStatus
        {
            RobotId = 1,
            ConnectionState = 1,
            FieldState = 1,
            RobotType = 1,
            AliveState = 2,
            Level = 5,
            MaxHealth = 450,
        });

        var heavy = store.State.GetActiveRobot()!;
        Assert.Equal(1, heavy.FieldState);
        Assert.Equal(1, heavy.RobotType);
        Assert.Equal(5, heavy.Level);
        Assert.True(heavy.IsDead);
        Assert.False(heavy.IsInvincible);

        // Lagging GlobalUnitStatus with non-zero HP must NOT overwrite active robot dead state (AliveState == 2).
        var global = new GlobalUnitStatus();
        global.RobotHealth.AddRange(new uint[] { 320, 200, 180, 350, 300, 150, 160, 380 });
        Rm2027DownlinkMapper.Apply(store, global);
        Assert.Equal(0, heavy.Health);
        Assert.True(heavy.IsDead);

        // Reviving from AliveState 2 -> 1 triggers invincibility on active robot.
        Rm2027DownlinkMapper.Apply(store, new RobotStaticStatus { RobotId = 1, AliveState = 1 });
        Assert.True(heavy.IsInvincible);
        Assert.Equal(1, heavy.AliveState);
    }

    [Fact]
    public void ModuleStatusMapsFourStateUwbShooterAndChineseLogs()
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        Rm2027DownlinkMapper.Apply(store, new RobotModuleStatus
        {
            PowerManager = 1,
            SmallShooter = 3,
            BigShooter = 0,
            Uwb = 3,
            MainController = 1,
        });

        Assert.Equal(ModuleConnectionState.Online, store.State.ModuleStates["power_manager"]);
        Assert.Equal(ModuleConnectionState.NonstandardOnline, store.State.ModuleStates["small_shooter"]);
        Assert.Equal(ModuleConnectionState.NotApplicable, store.State.ModuleStates["big_shooter"]);
        Assert.Equal(ModuleConnectionState.NonstandardOnline, store.State.ModuleStates["uwb"]);
        Assert.True(store.State.Modules["uwb"]);
        Assert.True(store.State.Modules["small_shooter"]);

        Rm2027DownlinkMapper.Apply(store, new RobotModuleStatus { Uwb = 2, BigShooter = 2 });
        Assert.Equal(ModuleConnectionState.Fault, store.State.ModuleStates["uwb"]);
        Assert.False(store.State.Modules["uwb"]);
        Assert.True(store.State.BigShooterFault);

        // Chinese labels for penalty, kill event, sentry result, and Event 12 outpost spin stopped.
        Rm2027DownlinkMapper.Apply(store, new PenaltyInfo { PenaltyType = 3, PenaltyEffectSec = 0, TotalPenaltyNum = 1 });
        Assert.Contains("红牌罚下", store.State.Events[^1]);
        Assert.Equal(3, store.State.GetActiveRobot()!.PenaltyType);

        Rm2027DownlinkMapper.Apply(store, new SentryCtrlResult { CommandId = 5, ResultCode = 0 });
        Assert.Contains("指令执行成功", store.State.Events[^1]);

        Rm2027DownlinkMapper.Apply(store, new Event { EventId = 1, Param = "3,104" });
        Assert.Contains("红方 3号 步兵 击杀 蓝方 4号 步兵", store.State.Events[^1]);

        Rm2027DownlinkMapper.Apply(store, new Event { EventId = 12, Param = "" });
        Assert.True(store.State.Blue.OutpostSpinStopped);
        Assert.False(store.State.Red.OutpostSpinStopped);
    }

    [Fact]
    public void RadarPreservesHighlightStateAndNeverOverwritesActiveOrAuthoritativeAllyPosition()
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        RadarPositionsUpdatedEvent? radarEvent = null;
        using var sub = store.Bus.Subscribe<RadarPositionsUpdatedEvent>(e => radarEvent = e);

        // Give active robot (Red 3) and ally Heavy (Red 1) authoritative RobotPosition samples; leave Red 4 without one.
        Rm2027DownlinkMapper.Apply(store, new RobotPosition { RobotId = 3, X = 14f, Y = 7.5f });
        Rm2027DownlinkMapper.Apply(store, new RobotPosition { RobotId = 1, X = 7f, Y = 3.75f });
        var activePos = store.State.Red.FindRobot(3)!.MapPosition;
        var ally1Pos = store.State.Red.FindRobot(1)!.MapPosition;

        var radar = new RadarInfoToClient();
        for (uint i = 0; i < 8; i++)
        {
            radar.RadarSingleRobotInfo.Add(new RadarInfoToClient.Types.RadarSingleRobotInfo
            {
                TargetPosX = 2100u,
                TargetPosY = 1125u,
                IsHighLight = i == 0 ? 2u : 1u,
            });
        }
        Rm2027DownlinkMapper.Apply(store, radar);

        Assert.NotNull(radarEvent);
        Assert.Equal(2, radarEvent!.Targets[0].HighlightState);
        Assert.True(radarEvent.Targets[0].IsHighlighted);
        // Enemy (Blue 1) is updated.
        Assert.Equal(0.75f, store.State.Blue.FindRobot(1)!.MapPosition.X, 3);
        // Active robot (Red 3) and ally with authoritative RobotPosition (Red 1) are NOT overwritten.
        Assert.Equal(activePos, store.State.Red.FindRobot(3)!.MapPosition);
        Assert.Equal(ally1Pos, store.State.Red.FindRobot(1)!.MapPosition);
        // Non-active ally without RobotPosition (Red 4) gets radar fallback.
        Assert.Equal(0.75f, store.State.Red.FindRobot(4)!.MapPosition.X, 3);

        // Once Red 4 receives authoritative RobotPosition, radar stops overwriting it.
        Rm2027DownlinkMapper.Apply(store, new RobotPosition { RobotId = 4, X = 2.8f, Y = 1.5f });
        var ally4Auth = store.State.Red.FindRobot(4)!.MapPosition;
        Rm2027DownlinkMapper.Apply(store, radar);
        Assert.Equal(ally4Auth, store.State.Red.FindRobot(4)!.MapPosition);
    }

    [Fact]
    public void HeavyRobot1SyncsShooterProfileButIgnoresChassisOnDownlink()
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 1));
        Rm2027DownlinkMapper.Apply(store, new RobotPerformanceSelectionSync
        {
            Shooter = 2u,
            Chassis = 1u,
            SentryControl = 1u,
        });
        Assert.Equal(2, store.State.PerformanceSelection.Shooter);
        Assert.Equal(0, store.State.PerformanceSelection.Chassis);
        Assert.Equal(1, store.State.PerformanceSelection.SentryControl);

        Rm2027DownlinkMapper.Apply(store, new RobotStaticStatus
        {
            RobotId = 1u,
            PerformanceSystemShooter = 1u,
            PerformanceSystemChassis = 2u,
        });
        Assert.Equal(1, store.State.PerformanceSelection.Shooter);
        Assert.Equal(0, store.State.PerformanceSelection.Chassis);
    }
}
