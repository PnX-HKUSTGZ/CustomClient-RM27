using System.Linq;
using RmClient.Core.Commands;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Events.Tactical;
using RmClient.Core.State;
using Xunit;

namespace RmClient.Core.Tests;

public sealed class TerminalStoreTests
{
    [Fact]
    public void InitialStateMatchesDemoBaselineAndDoesNotShareInstances()
    {
        var store = new TerminalStore();
        var state = store.State;

        Assert.Equal(116, state.RemainingSeconds);
        Assert.Equal(1, state.RoundIndex);
        Assert.Equal(650, state.Credits);
        Assert.Equal(TeamSide.Red, state.ActiveTeam);
        Assert.Equal(3, state.ActiveRobotId);
        Assert.Equal("未连接", state.ConnectionLabel);
        Assert.Equal(5000, state.Red.BaseHealth);
        Assert.Equal(5000, state.Blue.BaseHealth);
        Assert.Same(state.Red, state.GetTeam("red"));
        Assert.Same(state.Blue, state.GetTeam("blue"));
        Assert.Null(state.GetTeam("invalid"));
        Assert.Equal(225, state.GetActiveRobot()!.Health);
        Assert.Single(state.Events);

        foreach (var team in new[] { state.Red, state.Blue })
        {
            Assert.Equal(5, team.Robots.Count);
            Assert.Equal(DemoScenario.RobotIds, team.Robots.Select(r => r.Id).ToArray());
            Assert.Null(team.FindRobot(2));
            Assert.Equal("重装", team.FindRobot(1)!.Title);
            Assert.Equal("空中系统", team.FindRobot(6)!.Title);
            foreach (var robot in team.Robots)
            {
                Assert.Equal(150, robot.Ammo);
                Assert.Equal(29.5f, robot.MuzzleSpeed, 3);
                Assert.InRange(robot.Health, 1, robot.MaxHealth);
                Assert.True(robot.Online);
                Assert.True(robot.MapPosition.IsInBounds);
            }
        }

        var other = new TerminalStore();
        state.Red.Robots[0].Ammo = 0;
        state.Modules["chassis"] = false;
        Assert.Equal(150, other.State.Red.Robots[0].Ammo);
        Assert.True(other.State.Modules["chassis"]);
    }

    [Fact]
    public void SelectionEventsAndBoundedSystemLogWorkCorrectly()
    {
        var store = new TerminalStore();
        var selectionEvents = 0;
        var logEvents = 0;
        var resetEvents = 0;

        using var s1 = store.Bus.Subscribe<ActiveRobotChangedEvent>(_ => selectionEvents++);
        using var s2 = store.Bus.Subscribe<SystemEventAppendedEvent>(_ => logEvents++);
        using var s3 = store.Bus.Subscribe<DemoStateResetEvent>(_ => resetEvents++);

        Assert.True(store.SelectRobot(7, TeamSide.Blue));
        Assert.Equal(TeamSide.Blue, store.State.ActiveTeam);
        Assert.Equal(7, store.State.GetActiveRobot()!.Id);
        Assert.Equal(1, selectionEvents);

        // Invalid selections are inert.
        Assert.False(store.SelectRobot(5, TeamSide.Blue));
        Assert.False(store.SelectRobot(3, "invalid"));
        Assert.Equal(7, store.State.ActiveRobotId);
        Assert.Equal(1, selectionEvents);

        // Same selection does not re-emit.
        Assert.True(store.SelectRobot(7, TeamSide.Blue));
        Assert.Equal(1, selectionEvents);

        // Default team is red.
        Assert.True(store.SelectRobot(4));
        Assert.Equal(TeamSide.Red, store.State.ActiveTeam);
        Assert.Equal(4, store.State.ActiveRobotId);
        Assert.Equal(2, selectionEvents);

        // Whitespace log entries are ignored.
        store.AppendSystemEvent("   ");
        Assert.Equal(0, logEvents);

        for (var i = 0; i < TerminalStore.MaxEvents + 10; i++)
        {
            store.AppendSystemEvent($"event-{i}");
        }
        Assert.Equal(TerminalStore.MaxEvents, store.State.Events.Count);
        Assert.Equal("event-10", store.State.Events[0]);
        Assert.Equal("event-59", store.State.Events[^1]);

        var previousState = store.State;
        store.UpdateCredits(1);
        store.ResetDemo();
        Assert.NotSame(previousState, store.State);
        Assert.Equal(650, store.State.Credits);
        Assert.Equal(3, store.State.ActiveRobotId);
        Assert.Equal(TeamSide.Red, store.State.ActiveTeam);
        Assert.Equal(116, store.State.RemainingSeconds);
        Assert.Single(store.State.Events);
        Assert.Equal(1, resetEvents);
    }

    [Fact]
    public void VideoStatusPublishesVideoAndModuleEventsIndependently()
    {
        var store = new TerminalStore();
        VideoStatusUpdatedEvent? lastVideo = null;
        ModuleStatusUpdatedEvent? lastModule = null;

        using var s1 = store.Bus.Subscribe<VideoStatusUpdatedEvent>(e => lastVideo = e);
        using var s2 = store.Bus.Subscribe<ModuleStatusUpdatedEvent>(e => lastModule = e);

        store.SetVideoStatus("图传 · 1920×1080 · 60 fps", true);

        Assert.NotNull(lastVideo);
        Assert.True(lastVideo!.Live);
        Assert.NotNull(lastModule);
        Assert.Equal("video", lastModule!.ModuleKey);
        Assert.True(lastModule.Online);
    }

