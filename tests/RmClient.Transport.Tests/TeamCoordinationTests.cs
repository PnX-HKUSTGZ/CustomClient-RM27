using System;
using System.Threading;
using System.Threading.Tasks;
using RmClient.Core.Events.Tactical;
using RmClient.Core.State;
using RmClient.Transport.Abstractions;
using RmClient.Transport.MultiClient;
using Xunit;

namespace RmClient.Transport.Tests;

public sealed class TeamCoordinationTests
{
    [Fact]
    public void LwwFocusMergeAndTtlExpirationWork()
    {
        var state = TeamCoordinationState.Empty;

        var f1 = new TeamFocusTarget(3, new NormalizedPoint(0.4f, 0.5f), SenderRobotId: 1, LogicalClock: 10, ExpiresAtUnixSeconds: 200.0, IsHighSpeedSpin: false);
        state = state.MergeFocusLww(f1);
        Assert.Equal(3, state.ActiveFocus!.EnemyId);

        // Older logical clock is ignored
        var stale = new TeamFocusTarget(4, new NormalizedPoint(0.2f, 0.3f), SenderRobotId: 7, LogicalClock: 9, ExpiresAtUnixSeconds: 210.0, IsHighSpeedSpin: true);
        state = state.MergeFocusLww(stale);
        Assert.Equal(3, state.ActiveFocus!.EnemyId);
        Assert.Equal(10, state.LogicalClock);

        // Same clock, smaller sender is ignored; larger sender wins
        var tieLower = new TeamFocusTarget(5, new NormalizedPoint(0.6f, 0.6f), SenderRobotId: 0, LogicalClock: 10, ExpiresAtUnixSeconds: 205.0, IsHighSpeedSpin: false);
        state = state.MergeFocusLww(tieLower);
        Assert.Equal(3, state.ActiveFocus!.EnemyId);

        var tieHigher = new TeamFocusTarget(5, new NormalizedPoint(0.6f, 0.6f), SenderRobotId: 3, LogicalClock: 10, ExpiresAtUnixSeconds: 205.0, IsHighSpeedSpin: true);
        state = state.MergeFocusLww(tieHigher);
        Assert.Equal(5, state.ActiveFocus!.EnemyId);
        Assert.True(state.ActiveFocus.IsHighSpeedSpin);

        // Expiry clears ActiveFocus
        var pruned = state.PruneExpired(206.0);
        Assert.Null(pruned.ActiveFocus);
    }

    [Fact]
    public void EnemyRespawnSetsInvincibleMaskAndAutoClearsAfterWindow()
    {
        var now = 100.0;
        var store = new TerminalStore(clockSeconds: () => now);
        store.SelectRobot(3, TeamSide.Red);

        // Enemy Blue #4 dies (0 HP) then respawns (>0 HP)
        store.UpdateRobotHealth(TeamSide.Blue, 4, 0);
        Assert.Equal((ushort)0, store.State.TeamCoordination.EnemyInvincibleMask);

        now = 101.0;
        store.UpdateRobotHealth(TeamSide.Blue, 4, 200);
        Assert.True(store.State.TeamCoordination.IsEnemyInvincible(4));
        Assert.Equal(TeamCoordinationState.RobotIdToMaskBit(4), store.State.TeamCoordination.EnemyInvincibleMask);

        // Still invincible at 105.5s
        store.RefreshEnemyInvincibleMask(105.5);
        Assert.True(store.State.TeamCoordination.IsEnemyInvincible(4));

        // Cleared at 106.1s (> 5.0s window)
        store.RefreshEnemyInvincibleMask(106.1);
        Assert.False(store.State.TeamCoordination.IsEnemyInvincible(4));
        Assert.Equal((ushort)0, store.State.TeamCoordination.EnemyInvincibleMask);
    }

    [Fact]
    public void MapClickCoordinationDecodesMacroAndIgnoresNormalMarkers()
    {
        var now = 50.0;
        var store = new TerminalStore(clockSeconds: () => now);
        using var transport = new MapClickCoordinationTransport(store);
        transport.Start();

        TacticalMacroReceivedEvent? macroEvent = null;
        using var sub = store.Bus.Subscribe<TacticalMacroReceivedEvent>(e => macroEvent = e);

        // Regular marker (ascii == 0) is ignored
        store.Bus.Publish(new RemoteMapMarkerReceivedEvent(new NormalizedPoint(0.3f, 0.4f), MapMarkerKind.Attack, EnemyId: 3, Mode: 1, MarkType: 1, AsciiCode: 0));
        Assert.Null(macroEvent);
        Assert.Null(store.State.TeamCoordination.ActiveFocus);

        // Tactical macro ascii='F', enemyId=103 restores team focus and normalizes opponent ID to 3
        store.Bus.Publish(new RemoteMapMarkerReceivedEvent(new NormalizedPoint(0.7f, 0.25f), MapMarkerKind.Attack, EnemyId: 103, Mode: 4, MarkType: 2, AsciiCode: 'F'));
        Assert.NotNull(macroEvent);
        Assert.False(macroEvent!.IsLocalOrigin);
        Assert.Equal(TacticalMacroKind.FocusTarget, macroEvent.Signal.Kind);
        Assert.Equal(3, store.State.TeamCoordination.ActiveFocus?.EnemyId);
    }

