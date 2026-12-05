using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using RmClient.Core.State;
using RmClient.Transport.Abstractions;
using RmClient.Transport.Mqtt;
using RmClient.Transport.MultiClient;
using RmClient.Transport.Protocol.Rm2027;
using RmClientDown;
using Xunit;

namespace RmClient.Transport.Tests;

public sealed class RelaySnapshotTests
{
    [Fact]
    public async Task AgedSnapshotStillPassesLegacyExactLengthCheck()
    {
        using var source = new Rm2027MqttTelemetrySource(new TerminalStore(), new ImmediateDispatcher());
        using var server = new LocalRelayServer(new CommandArbiter(source, "primary"), port: 0);
        var payload = new GameStatus { RedScore = 123 }.ToByteArray();
        server.BroadcastDownlink(Rm2027Topics.GameStatus, payload);
        await Task.Delay(30);
        server.Start();
        var frames = await ReadSnapshotAsync(server.BoundPort);
        var metadata = frames.FindIndex(frame => frame.Type == RelayMessageType.SnapshotAge);
        Assert.True(metadata >= 0);
        Assert.True(RelayProtocol.TryDecodeDownlinkFrame(frames[metadata].Payload, out var ageTopic, out var empty, out var age));
        Assert.Equal(Rm2027Topics.GameStatus, ageTopic);
        Assert.Empty(empty);
        Assert.True(age > 0);
        var legacy = frames[metadata + 1];
        Assert.Equal(RelayMessageType.DownlinkFrame, legacy.Type);
        var nameLength = BinaryPrimitives.ReadUInt16BigEndian(legacy.Payload);
        Assert.Equal(Rm2027Topics.GameStatus, Encoding.UTF8.GetString(legacy.Payload, 2, nameLength));
        var dataOffset = 2 + nameLength + 4;
        Assert.Equal(legacy.Payload.Length - dataOffset, BinaryPrimitives.ReadInt32BigEndian(legacy.Payload.AsSpan(dataOffset - 4)));
        Assert.Equal(payload, legacy.Payload[dataOffset..]);
    }

    [Fact]
    public async Task GraphicSnapshotRestoresOnlySurvivingFiguresBeyondStreamQueueCapacity()
    {
        using var source = new Rm2027MqttTelemetrySource(new TerminalStore(), new ImmediateDispatcher());
        using var server = new LocalRelayServer(new CommandArbiter(source, "primary"), port: 0);
        void Send(byte[] command) => server.BroadcastDownlink(Rm2027Topics.CustomByteBlock,
            new CustomByteBlock { Data = ByteString.CopyFrom(command) }.ToByteArray());

        Send(Figure(200, 1, 1));
        Send(new byte[] { 0, 1, 2, 0 });
        for (byte id = 1; id <= 140; id++) Send(Figure(id, 1, 0));
        Send(Figure(1, 3, 0));
        Send(Figure(142, 1, 1));
        Send(new byte[] { 0, 1, 1, 1 });
        Send(Figure(141, 1, 2, "old"));
        Send(Figure(141, 2, 2, "new"));
        foreach (var prefix in new[] { "PX", "PV" })
        {
            var data = Figure(1, 1, 0)[2..];
            data[0] = (byte)prefix[0];
            data[1] = (byte)prefix[1];
            Send(data);
        }
        server.BroadcastDownlink(Rm2027Topics.Event, new Event { EventId = 1 }.ToByteArray());
        server.Start();

        var frames = await ReadSnapshotAsync(server.BoundPort);
        var graphics = frames.Where(f => f.Type == RelayMessageType.DownlinkFrame).Select(frame =>
        {
            Assert.True(RelayProtocol.TryDecodeDownlinkFrame(frame.Payload, out var topic, out var bytes));
            Assert.Equal(Rm2027Topics.CustomByteBlock, topic);
            return CustomByteBlock.Parser.ParseFrom(bytes).Data.ToByteArray();
        }).ToList();
        Assert.Equal(new byte[] { 0, 1, 2, 0 }, graphics[0]);
        var byName = graphics.Skip(1).ToDictionary(g => (int)g[2]);
        Assert.Equal(Enumerable.Range(2, 140), byName.Keys.Order());
        Assert.Equal(Figure(141, 1, 2, "new"), byName[141]);
    }

