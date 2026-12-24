using System.Collections.Generic;
using RmClient.Core.Commands;
using RmClient.Core.Events.Commands;
using RmClient.Core.Events.Tactical;
using RmClient.Core.State;
using Xunit;

namespace RmClient.Core.Tests;

public sealed class TerminalCommandsTests
{
    [Fact]
    public void PurchaseAmmoEnforcesQuotesLimitsAndAtomicity()
    {
        var store = new TerminalStore();
        var commands = new TerminalCommands(store);
        var feedbacks = new List<CommandFeedbackEvent>();
        using var sub = store.Bus.Subscribe<CommandFeedbackEvent>(feedbacks.Add);

        Assert.Equal(10, TerminalCommands.GetPurchaseCost(10, 17));
        Assert.Equal(50, TerminalCommands.GetPurchaseCost(5, 42));
        Assert.Equal(-1, TerminalCommands.GetPurchaseCost(0, 17));
        Assert.Equal(-1, TerminalCommands.GetPurchaseCost(501, 17));
        Assert.Equal(-1, TerminalCommands.GetPurchaseCost(1, 18));

        Assert.True(commands.PurchaseAmmo(10, 17));
        Assert.Equal(640, store.State.Credits);
        Assert.Equal(160, store.State.GetActiveRobot()!.Ammo);
        Assert.True(feedbacks[^1].Accepted);

        Assert.True(commands.PurchaseAmmo(5, 42));
        Assert.Equal(590, store.State.Credits);
        Assert.Equal(165, store.State.GetActiveRobot()!.Ammo);

        // Insufficient balance must not partially mutate state.
        store.UpdateCredits(49);
        Assert.False(commands.PurchaseAmmo(50, 17));
        Assert.Equal(49, store.State.Credits);
        Assert.Equal(165, store.State.GetActiveRobot()!.Ammo);
        Assert.False(feedbacks[^1].Accepted);

        // Exact capacity allowed; exceeding rejected.
        store.UpdateCredits(10000);
        store.UpdateRobotAmmo(TeamSide.Red, 3, TerminalCommands.MaxAmmo - 1);
        Assert.True(commands.PurchaseAmmo(1, 17));
        Assert.False(commands.PurchaseAmmo(1, 17));
        Assert.Equal(TerminalCommands.MaxAmmo, store.State.GetActiveRobot()!.Ammo);
    }

    [Fact]
    public void RemoteExchangeValidatesRm2027KindsAndRejectsRemovedKinds()
    {
        var store = new TerminalStore();
        var commands = new TerminalCommands(store);
        store.UpdateCredits(2000);

        // Health full -> rejected.
        Assert.False(commands.RemoteExchange(RemoteExchangeKind.Health));
        Assert.Equal(2000, store.State.Credits);

        // Injured -> healed up to max.
        store.UpdateRobotHealth(TeamSide.Red, 3, 180);
        Assert.True(commands.RemoteExchange(RemoteExchangeKind.Health));
        Assert.Equal(225, store.State.GetActiveRobot()!.Health);
        Assert.Equal(1800, store.State.Credits);

        // Ammo +50.
        var ammoBefore = store.State.GetActiveRobot()!.Ammo;
        Assert.True(commands.RemoteExchange("ammo"));
        Assert.Equal(ammoBefore + 50, store.State.GetActiveRobot()!.Ammo);

        // Removed RM2026 kinds and invalid kind rejected.
        Assert.False(commands.RemoteExchange("air_support"));
        Assert.False(commands.RemoteExchange("energy"));
        Assert.False(commands.RemoteExchange("unknown"));
    }

    [Fact]
    public void MapMarkerValidatesCoordinatesKindsReceiversAndPublishesEvent()
    {
        var store = new TerminalStore();
        var commands = new TerminalCommands(store);
        MapMarkerSubmittedEvent? received = null;
        using var sub = store.Bus.Subscribe<MapMarkerSubmittedEvent>(e => received = e);

        Assert.False(commands.SubmitMapMarker(new NormalizedPoint(float.NaN, 0.5f), "attack", 3));
        Assert.False(commands.SubmitMapMarker(new NormalizedPoint(1.1f, 0.5f), "attack", 3));
        Assert.False(commands.SubmitMapMarker(new NormalizedPoint(0.5f, 0.5f), "bogus", 3));
        Assert.False(commands.SubmitMapMarker(new NormalizedPoint(0.5f, 0.5f), "attack", 99));
        Assert.Null(received);

        Assert.True(commands.SubmitMapMarker(new NormalizedPoint(0.25f, 0.75f), "defend", 3));
        Assert.NotNull(received);
        Assert.Equal(MapMarkerKind.Defend, received!.Kind);
        Assert.Equal(3, received.ReceiverId);

        Assert.True(commands.SubmitMapMarker(new NormalizedPoint(0.5f, 0.5f), "alert", TerminalCommands.TeamReceiver));
        Assert.Equal(TerminalCommands.TeamReceiver, received.ReceiverId);
    }

