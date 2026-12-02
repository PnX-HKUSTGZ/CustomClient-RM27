using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Threading.Tasks;
using Google.Protobuf;
using RmClient.Core.Commands;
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
        public List<string> ExecutedCommands { get; } = new();

        public CommandDispatchResult PurchaseAmmo(int amount, int caliber)
        {
            ExecutedCommands.Add($"PurchaseAmmo:{amount}:{caliber}");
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
            ExecutedCommands.Add($"CustomControl:{data.Length}");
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
                  && store1.State.GetTeam(TeamSide.Red).FindRobot(3)!.Ammo == 88,
            TimeSpan.FromSeconds(4));

        // Replica #1 forwards PurchaseAmmo; duplicate from Primary within 1.5s is rejected.
        var resReplica = replica1.PurchaseAmmo(20, 17);
        Assert.True(resReplica.Accepted);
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
