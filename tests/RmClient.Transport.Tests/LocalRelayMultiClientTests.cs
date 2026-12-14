using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using RmClient.Core.Commands;
using RmClient.Core.Events.Commands;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Events.Tactical;
using RmClient.Core.Events;
using RmClient.Core.Settings;
using RmClient.Core.State;
using RmClient.Transport.Abstractions;
using RmClient.Transport.MultiClient;
using RmClient.Transport.Protocol.Rm2027;
using RmClientDown;
using Xunit;

namespace RmClient.Transport.Tests;

public sealed class LocalRelayMultiClientTests
{
    private sealed class StubLiveTransport : ICommandTransport
    {
        public bool IsLive => true;
        public ConcurrentQueue<string> ExecutedCommands { get; } = new();

        public CommandDispatchResult PurchaseAmmo(int amount, int caliber)
        {
            ExecutedCommands.Enqueue($"PurchaseAmmo:{amount}:{caliber}");
            return new CommandDispatchResult(true, $"已购买 {amount} 发 {caliber}mm");
        }

        public CommandDispatchResult RemoteExchange(RemoteExchangeKind kind) => new(true, "ok");
        public CommandDispatchResult SubmitMapMarker(NormalizedPoint position, MapMarkerKind kind, int receiverId, TeamSide activeTeam) => new(true, "ok");
        public CommandDispatchResult TriggerRune() => new(true, "ok");
        public CommandDispatchResult RequestRespawn(bool paid) => new(true, "ok");
        public CommandDispatchResult SendAssembly(int operation, int difficulty) => new(true, "ok");
        public CommandDispatchResult SendPerformanceSelection(int shooter, int chassis, int sentryControl) => new(true, "ok");
        public CommandDispatchResult SendSentryControl(int commandId) => new(true, "ok");
        public CommandDispatchResult SendDartCommand(int targetId, bool open, bool launchConfirm) => new(true, "ok");
        public CommandDispatchResult SendKeyboardMouse(int mouseX, int mouseY, int mouseZ, bool leftDown, bool rightDown, uint keyboardValue, bool midDown) => new(true, "ok");
        public CommandDispatchResult SendCustomControl(byte[] data)
        {
            ExecutedCommands.Enqueue($"CustomControl:{data.Length}");
            return new CommandDispatchResult(true, "ok");
        }
    }

    [Fact]
    public async Task RelayBroadcastsDownlinkAlignsLateReplicaExecutesCommandsAndIsolatesDisconnects()
    {
        var stubTransport = new StubLiveTransport();
        var primaryId = ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Primary);
        var arbiter = new CommandArbiter(stubTransport, primaryId.InstanceId);
        var primaryCommands = new ArbitratedCommandTransport(arbiter, primaryId.InstanceId);

        using var server = new LocalRelayServer(arbiter, port: 0, bindAddress: IPAddress.Loopback, leaseCheckIntervalMs: 50);
        server.Start();
        Assert.True(server.BoundPort > 0);

        // Broadcast cached frames BEFORE Replica #1 connects (late-join snapshot test).
        server.BroadcastDownlink(Rm2027Topics.GameStatus, new GameStatus
        {
            CurrentRound = 2,
            TotalRounds = 3,
            CurrentStage = 4,
            StageCountdownSec = 245,
            RedScore = 1800,
            BlueScore = 1500,
        }.ToByteArray());
        server.BroadcastDownlink(Rm2027Topics.RobotStaticStatus, new RobotStaticStatus
        {
            RobotId = 3,
            Level = 2,
            MaxHealth = 250,
            MaxHeat = 200,
        }.ToByteArray());
        server.BroadcastDownlink(Rm2027Topics.RobotDynamicStatus, new RobotDynamicStatus
        {
            CurrentHealth = 195,
            RemainingAmmo = 88,
            CurrentHeat = 42,
        }.ToByteArray());
        server.BroadcastDownlink(Rm2027Topics.TechCoreMotionStateSync, new TechCoreMotionStateSync
        {
            MaximumDifficultyLevel = 3,
            BasicState = 2,
            RemainTimeAll = 45,
        }.ToByteArray());
        server.BroadcastDownlink(Rm2027Topics.RobotInjuryStat, new RobotInjuryStat
        {
            TotalDamage = 120,
            SmallProjectileDamage = 90,
        }.ToByteArray());
        server.BroadcastDownlink(Rm2027Topics.PenaltyInfo, new PenaltyInfo
        {
            PenaltyType = 1,
            PenaltyEffectSec = 5,
            TotalPenaltyNum = 1,
        }.ToByteArray());