    [Fact]
    public async Task LanHubLoopbackSyncsMacrosAndPeerAimsBetweenHostAndClient()
    {
        var hostStore = new TerminalStore();
        var clientStore = new TerminalStore();

        using var host = new LanHubCoordinationTransport(hostStore, new ImmediateDispatcher(), "127.0.0.1", 0, isHost: true);
        host.Start();
        Assert.True(host.BoundPort > 0);

        using var client = new LanHubCoordinationTransport(clientStore, new ImmediateDispatcher(), "127.0.0.1", host.BoundPort, isHost: false);
        client.Start();

        var macroReceived = new TaskCompletionSource<TacticalMacroReceivedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var aimReceived = new TaskCompletionSource<TeamCoordinationState>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var sub1 = clientStore.Bus.Subscribe<TacticalMacroReceivedEvent>(e => macroReceived.TrySetResult(e));
        using var sub2 = hostStore.Bus.Subscribe<TeamCoordinationUpdatedEvent>(e =>
        {
            if (e.State.PeerAims.ContainsKey(4))
            {
                aimReceived.TrySetResult(e.State);
            }
        });

        // Wait briefly for loopback TCP handshake
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (host.ConnectedClientsCount == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
        Assert.True(host.ConnectedClientsCount >= 1);

        var signal = new TacticalMacroSignal(
            TacticalMacroKind.FocusTarget,
            SenderRobotId: 3,
            EnemyId: 1,
            Position: new NormalizedPoint(0.45f, 0.55f),
            LogicalClock: 7,
            ExpiresAtUnixSeconds: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 + 10.0,
            Note: "集火 #1 [陀螺]");
        host.PublishMacro(signal);

        var peerAim = new PeerAimSummary(
            RobotId: 4,
            LockedEnemyId: 1,
            TargetOmegaRadS: 7.5f,
            IsFiring: true,
            UpdatedUnixSeconds: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        client.PublishLocalAim(peerAim);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var gotEvent = await macroReceived.Task.WaitAsync(cts.Token);
        var gotHostState = await aimReceived.Task.WaitAsync(cts.Token);

        Assert.False(gotEvent.IsLocalOrigin);
        Assert.Equal(TacticalMacroKind.FocusTarget, gotEvent.Signal.Kind);
        Assert.Equal(1, gotEvent.Signal.EnemyId);
        Assert.Equal(1, clientStore.State.TeamCoordination.ActiveFocus?.EnemyId);
        Assert.True(gotHostState.PeerAims.TryGetValue(4, out var syncedAim));
        Assert.Equal((byte)1, syncedAim!.LockedEnemyId);
        Assert.True(syncedAim.IsFiring);
    }

    [Fact]
    public void LanHubMacroRoundTripPreservesSpinFlagAndTruncatesUtf8Cleanly()
    {
        var signal = new TacticalMacroSignal(
            TacticalMacroKind.FocusTarget,
            SenderRobotId: 3,
            EnemyId: 4,
            Position: new NormalizedPoint(0.25f, 0.75f),
            LogicalClock: 9,
            ExpiresAtUnixSeconds: 500.0,
            Note: new string('中', 120),
            IsHighSpeedSpin: true);

        var bytes = LanHubCoordinationTransport.EncodeMacro(signal);
        Assert.Equal(35 + bytes[33], bytes.Length);
        Assert.True(LanHubCoordinationTransport.TryDecodeMacro(bytes, out var decoded));
        Assert.True(decoded.IsHighSpeedSpin);
        Assert.Equal(TacticalMacroKind.FocusTarget, decoded.Kind);
        Assert.DoesNotContain('\uFFFD', decoded.Note);
        Assert.StartsWith("中", decoded.Note);

        var nonSpinMention = LanHubCoordinationTransport.EncodeMacro(signal with { Note = "未开陀螺", IsHighSpeedSpin = false });
        Assert.True(LanHubCoordinationTransport.TryDecodeMacro(nonSpinMention, out var nonSpinDecoded));
        Assert.False(nonSpinDecoded.IsHighSpeedSpin);
        Assert.Equal("未开陀螺", nonSpinDecoded.Note);

        var plain = LanHubCoordinationTransport.EncodeMacro(signal with { Note = "plain", IsHighSpeedSpin = false });
        Assert.Equal(40, plain.Length);
        Assert.True(LanHubCoordinationTransport.TryDecodeMacro(plain, out var plainDecoded));
        Assert.False(plainDecoded.IsHighSpeedSpin);
        Assert.True(LanHubCoordinationTransport.TryDecodeMacro(plain[..39], out var legacyDecoded));
        Assert.False(legacyDecoded.IsHighSpeedSpin);
    }

    [Fact]
    public void MapClickTransportResetsClockOnStop()
    {
        var store = new TerminalStore();
        var restartedCount = 0;
        using var transport = new MapClickCoordinationTransport(store, _ => restartedCount++);
        transport.Start();
        transport.PublishMacro(new TacticalMacroSignal(TacticalMacroKind.FocusTarget, 3, 4, new NormalizedPoint(0.5f, 0.5f), 5, 100.0, "first", false));
        transport.Stop();
        transport.Start();
        transport.PublishMacro(new TacticalMacroSignal(TacticalMacroKind.FocusTarget, 3, 4, new NormalizedPoint(0.5f, 0.5f), 1, 100.0, "after-reset", false));
        Assert.Equal(2, restartedCount);
    }

    [Fact]
    public void MapClickTransportDeduplicatesRepeatedRemoteMarkers()
    {
        var store = new TerminalStore();
        var received = 0;
        using var sub = store.Bus.Subscribe<TacticalMacroReceivedEvent>(_ => received++);
        using var transport = new MapClickCoordinationTransport(store);
        transport.Start();

        var marker = new RemoteMapMarkerReceivedEvent(new NormalizedPoint(0.5f, 0.5f), MapMarkerKind.Alert, 104, 4, 0, (byte)'F');
        store.Bus.Publish(marker);
        store.Bus.Publish(marker);

        Assert.Equal(1, received);
        Assert.Single(store.State.TeamCoordination.RecentMacros);
        Assert.Equal(4, store.State.TeamCoordination.RecentMacros[0].EnemyId);
    }
}