    [Fact]
    public void LoginRuneAndResetCommandsWorkAndRejectReservedRobotId2()
    {
        var store = new TerminalStore();
        var commands = new TerminalCommands(store);

        Assert.False(commands.SelectLogin(2, "red"));
        Assert.False(commands.SelectLogin(2, "blue"));
        Assert.False(commands.SelectLogin(99, "red"));
        Assert.False(commands.SelectLogin(3, "green"));
        Assert.True(commands.SelectLogin(6, "blue"));
        Assert.Equal(TeamSide.Blue, store.State.ActiveTeam);
        Assert.Equal(6, store.State.ActiveRobotId);

        Assert.True(commands.TriggerRune());
        Assert.True(store.State.Modules["rune"]);

        Assert.True(commands.ResetDemo());
        Assert.Equal(TeamSide.Red, store.State.ActiveTeam);
        Assert.Equal(3, store.State.ActiveRobotId);
        Assert.Equal(650, store.State.Credits);
    }

    [Fact]
    public void LiveTransportRoutesCommandsWithoutLocalMutationAndEnforces17mmMultiples()
    {
        var store = new TerminalStore();
        var fakeTransport = new FakeCommandTransport();
        var commands = new TerminalCommands(store, fakeTransport);

        Assert.True(commands.IsLiveTransport);
        var creditsBefore = store.State.Credits;
        var ammoBefore = store.State.GetActiveRobot()!.Ammo;

        // RM2027 17mm ammo must be a multiple of 10.
        Assert.False(commands.PurchaseAmmo(15, 17));
        Assert.Empty(fakeTransport.Calls);

        Assert.True(commands.PurchaseAmmo(20, 17));
        Assert.Equal("PurchaseAmmo:20:17", fakeTransport.Calls[^1]);
        // Live mode does not fabricate local credits/ammo before server downlink arrives.
        Assert.Equal(creditsBefore, store.State.Credits);
        Assert.Equal(ammoBefore, store.State.GetActiveRobot()!.Ammo);

        store.UpdateRobotCombatState(isOutOfCombat: true, outOfCombatCountdown: 0, canRemoteHeal: true, canRemoteAmmo: true);
        Assert.True(commands.RemoteExchange(RemoteExchangeKind.Ammo));
        Assert.Equal("RemoteExchange:Ammo", fakeTransport.Calls[^1]);

        Assert.True(commands.SubmitMapMarker(new NormalizedPoint(0.2f, 0.8f), MapMarkerKind.Alert, 3));
        Assert.Equal("SubmitMapMarker:alert:3", fakeTransport.Calls[^1]);

        Assert.True(commands.TriggerRune());
        Assert.Equal("TriggerRune", fakeTransport.Calls[^1]);

        Assert.False(commands.ResetDemo());
        Assert.False(commands.SelectLogin(4, TeamSide.Red));
        Assert.Equal(3, store.State.ActiveRobotId);
    }

