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

    [Fact]
    public void SnapshotMergesSyncStatusMessagesAcrossPartialUpdates()
    {
        var cache = new RelayTelemetrySnapshot();
        cache.Observe(Rm2027Topics.RuneStatusSync, new RuneStatusSync { RuneStatus = 2, ActivatedArms = 3 }.ToByteArray(), 10);
        cache.Observe(Rm2027Topics.RuneStatusSync, new RuneStatusSync { AverageRings = 8.5f }.ToByteArray(), 11);
        cache.Observe(Rm2027Topics.SentryStatusSync, new SentryStatusSync { PostureId = 2 }.ToByteArray(), 12);
        cache.Observe(Rm2027Topics.SentryStatusSync, new SentryStatusSync { IsPowered = true }.ToByteArray(), 13);

        var byTopic = cache.Capture().ToDictionary(s => s.Topic, s => s.Payload);
        var rune = RuneStatusSync.Parser.ParseFrom(byTopic[Rm2027Topics.RuneStatusSync]);
        Assert.Equal(2u, rune.RuneStatus);
        Assert.Equal(3u, rune.ActivatedArms);
        Assert.Equal(8.5f, rune.AverageRings);

        var sentry = SentryStatusSync.Parser.ParseFrom(byTopic[Rm2027Topics.SentryStatusSync]);
        Assert.Equal(2u, sentry.PostureId);
        Assert.True(sentry.IsPowered);
    }

    [Fact]
    public void PartialAxisRobotPositionPreservesMissingAxisInSnapshot()
    {
        var cache = new RelayTelemetrySnapshot();
        cache.Observe(Rm2027Topics.RobotPosition, new RobotPosition { RobotId = 3, X = 10f, Y = 5f }.ToByteArray(), 10);
        cache.Observe(Rm2027Topics.RobotPosition, new RobotPosition { RobotId = 3, X = 14f }.ToByteArray(), 11);
        var sample = Assert.Single(cache.Capture());
        var pos = RobotPosition.Parser.ParseFrom(sample.Payload);
        Assert.Equal(14f, pos.X);
        Assert.True(pos.HasY);
        Assert.Equal(5f, pos.Y);
    }

    [Fact]
    public void PerspectiveFlipMirrorsOutpostControlStatesWhileKeepingAbsoluteFieldSides()
    {
        var cache = new RelayTelemetrySnapshot();
        cache.Observe(Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { RobotId = 3 }.ToByteArray(), 1);
        cache.Observe(Rm2027Topics.GlobalUnitStatus, new GlobalUnitStatus
        {
            BaseHealth = 4800,
            EnemyBaseHealth = 3200,
            BaseShield = 2,
            EnemyBaseShield = 1,
            OutpostRHealth = 1100,
            OutpostRStatus = 2, // Red ally temporary -> Blue enemy temporary (3)
            OutpostBHealth = 900,
            OutpostBStatus = 4, // Red enemy full -> Blue ally full (1)
        }.ToByteArray(), 2);
        cache.Observe(Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { RobotId = 103 }.ToByteArray(), 3);

        var sample = Assert.Single(cache.Capture(), s => s.Topic == Rm2027Topics.GlobalUnitStatus);
        var flipped = GlobalUnitStatus.Parser.ParseFrom(sample.Payload);
        Assert.Equal(3200u, flipped.BaseHealth);
        Assert.Equal(4800u, flipped.EnemyBaseHealth);
        Assert.Equal(1u, flipped.BaseShield);
        Assert.Equal(2u, flipped.EnemyBaseShield);
        Assert.Equal(1100u, flipped.OutpostRHealth);
        Assert.Equal(3u, flipped.OutpostRStatus);
        Assert.Equal(900u, flipped.OutpostBHealth);
        Assert.Equal(1u, flipped.OutpostBStatus);
    }

    [Fact]
    public void SnapshotPreservesLatestHealthAndAmmoAcrossTopics()
    {
        var cache = new RelayTelemetrySnapshot();
        var primary = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState());
        var secondary = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState());

        void Receive(string topic, IMessage update, long timestamp)
        {
            Rm2027DownlinkMapper.Apply(primary, update);
            cache.Observe(topic, update.ToByteArray(), timestamp);
        }

        Receive(Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { RobotId = 3, MaxHealth = 300 }, 1);
        Receive(Rm2027Topics.RobotDynamicStatus, new RobotDynamicStatus { CurrentHealth = 200, RemainingAmmo = 120 }, 2);
        Receive(Rm2027Topics.GlobalUnitStatus, new GlobalUnitStatus
        {
            RobotHealth = { 210, 150, 250, 300, 220, 240, 250, 300 },
            RobotBullets = { 10, 45, 20, 30 },
        }, 3);
        Receive(Rm2027Topics.RobotDynamicStatus, new RobotDynamicStatus { CurrentExperience = 2 }, 4);

        foreach (var sample in cache.Capture())
        {
            Assert.True(Rm2027Codec.TryDecodeDownlink(sample.Topic, sample.Payload, RadarWireFormat.NestedMessage, out var msg, out _));
            Rm2027DownlinkMapper.Apply(secondary, msg!);
        }

        Assert.Equal(150, primary.State.GetActiveRobot()!.Health);
        Assert.Equal(45, primary.State.GetActiveRobot()!.Ammo);
        Assert.Equal(primary.State.GetActiveRobot()!.Health, secondary.State.GetActiveRobot()!.Health);
        Assert.Equal(primary.State.GetActiveRobot()!.Ammo, secondary.State.GetActiveRobot()!.Ammo);

        // Explicit AliveState == 2 (dead) must win over earlier cached non-zero health.
        Receive(Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { AliveState = 2 }, 5);
        var secondaryAfterDeath = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState());
        foreach (var sample in cache.Capture())
        {
            Assert.True(Rm2027Codec.TryDecodeDownlink(sample.Topic, sample.Payload, RadarWireFormat.NestedMessage, out var msg, out _));
            Rm2027DownlinkMapper.Apply(secondaryAfterDeath, msg!);
        }
        Assert.Equal(0, primary.State.GetActiveRobot()!.Health);
        Assert.Equal(0, secondaryAfterDeath.State.GetActiveRobot()!.Health);
    }

    [Fact]
    public void SnapshotIgnoresInvalidPositionRobotIdAndNonFiniteCoordsLikePrimary()
    {
        var cache = new RelayTelemetrySnapshot();
        cache.Observe(Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { RobotId = 3 }.ToByteArray(), 1);
        cache.Observe(Rm2027Topics.RobotPosition, new RobotPosition { RobotId = 3, X = 10f, Y = 5f }.ToByteArray(), 2);
        cache.Observe(Rm2027Topics.RobotPosition, new RobotPosition { RobotId = 100, X = 14f }.ToByteArray(), 3);
        cache.Observe(Rm2027Topics.RobotPosition, new RobotPosition { RobotId = 3, X = float.NaN }.ToByteArray(), 4);

        var sample = Assert.Single(cache.Capture(), s => s.Topic == Rm2027Topics.RobotPosition);
        Assert.Equal(10f, RobotPosition.Parser.ParseFrom(sample.Payload).X);
    }

    [Fact]
    public void GraphicSnapshot_MoveToFullTargetLayer_PreservesOriginalFigure()
    {
        var snapshot = new RelayGraphicSnapshot();
        byte[] BuildFigure(uint name, byte op, byte layer)
        {
            var data = new byte[17];
            BinaryPrimitives.WriteUInt16LittleEndian(data, 0x0101);
            data[2] = (byte)(name & 0xFF);
            data[3] = (byte)((name >> 8) & 0xFF);
            data[4] = (byte)((name >> 16) & 0xFF);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(5), (ushort)(op | (layer << 6)));
            return new CustomByteBlock { Data = ByteString.CopyFrom(data) }.ToByteArray();
        }

        Assert.True(snapshot.Observe(BuildFigure(999, 1, 1)));
        for (uint i = 1; i <= 256; i++)
        {
            Assert.True(snapshot.Observe(BuildFigure(i, 1, 2)));
        }

        // Moving 999 from layer 1 to full layer 2 must fail atomically and preserve 999 in layer 1.
        Assert.False(snapshot.Observe(BuildFigure(999, 2, 2)));
        var frames = snapshot.Capture();
        Assert.Equal(1 + 257, frames.Count); // ClearFrame + 1 in layer 1 + 256 in layer 2
    }

    [Fact]
    public void SettlementCannotLeakAcrossStagesOrRoundsOnLateJoin()
    {
        var end = new GameStatus { CurrentRound = 1, CurrentStage = 5, GameResult = 2, EndReason = 2 };
        var topic = Rm2027Topics.GameStatus;
        foreach (var next in new[]
        {
            new GameStatus { CurrentRound = 2 },
            new GameStatus { CurrentStage = 4, GameResult = 0, EndReason = 3 },
            new GameStatus { CurrentRound = 2, CurrentStage = 5 },
        })
        {
            var (primary, secondary) = ReplaySnapshot((topic, end), (topic, next),
                (topic, new GameStatus { CurrentStage = 5, BlueScore = 8 }));
            foreach (var state in new[] { primary, secondary })
            {
                Assert.Equal(255, state.GameResult);
                Assert.Equal(255, state.EndReason);
                Assert.Equal(8, state.Blue.Score);
            }
        }

        var (live, replay) = ReplaySnapshot((topic, end), (topic, new GameStatus { BlueScore = 8 }));
        Assert.Equal(2, live.EndReason);
        Assert.Equal(2, replay.GameResult);
    }

    private static (MatchState Primary, MatchState Secondary) ReplaySnapshot(params (string Topic, IMessage Message)[] events)
    {
        var cache = new RelayTelemetrySnapshot();
        var primary = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState());
        var secondary = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState());
        long order = 0;
        foreach (var (topic, message) in events)
        {
            Rm2027DownlinkMapper.Apply(primary, message);
            cache.Observe(topic, message.ToByteArray(), ++order);
        }
        foreach (var sample in cache.Capture())
        {
            Assert.True(Rm2027Codec.TryDecodeDownlink(sample.Topic, sample.Payload, RadarWireFormat.NestedMessage, out var msg, out _));
            Rm2027DownlinkMapper.Apply(secondary, msg!);
        }
        return (primary.State, secondary.State);
    }

    [Fact]
    public void SnapshotMatchesPrimary_AcrossAllSixPermutationsOfStaticGlobalDynamic()
    {
        var items = new (string Topic, IMessage Message)[]
        {
            (Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { RobotId = 3, MaxHealth = 300 }),
            (Rm2027Topics.GlobalUnitStatus, new GlobalUnitStatus { RobotHealth = { 210, 150, 250, 300, 220, 240, 250, 300 } }),
            (Rm2027Topics.RobotDynamicStatus, new RobotDynamicStatus { CurrentHealth = 200 }),
        };
        int[][] perms =
        {
            new[] { 0, 1, 2 }, new[] { 0, 2, 1 },
            new[] { 1, 0, 2 }, new[] { 1, 2, 0 },
            new[] { 2, 0, 1 }, new[] { 2, 1, 0 },
        };

        foreach (var p in perms)
        {
            var (a, b) = ReplaySnapshot(items[p[0]], items[p[1]], items[p[2]]);
            Assert.Equal(a.GetActiveRobot()!.Health, b.GetActiveRobot()!.Health);
            Assert.Equal(a.GetActiveRobot()!.MaxHealth, b.GetActiveRobot()!.MaxHealth);
        }
    }

    [Fact]
    public void SnapshotPreservesImplicitPositionAndIgnoresUnsupportedStaticRobotIds()
    {
        var (a1, b1) = ReplaySnapshot(
            (Rm2027Topics.RobotPosition, new RobotPosition { X = 14, Y = 7.5f }),
            (Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { RobotId = 3 }));
        Assert.Equal(a1.GetActiveRobot()!.MapPosition, b1.GetActiveRobot()!.MapPosition);

        foreach (var invalidId in new uint[] { 99, 100, 199 })
        {
            var (a2, b2) = ReplaySnapshot(
                (Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { RobotId = 3, MaxHealth = 300 }),
                (Rm2027Topics.RobotDynamicStatus, new RobotDynamicStatus { CurrentHealth = 200 }),
                (Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { RobotId = invalidId }));
            Assert.Equal(200, a2.GetActiveRobot()!.Health);
            Assert.Equal(a2.GetActiveRobot()!.Health, b2.GetActiveRobot()!.Health);
            Assert.Equal(a2.ActiveRobotId, b2.ActiveRobotId);
        }
    }

    [Fact]
    public void SnapshotPreservesGlobalHealthAcrossSameTeamAndCrossTeamSwitch()
    {
        var global = new GlobalUnitStatus { RobotHealth = { 210, 150, 250, 300, 220, 240, 250, 300 } };

        var (aSame, bSame) = ReplaySnapshot(
            (Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { RobotId = 3, MaxHealth = 300 }),
            (Rm2027Topics.GlobalUnitStatus, global),
            (Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { RobotId = 4, MaxHealth = 300 }));
        Assert.Equal(250, aSame.GetActiveRobot()!.Health);
        Assert.Equal(aSame.GetActiveRobot()!.Health, bSame.GetActiveRobot()!.Health);

        var (aCross, bCross) = ReplaySnapshot(
            (Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { RobotId = 3, MaxHealth = 300 }),
            (Rm2027Topics.GlobalUnitStatus, global),
            (Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { RobotId = 103, MaxHealth = 300 }));
        Assert.Equal(240, aCross.GetActiveRobot()!.Health);
        Assert.Equal(aCross.GetActiveRobot()!.Health, bCross.GetActiveRobot()!.Health);
    }

    [Fact]
    public void CrossTeamSwitchDropsTeamRelativeTopicsFromSnapshot()
    {
        var cache = new RelayTelemetrySnapshot();
        cache.Observe(Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { RobotId = 3 }.ToByteArray(), 1);
        cache.Observe(Rm2027Topics.GlobalLogisticsStatus, new GlobalLogisticsStatus { RemainingEconomy = 500 }.ToByteArray(), 2);
        cache.Observe(Rm2027Topics.GlobalSpecialMechanism, new GlobalSpecialMechanism { MechanismId = { 1 }, MechanismTimeSec = { 12 } }.ToByteArray(), 3);
        cache.Observe(Rm2027Topics.TechCoreMotionStateSync, new TechCoreMotionStateSync { BasicState = 2 }.ToByteArray(), 4);
        cache.Observe(Rm2027Topics.RadarInfoToClient, new RadarInfoToClient().ToByteArray(), 5);

        cache.Observe(Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { RobotId = 103 }.ToByteArray(), 6);
        var topics = cache.Capture().Select(s => s.Topic).ToHashSet();
        Assert.DoesNotContain(Rm2027Topics.GlobalLogisticsStatus, topics);
        Assert.DoesNotContain(Rm2027Topics.GlobalSpecialMechanism, topics);
        Assert.DoesNotContain(Rm2027Topics.TechCoreMotionStateSync, topics);
        Assert.DoesNotContain(Rm2027Topics.RadarInfoToClient, topics);
    }

    [Fact]
    public void SnapshotPreservesDerivedMaxHealthAndFiltersNonFiniteFloatsPerField()
    {
        var (aDrop, bDrop) = ReplaySnapshot(
            (Rm2027Topics.RobotDynamicStatus, new RobotDynamicStatus { CurrentHealth = 200 }),
            (Rm2027Topics.RobotDynamicStatus, new RobotDynamicStatus { CurrentHealth = 50 }));
        Assert.Equal(200, aDrop.GetActiveRobot()!.MaxHealth);
        Assert.Equal(aDrop.GetActiveRobot()!.MaxHealth, bDrop.GetActiveRobot()!.MaxHealth);
        Assert.Equal(aDrop.GetActiveRobot()!.Health, bDrop.GetActiveRobot()!.Health);

        var (aNan, bNan) = ReplaySnapshot(
            (Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { RobotId = 3 }),
            (Rm2027Topics.RobotDynamicStatus, new RobotDynamicStatus { CurrentHeat = 12.5f, CurrentHealth = 180 }),
            (Rm2027Topics.RobotDynamicStatus, new RobotDynamicStatus { CurrentHeat = float.NaN, CurrentHealth = 140 }));
        Assert.Equal(12.5f, aNan.GetActiveRobot()!.Heat);
        Assert.Equal(aNan.GetActiveRobot()!.Heat, bNan.GetActiveRobot()!.Heat);
        Assert.Equal(140, bNan.GetActiveRobot()!.Health);
    }

    [Fact]
    public void SnapshotMatchesPrimary_AcrossAllThreeStepEventSequences()
    {
        static (string Topic, IMessage Message) E(IMessage value) => (value.Descriptor.Name, value);
        var events = new (string Topic, IMessage Message)[]
        {
            E(new RobotStaticStatus { RobotId = 3, MaxHealth = 300 }),
            E(new RobotStaticStatus { RobotId = 4, MaxHealth = 300 }),
            E(new RobotStaticStatus { RobotId = 103, MaxHealth = 300 }),
            E(new RobotDynamicStatus { CurrentHealth = 200 }),
            E(new RobotDynamicStatus { CurrentHealth = 50 }),
            E(new RobotDynamicStatus { CurrentHealth = 0 }),
            E(new GlobalUnitStatus { RobotHealth = { 210, 150, 250, 300, 220, 240, 250, 300 } }),
            E(new RobotPosition { X = 14, Y = 7.5f }),
            E(new RobotPosition { RobotId = 3, X = 7 }),
            E(new RobotPosition { RobotId = 3, Y = 3 }),
            E(new RobotStaticStatus { AliveState = 2 }),
            E(new RobotStaticStatus { AliveState = 1 }),
            E(new GameStatus { RedScore = 12 }),
            E(new GameStatus { BlueScore = 34 }),
        };

        var mismatches = new List<string>();
        for (var a = 0; a < events.Length; a++)
        for (var b = 0; b < events.Length; b++)
        for (var c = 0; c < events.Length; c++)
        {
            var (l, r) = ReplaySnapshot(events[a], events[b], events[c]);
            var x = l.GetActiveRobot()!;
            var y = r.GetActiveRobot()!;
            if (x.Id != y.Id || l.ActiveTeam != r.ActiveTeam) mismatches.Add($"{a},{b},{c}:identity");
            if (x.Health != y.Health) mismatches.Add($"{a},{b},{c}:health({x.Health}!={y.Health})");
            if (x.HasHealthSample != y.HasHealthSample) mismatches.Add($"{a},{b},{c}:known");
            if (x.MaxHealth != y.MaxHealth) mismatches.Add($"{a},{b},{c}:max({x.MaxHealth}!={y.MaxHealth})");
            if (x.MapPosition != y.MapPosition) mismatches.Add($"{a},{b},{c}:pos({x.MapPosition}!={y.MapPosition})");
            if (l.Red.Score != r.Red.Score || l.Blue.Score != r.Blue.Score) mismatches.Add($"{a},{b},{c}:score");
        }
        Assert.Empty(mismatches);
    }

    [Fact]
    public void SnapshotCachesMultipleBuffsByRobotAndTypeWithoutOverwriting()
    {
        var (primary, secondary) = ReplaySnapshot(
            (Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { RobotId = 3 }),
            (Rm2027Topics.Buff, new Buff { RobotId = 3, BuffType = 1, BuffLevel = 50, BuffMaxTime = 0, BuffLeftTime = 0 }),
            (Rm2027Topics.Buff, new Buff { RobotId = 3, BuffType = 2, BuffLevel = 25, BuffMaxTime = 30, BuffLeftTime = 15 }),
            (Rm2027Topics.Buff, new Buff { RobotId = 3, BuffType = 5, BuffLevel = 10, BuffMaxTime = 20, BuffLeftTime = 10 }),
            (Rm2027Topics.Buff, new Buff { RobotId = 104, BuffType = 1, BuffLevel = 30, BuffMaxTime = 0, BuffLeftTime = 0 }),
            // Remove buffType 5 on robot 3 by setting level=0; expire buffType 2 by setting left=0? Keep 2 active!
            (Rm2027Topics.Buff, new Buff { RobotId = 3, BuffType = 5, BuffLevel = 0, BuffMaxTime = 20, BuffLeftTime = 8 }));

        var primaryR3 = primary.Red.FindRobot(3)!.Buffs;
        var secondaryR3 = secondary.Red.FindRobot(3)!.Buffs;
        Assert.Equal(2, primaryR3.Count);
        Assert.Equal(primaryR3, secondaryR3);

        var primaryB4 = primary.Blue.FindRobot(4)!.Buffs;
        var secondaryB4 = secondary.Blue.FindRobot(4)!.Buffs;
        Assert.Single(primaryB4);
        Assert.Equal(primaryB4, secondaryB4);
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