    [Fact]
    public void SetConnectionStatusDeduplicatesUnchangedValues()
    {
        var store = new TerminalStore();
        var count = 0;
        using var sub = store.Bus.Subscribe<ConnectionStatusChangedEvent>(_ => count++);

        // Same as initial defaults (disconnected) -> no event.
        store.SetConnectionStatus("未连接", false);
        Assert.Equal(0, count);

        store.SetConnectionStatus("MQTT 已连接", true);
        store.SetConnectionStatus("MQTT 已连接", true);
        Assert.Equal(1, count);
        Assert.True(store.State.IsConnected);

        store.SetConnectionStatus("MQTT 重连中", false);
        Assert.Equal(2, count);
        Assert.False(store.State.IsConnected);
    }

    [Fact]
    public void UpdateRobotHeatAndPowerDeduplicatesWithinTolerance()
    {
        var store = new TerminalStore();
        var count = 0;
        using var sub = store.Bus.Subscribe<RobotHeatPowerUpdatedEvent>(_ => count++);

        store.UpdateRobotHeatAndPower(TeamSide.Red, 3, 50.0f, 60.0f);
        store.UpdateRobotHeatAndPower(TeamSide.Red, 3, 50.00005f, 60.00005f);
        Assert.Equal(1, count);

        store.UpdateRobotHeatAndPower(TeamSide.Red, 3, 50.5f, 60.0f);
        Assert.Equal(2, count);
    }

    [Fact]
    public void CustomInitialStateFactoryDecouplesStoreFromDemoScenario()
    {
        var store = new TerminalStore(initialStateFactory: () => new MatchState
        {
            RemainingSeconds = 300,
            Credits = 0,
            ConnectionLabel = "等待连接",
        });

        Assert.Equal(300, store.State.RemainingSeconds);
        Assert.Equal(0, store.State.Credits);
        Assert.Equal("等待连接", store.State.ConnectionLabel);
        Assert.Empty(store.State.Red.Robots);
    }

    [Fact]
    public void LiveScenarioAndLoadSnapshotInitializeOfflineBaselineAndEmitReset()
    {
        var store = new TerminalStore();
        var resetCount = 0;
        var staleCount = 0;
        using var s1 = store.Bus.Subscribe<DemoStateResetEvent>(_ => resetCount++);
        using var s2 = store.Bus.Subscribe<TelemetryTopicStalenessChangedEvent>(_ => staleCount++);

        var live = LiveScenario.CreateInitialState(TeamSide.Blue, 7);
        store.LoadSnapshot(live);

        Assert.Equal(1, resetCount);
        Assert.Equal(TeamSide.Blue, store.State.ActiveTeam);
        Assert.Equal(7, store.State.ActiveRobotId);
        Assert.Equal(0, store.State.Credits);
        Assert.Equal(0, store.State.RemainingSeconds);
        Assert.All(store.State.Red.Robots, r => Assert.False(r.Online));
        Assert.All(store.State.Blue.Robots, r => Assert.Equal(0, r.Health));

        store.SetTopicStaleness("GameStatus", true);
        store.SetTopicStaleness("GameStatus", true);
        store.SetTopicStaleness("GameStatus", false);
        Assert.Equal(2, staleCount);
        Assert.True(store.State.IsLiveMode);
    }

    [Fact]
    public void HeatPowerUnclampedCombatStatsYawAndExperienceEmitEvents()
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        TeamCombatStatsUpdatedEvent? combatEvent = null;
        RobotYawUpdatedEvent? yawEvent = null;
        RobotExperienceUpdatedEvent? expEvent = null;
        var yawCount = 0;

        using var s1 = store.Bus.Subscribe<TeamCombatStatsUpdatedEvent>(e => combatEvent = e);
        using var s2 = store.Bus.Subscribe<RobotYawUpdatedEvent>(e =>
        {
            yawEvent = e;
            yawCount++;
        });
        using var s3 = store.Bus.Subscribe<RobotExperienceUpdatedEvent>(e => expEvent = e);

        // LiveScenario starts with HeatLimit=0; incoming real heat must not be clamped to 0, and overheat above limit is preserved.
        store.UpdateRobotHeatAndPower(TeamSide.Red, 3, 285f, 90f);
        Assert.Equal(285f, store.State.GetActiveRobot()!.Heat);
        Assert.Equal(90f, store.State.GetActiveRobot()!.Power);

        // Non-finite inputs are ignored.
        store.UpdateRobotHeatAndPower(TeamSide.Red, 3, float.NaN, 10f);
        Assert.Equal(285f, store.State.GetActiveRobot()!.Heat);

        store.UpdateTeamCombatStats(TeamSide.Red, 1, 2, 1, 1200, 40);
        Assert.NotNull(combatEvent);
        Assert.Equal(1200, combatEvent!.TotalDamage);
        Assert.Equal(40, combatEvent.TotalControlPoints);

        store.UpdateRobotYaw(TeamSide.Red, 3, 45.5f);
        store.UpdateRobotYaw(TeamSide.Red, 3, 45.50001f);
        Assert.Equal(1, yawCount);
        Assert.NotNull(yawEvent);
        Assert.Equal(45.5f, yawEvent!.YawDegrees);