    [Fact]
    public void AutomaticUplinkReturnsAcceptanceWithoutReplacingOperatorFeedbackOrLog()
    {
        var store = new TerminalStore();
        var transport = new FakeCommandTransport();
        var commands = new TerminalCommands(store, transport);
        var feedbacks = new List<CommandFeedbackEvent>();
        using var sub = store.Bus.Subscribe<CommandFeedbackEvent>(feedbacks.Add);
        var payload = new byte[] { 1, 2, 3 };

        Assert.True(commands.TriggerRune());
        var operatorFeedback = Assert.Single(feedbacks);
        Assert.True(operatorFeedback.Accepted);
        var operatorLog = store.State.Events.ToArray();

        for (var i = 0; i < 5; i++)
        {
            Assert.True(commands.SendCustomControl(payload, reportFeedback: false));
        }
        transport.AcceptStreamFrames = false;
        for (var i = 0; i < 5; i++)
        {
            Assert.False(commands.SendCustomControl(payload, reportFeedback: false));
            Assert.False(commands.SendKeyboardMouse(0, 0, 0, false, false, 0, false, reportFeedback: false));
        }
        Assert.Equal(10, transport.CustomControlAttempts);
        Assert.Equal(operatorFeedback, Assert.Single(feedbacks));
        Assert.Equal(operatorLog, store.State.Events.ToArray());

        // Explicit commands still use the operator feedback path.
        Assert.False(commands.SendCustomControl(payload));
        Assert.False(feedbacks[^1].Accepted);
        transport.AcceptStreamFrames = true;
        Assert.True(commands.SendCustomControl(payload));
        Assert.True(feedbacks[^1].Accepted);
        Assert.Equal(operatorLog.Length + 1, store.State.Events.Count);
    }

    [Fact]
    public void Official176DemoCommandsWorkAndValidateBounds()
    {
        var store = new TerminalStore();
        var commands = new TerminalCommands(store);
        var robot = store.State.GetActiveRobot()!;

        store.UpdateRobotHealth(TeamSide.Red, robot.Id, 0, robot.MaxHealth, online: true);
        store.UpdateRobotRespawnStatus(true, 10, 10, true, 100, true);
        Assert.True(commands.RequestRespawn(paid: true));
        Assert.Equal(550, store.State.Credits);
        Assert.Equal(robot.MaxHealth, store.State.GetActiveRobot()!.Health);
        Assert.True(store.State.GetActiveRobot()!.IsInvincible);
        Assert.False(store.State.IsPendingRespawn);

        // Assembly requires robot 1 (Heavy); non-1 is rejected.
        Assert.False(commands.SendAssembly(1, 4));
        store.SelectRobot(1, TeamSide.Red);
        Assert.False(commands.SendAssembly(9, 1));
        Assert.True(commands.SendAssembly(0, 4));
        Assert.Equal(3, store.State.TechCoreMotion.BasicState);
        Assert.Equal(45, store.State.TechCoreMotion.RemainTimeAllSeconds);
        Assert.True(commands.SendAssembly(1, 4));
        Assert.Equal(2, store.State.TechCoreMotion.BasicState);
        Assert.Equal(45, store.State.TechCoreMotion.RemainTimeAllSeconds);
        Assert.True(commands.SendAssembly(2, 4));
        Assert.Equal(1, store.State.TechCoreMotion.BasicState);
        Assert.Equal(0, store.State.TechCoreMotion.RemainTimeAllSeconds);
        Assert.Equal(0, store.State.TechCoreMotion.RemainTimeStepSeconds);
        store.SelectRobot(3, TeamSide.Red);

        Assert.True(commands.SendPerformanceSelection(2, 1, 1));
        Assert.Equal(2, store.State.PerformanceSelection.Shooter);

        Assert.False(commands.SendSentryControl(2));
        Assert.True(commands.SendSentryControl(8));
        Assert.Equal(2, store.State.Sentry.PostureId);
        Assert.False(store.State.Sentry.IsPowered);
        Assert.True(commands.SendSentryControl(10));
        Assert.Equal(1, store.State.Sentry.PostureId);
        Assert.True(store.State.Sentry.IsPowered);

        Assert.False(commands.SendDartCommand(0, open: true, launchConfirm: false));
        Assert.False(commands.SendDartCommand(6, open: true, launchConfirm: false));
        Assert.True(commands.SendDartCommand(3, open: true, launchConfirm: false));
        Assert.True(store.State.Dart.IsOpen);
        Assert.Equal(3, store.State.Dart.TargetId);
    }