    [Fact]
    public async Task LiveUpdateAtRegistrationFollowsSnapshotForTheSameTopic()
    {
        using var source = new Rm2027MqttTelemetrySource(new TerminalStore(), new ImmediateDispatcher());
        Action publish = () => { };
        using var server = new LocalRelayServer(new CommandArbiter(source, "primary"), port: 0,
            onTopologyChanged: (count, _) => { if (count == 1) publish(); });
        void Score(uint value) => server.BroadcastDownlink(Rm2027Topics.GameStatus, new GameStatus { RedScore = value }.ToByteArray());
        Score(100);
        publish = () => Score(101);
        server.Start();
        var frames = await ReadSnapshotAsync(server.BoundPort);
        var scores = new List<uint>();
        foreach (var f in frames.Where(f => f.Type == RelayMessageType.DownlinkFrame))
        {
            Assert.True(RelayProtocol.TryDecodeDownlinkFrame(f.Payload, out var topic, out var data));
            if (topic == Rm2027Topics.GameStatus) scores.Add(GameStatus.Parser.ParseFrom(data).RedScore);
        }
        Assert.Equal(new uint[] { 100, 101 }, scores);
    }

    [Fact]
    public async Task SnapshotMergesOptionalScalarsAndIndexedUnitUpdates()
    {
        using var source = new Rm2027MqttTelemetrySource(new TerminalStore(), new ImmediateDispatcher());
        using var server = new LocalRelayServer(new CommandArbiter(source, "primary"), port: 0);
        void Send(string topic, IMessage message) => server.BroadcastDownlink(topic, message.ToByteArray());
        Send(Rm2027Topics.GameStatus, new GameStatus { RedScore = 123, BlueScore = 80, IsPaused = true });
        Send(Rm2027Topics.GameStatus, new GameStatus { StageCountdownSec = 42, IsPaused = false });
        Send(Rm2027Topics.GlobalUnitStatus, new GlobalUnitStatus
        {
            BaseHealth = 1600,
            RobotHealth = { 250, 200 },
            RobotBullets = { 10, 20 },
        });
        Send(Rm2027Topics.GlobalUnitStatus, new GlobalUnitStatus { RobotHealth = { 0 }, RobotBullets = { -1, 18 } });
        Send(Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { RobotId = 3, MaxHealth = 300 });
        Send(Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { Level = 2 });
        Send(Rm2027Topics.RobotDynamicStatus, new RobotDynamicStatus { RemainingAmmo = 8 });
        Send(Rm2027Topics.RobotDynamicStatus, new RobotDynamicStatus { CurrentHealth = 150, RemainingAmmo = 0 });
        Send(Rm2027Topics.RobotPosition, new RobotPosition { RobotId = 3, X = 10, Y = 5 });
        Send(Rm2027Topics.RobotPosition, new RobotPosition { RobotId = 4, X = 20, Y = 6 });
        Send(Rm2027Topics.RobotPosition, new RobotPosition { RobotId = 3, Yaw = 45 });
        server.Start();

        var byTopic = DecodeSnapshot(await ReadSnapshotAsync(server.BoundPort)).ToLookup(x => x.Topic, x => x.Data);
        var game = GameStatus.Parser.ParseFrom(Assert.Single(byTopic[Rm2027Topics.GameStatus]));
        Assert.Equal(123u, game.RedScore);
        Assert.Equal(80u, game.BlueScore);
        Assert.Equal(42, game.StageCountdownSec);
        Assert.True(game.HasIsPaused);
        Assert.False(game.IsPaused);
        var units = GlobalUnitStatus.Parser.ParseFrom(Assert.Single(byTopic[Rm2027Topics.GlobalUnitStatus]));
        Assert.Equal(1600u, units.BaseHealth);
        Assert.Equal(new uint[] { 0, 200 }, units.RobotHealth.ToArray());
        Assert.Equal(new[] { 10, 18 }, units.RobotBullets.ToArray());
        var robot = RobotStaticStatus.Parser.ParseFrom(Assert.Single(byTopic[Rm2027Topics.RobotStaticStatus]));
        Assert.Equal(3u, robot.RobotId);
        Assert.Equal(300u, robot.MaxHealth);
        Assert.Equal(2u, robot.Level);
        var dynamicStatus = RobotDynamicStatus.Parser.ParseFrom(Assert.Single(byTopic[Rm2027Topics.RobotDynamicStatus]));
        Assert.Equal(150u, dynamicStatus.CurrentHealth);
        Assert.True(dynamicStatus.HasRemainingAmmo);
        Assert.Equal(0u, dynamicStatus.RemainingAmmo);
        var poses = byTopic[Rm2027Topics.RobotPosition].Select(p => RobotPosition.Parser.ParseFrom(p)).ToDictionary(p => p.RobotId);
        Assert.Equal(2, poses.Count);
        Assert.Equal(10f, poses[3].X);
        Assert.Equal(45f, poses[3].Yaw);
        Assert.Equal(20f, poses[4].X);
        Assert.False(poses[4].HasYaw);
    }