        var store1 = new TerminalStore(new EventBus(), () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        var identity1 = ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Secondary);
        using var replica1 = new ReplicaTelemetrySource(
            store1,
            new ImmediateDispatcher(),
            identity1,
            "127.0.0.1",
            server.BoundPort,
            commandTimeoutMs: 1200);
        replica1.Start();

        // Late-joining Replica immediately aligns snapshot state on first frames.
        await WaitUntilAsync(
            () => replica1.IsConnected
                  && store1.State.Red.Score == 1800
                  && store1.State.Blue.Score == 1500
                  && store1.State.GetTeam(TeamSide.Red).FindRobot(3)!.Health == 195
                  && store1.State.GetTeam(TeamSide.Red).FindRobot(3)!.Ammo == 88
                  && store1.State.TechCoreMotion.BasicState == 2
                  && store1.State.HasInjuryStat
                  && store1.State.InjuryStat.TotalDamage == 120,
            TimeSpan.FromSeconds(4));
        Assert.False(store1.State.HasPenalty);

        // Replica #1 forwards PurchaseAmmo (non-blocking); duplicate from Primary within 1.5s is rejected.
        var resReplica = replica1.PurchaseAmmo(20, 17);
        Assert.True(resReplica.Accepted);
        await WaitUntilAsync(() => stubTransport.ExecutedCommands.Count == 1, TimeSpan.FromSeconds(3));
        var resPrimaryDup = primaryCommands.PurchaseAmmo(20, 17);
        Assert.False(resPrimaryDup.Accepted);
        Assert.Equal(CommandArbiter.DuplicateCommandRejectedMessage, resPrimaryDup.Message);
        Assert.Single(stubTransport.ExecutedCommands);

        // Replica #1 acquires CustomControl lease and sends custom frame.
        Assert.True(await replica1.RequestCustomControlLeaseAsync(true));
        await WaitUntilAsync(() => replica1.IsLocalCustomControlOwner, TimeSpan.FromSeconds(3));
        Assert.True(replica1.SendCustomControl(new byte[] { 10, 20, 30, 40 }).Accepted);
        await WaitUntilAsync(() => stubTransport.ExecutedCommands.Count == 2, TimeSpan.FromSeconds(3));

        // Connect Replica #2, then abruptly dispose Replica #1 and burst frames; Replica #2 must keep receiving.
        var store2 = new TerminalStore(new EventBus(), () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        var identity2 = ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Secondary);
        using var replica2 = new ReplicaTelemetrySource(
            store2,
            new ImmediateDispatcher(),
            identity2,
            "127.0.0.1",
            server.BoundPort,
            commandTimeoutMs: 1200);
        replica2.Start();

        await WaitUntilAsync(() => replica2.IsConnected && store2.State.Red.Score == 1800, TimeSpan.FromSeconds(4));

        replica1.Dispose();
        await WaitUntilAsync(() => server.ConnectedReplicaCount == 1 && arbiter.CustomControlOwnerId == primaryId.InstanceId, TimeSpan.FromSeconds(4));

        var updatedGame = new GameStatus { RedScore = 2400, BlueScore = 1900, StageCountdownSec = 180 }.ToByteArray();
        for (var i = 0; i < 20; i++)
        {
            server.BroadcastDownlink(Rm2027Topics.GameStatus, updatedGame);
        }