    [Fact]
    public void QuickMacroCommandsExecuteDirectlyInDemoAndLiveTransport()
    {
        var store = new TerminalStore();
        var commands = new TerminalCommands(store);
        var feedbacks = new List<CommandFeedbackEvent>();
        TacticalMacroReceivedEvent? tactical = null;
        using var sub1 = store.Bus.Subscribe<CommandFeedbackEvent>(feedbacks.Add);
        using var sub2 = store.Bus.Subscribe<TacticalMacroReceivedEvent>(e => tactical = e);

        store.UpdateCredits(1000);
        store.UpdateRobotHealth(TeamSide.Red, 3, 150);

        Assert.True(commands.PurchaseAmmo(50, 17));
        Assert.Equal(200, store.State.GetActiveRobot()!.Ammo);
        Assert.True(commands.RemoteExchange(RemoteExchangeKind.Health));
        Assert.Equal(225, store.State.GetActiveRobot()!.Health);
        Assert.True(commands.SendTacticalMacro(TacticalMacroKind.FocusTarget, new NormalizedPoint(0.5f, 0.5f), enemyId: 4));
        Assert.NotNull(tactical);
        Assert.True(tactical!.IsLocalOrigin);
        Assert.Equal(TacticalMacroKind.FocusTarget, tactical.Signal.Kind);
        Assert.Equal(4, tactical.Signal.EnemyId);
        Assert.True(feedbacks.Count >= 3);

        var liveTransport = new FakeCommandTransport();
        var liveCommands = new TerminalCommands(store, liveTransport);
        store.UpdateRobotCombatState(isOutOfCombat: true, outOfCombatCountdown: 0, canRemoteHeal: true, canRemoteAmmo: true);
        Assert.True(liveCommands.PurchaseAmmo(100, 17));
        Assert.Equal("PurchaseAmmo:100:17", liveTransport.Calls[^1]);
        Assert.True(liveCommands.RemoteExchange(RemoteExchangeKind.Ammo));
        Assert.Equal("RemoteExchange:Ammo", liveTransport.Calls[^1]);
        Assert.True(liveCommands.SendTacticalMacro(TacticalMacroKind.NeedSupport, new NormalizedPoint(0.5f, 0.5f)));
        Assert.Equal($"SubmitMapMarker:defend:{TerminalCommands.TeamReceiverExcludeSentry}", liveTransport.Calls[^1]);

        // Live macro rejection must be atomic: no TeamCoordination mutation or TacticalMacroReceivedEvent.
        liveTransport.AcceptMarkerCommands = false;
        var prevClock = store.State.TeamCoordination.LogicalClock;
        var prevMacroCount = store.State.TeamCoordination.RecentMacros.Count;
        TacticalMacroReceivedEvent? rejectedTactical = null;
        using var sub3 = store.Bus.Subscribe<TacticalMacroReceivedEvent>(e => rejectedTactical = e);
        Assert.False(liveCommands.SendTacticalMacro(TacticalMacroKind.FocusTarget, new NormalizedPoint(0.4f, 0.4f), enemyId: 4));
        Assert.Null(rejectedTactical);
        Assert.Equal(prevClock, store.State.TeamCoordination.LogicalClock);
        Assert.Equal(prevMacroCount, store.State.TeamCoordination.RecentMacros.Count);
    }

    private sealed class FakeCommandTransport : ICommandTransport
    {
        public bool IsLive => true;
        public List<string> Calls { get; } = new();
        public bool AcceptStreamFrames { get; set; } = true;
        public bool AcceptMarkerCommands { get; set; } = true;
        public int CustomControlAttempts { get; private set; }

        public CommandDispatchResult PurchaseAmmo(int amount, int caliber)
        {
            Calls.Add($"PurchaseAmmo:{amount}:{caliber}");
            return new CommandDispatchResult(true, $"sent {amount}");
        }

        public CommandDispatchResult RemoteExchange(RemoteExchangeKind kind)
        {
            Calls.Add($"RemoteExchange:{kind}");
            return new CommandDispatchResult(true, $"sent {kind}");
        }

        public CommandDispatchResult SubmitMapMarker(NormalizedPoint position, MapMarkerKind kind, int receiverId, TeamSide activeTeam)
        {
            Calls.Add($"SubmitMapMarker:{kind.ToCode()}:{receiverId}");
            return AcceptMarkerCommands
                ? new CommandDispatchResult(true, "sent marker")
                : new CommandDispatchResult(false, "disconnected");
        }

        public CommandDispatchResult TriggerRune()
        {
            Calls.Add("TriggerRune");
            return new CommandDispatchResult(true, "sent rune");
        }