    [Fact]
    public void ActiveRobotChangeDoesNotMergeOldRobotFieldsIntoTheNewRobot()
    {
        var cache = new RelayTelemetrySnapshot();
        cache.Observe(Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { RobotId = 3, MaxHealth = 300 }.ToByteArray(), 10);
        cache.Observe(Rm2027Topics.RobotDynamicStatus, new RobotDynamicStatus { RemainingAmmo = 50 }.ToByteArray(), 11);
        cache.Observe(Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { RobotId = 103 }.ToByteArray(), 12);
        cache.Observe(Rm2027Topics.RobotDynamicStatus, new RobotDynamicStatus { CurrentHealth = 80 }.ToByteArray(), 13);
        var samples = cache.Capture();
        Assert.Equal(2, samples.Count);
        Assert.False(RobotStaticStatus.Parser.ParseFrom(samples[0].Payload).HasMaxHealth);
        Assert.False(RobotDynamicStatus.Parser.ParseFrom(samples[1].Payload).HasRemainingAmmo);
    }

    private static IEnumerable<(string Topic, byte[] Data)> DecodeSnapshot(IEnumerable<RelayFrame> frames)
    {
        foreach (var frame in frames.Where(f => f.Type == RelayMessageType.DownlinkFrame))
        {
            Assert.True(RelayProtocol.TryDecodeDownlinkFrame(frame.Payload, out var topic, out var data));
            yield return (topic, data);
        }
    }

    private static byte[] Figure(byte name, byte operation, byte layer, string? text = null)
    {
        var data = new byte[text is null ? 17 : 47];
        BinaryPrimitives.WriteUInt16LittleEndian(data, text is null ? (ushort)0x0101 : (ushort)0x0110);
        data[2] = name;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(5), (ushort)(operation | (layer << 6) | (text is null ? 0 : 7 << 3)));
        if (text is not null) Encoding.UTF8.GetBytes(text).CopyTo(data, 17);
        return data;
    }

    private static async Task<List<RelayFrame>> ReadSnapshotAsync(int port)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
        var stream = client.GetStream();
        await RelayProtocol.WriteFrameAsync(stream, RelayMessageType.Hello, RelayProtocol.EncodeHello("replica", "3"), deadline.Token);
        await RelayProtocol.WriteFrameAsync(stream, RelayMessageType.Ping, Array.Empty<byte>(), deadline.Token);
        var result = new List<RelayFrame>();
        while (true)
        {
            var frame = await RelayProtocol.TryReadFrameAsync(stream, deadline.Token);
            Assert.True(frame.HasValue);
            if (frame.Value.Type == RelayMessageType.Pong) return result;
            result.Add(frame.Value);
        }
    }
}
