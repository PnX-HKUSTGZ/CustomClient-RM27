using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Google.Protobuf;
using RmClient.Core.Events;
using RmClient.Core.Settings;
using RmClient.Core.State;
using RmClient.Transport.Abstractions;
using RmClient.Transport.MultiClient;
using RmClient.Transport.Protocol.Rm2027;
using RmClientDown;
using Xunit;

namespace RmClient.Transport.Tests;

public sealed class ReplicaFreshnessLifecycleTests
{
    private const string Game = Rm2027Topics.GameStatus;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectOrStopClearsDisplayedStalenessOnDispatcher(bool stop)
    {
        using var rig = new RelayRig();
        rig.Replica.Start();
        using var peer = await rig.AcceptReadyAsync();
        await rig.SendGameAsync(peer, 11, ageMs: 60_000);
        (await rig.NextAsync())();
        Assert.True(rig.IsStale(Game));

        // The tracker now knows the topic is fresh, but the HUD still displays stale.
        await rig.SendGameAsync(peer, 22);
        var undeliveredFrame = await rig.NextAsync();
        rig.Listener.Stop();
        if (stop)
            rig.Replica.Stop();
        else
            peer.Dispose();

        var cleanup = await rig.NextAsync();
        Assert.True(rig.IsStale(Game));
        cleanup();
        Assert.False(rig.IsStale(Game));
        undeliveredFrame();
        Assert.Equal(11, rig.Store.State.Red.Score);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewLinkReconcilesHudEvenWhenOldCallbacksAreDelayed(bool stopAndStart)
    {
        using var rig = new RelayRig();
        rig.Replica.Start();
        using var first = await rig.AcceptReadyAsync();
        rig.AdvanceClock(60);
        rig.Replica.Tick(0.6);
        (await rig.NextAsync())();
        Assert.True(rig.IsStale(Game));
        Assert.True(rig.IsStale(Rm2027Topics.GlobalUnitStatus));

        await rig.SendGameAsync(first, 11);
        var oldFrame = await rig.NextAsync();
        if (stopAndStart)
            rig.Replica.Stop();
        else
            first.Dispose();
        var oldCleanup = await rig.NextAsync();
        if (stopAndStart)
            rig.Replica.Start();

        using var second = await rig.AcceptReadyAsync();
        Assert.False(rig.IsStale(Game));
        Assert.False(rig.IsStale(Rm2027Topics.GlobalUnitStatus));
        await rig.SendGameAsync(second, 22, ageMs: 60_000);
        (await rig.NextAsync())();
        Assert.True(rig.IsStale(Game));
        oldCleanup();
        oldFrame();
        Assert.True(rig.IsStale(Game));
        Assert.Equal(22, rig.Store.State.Red.Score);
    }

    [Fact]
    public async Task SnapshotAgeOnlyAppliesToTheImmediatelyFollowingMatchingFrame()
    {
        using var rig = new RelayRig();
        rig.Replica.Start();
        using var peer = await rig.AcceptReadyAsync();
        async Task AssertGameAsync(bool stale, int inlineAgeMs = 0)
        {
            await rig.SendGameAsync(peer, 7, inlineAgeMs);
            (await rig.NextAsync())();
            Assert.Equal(stale, rig.IsStale(Game));
        }

        await rig.SendAgeAsync(peer, Game);
        await AssertGameAsync(true);
        await AssertGameAsync(false);
        await rig.SendAgeAsync(peer, Rm2027Topics.GlobalUnitStatus);
        await AssertGameAsync(false);
        await rig.SendAgeAsync(peer, Game);
        await RelayProtocol.WriteFrameAsync(peer.GetStream(), RelayMessageType.Pong, Array.Empty<byte>(), rig.Token);
        await AssertGameAsync(false);
        await AssertGameAsync(true, inlineAgeMs: 60_000);
    }

    [Fact]
    public async Task ReplicaCountsMainThreadDispatchDelayTowardFreshnessImmediately()
    {
        using var rig = new RelayRig();
        rig.Replica.Start();
        using var peer = await rig.AcceptReadyAsync();
        await rig.SendGameAsync(peer, 22);
        var frame = await rig.NextAsync();

        // Advance the clock past GameStatus stale timeout before main-thread dispatch runs.
        rig.AdvanceClock(10);
        frame();
        Assert.Equal(22, rig.Store.State.Red.Score);
        Assert.True(rig.IsStale(Game));

        // A timely subsequent frame clears staleness immediately.
        await rig.SendGameAsync(peer, 23);
        (await rig.NextAsync())();
        Assert.Equal(23, rig.Store.State.Red.Score);
        Assert.False(rig.IsStale(Game));
    }

    private sealed class RelayRig : IMainThreadDispatcher, IDisposable
    {
        private readonly Channel<Action> _callbacks = Channel.CreateUnbounded<Action>();
        private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(10));
        private long _clockSeconds;
        private string _lastLease = string.Empty;
        public CancellationToken Token => _deadline.Token;
        public TcpListener Listener { get; } = new(IPAddress.Loopback, 0);
        public TerminalStore Store { get; } = new(new EventBus(), () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        public ReplicaTelemetrySource Replica { get; }

        public RelayRig()
        {
            Listener.Start();
            Replica = new ReplicaTelemetrySource(Store, this,
                ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Secondary),
                relayPort: ((IPEndPoint)Listener.LocalEndpoint).Port,
                clockSeconds: () => Interlocked.Read(ref _clockSeconds),
                onLeaseChanged: (owner, _) => _lastLease = owner);
        }

        public void Post(Action action) => _callbacks.Writer.TryWrite(action);
        public ValueTask<Action> NextAsync() => _callbacks.Reader.ReadAsync(Token);
        public bool IsStale(string topic) => Store.State.StaleTopics.TryGetValue(topic, out var stale) && stale;
        public void AdvanceClock(int seconds) => Interlocked.Add(ref _clockSeconds, seconds);

        public async Task<TcpClient> AcceptReadyAsync()
        {
            var peer = await Listener.AcceptTcpClientAsync(Token);
            var stream = peer.GetStream();
            var hello = await RelayProtocol.TryReadFrameAsync(stream, Token);
            Assert.Equal(RelayMessageType.Hello, hello?.Type);
            // An in-band barrier drains all lifecycle callbacks posted before this read loop.
            var marker = Guid.NewGuid().ToString("N");
            await RelayProtocol.WriteFrameAsync(stream, RelayMessageType.LeaseNotice,
                RelayProtocol.EncodeLeaseNotice(marker), Token);
            while (_lastLease != marker)
                (await NextAsync())();
            return peer;
        }

        public ValueTask SendGameAsync(TcpClient peer, uint score, int ageMs = 0) =>
            RelayProtocol.WriteFrameAsync(peer.GetStream(), RelayMessageType.DownlinkFrame,
                RelayProtocol.EncodeDownlinkFrame(Game, new GameStatus { RedScore = score }.ToByteArray(), ageMs), Token);

        public ValueTask SendAgeAsync(TcpClient peer, string topic) =>
            RelayProtocol.WriteFrameAsync(peer.GetStream(), RelayMessageType.SnapshotAge,
                RelayProtocol.EncodeDownlinkFrame(topic, Array.Empty<byte>(), 60_000), Token);

        public void Dispose()
        {
            Replica.Dispose();
            Listener.Stop();
            _deadline.Dispose();
        }
    }
}