        public CommandDispatchResult RequestRespawn(bool paid)
        {
            Calls.Add($"RequestRespawn:{paid}");
            return new(true, "ok");
        }
        public CommandDispatchResult SendAssembly(int operation, int difficulty)
        {
            Calls.Add($"SendAssembly:{operation}:{difficulty}");
            return new(true, "ok");
        }
        public CommandDispatchResult SendPerformanceSelection(int shooter, int chassis, int sentryControl)
        {
            Calls.Add($"SendPerformanceSelection:{shooter}:{chassis}:{sentryControl}");
            return new(true, "ok");
        }
        public CommandDispatchResult SendSentryControl(int commandId) => new(true, "ok");
        public CommandDispatchResult SendDartCommand(int targetId, bool open, bool launchConfirm) => new(true, "ok");
        public CommandDispatchResult SendKeyboardMouse(int mouseX, int mouseY, int mouseZ, bool leftDown, bool rightDown, uint keyboardValue, bool midDown) =>
            StreamResult();

        public CommandDispatchResult SendCustomControl(byte[] data)
        {
            CustomControlAttempts++;
            return StreamResult();
        }

        private CommandDispatchResult StreamResult() =>
            AcceptStreamFrames ? new(true, "ok") : new(false, "rate limited");
    }

    [Fact]
    public void LiveModeValidatesBoundsAndDefersTacticalMacroUntilAccepted()
    {
        var store = new TerminalStore();
        var transport = new DeferredMarkerTransport();
        var commands = new TerminalCommands(store, transport);

        Assert.False(commands.SendAssembly(9, 1));
        Assert.False(commands.SendAssembly(1, 9));
        Assert.False(commands.SendPerformanceSelection(3, 0, 0));
        Assert.False(commands.SendSentryControl(2));
        Assert.False(commands.SendDartCommand(0, open: true, launchConfirm: false));
        Assert.False(commands.SendDartCommand(6, open: true, launchConfirm: false));
        Assert.False(commands.SendDartCommand(9, open: true, launchConfirm: false));
        Assert.Empty(transport.Calls);

        var received = new List<TacticalMacroSignal>();
        using var sub = store.Bus.Subscribe<TacticalMacroReceivedEvent>(e => received.Add(e.Signal));
        var position = new NormalizedPoint(0.5f, 0.5f);
        Assert.True(commands.SendTacticalMacro(TacticalMacroKind.FocusTarget, position, enemyId: 3));
        Assert.True(commands.SendTacticalMacro(TacticalMacroKind.NeedSupport, position));
        Assert.Contains("SubmitMapMarker:Attack:3:70", transport.Calls);
        Assert.Contains("SubmitMapMarker:Defend:0:72", transport.Calls);
        Assert.Empty(store.State.TeamCoordination.RecentMacros);
        Assert.Empty(received);

        transport.FlushAccepted(index: 1);
        transport.FlushAccepted();
        Assert.Equal(2, store.State.TeamCoordination.RecentMacros.Count);
        Assert.Equal(2, received.Count);
        Assert.Equal(TacticalMacroKind.NeedSupport, received[0].Kind);
        Assert.Equal(TacticalMacroKind.FocusTarget, received[1].Kind);
        Assert.True(received[1].LogicalClock > received[0].LogicalClock);
    }

    [Fact]
    public void DemoRequestRespawnRejectsAliveRobot()
    {
        var store = new TerminalStore();
        var commands = new TerminalCommands(store);
        Assert.False(commands.RequestRespawn(paid: false));
    }