        store.UpdateRobotExperience(TeamSide.Red, 3, 120, 300, 42);
        Assert.NotNull(expEvent);
        Assert.Equal(120, store.State.GetActiveRobot()!.CurrentExperience);
        Assert.Equal(300, store.State.GetActiveRobot()!.ExperienceForUpgrade);
        Assert.Equal(120f / 420f, store.State.GetActiveRobot()!.ExpRatio, 4);
        Assert.Equal(42, store.State.GetActiveRobot()!.TotalProjectilesFired);
    }

    [Fact]
    public void UpdateVehicleCustomStateDeduplicatesAndPublishesEvents()
    {
        var store = new TerminalStore();
        var count = 0;
        VehicleCustomStateUpdatedEvent? last = null;
        using var sub = store.Bus.Subscribe<VehicleCustomStateUpdatedEvent>(e =>
        {
            count++;
            last = e;
        });

        Assert.False(store.State.VehicleCustom.HasData);
        store.UpdateVehicleCustomState(VehicleCustomState.Empty);
        Assert.Equal(0, count);

        var common = new CommonVehicleExtension(23000, 85, 2, 450, -300, 1u);
        var next = new VehicleCustomState(
            HasData: true,
            SchemaId: 0x03,
            LastSequence: 12,
            ReceivedFrames: 1,
            DroppedFrames: 0,
            LastUpdatedUnixSeconds: 5.0,
            Common: common,
            Heavy: null,
            Infantry: new InfantryCustomTelemetry(300, 90, 20, 45),
            Sentry: null,
            Dart: null);

        store.UpdateVehicleCustomState(next);
        Assert.Equal(1, count);
        Assert.NotNull(last);
        Assert.Equal(next, store.State.VehicleCustom);

        // Value-equal state is deduplicated.
        var duplicate = next with { };
        store.UpdateVehicleCustomState(duplicate);
        Assert.Equal(1, count);
    }

    [Fact]
    public void RespawnInvincibilityTrackerTracksWindowAndPrunesExpiredIds()
    {
        var tracker = new RespawnInvincibilityTracker(windowSeconds: 5.0);
        tracker.TrackRespawn(1, 100.0);
        tracker.TrackRespawn(11, 102.0);
        tracker.TrackRespawn(0, 100.0);

        var activeAt103 = tracker.ComputeActiveMaskAndPrune(103.0);
        Assert.Equal(
            (ushort)(TeamCoordinationState.RobotIdToMaskBit(1) | TeamCoordinationState.RobotIdToMaskBit(11)),
            activeAt103);

        var activeAt105 = tracker.ComputeActiveMaskAndPrune(105.0);
        Assert.Equal(TeamCoordinationState.RobotIdToMaskBit(11), activeAt105);

        tracker.Clear();
        Assert.Equal((ushort)0, tracker.ComputeActiveMaskAndPrune(106.0));
    }

    [Fact]
    public void ApplyTacticalMacroFocusTargetEmitsSingleEventAndRespectsSpinFlag()
    {
        var now = 200.0;
        var store = new TerminalStore(clockSeconds: () => now);
        var commands = new TerminalCommands(store);
        var coordEvents = 0;
        using var sub = store.Bus.Subscribe<TeamCoordinationUpdatedEvent>(_ => coordEvents++);

        var result = commands.SendTacticalMacro(
            TacticalMacroKind.FocusTarget,
            new NormalizedPoint(0.4f, 0.6f),
            enemyId: 4,
            isHighSpeedSpin: true);

        Assert.True(result);
        Assert.Equal(1, coordEvents);
        Assert.NotNull(store.State.TeamCoordination.ActiveFocus);
        Assert.Equal(4, store.State.TeamCoordination.ActiveFocus!.EnemyId);
        Assert.True(store.State.TeamCoordination.ActiveFocus.IsHighSpeedSpin);

        store.ApplyTacticalMacro(new TacticalMacroSignal(
            TacticalMacroKind.FocusTarget,
            SenderRobotId: 3,
            EnemyId: 5,
            Position: new NormalizedPoint(0.5f, 0.5f),
            LogicalClock: store.State.TeamCoordination.LogicalClock + 1,
            ExpiresAtUnixSeconds: now + 10.0,
            Note: "Focus #5",
            IsHighSpeedSpin: true), now);

        Assert.Equal(2, coordEvents);
        Assert.Equal(5, store.State.TeamCoordination.ActiveFocus!.EnemyId);
        Assert.True(store.State.TeamCoordination.ActiveFocus.IsHighSpeedSpin);
    }

    [Fact]
    public void Official176StateSlicesUpdatePersistDeduplicateAndEmitEvents()
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        var buffEvents = 0;
        var mechEvents = 0;
        var penaltyEvents = 0;
        var techEvents = 0;
        var perfEvents = 0;
        var runeEvents = 0;
        var sentryEvents = 0;
        var sentryResultEvents = 0;
        var pathEvents = 0;
        var dartEvents = 0;
        var floatingEvents = 0;

        using var s1 = store.Bus.Subscribe<RobotBuffUpdatedEvent>(_ => buffEvents++);
        using var s2 = store.Bus.Subscribe<SpecialMechanismUpdatedEvent>(_ => mechEvents++);
        using var s3 = store.Bus.Subscribe<PenaltyReceivedEvent>(_ => penaltyEvents++);
        using var s4 = store.Bus.Subscribe<TechCoreMotionUpdatedEvent>(_ => techEvents++);
        using var s5 = store.Bus.Subscribe<PerformanceSelectionUpdatedEvent>(_ => perfEvents++);
        using var s6 = store.Bus.Subscribe<RuneStatusUpdatedEvent>(_ => runeEvents++);
        using var s7 = store.Bus.Subscribe<SentryStatusUpdatedEvent>(_ => sentryEvents++);
        using var s8 = store.Bus.Subscribe<SentryControlResultEvent>(_ => sentryResultEvents++);
        using var s9 = store.Bus.Subscribe<RobotPathPlanReceivedEvent>(_ => pathEvents++);
        using var s10 = store.Bus.Subscribe<DartStatusUpdatedEvent>(_ => dartEvents++);
        using var s11 = store.Bus.Subscribe<FloatingEventReceivedEvent>(_ => floatingEvents++);

        store.UpdateRobotBuff(TeamSide.Red, 3, 2, 1, 30, 15);
        Assert.Single(store.State.GetActiveRobot()!.Buffs);
        store.UpdateRobotBuff(TeamSide.Red, 3, 2, 1, 30, 0);
        Assert.Empty(store.State.GetActiveRobot()!.Buffs);
        Assert.Equal(2, buffEvents);

        store.UpdateSpecialMechanisms(new[] { 1 }, new[] { 20 });
        store.UpdateSpecialMechanisms(new[] { 1 }, new[] { 20 });
        Assert.Equal(1, mechEvents);
        Assert.Single(store.State.SpecialMechanisms);

        store.UpdatePenalty(1, 5, 1);
        store.UpdatePenalty(1, 5, 1);
        Assert.Equal(1, penaltyEvents);
        Assert.True(store.State.HasPenalty);
        Assert.True(store.State.GetActiveRobot()!.IsPenalized);

        store.UpdateTechCoreMotion(4, 2, 1, 1, 0, 0, 45, 5);
        store.UpdateTechCoreMotion(4, 2, 1, 1, 0, 0, 45, 5);
        Assert.Equal(1, techEvents);
        Assert.Equal(4, store.State.TechCoreMotion.MaxDifficultyLevel);

        store.UpdatePerformanceSelection(2, 1, 1);
        store.UpdatePerformanceSelection(2, 1, 1);
        Assert.Equal(1, perfEvents);
        Assert.Equal(2, store.State.PerformanceSelection.Shooter);

        store.UpdateRuneStatus(2, 3, 8.5f);
        store.UpdateRuneStatus(2, 3, 8.5f);
        Assert.Equal(1, runeEvents);
        Assert.Equal(2, store.State.Rune.RuneStatus);
        Assert.False(store.State.Modules.ContainsKey("rune"));
        Assert.False(store.State.ModuleStates.ContainsKey("rune"));

        store.UpdateSentryStatus(1, false, true);
        store.UpdateSentryStatus(1, false, true);
        store.UpdateSentryControlResult(8, 0);
        Assert.Equal(1, sentryEvents);
        Assert.Equal(1, sentryResultEvents);
        Assert.Equal(1, store.State.Sentry.PostureId);
        Assert.Equal(8, store.State.Sentry.LastCommandId);

        store.UpdateRobotPathPlan(1, 100, 50, new[] { 10 }, new[] { -5 }, 7);
        Assert.Equal(1, pathEvents);
        Assert.Equal(7, store.State.SentryPathPlan.SenderId);

        store.UpdateDartStatus(2, true);
        store.UpdateDartStatus(2, true);
        Assert.Equal(1, dartEvents);
        Assert.True(store.State.Dart.IsOpen);

        store.PushFloatingEvent(1, "击杀事件", FloatingEventTone.Positive);
        Assert.Equal(1, floatingEvents);
        Assert.Single(store.State.FloatingEvents);

        store.UpdateRobotInvincibility(TeamSide.Red, 3, true, 1);
        Assert.True(store.State.GetActiveRobot()!.IsInvincible);
    }

    [Fact]
    public void UpdateEnemyCreditsPublishesDeduplicatedEventsAndClearsCorrectly()
    {
        var store = new TerminalStore();
        var events = 0;
        EnemyCreditsUpdatedEvent? last = null;
        using var sub = store.Bus.Subscribe<EnemyCreditsUpdatedEvent>(e =>
        {
            events++;
            last = e;
        });

        Assert.Null(store.State.EnemyCredits);

        store.UpdateEnemyCredits(420, "雷达");
        store.UpdateEnemyCredits(420, "雷达");
        Assert.Equal(1, events);
        Assert.Equal(420, store.State.EnemyCredits);
        Assert.Equal("雷达", store.State.EnemyCreditsSource);
        Assert.NotNull(last);
        Assert.Equal(420, last!.EnemyCredits);
        Assert.Equal("雷达", last.Source);

        store.UpdateEnemyCredits(null);
        Assert.Equal(2, events);
        Assert.Null(store.State.EnemyCredits);
        Assert.Equal(string.Empty, store.State.EnemyCreditsSource);
    }

    [Fact]
    public void InitialLiveEnemyHealthDoesNotTriggerInvincibilityAndNonFiniteUpdatesAreIgnored()
    {
        var now = 500.0;
        var store = new TerminalStore(
            initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3),
            clockSeconds: () => now);

        // Initial connection brings offline enemy from 0 -> 300 HP: must NOT mark as respawn-invincible.
        store.UpdateRobotHealth(TeamSide.Blue, 3, 300, online: true);
        Assert.Equal(0, store.State.TeamCoordination.EnemyInvincibleMask);

        // Once online, enemy dying (300 -> 0) and respawning (0 -> 300) DOES trigger 5s invincibility.
        store.UpdateRobotHealth(TeamSide.Blue, 3, 0, online: true);
        store.UpdateRobotHealth(TeamSide.Blue, 3, 300, online: true);
        Assert.NotEqual(0, store.State.TeamCoordination.EnemyInvincibleMask);

        // Non-finite floats in energy/limits/rune/ammo are ignored cleanly.
        store.UpdateRobotEnergy(TeamSide.Red, 3, float.NaN, 50f);
        Assert.Equal(0f, store.State.GetActiveRobot()!.ChassisEnergy);
        store.UpdateRuneStatus(1, 2, float.NaN);
        Assert.Equal(0f, store.State.Rune.AverageRings);
    }

    [Fact]
    public void VideoErrorClearRuneOrderingTeamSwitchAndNanInvincibilityWork()
    {
        var store = new TerminalStore(
            initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3),
            clockSeconds: () => 500.0);

        var videoEvents = new System.Collections.Generic.List<RmClient.Core.Events.Runtime.VideoStatusUpdatedEvent>();
        using var s1 = store.Bus.Subscribe<RmClient.Core.Events.Runtime.VideoStatusUpdatedEvent>(videoEvents.Add);
        store.SetVideoStatus("UDP 3334", false, "bind failed");
        store.SetVideoStatus("UDP 3334", false, string.Empty);
        Assert.Equal(2, videoEvents.Count);
        Assert.Equal(string.Empty, videoEvents[1].Error);

        int observedRuneStatus = -1;
        using var s2 = store.Bus.Subscribe<RmClient.Core.Events.Match.RuneStatusUpdatedEvent>(e =>
        {
            observedRuneStatus = store.State.Rune.RuneStatus;
        });
        store.UpdateRuneStatus(2, 3, 8.5f);
        Assert.Equal(2, observedRuneStatus);
        Assert.False(store.State.Modules.ContainsKey("rune"));

        store.UpdateRobotHealth(TeamSide.Blue, 3, 200, online: true);
        store.UpdateRobotHealth(TeamSide.Blue, 3, 0, online: true);
        store.UpdateRobotHealth(TeamSide.Blue, 3, 200, online: true);
        Assert.NotEqual(0, store.State.TeamCoordination.EnemyInvincibleMask);
        Assert.True(store.SelectRobot(3, TeamSide.Blue));
        Assert.Equal(0, store.State.TeamCoordination.EnemyInvincibleMask);

        var tracker = new RespawnInvincibilityTracker();
        tracker.TrackRespawn(3, double.NaN);
        Assert.Equal(0, tracker.ComputeActiveMaskAndPrune(500.0));
    }

    [Fact]
    public void UpdateGameStatusRuneAndVehicleProfilesWorkCorrectly()
    {
        var store = new TerminalStore(
            initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 5),
            clockSeconds: () => 100.0);
        Assert.Equal(5, store.State.ActiveRobotId);

        var stageEvents = 0;
        var clockEvents = 0;
        using var s1 = store.Bus.Subscribe<RmClient.Core.Events.Match.MatchStageUpdatedEvent>(_ => stageEvents++);
        using var s2 = store.Bus.Subscribe<RmClient.Core.Events.Match.MatchClockUpdatedEvent>(_ => clockEvents++);
        store.UpdateGameStatus(2, 3, 4, 240, 10, false, 0, 0);
        Assert.Equal(1, stageEvents);
        Assert.Equal(1, clockEvents);

        store.UpdateRuneStatus(1, 0, 0f);
        Assert.Equal(1, store.State.Rune.RuneStatus);
        Assert.False(store.State.Modules.ContainsKey("rune"));
        store.UpdateRuneStatus(3, 5, 9.0f);
        Assert.Equal(3, store.State.Rune.RuneStatus);
        Assert.False(store.State.Modules.ContainsKey("rune"));

        Assert.Equal(RmClient.Core.Profiles.VehicleKind.Infantry, RmClient.Core.Profiles.VehicleProfileRegistry.ResolveVehicleKind(5));
        Assert.Equal(RmClient.Core.Profiles.VehicleKind.Heavy, RmClient.Core.Profiles.VehicleProfileRegistry.ResolveVehicleKind(1));
        Assert.Equal(RmClient.Core.Profiles.VehicleKind.Unknown, RmClient.Core.Profiles.VehicleProfileRegistry.ResolveVehicleKind(2));
        Assert.False(LiveScenario.IsSupportedLiveRobotId(2));
        Assert.Equal(3, LiveScenario.CreateInitialState(TeamSide.Red, 2).ActiveRobotId);
        var heavyProfile = RmClient.Core.Profiles.VehicleProfileRegistry.GetDefaultProfile(1);
        Assert.Equal(RmClient.Core.Profiles.VehicleProfileRegistry.WidgetSuperCapCompass, heavyProfile.UpperLeftWidgetId);
        Assert.Equal(RmClient.Core.Profiles.VehicleProfileRegistry.WidgetHeavyLob, heavyProfile.UpperRightWidgetId);
        var overridden = RmClient.Core.Profiles.VehicleProfileRegistry.ResolveProfile(
            1,
            new System.Collections.Generic.Dictionary<string, string> { ["1.upper_left"] = "none" });
        Assert.Null(overridden.UpperLeftWidgetId);
    }

    [Fact]
    public void SelectRobotInLiveModeDoesNotDuplicateExistingRobotOnOtherTeam()
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        store.State.Red.Robots.Add(LiveScenario.CreateOfflineRobot(5));

        Assert.True(store.SelectRobot(5, TeamSide.Blue));
        Assert.Equal(1, store.State.Red.Robots.Count(r => r.Id == 5));
        Assert.Equal(1, store.State.Blue.Robots.Count(r => r.Id == 5));
    }

    [Fact]
    public void Rm2027HasExperienceSignedMechanismTeamSwitchInvincibilityAndBlueSlotOverrideWork()
    {
        var now = 100.0;
        var store = new TerminalStore(clockSeconds: () => now);

        // RM2027: only Infantry (3/4/5) have experience.
        Assert.False(store.State.Red.FindRobot(1)!.HasExperience);
        Assert.True(store.State.Red.FindRobot(3)!.HasExperience);
        Assert.True(store.State.Red.FindRobot(4)!.HasExperience);
        Assert.False(store.State.Red.FindRobot(6)!.HasExperience);
        Assert.False(store.State.Red.FindRobot(7)!.HasExperience);

        // Signed mechanism_time_sec (<0 enemy progress) must be preserved without Math.Abs.
        store.UpdateSpecialMechanisms(new[] { 1 }, new[] { -15 });
        Assert.Equal(-15, store.State.SpecialMechanisms[0].TimeSeconds);

        // RefreshEnemyInvincibleMask updates TeamCoordination before firing RobotInvincibilityUpdatedEvent.
        store.UpdateRobotHealth(TeamSide.Blue, 3, 0, 225, online: true);
        store.UpdateRobotHealth(TeamSide.Blue, 3, 225, 225, online: true);
        ushort? maskDuringEvent = null;
        using (store.Bus.Subscribe<RobotInvincibilityUpdatedEvent>(_ =>
            maskDuringEvent = store.State.TeamCoordination.EnemyInvincibleMask))
        {
            now = 110.0;
            store.RefreshEnemyInvincibleMask(now);
        }
        Assert.Equal((ushort)0, maskDuringEvent);

        // Cross-team SelectRobot clears invincibility on both teams.
        store.UpdateRobotInvincibility(TeamSide.Red, 3, true, 1);
        store.SelectRobot(3, TeamSide.Blue);
        Assert.False(store.State.Red.FindRobot(3)!.IsInvincible);
        Assert.Equal((ushort)0, store.State.TeamCoordination.EnemyInvincibleMask);

        // Blue protocol ID normalizes when looking up slot override keys.
        var profile = RmClient.Core.Profiles.VehicleProfileRegistry.ResolveProfile(
            101,
            new System.Collections.Generic.Dictionary<string, string> { ["1.upper_left"] = "none" });
        Assert.Null(profile.UpperLeftWidgetId);
    }

    [Fact]
    public void UpdateRobotBuffRetainsPermanentBuffsAndRemovesExpiredOrZeroLevelBuffs()
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        var events = new System.Collections.Generic.List<RobotBuffUpdatedEvent>();
        using var sub = store.Bus.Subscribe<RobotBuffUpdatedEvent>(events.Add);

        // Permanent buff (maxTimeSeconds == 0, leftTimeSeconds == 0, buffLevel != 0) is retained and emits event.
        store.UpdateRobotBuff(TeamSide.Red, 3, buffType: 1, buffLevel: 50, maxTimeSeconds: 0, leftTimeSeconds: 0);
        var buffs = store.State.GetActiveRobot()!.Buffs;
        Assert.Single(buffs);
        Assert.Equal(new RobotBuffEntry(1, 50, 0, 0), buffs[0]);
        Assert.Single(events);

        // Identical permanent buff update is deduplicated.
        store.UpdateRobotBuff(TeamSide.Red, 3, buffType: 1, buffLevel: 50, maxTimeSeconds: 0, leftTimeSeconds: 0);
        Assert.Single(events);

        // Timed buff coexists with permanent buff.
        store.UpdateRobotBuff(TeamSide.Red, 3, buffType: 2, buffLevel: 25, maxTimeSeconds: 30, leftTimeSeconds: 18);
        Assert.Equal(2, buffs.Count);
        Assert.Equal(2, events.Count);

        // Timed buff expires when maxTimeSeconds > 0 and leftTimeSeconds <= 0.
        store.UpdateRobotBuff(TeamSide.Red, 3, buffType: 2, buffLevel: 25, maxTimeSeconds: 30, leftTimeSeconds: 0);
        Assert.Single(buffs);
        Assert.Equal(1, buffs[0].BuffType);
        Assert.Equal(3, events.Count);

        // Expiring an already-absent timed buff does not re-emit.
        store.UpdateRobotBuff(TeamSide.Red, 3, buffType: 2, buffLevel: 25, maxTimeSeconds: 30, leftTimeSeconds: 0);
        Assert.Equal(3, events.Count);

        // Permanent buff is removed when buffLevel == 0.
        store.UpdateRobotBuff(TeamSide.Red, 3, buffType: 1, buffLevel: 0, maxTimeSeconds: 0, leftTimeSeconds: 0);
        Assert.Empty(buffs);
        Assert.Equal(4, events.Count);

        // Timed buff is also removed immediately when buffLevel == 0 even if leftTimeSeconds > 0.
        store.UpdateRobotBuff(TeamSide.Red, 3, buffType: 5, buffLevel: 10, maxTimeSeconds: 20, leftTimeSeconds: 12);
        Assert.Single(buffs);
        store.UpdateRobotBuff(TeamSide.Red, 3, buffType: 5, buffLevel: 0, maxTimeSeconds: 20, leftTimeSeconds: 10);
        Assert.Empty(buffs);
        Assert.Equal(6, events.Count);
    }

    [Fact]
    public void ModuleConnectionStateSyncsLegacyModulesShooterFaultsAndApplicability()
    {
        var live = LiveScenario.CreateInitialState(TeamSide.Red, 3);
        Assert.False(live.Modules.ContainsKey("gimbal"));
        Assert.False(live.ModuleStates.ContainsKey("gimbal"));

        var store = new TerminalStore(initialStateFactory: () => live);
        store.SetModuleState("uwb", ModuleConnectionState.NonstandardOnline);
        Assert.Equal(ModuleConnectionState.NonstandardOnline, store.State.ModuleStates["uwb"]);
        Assert.True(store.State.Modules["uwb"]);

        store.SetModuleState("uwb", ModuleConnectionState.Fault);
        Assert.Equal(ModuleConnectionState.Fault, store.State.ModuleStates["uwb"]);
        Assert.False(store.State.Modules["uwb"]);

        // Infantry (3): small_shooter applicable, big_shooter not applicable.
        store.UpdateShooterModules(smallShooterState: 3, bigShooterState: 0);
        Assert.Equal(ModuleConnectionState.NonstandardOnline, store.State.ModuleStates["small_shooter"]);
        Assert.Equal(ModuleConnectionState.NotApplicable, store.State.ModuleStates["big_shooter"]);
        Assert.Equal(ModuleConnectionState.NonstandardOnline, store.State.ModuleStates["shooter"]);
        Assert.True(store.State.Modules["shooter"]);
        Assert.False(store.State.SmallShooterFault);
        Assert.False(store.State.BigShooterFault);

        // Explicit fault (2) synchronizes MatchState.SmallShooterFault / BigShooterFault.
        store.UpdateShooterModules(smallShooterState: 2, bigShooterState: 0);
        Assert.True(store.State.SmallShooterFault);
        Assert.False(store.State.BigShooterFault);
        Assert.Equal(ModuleConnectionState.Fault, store.State.ModuleStates["shooter"]);
        Assert.False(store.State.Modules["shooter"]);

        // Partial update reporting only non-applicable big_shooter=0 leaves aggregate Unknown (not false Offline).
        var partialStore = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        partialStore.UpdateShooterModules(smallShooterState: null, bigShooterState: 0);
        Assert.Equal(ModuleConnectionState.NotApplicable, partialStore.State.ModuleStates["big_shooter"]);
        Assert.Equal(ModuleConnectionState.Unknown, partialStore.State.ModuleStates["shooter"]);

        // Dart gate emergency stop (3) is preserved without clamping to open (2) and IsOpen is false.
        partialStore.UpdateDartStatus(targetId: 1, gateState: 3);
        Assert.Equal(3, partialStore.State.Dart.GateState);
        Assert.False(partialStore.State.Dart.IsOpen);
        partialStore.UpdateDartStatus(targetId: 1, gateState: 2);
        Assert.True(partialStore.State.Dart.IsOpen);

        // RobotModuleConfig.csv applicability matrix checks.
        Assert.False(LiveScenario.IsModuleApplicableToRobot("big_shooter", 3));
        Assert.False(LiveScenario.IsModuleApplicableToRobot("modular_42mm", 107));
        Assert.True(LiveScenario.IsModuleApplicableToRobot("small_shooter", 4));
        Assert.False(LiveScenario.IsModuleApplicableToRobot("small_shooter", 1));
        Assert.True(LiveScenario.IsModuleApplicableToRobot("big_shooter", 1));
        Assert.True(LiveScenario.IsModuleApplicableToRobot("modular_42mm", 101));
        Assert.False(LiveScenario.IsModuleApplicableToRobot("armor", 6));
        Assert.False(LiveScenario.IsModuleApplicableToRobot("capacitor", 6));
        Assert.True(LiveScenario.IsModuleApplicableToRobot("uwb", 6));
        Assert.True(LiveScenario.IsModuleApplicableToRobot("main_controller", 8));
        Assert.False(LiveScenario.IsModuleApplicableToRobot("power_manager", 8));
        Assert.False(LiveScenario.IsModuleApplicableToRobot("uwb", 9));
    }

    [Fact]
    public void TickExpirationsCountsDownTimedBuffsKeepsPermanentAndExpiresYellowButNotRedPenalty()
    {
        var now = 1000.0;
        var store = new TerminalStore(
            initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3),
            clockSeconds: () => now);
        var clearedPenalties = new System.Collections.Generic.List<RobotPenaltyClearedEvent>();
        using var sub = store.Bus.Subscribe<RobotPenaltyClearedEvent>(clearedPenalties.Add);

        // Permanent buffs: 0/0 and official -1/-1 are retained and never expire.
        store.UpdateRobotBuff(TeamSide.Red, 3, buffType: 1, buffLevel: 50, maxTimeSeconds: 0, leftTimeSeconds: 0);
        store.UpdateRobotBuff(TeamSide.Red, 3, buffType: 4, buffLevel: 20, maxTimeSeconds: -1, leftTimeSeconds: -1);
        store.UpdateRobotBuff(TeamSide.Red, 3, buffType: 2, buffLevel: 25, maxTimeSeconds: 30, leftTimeSeconds: 10);
        Assert.Equal(3, store.State.GetActiveRobot()!.Buffs.Count);

        now = 1004.0;
        store.TickExpirations();
        var timed = store.State.GetActiveRobot()!.Buffs.Single(b => b.BuffType == 2);
        Assert.Equal(6, timed.LeftTimeSeconds);

        now = 1010.0;
        store.TickExpirations();
        Assert.Equal(2, store.State.GetActiveRobot()!.Buffs.Count);
        Assert.DoesNotContain(store.State.GetActiveRobot()!.Buffs, b => b.BuffType == 2);

        // Yellow card expires after effect_sec.
        store.UpdatePenalty(penaltyType: 1, effectSeconds: 5, totalPenaltyCount: 1);
        var active = store.State.GetActiveRobot()!;
        Assert.True(active.IsPenalized);
        Assert.Equal(1, active.PenaltyType);
        Assert.Equal(1015.0, active.PenaltyExpiresAtUnixSeconds, 3);

        now = 1015.0;
        store.TickExpirations();
        Assert.False(active.IsPenalized);
        Assert.Equal(0, active.PenaltyType);
        Assert.False(store.State.HasPenalty);
        Assert.Single(clearedPenalties);
        Assert.Equal(1, clearedPenalties[0].PreviousPenaltyType);

        // Red card (3) persists for the entire round.
        store.UpdatePenalty(penaltyType: 3, effectSeconds: 0, totalPenaltyCount: 2);
        Assert.True(active.IsPenalized);
        Assert.Equal(3, active.PenaltyType);
        now = 2000.0;
        store.TickExpirations();
        Assert.True(active.IsPenalized);
        Assert.Equal(3, active.PenaltyType);

        // Ally invincibility expires via TickExpirations.
        store.UpdateRobotInvincibility(TeamSide.Red, 3, isInvincible: true, aliveState: 1);
        Assert.True(active.IsInvincible);
        now = 2006.0;
        store.TickExpirations();
        Assert.False(active.IsInvincible);
    }

    [Fact]
    public void UpdateGameStatusResetsRoundStateAcrossRoundsAndReturnToPrep()
    {
        var now = 500.0;
        var store = new TerminalStore(
            initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3),
            clockSeconds: () => now);
        store.UpdateGameStatus(1, 3, 4, 300, 10, false, 255, 255);

        void PopulateRoundState()
        {
            store.UpdateRobotBuff(TeamSide.Red, 3, 1, 50, 0, 0);
            store.UpdatePenalty(3, 0, 1);
            store.UpdateRobotInjuryStat(new RobotInjurySummary(100, 0, 100, 0, 0, 0, 0, 0, 0, 103));
            store.UpdateSpecialMechanisms(new[] { 1 }, new[] { 20 });
            store.UpdateRobotHealth(TeamSide.Blue, 3, 200, online: true);
            store.UpdateRobotHealth(TeamSide.Blue, 3, 0, online: true);
            store.UpdateRobotHealth(TeamSide.Blue, 3, 200, online: true);
            store.UpdateRobotPathPlan(1, 100, 50, new[] { 10, -5 }, new[] { 5, 10 }, 7);
            store.SetOutpostSpinStopped(TeamSide.Blue, true);
        }

        RobotPathPlanReceivedEvent? lastPathPlanEvent = null;
        using var pathSub = store.Bus.Subscribe<RobotPathPlanReceivedEvent>(e => lastPathPlanEvent = e);

        PopulateRoundState();
        Assert.NotEmpty(store.State.GetActiveRobot()!.Buffs);
        Assert.True(store.State.HasPenalty);
        Assert.True(store.State.GetActiveRobot()!.IsPenalized);
        Assert.Equal(3, store.State.GetActiveRobot()!.PenaltyType);
        Assert.True(store.State.HasInjuryStat);
        Assert.NotEmpty(store.State.SpecialMechanisms);
        Assert.NotEqual(0, store.State.TeamCoordination.EnemyInvincibleMask);
        Assert.Equal(7, store.State.SentryPathPlan.SenderId);
        Assert.True(store.State.Blue.OutpostSpinStopped);

        // Cross-round reset (round 1 -> 2).
        store.UpdateGameStatus(2, 3, 1, 180, 0, false, 255, 255);
        Assert.Empty(store.State.GetActiveRobot()!.Buffs);
        Assert.False(store.State.HasPenalty);
        Assert.False(store.State.GetActiveRobot()!.IsPenalized);
        Assert.Equal(0, store.State.GetActiveRobot()!.PenaltyType);
        Assert.False(store.State.HasInjuryStat);
        Assert.Empty(store.State.SpecialMechanisms);
        Assert.Equal(0, store.State.TeamCoordination.EnemyInvincibleMask);
        Assert.Equal(RobotPathPlanState.Empty, store.State.SentryPathPlan);
        Assert.NotNull(lastPathPlanEvent);
        Assert.Equal(0, lastPathPlanEvent!.SenderId);
        Assert.Empty(lastPathPlanEvent.OffsetX);
        Assert.False(store.State.Blue.OutpostSpinStopped);

        // Return from settlement/in-match back to preparation stage (stage 5 -> 1) resets state as well.
        store.UpdateGameStatus(2, 3, 5, 0, 10, false, 1, 1);
        PopulateRoundState();
        Assert.Equal(7, store.State.SentryPathPlan.SenderId);
        store.UpdateGameStatus(2, 3, 1, 180, 0, false, 255, 255);
        Assert.Empty(store.State.GetActiveRobot()!.Buffs);
        Assert.False(store.State.HasPenalty);
        Assert.False(store.State.HasInjuryStat);
        Assert.Empty(store.State.SpecialMechanisms);
        Assert.Equal(0, store.State.TeamCoordination.EnemyInvincibleMask);
        Assert.Equal(RobotPathPlanState.Empty, store.State.SentryPathPlan);
        Assert.False(store.State.Blue.OutpostSpinStopped);
    }

    [Fact]
    public void HeavyAllowsLevelSyncAndDomainLabelsFormatChineseDescriptions()
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 1));
        store.UpdateRobotLimits(TeamSide.Red, 1, level: 4, maxHealth: 450, 300f, 50f, 120f, 60f, 200f);
        var heavy = store.State.GetActiveRobot()!;
        Assert.False(heavy.HasExperience);
        Assert.Equal(4, heavy.Level);

        Assert.Equal("黄牌警告", DomainLabels.FormatPenaltyType(1));
        Assert.Equal("双方黄牌", DomainLabels.FormatPenaltyType(2));
        Assert.Equal("红牌罚下", DomainLabels.FormatPenaltyType(3));
        Assert.Equal("超功率/热量判罚", DomainLabels.FormatPenaltyType(5));
        Assert.Equal("指令执行成功", DomainLabels.FormatSentryResultCode(0));
        Assert.Contains("代码 9", DomainLabels.FormatSentryResultCode(9));
        Assert.Equal("无", DomainLabels.FormatRobotProtocolId(0));
        Assert.Equal("蓝方 3号 步兵", DomainLabels.FormatRobotProtocolId(103));
        Assert.Equal("红方 1号 重装", DomainLabels.FormatRobotProtocolId(1));
        Assert.Equal("蓝方 前哨站", DomainLabels.FormatRobotProtocolId(111));
    }
}
