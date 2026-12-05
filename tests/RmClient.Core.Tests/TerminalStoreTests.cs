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
        Assert.Equal("演示数据 · 未连接", state.ConnectionLabel);
        Assert.Equal(5000, state.Red.BaseHealth);
        Assert.Equal(5000, state.Blue.BaseHealth);
        Assert.Same(state.Red, state.GetTeam("red"));
        Assert.Same(state.Blue, state.GetTeam("blue"));
        Assert.Null(state.GetTeam("invalid"));
        Assert.Equal(225, state.GetActiveRobot()!.Health);
        Assert.Equal(4, state.Events.Count);

        foreach (var team in new[] { state.Red, state.Blue })
        {
            Assert.Equal(6, team.Robots.Count);
            Assert.Equal(DemoScenario.RobotIds, team.Robots.Select(r => r.Id).ToArray());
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
        Assert.Equal(4, store.State.Events.Count);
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

        // Same as initial defaults ("演示数据 · 未连接", false) -> no event.
        store.SetConnectionStatus("演示数据 · 未连接", false);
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
            Hero: null,
            Infantry: new InfantryCustomTelemetry(300, 90, 20, 45),
            Sentry: null,
            Engineer: null,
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
}