    [Fact]
    public void CustomControlEnforces60ByteLimitAndPerformanceSelectionEnforcesInfantryAnd1Or2()
    {
        var store = new TerminalStore();
        var transport = new DeferredMarkerTransport();
        var commands = new TerminalCommands(store, transport);

        Assert.False(commands.SendCustomControl(System.Array.Empty<byte>()));
        Assert.False(commands.SendCustomControl(new byte[TerminalCommands.MaxCustomControlBytes + 1]));
        Assert.True(commands.SendCustomControl(new byte[TerminalCommands.MaxCustomControlBytes]));

        // Infantry (3/4/5) requires both shooter & chassis in {1, 2} or both 0 (sentry-only).
        Assert.False(commands.SendPerformanceSelection(0, 1, 0));
        Assert.False(commands.SendPerformanceSelection(1, 0, 0));
        Assert.False(commands.SendPerformanceSelection(3, 1, 0));
        Assert.True(commands.SendPerformanceSelection(1, 2, 1));
        Assert.True(commands.SendPerformanceSelection(0, 0, 1));

        // Heavy (1) allows melee/ranged (1..2) or 0 (unchanged) + sentry_control.
        store.SelectRobot(1, TeamSide.Red);
        Assert.False(commands.SendPerformanceSelection(1, 2, 0));
        Assert.True(commands.SendPerformanceSelection(1, 0, 0));
        Assert.True(commands.SendPerformanceSelection(2, 0, 1));
        Assert.True(commands.SendPerformanceSelection(0, 0, 1));

        // Non-infantry/non-heavy (e.g. Sentry 7, Aerial 6) only allow sentry_control with shooter=0, chassis=0.
        store.SelectRobot(7, TeamSide.Red);
        Assert.False(commands.SendPerformanceSelection(1, 2, 1));
        Assert.False(commands.SendPerformanceSelection(1, 0, 1));
        Assert.True(commands.SendPerformanceSelection(0, 0, 1));
        Assert.True(commands.SendPerformanceSelection(0, 0, 0));
    }

    [Fact]
    public void LiveModeGuardsRespawnRemoteExchangeAndAssemblyPreconditions()
    {
        var store = new TerminalStore();
        var transport = new FakeCommandTransport();
        var commands = new TerminalCommands(store, transport);
        var feedbacks = new List<CommandFeedbackEvent>();
        using var sub = store.Bus.Subscribe<CommandFeedbackEvent>(feedbacks.Add);

        // Respawn blocked when flags are false.
        Assert.False(commands.RequestRespawn(paid: false));
        Assert.False(commands.RequestRespawn(paid: true));
        Assert.Empty(transport.Calls);
        Assert.False(feedbacks[^1].Accepted);

        store.UpdateRobotRespawnStatus(true, 10, 10, canFreeRespawn: true, goldCost: 100, canPayRespawn: false);
        Assert.True(commands.RequestRespawn(paid: false));
        Assert.False(commands.RequestRespawn(paid: true));
        Assert.Equal("RequestRespawn:False", Assert.Single(transport.Calls));

        store.UpdateRobotRespawnStatus(true, 5, 10, canFreeRespawn: false, goldCost: 100, canPayRespawn: true);
        Assert.False(commands.RequestRespawn(paid: false));
        Assert.True(commands.RequestRespawn(paid: true));
        Assert.Equal("RequestRespawn:True", transport.Calls[^1]);

        // Remote exchange blocked when flags are false.
        transport.Calls.Clear();
        Assert.False(commands.RemoteExchange(RemoteExchangeKind.Ammo));
        Assert.False(commands.RemoteExchange(RemoteExchangeKind.Health));
        Assert.Empty(transport.Calls);

        store.UpdateRobotCombatState(isOutOfCombat: true, outOfCombatCountdown: 0, canRemoteHeal: false, canRemoteAmmo: true);
        Assert.True(commands.RemoteExchange(RemoteExchangeKind.Ammo));
        Assert.False(commands.RemoteExchange(RemoteExchangeKind.Health));
        Assert.Equal("RemoteExchange:Ammo", Assert.Single(transport.Calls));

        store.UpdateRobotCombatState(isOutOfCombat: true, outOfCombatCountdown: 0, canRemoteHeal: true, canRemoteAmmo: false);
        Assert.False(commands.RemoteExchange(RemoteExchangeKind.Ammo));
        Assert.True(commands.RemoteExchange(RemoteExchangeKind.Health));
        Assert.Equal("RemoteExchange:Health", transport.Calls[^1]);

        // Assembly restricted to robot 1 (Heavy).
        transport.Calls.Clear();
        Assert.False(commands.SendAssembly(0, 1));
        Assert.Empty(transport.Calls);
        store.SelectRobot(1, TeamSide.Red);
        Assert.True(commands.SendAssembly(0, 2));
        Assert.Equal("SendAssembly:0:2", Assert.Single(transport.Calls));
    }