        await WaitUntilAsync(() => store2.State.Red.Score == 2400 && store2.State.Blue.Score == 1900, TimeSpan.FromSeconds(4));

        replica2.Stop();
        server.Stop();
    }

    [Fact]
    public async Task Replica_DiscreteCommand_DoesNotBlock_AndPublishesAsyncAndTimeoutFeedback()
    {
        var stubTransport = new StubLiveTransport();
        var primaryId = ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Primary);
        var arbiter = new CommandArbiter(stubTransport, primaryId.InstanceId);

        using var server = new LocalRelayServer(arbiter, 0, IPAddress.Loopback);
        server.Start();

        var bus = new EventBus();
        var feedbacks = new List<CommandFeedbackEvent>();
        bus.Subscribe<CommandFeedbackEvent>(e => feedbacks.Add(e));
        var store = new TerminalStore(bus, () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        var identity = ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Secondary);
        using var replica = new ReplicaTelemetrySource(
            store,
            new ImmediateDispatcher(),
            identity,
            "127.0.0.1",
            server.BoundPort,
            commandTimeoutMs: 150);
        replica.Start();
        await WaitUntilAsync(() => replica.IsConnected, TimeSpan.FromSeconds(3));

        var sw = Stopwatch.StartNew();
        var res = replica.PurchaseAmmo(10, 17);
        sw.Stop();
        Assert.True(res.Accepted);
        Assert.True(sw.ElapsedMilliseconds < 100, $"Expected non-blocking call, took {sw.ElapsedMilliseconds}ms");

        await WaitUntilAsync(() => feedbacks.Any(f => f.Accepted && f.Message.Contains("主端已受理")), TimeSpan.FromSeconds(3));

        // Stop server so next command times out without response
        server.Stop();
        // Force timeout test with a fresh replica whose server never replies
        using var silentListener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        silentListener.Start();
        var silentPort = ((IPEndPoint)silentListener.LocalEndpoint).Port;
        var silentAccept = silentListener.AcceptTcpClientAsync();

        var bus2 = new EventBus();
        var feedbacks2 = new List<CommandFeedbackEvent>();
        bus2.Subscribe<CommandFeedbackEvent>(e => feedbacks2.Add(e));
        var store2 = new TerminalStore(bus2, () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        using var replica2 = new ReplicaTelemetrySource(
            store2,
            new ImmediateDispatcher(),
            identity,
            "127.0.0.1",
            silentPort,
            commandTimeoutMs: 120);
        replica2.Start();
        using var acceptedClient = await silentAccept;
        await WaitUntilAsync(() => replica2.IsConnected, TimeSpan.FromSeconds(3));

        var timeoutRes = replica2.PurchaseAmmo(5, 17);
        Assert.True(timeoutRes.Accepted);
        await WaitUntilAsync(() => feedbacks2.Any(f => !f.Accepted && f.Message.Contains("结果未知")), TimeSpan.FromSeconds(3));

        replica2.Stop();
        replica.Stop();
    }

    [Fact]
    public async Task PrimaryCache_FiltersTriggeredTopics_AndReplicaDetectsStaleness()
    {
        var stubTransport = new StubLiveTransport();
        var primaryId = ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Primary);
        var arbiter = new CommandArbiter(stubTransport, primaryId.InstanceId);

        using var server = new LocalRelayServer(arbiter, 0, IPAddress.Loopback);
        server.Start();

        server.BroadcastDownlink(Rm2027Topics.GameStatus, new GameStatus { RedScore = 777, BlueScore = 333, StageCountdownSec = 100 }.ToByteArray());
        server.BroadcastDownlink(Rm2027Topics.Event, new Event { EventId = 99, Param = "triggered" }.ToByteArray());

        var nowSec = 100.0;
        var store = new TerminalStore(new EventBus(), () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        var identity = ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Secondary);
        using var replica = new ReplicaTelemetrySource(
            store,
            new ImmediateDispatcher(),
            identity,
            "127.0.0.1",
            server.BoundPort,
            clockSeconds: () => nowSec);
        replica.Start();

        await WaitUntilAsync(() => replica.IsConnected && store.State.Red.Score == 777, TimeSpan.FromSeconds(4));
        Assert.DoesNotContain(store.State.Events, e => e.Contains("triggered"));

        nowSec += 10.0;
        replica.Tick(0.6);
        Assert.True(store.State.StaleTopics.TryGetValue(Rm2027Topics.GameStatus, out var isStale) && isStale);

        replica.Stop();
        server.Stop();
    }

    [Fact]
    public async Task ReplicaCanSubmitTheFirstCommandFromItsConnectedNotification()
    {
        var bus = new EventBus();
        var store = new TerminalStore(bus);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var replica = new ReplicaTelemetrySource(
            store, new ImmediateDispatcher(), ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Secondary),
            relayPort: ((IPEndPoint)listener.LocalEndpoint).Port);
        var queued = new TaskCompletionSource<CommandDispatchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = bus.Subscribe<ConnectionStatusChangedEvent>(e =>
        {
            if (e.Connected)
            {
                queued.TrySetResult(replica.PurchaseAmmo(10, 17));
            }
        });

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        replica.Start();
        using var client = await listener.AcceptTcpClientAsync(deadline.Token);
        var stream = client.GetStream();
        var hello = await RelayProtocol.TryReadFrameAsync(stream, deadline.Token);
        Assert.Equal(RelayMessageType.Hello, hello?.Type);
        Assert.True((await queued.Task.WaitAsync(deadline.Token)).Accepted);
        var request = await RelayProtocol.TryReadFrameAsync(stream, deadline.Token);
        Assert.Equal(RelayMessageType.CommandRequest, request?.Type);
    }

    [Fact]
    public async Task ReplicaOnlyPublishesMapMarkerAfterPrimaryAcceptsIt()
    {
        var bus = new EventBus();
        var store = new TerminalStore(bus, () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var replica = new ReplicaTelemetrySource(
            store, new ImmediateDispatcher(), ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Secondary),
            relayPort: ((IPEndPoint)listener.LocalEndpoint).Port,
            commandTimeoutMs: 3000);
        var commands = new TerminalCommands(store);
        commands.SetTransport(replica);
        var feedback = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var feedbackSubscription = bus.Subscribe<CommandFeedbackEvent>(e =>
        {
            if (e.Message.StartsWith("主端已受理", StringComparison.Ordinal)
                || e.Message.StartsWith("主端拒绝", StringComparison.Ordinal))
            {
                feedback.TrySetResult(e.Accepted);
            }
        });
        var markerCount = 0;
        using var markerSubscription = bus.Subscribe<MapMarkerSubmittedEvent>(_ => Interlocked.Increment(ref markerCount));

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        replica.Start();
        using var client = await listener.AcceptTcpClientAsync(deadline.Token);
        var stream = client.GetStream();
        var hello = await RelayProtocol.TryReadFrameAsync(stream, deadline.Token);
        Assert.Equal(RelayMessageType.Hello, hello?.Type);
        await WaitUntilAsync(() => replica.IsConnected, TimeSpan.FromSeconds(2));

        foreach (var acceptedByPrimary in new[] { false, true })
        {
            feedback = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(commands.SubmitMapMarker(new NormalizedPoint(0.5f, 0.5f), MapMarkerKind.Alert, TerminalCommands.TeamReceiver));
            var request = await RelayProtocol.TryReadFrameAsync(stream, deadline.Token);
            Assert.Equal(RelayMessageType.CommandRequest, request?.Type);
            Assert.True(RelayProtocol.TryDecodeCommandRequest(request!.Value.Payload, out var envelope));
            Assert.Equal(0, Volatile.Read(ref markerCount));

            await RelayProtocol.WriteFrameAsync(stream, RelayMessageType.CommandResponse,
                RelayProtocol.EncodeCommandResponse(envelope!.CorrelationId, acceptedByPrimary, "test"), deadline.Token);
            Assert.Equal(acceptedByPrimary, await feedback.Task.WaitAsync(deadline.Token));
            Assert.Equal(acceptedByPrimary ? 1 : 0, Volatile.Read(ref markerCount));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplicaReportsLatePrimaryResponseAfterUnknownResult(bool acceptedByPrimary)
    {
        var bus = new EventBus();
        var store = new TerminalStore(bus);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var replica = new ReplicaTelemetrySource(
            store, new ImmediateDispatcher(), ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Secondary),
            relayPort: ((IPEndPoint)listener.LocalEndpoint).Port,
            commandTimeoutMs: 600);
        var timeout = new TaskCompletionSource<CommandFeedbackEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reported = new TaskCompletionSource<CommandFeedbackEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var feedbackSubscription = bus.Subscribe<CommandFeedbackEvent>(e =>
        {
            if (e.Message.Contains("结果未知", StringComparison.Ordinal))
            {
                timeout.TrySetResult(e);
            }
            if (e.Message.Contains("迟到回执", StringComparison.Ordinal))
            {
                reported.TrySetResult(e);
            }
        });

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        replica.Start();
        using var client = await listener.AcceptTcpClientAsync(deadline.Token);
        var stream = client.GetStream();
        Assert.Equal(RelayMessageType.Hello, (await RelayProtocol.TryReadFrameAsync(stream, deadline.Token))?.Type);
        await WaitUntilAsync(() => replica.IsConnected, TimeSpan.FromSeconds(2));
        Assert.True(replica.PurchaseAmmo(10, 17).Accepted);
        var request = await RelayProtocol.TryReadFrameAsync(stream, deadline.Token);
        Assert.Equal(RelayMessageType.CommandRequest, request?.Type);
        Assert.True(RelayProtocol.TryDecodeCommandRequest(request!.Value.Payload, out var envelope));

        var unknown = await timeout.Task.WaitAsync(deadline.Token);
        Assert.False(unknown.Accepted);
        Assert.Contains(envelope!.CorrelationId, unknown.Message);
        await RelayProtocol.WriteFrameAsync(stream, RelayMessageType.CommandResponse,
            RelayProtocol.EncodeCommandResponse(envelope.CorrelationId, acceptedByPrimary, "test"), deadline.Token);

        var final = await reported.Task.WaitAsync(deadline.Token);
        Assert.Equal(acceptedByPrimary, final.Accepted);
        Assert.Contains(envelope.CorrelationId, final.Message);
    }

    [Fact]
    public async Task DuplicateConnectionDoesNotReleaseTheRegisteredReplicasLease()
    {
        var arbiter = new CommandArbiter(new StubLiveTransport(), "primary", clockSeconds: () => 1);
        using var server = new LocalRelayServer(arbiter, port: 0);
        server.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        using var owner = new TcpClient();
        await owner.ConnectAsync(IPAddress.Loopback, server.BoundPort, deadline.Token);
        var stream = owner.GetStream();
        var hello = RelayProtocol.EncodeHello("secondary", "3");
        await RelayProtocol.WriteFrameAsync(stream, RelayMessageType.Hello, hello, deadline.Token);
        Assert.Equal(RelayMessageType.LeaseNotice, (await RelayProtocol.TryReadFrameAsync(stream, deadline.Token))?.Type);
        await RelayProtocol.WriteFrameAsync(stream, RelayMessageType.LeaseRequest,
            RelayProtocol.EncodeLeaseRequest("secondary", true), deadline.Token);
        var lease = await RelayProtocol.TryReadFrameAsync(stream, deadline.Token);
        while (lease?.Type == RelayMessageType.DownlinkFrame)
            lease = await RelayProtocol.TryReadFrameAsync(stream, deadline.Token);
        Assert.Equal(RelayMessageType.LeaseNotice, lease?.Type);
        Assert.Equal("secondary", arbiter.CustomControlOwnerId);

        using var duplicate = new TcpClient();
        await duplicate.ConnectAsync(IPAddress.Loopback, server.BoundPort, deadline.Token);
        await RelayProtocol.WriteFrameAsync(duplicate.GetStream(), RelayMessageType.Hello, hello, deadline.Token);
        Assert.Null(await RelayProtocol.TryReadFrameAsync(duplicate.GetStream(), deadline.Token));
        Assert.Equal(1, server.ConnectedReplicaCount);
        Assert.Equal("secondary", arbiter.CustomControlOwnerId);

        owner.Dispose();
        await WaitUntilAsync(() => server.ConnectedReplicaCount == 0, TimeSpan.FromSeconds(3));
        Assert.Equal("primary", arbiter.CustomControlOwnerId);

        using var reconnected = new TcpClient();
        await reconnected.ConnectAsync(IPAddress.Loopback, server.BoundPort, deadline.Token);
        var reconnectedStream = reconnected.GetStream();
        await RelayProtocol.WriteFrameAsync(reconnectedStream, RelayMessageType.Hello, hello, deadline.Token);
        Assert.Equal(RelayMessageType.LeaseNotice, (await RelayProtocol.TryReadFrameAsync(reconnectedStream, deadline.Token))?.Type);
        await RelayProtocol.WriteFrameAsync(reconnectedStream, RelayMessageType.LeaseRequest,
            RelayProtocol.EncodeLeaseRequest("secondary", true), deadline.Token);
        await WaitUntilAsync(() => arbiter.CustomControlOwnerId == "secondary", TimeSpan.FromSeconds(2));
        server.Stop();
        Assert.Equal(0, server.ConnectedReplicaCount);
        Assert.Equal("primary", arbiter.CustomControlOwnerId);
    }

    [Fact]
    public async Task PrimaryRejectsExpiredCommandBeforeForwarding()
    {
        var stubTransport = new StubLiveTransport();
        var primaryId = ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Primary);
        using var server = new LocalRelayServer(new CommandArbiter(stubTransport, primaryId.InstanceId), 0, IPAddress.Loopback);
        server.Start();

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.BoundPort, deadline.Token);
        var stream = client.GetStream();
        var replicaId = ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Secondary);
        await RelayProtocol.WriteFrameAsync(stream, RelayMessageType.Hello,
            RelayProtocol.EncodeHello(replicaId.InstanceId, replicaId.RobotId), deadline.Token);
        Assert.Equal(RelayMessageType.LeaseNotice, (await RelayProtocol.TryReadFrameAsync(stream, deadline.Token))?.Type);

        var graphicReset = await RelayProtocol.TryReadFrameAsync(stream, deadline.Token);
        Assert.Equal(RelayMessageType.DownlinkFrame, graphicReset?.Type);
        Assert.True(RelayProtocol.TryDecodeDownlinkFrame(graphicReset!.Value.Payload, out var resetTopic, out _));
        Assert.Equal(Rm2027Topics.CustomByteBlock, resetTopic);

        var aged = new CommandEnvelope("aged", CommandArbiter.BuildPurchaseAmmoKey(10, 17), replicaId.InstanceId,
            RelayCommandKind.PurchaseAmmo, RelayProtocol.EncodePurchaseAmmoPayload(10, 17),
            DateTimeOffset.UtcNow.AddSeconds(-10).ToUnixTimeMilliseconds());
        await RelayProtocol.WriteFrameAsync(stream, RelayMessageType.CommandRequest,
            RelayProtocol.EncodeCommandRequest(aged), deadline.Token);
        var oldResponse = await RelayProtocol.TryReadFrameAsync(stream, deadline.Token);
        Assert.Equal(RelayMessageType.CommandResponse, oldResponse?.Type);
        Assert.True(RelayProtocol.TryDecodeCommandResponse(oldResponse!.Value.Payload, out _, out var accepted, out var reason));
        Assert.False(accepted);
        Assert.Contains("未执行", reason);
        Assert.Empty(stubTransport.ExecutedCommands);

        var fresh = aged with { CorrelationId = "fresh", SentAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        await RelayProtocol.WriteFrameAsync(stream, RelayMessageType.CommandRequest,
            RelayProtocol.EncodeCommandRequest(fresh), deadline.Token);
        var freshResponse = await RelayProtocol.TryReadFrameAsync(stream, deadline.Token);
        Assert.Equal(RelayMessageType.CommandResponse, freshResponse?.Type);
        Assert.True(RelayProtocol.TryDecodeCommandResponse(freshResponse!.Value.Payload, out _, out accepted, out _));
        Assert.True(accepted);
        Assert.Single(stubTransport.ExecutedCommands);
    }

    [Fact]
    public async Task RelayOutboxSkipsExpiredAndCancelledCommandsBeforeWriting()
    {
        var outbox = new RelayOutboundQueue(controlCapacity: 3, streamCapacity: 1);
        var expired = new ReplicaTelemetrySource.PendingCommand("expired", 0, null);
        var cancelled = new ReplicaTelemetrySource.PendingCommand("cancelled", 5000, null);
        using var expiredTimer = expired.TimeoutCts;
        using var cancelledTimer = cancelled.TimeoutCts;
        Assert.True(outbox.TryWriteControl(new byte[] { 1 }, expired.TryBeginSend));
        Assert.True(outbox.TryWriteControl(new byte[] { 2 }, cancelled.TryBeginSend));
        Assert.True(outbox.TryWriteControl(new byte[] { 3 }));
        Assert.True(cancelled.CancelBeforeSend());
        outbox.Complete();

        var sent = new List<byte>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var frame in outbox.ReadAllAsync(deadline.Token))
        {
            sent.Add(frame[0]);
        }

        Assert.Equal(new byte[] { 3 }, sent);
    }

    [Fact]
    public async Task RelayOutboxReservesControlCapacityDuringStreamOverflow()
    {
        var outbox = new RelayOutboundQueue(controlCapacity: 2, streamCapacity: 2);
        Assert.True(outbox.TryWriteStream(new byte[] { 1 }));
        Assert.True(outbox.TryWriteControl(new byte[] { 10 }));
        Assert.True(outbox.TryWriteControl(new byte[] { 11 }));
        Assert.True(outbox.TryWriteStream(new byte[] { 2 }));
        Assert.True(outbox.TryWriteStream(new byte[] { 3 }));
        Assert.False(outbox.TryWriteBestEffort(new byte[] { 99 }));
        Assert.False(outbox.TryWriteControl(new byte[] { 12 }));

        outbox.Complete();
        Assert.False(outbox.TryWriteControl(new byte[] { 13 }));
        Assert.False(outbox.TryWriteStream(new byte[] { 4 }));
        var sent = new List<byte>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var frame in outbox.ReadAllAsync(deadline.Token))
        {
            sent.Add(frame[0]);
        }

        Assert.Equal(new byte[] { 10, 11, 2, 3 }, sent);
    }

    [Fact]
    public async Task ReplicaSendCustomControlRejectsPayloadsOver60BytesAnd64KbWithoutThrowing()
    {
        var stubTransport = new StubLiveTransport();
        var primaryId = ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Primary);
        var arbiter = new CommandArbiter(stubTransport, primaryId.InstanceId);
        using var server = new LocalRelayServer(arbiter, 0, IPAddress.Loopback);
        server.Start();

        var replicaStore = new TerminalStore();
        var replicaId = ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Secondary);
        var dispatcher = new ImmediateDispatcher();
        using var replica = new ReplicaTelemetrySource(
            replicaStore,
            dispatcher,
            replicaId,
            "127.0.0.1",
            server.BoundPort);
        replica.Start();

        await WaitUntilAsync(() => replica.IsConnected, TimeSpan.FromSeconds(2));
        Assert.True(await replica.RequestCustomControlLeaseAsync(true));
        await WaitUntilAsync(() => replica.IsLocalCustomControlOwner, TimeSpan.FromSeconds(2));

        var overLimit61 = replica.SendCustomControl(new byte[61]);
        Assert.False(overLimit61.Accepted);

        var overFrame70Kb = replica.SendCustomControl(new byte[70 * 1024]);
        Assert.False(overFrame70Kb.Accepted);
        Assert.Empty(stubTransport.ExecutedCommands);
    }

    [Fact]
    public async Task OversizedDownlinkFrameDoesNotPoisonServerSnapshot()
    {
        var stubTransport = new StubLiveTransport();
        var primaryId = ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Primary);
        using var server = new LocalRelayServer(new CommandArbiter(stubTransport, primaryId.InstanceId), 0, IPAddress.Loopback);
        server.Start();

        var validPayload = new GameStatus { CurrentRound = 2, CurrentStage = 4, StageCountdownSec = 180 }.ToByteArray();
        server.BroadcastDownlink(Rm2027Topics.GameStatus, validPayload);
        server.BroadcastDownlink(Rm2027Topics.GameStatus, new byte[RelayProtocol.MaxFrameLength + 128]);

        var replicaStore = new TerminalStore();
        var replicaId = ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Secondary);
        using var replica = new ReplicaTelemetrySource(
            replicaStore,
            new ImmediateDispatcher(),
            replicaId,
            "127.0.0.1",
            server.BoundPort);
        replica.Start();

        await WaitUntilAsync(() => replicaStore.State.RoundIndex == 2 && replicaStore.State.RemainingSeconds == 180, TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task LateJoiningReplicaReceivesCachedTriggeredSyncTopicsSnapshot()
    {
        var stubTransport = new StubLiveTransport();
        var primaryId = ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Primary);
        using var server = new LocalRelayServer(new CommandArbiter(stubTransport, primaryId.InstanceId), 0, IPAddress.Loopback);
        server.Start();

        server.BroadcastDownlink(Rm2027Topics.RobotRespawnStatus, new RobotRespawnStatus
        {
            IsPendingRespawn = true,
            CurrentRespawnProgress = 42,
            TotalRespawnProgress = 100,
            CanFreeRespawn = true,
            GoldCostForRespawn = 120,
            CanPayForRespawn = true,
        }.ToByteArray());
        server.BroadcastDownlink(Rm2027Topics.RuneStatusSync, new RuneStatusSync
        {
            RuneStatus = 2,
            ActivatedArms = 3,
            AverageRings = 7.5f,
        }.ToByteArray());
        server.BroadcastDownlink(Rm2027Topics.SentryStatusSync, new SentryStatusSync
        {
            PostureId = 2,
            IsWeakened = true,
        }.ToByteArray());

        var replicaStore = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        var replicaId = ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Secondary);
        using var replica = new ReplicaTelemetrySource(
            replicaStore,
            new ImmediateDispatcher(),
            replicaId,
            "127.0.0.1",
            server.BoundPort);
        replica.Start();

        await WaitUntilAsync(() =>
            replicaStore.State.IsPendingRespawn
            && replicaStore.State.RespawnProgress == 42
            && replicaStore.State.Rune.RuneStatus == 2
            && replicaStore.State.Sentry.PostureId == 2,
            TimeSpan.FromSeconds(3));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (condition())
            {
                return;
            }
            await Task.Delay(25).ConfigureAwait(false);
        }
        throw new TimeoutException($"Condition not satisfied within {timeout.TotalSeconds:F1}s.");
    }
}