    [Fact]
    public void MapMarkerAndTacticalMacroDistinguishTeamWithAndWithoutSentry()
    {
        var store = new TerminalStore();
        var commands = new TerminalCommands(store);
        var feedbacks = new List<CommandFeedbackEvent>();
        MapMarkerSubmittedEvent? lastMarker = null;
        using var sub1 = store.Bus.Subscribe<CommandFeedbackEvent>(feedbacks.Add);
        using var sub2 = store.Bus.Subscribe<MapMarkerSubmittedEvent>(e => lastMarker = e);

        Assert.True(commands.SubmitMapMarker(
            new NormalizedPoint(0.4f, 0.6f), MapMarkerKind.Attack, TerminalCommands.TeamReceiverExcludeSentry));
        Assert.NotNull(lastMarker);
        Assert.Equal(TerminalCommands.TeamReceiverExcludeSentry, lastMarker!.ReceiverId);
        Assert.Contains("全队(不含哨兵)", feedbacks[^1].Message);

        Assert.True(commands.SubmitMapMarker(
            new NormalizedPoint(0.4f, 0.6f), MapMarkerKind.Defend, TerminalCommands.TeamReceiver));
        Assert.Equal(TerminalCommands.TeamReceiver, lastMarker.ReceiverId);
        Assert.Contains("全队(含哨兵)", feedbacks[^1].Message);

        Assert.True(commands.SendTacticalMacro(
            TacticalMacroKind.NeedSupport,
            new NormalizedPoint(0.3f, 0.7f),
            receiverId: TerminalCommands.TeamReceiverExcludeSentry));
        Assert.Equal(TerminalCommands.TeamReceiverExcludeSentry, lastMarker.ReceiverId);

        var liveTransport = new FakeCommandTransport();
        var liveCommands = new TerminalCommands(store, liveTransport);
        Assert.True(liveCommands.SubmitMapMarker(
            new NormalizedPoint(0.5f, 0.5f), MapMarkerKind.Alert, TerminalCommands.TeamReceiverExcludeSentry));
        Assert.Equal($"SubmitMapMarker:alert:{TerminalCommands.TeamReceiverExcludeSentry}", liveTransport.Calls[^1]);
    }

    [Fact]
    public void SendPerformanceSelectionAlignsStage2SelfCheckAndStage3LockInLiveMode()
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        var transport = new FakeCommandTransport();
        var commands = new TerminalCommands(store, transport);
        var feedbacks = new List<CommandFeedbackEvent>();
        using var sub = store.Bus.Subscribe<CommandFeedbackEvent>(feedbacks.Add);

        // Stage 1 (prep): infantry and sentry can both change profiles including sentryControl.
        store.UpdateGameStatus(1, 1, currentStage: 1, remainingSeconds: 180, stageElapsedSeconds: 0, false, 255, 255);
        store.UpdatePerformanceSelection(shooter: 1, chassis: 1, sentryControl: 1);
        Assert.True(commands.SendPerformanceSelection(2, 1, 0));
        Assert.Equal("SendPerformanceSelection:2:1:0", transport.Calls[^1]);

        store.SelectRobot(7, TeamSide.Red);
        Assert.True(commands.SendPerformanceSelection(0, 0, 1));
        Assert.Equal("SendPerformanceSelection:0:0:1", transport.Calls[^1]);

        // Stage 2 (15s self-check): sentry control locked; infantry/heavy may still edit shooter/chassis.
        store.UpdateGameStatus(1, 1, currentStage: 2, remainingSeconds: 15, stageElapsedSeconds: 0, false, 255, 255);
        transport.Calls.Clear();

        // Non-infantry/non-heavy (robot 7) is blocked in stage 2.
        Assert.False(commands.SendPerformanceSelection(0, 0, 0));
        Assert.False(commands.SendPerformanceSelection(0, 0, 1));
        Assert.Contains("自检阶段已锁定哨兵控制模式", feedbacks[^1].Message);
        Assert.Empty(transport.Calls);

        // Infantry (robot 3): unchanged sentryControl succeeds cleanly without lock warning.
        store.SelectRobot(3, TeamSide.Red);
        Assert.True(commands.SendPerformanceSelection(1, 2, 1));
        Assert.Equal("SendPerformanceSelection:1:2:1", transport.Calls[^1]);
        Assert.DoesNotContain("自检阶段已锁定哨兵控制模式", feedbacks[^1].Message);

        // Infantry (robot 3): attempting to change sentryControl preserves original sentryControl (1) and warns.
        Assert.True(commands.SendPerformanceSelection(2, 2, 0));
        Assert.Equal("SendPerformanceSelection:2:2:1", transport.Calls[^1]);
        Assert.Contains("自检阶段已锁定哨兵控制模式，仅可修改发射/底盘体系", feedbacks[^1].Message);

        // Infantry (robot 3): sentry-only (0, 0, ...) is rejected in stage 2.
        transport.Calls.Clear();
        Assert.False(commands.SendPerformanceSelection(0, 0, 0));
        Assert.Contains("自检阶段已锁定哨兵控制模式", feedbacks[^1].Message);
        Assert.Empty(transport.Calls);

        // Heavy (robot 1): modifying melee/ranged succeeds and preserves original sentryControl (1).
        store.SelectRobot(1, TeamSide.Red);
        Assert.True(commands.SendPerformanceSelection(2, 0, 0));
        Assert.Equal("SendPerformanceSelection:2:0:1", transport.Calls[^1]);
        Assert.Contains("自检阶段已锁定哨兵控制模式，仅可修改发射/底盘体系", feedbacks[^1].Message);

        // Stage 3/4/5: locked completely for all robots.
        foreach (var lockedStage in new[] { 3, 4, 5 })
        {
            store.UpdateGameStatus(1, 1, currentStage: lockedStage, remainingSeconds: 5, stageElapsedSeconds: 0, false, 255, 255);
            transport.Calls.Clear();
            store.SelectRobot(3, TeamSide.Red);
            Assert.False(commands.SendPerformanceSelection(1, 2, 1));
            store.SelectRobot(1, TeamSide.Red);
            Assert.False(commands.SendPerformanceSelection(1, 0, 1));
            store.SelectRobot(7, TeamSide.Red);
            Assert.False(commands.SendPerformanceSelection(0, 0, 1));
            Assert.Empty(transport.Calls);
        }
    }

    private sealed class DeferredMarkerTransport : ICommandTransport
    {
        public bool IsLive => true;
        public List<string> Calls { get; } = new();
        private readonly List<System.Action> _pendingOnAccepted = new();

        public void FlushAccepted(int index = 0)
        {
            var callback = _pendingOnAccepted[index];
            _pendingOnAccepted.RemoveAt(index);
            callback();
        }

        public CommandDispatchResult PurchaseAmmo(int amount, int caliber) => new(true, "ok");
        public CommandDispatchResult RemoteExchange(RemoteExchangeKind kind) => new(true, "ok");
        public CommandDispatchResult SubmitMapMarker(NormalizedPoint position, MapMarkerKind kind, int receiverId, TeamSide activeTeam) =>
            SubmitMapMarker(position, kind, receiverId, activeTeam, 0, 0, null);
        public CommandDispatchResult SubmitMapMarker(NormalizedPoint position, MapMarkerKind kind, int receiverId, TeamSide activeTeam, int enemyId, int ascii, System.Action? onAccepted = null)
        {
            Calls.Add($"SubmitMapMarker:{kind}:{enemyId}:{ascii}");
            if (onAccepted is not null) _pendingOnAccepted.Add(onAccepted);
            return new(true, "queued");
        }
        public CommandDispatchResult TriggerRune() => new(true, "ok");
        public CommandDispatchResult RequestRespawn(bool paid)
        {
            Calls.Add($"RequestRespawn:{paid}");
            return new(true, "ok");
        }
        public CommandDispatchResult SendAssembly(int operation, int difficulty)
        {
            Calls.Add($"SendAssembly:{operation}:{difficulty}");
            return new(true, "ok");
        }
        public CommandDispatchResult SendPerformanceSelection(int shooter, int chassis, int sentryControl)
        {
            Calls.Add($"SendPerformanceSelection:{shooter}:{chassis}:{sentryControl}");
            return new(true, "ok");
        }
        public CommandDispatchResult SendSentryControl(int commandId) => new(true, "ok");
        public CommandDispatchResult SendDartCommand(int targetId, bool open, bool launchConfirm) => new(true, "ok");
        public CommandDispatchResult SendKeyboardMouse(int mouseX, int mouseY, int mouseZ, bool leftDown, bool rightDown, uint keyboardValue, bool midDown) => new(true, "ok");
        public CommandDispatchResult SendCustomControl(byte[] data) => new(true, "ok");
    }
}
