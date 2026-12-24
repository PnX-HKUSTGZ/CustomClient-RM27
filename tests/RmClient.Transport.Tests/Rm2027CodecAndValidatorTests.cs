using System;
using System.Collections.Generic;
using Google.Protobuf;
using RmClient.Core.Commands;
using RmClient.Core.State;
using RmClient.Transport.Protocol.Rm2027;
using RmClientDown;
using RmClientUp;
using Xunit;

namespace RmClient.Transport.Tests;

public sealed class Rm2027CodecAndValidatorTests
{
    [Fact]
    public void AppendixIdsSeparateStructuresFromMqttClients()
    {
        for (var id = 0; id <= 200; id++)
        {
            var local = id >= 100 ? id - 100 : id;
            var robot = local is 1 or >= 3 and <= 9;
            var unit = robot || local is 10 or 11;
            Assert.Equal(unit, Rm2027Ids.TryParseProtocolRobotId(id, out var team, out var parsed));
            Assert.Equal(robot, Rm2027Ids.TryParseClientId(id.ToString(), out _, out _));
            if (unit)
            {
                Assert.Equal(local, parsed);
                Assert.Equal(id, Rm2027Ids.ToProtocolRobotId(team, parsed));
            }
        }
        Assert.Equal(0, Rm2027Ids.ToProtocolRobotId(TeamSide.Blue, 99));
        Assert.Throws<ArgumentException>(() => new RmClient.Transport.Mqtt.MqttTransportOptions { ClientId = "102" });
    }

    [Fact]
    public void DownlinkDecoderChecksShapeBeforeDispatch()
    {
        IMessage[] invalid =
        [
            new MapClickInfo { RobotId = ByteString.CopyFrom(new byte[8]) },
            new GlobalSpecialMechanism { MechanismId = { 3, 4 }, MechanismTimeSec = { -8 } },
            new CustomByteBlock { Data = ByteString.CopyFrom(new byte[301]) },
        ];
        foreach (var bad in invalid)
        {
            var payload = bad.ToByteArray();
            Assert.False(Rm2027Codec.TryDecodeDownlink(bad.Descriptor.Name, payload,
                RadarWireFormat.NestedMessage, out var decoded, out var error));
            Assert.Null(decoded);
            Assert.Contains(bad.Descriptor.Name, error);
            Assert.Contains(Convert.ToHexString(payload.AsSpan(0, Math.Min(payload.Length, 16))), error);
        }

        // Malformed flat radar (not a multiple of 3) fails both flat and nested fallback.
        var badFlat = new RmRadarFlat.RadarInfoToClient { RadarSingleRobotInfo = { 10, 20 } };
        Assert.False(Rm2027Codec.TryDecodeDownlink(Rm2027Topics.RadarInfoToClient, badFlat.ToByteArray(),
            RadarWireFormat.FlatPackedUint32, out _, out var radarErr));
        Assert.Contains(Rm2027Topics.RadarInfoToClient, radarErr);

        // Server boundary/partial downlink shapes are accepted without dropping the frame.
        Assert.True(Rm2027Codec.TryDecodeDownlink(Rm2027Topics.GlobalUnitStatus,
            new GlobalUnitStatus { RobotHealth = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 } }.ToByteArray(),
            RadarWireFormat.NestedMessage, out _, out _));
        Assert.True(Rm2027Codec.TryDecodeDownlink(Rm2027Topics.GlobalUnitStatus,
            new GlobalUnitStatus { TotalCPAlly = 45 }.ToByteArray(), RadarWireFormat.NestedMessage, out _, out _));
        Assert.True(Rm2027Codec.TryDecodeDownlink(Rm2027Topics.RadarInfoToClient,
            new RadarInfoToClient { RadarSingleRobotInfo = { new RadarInfoToClient.Types.RadarSingleRobotInfo { TargetPosX = 100, TargetPosY = 200 } } }.ToByteArray(),
            RadarWireFormat.NestedMessage, out _, out _));
        Assert.True(Rm2027Codec.TryDecodeDownlink(Rm2027Topics.RadarInfoToClient,
            new RmRadarFlat.RadarInfoToClient { RadarSingleRobotInfo = { 10, 20, 0 } }.ToByteArray(),
            RadarWireFormat.FlatPackedUint32, out _, out _));
        Assert.True(Rm2027Codec.TryDecodeDownlink(Rm2027Topics.MapClickInfo,
            new MapClickInfo { RobotId = ByteString.CopyFrom(new byte[6]) }.ToByteArray(),
            RadarWireFormat.NestedMessage, out _, out _));
        Assert.True(Rm2027Codec.TryDecodeDownlink(Rm2027Topics.MapClickInfo,
            new MapClickInfo { IsSendAll = 0, RobotId = ByteString.Empty }.ToByteArray(),
            RadarWireFormat.NestedMessage, out _, out _));
    }

    [Fact]
    public void All32ProtocolMessagesRoundTripThroughCodec()
    {
        IMessage[] uplinks =
        {
            new KeyboardMouseControl { MouseX = 10, MouseY = -5, MouseZ = 1, LeftButtonDown = true, KeyboardValue = 0x1234 },
            new CustomControl { Data = ByteString.CopyFrom(new byte[60]) },
            new MapClickCmd { IsSendAll = 0, RobotId = ByteString.CopyFrom(new byte[] { 3, 0, 0, 0, 0, 0, 0 }), Mode = 1, Type = 1, MapX = 10f, MapY = 5f },
            new AssemblyCommand { Operation = 1, Difficulty = 3 },
            new RobotPerformanceSelectionCommand { Shooter = 2, Chassis = 1, SentryControl = 1 },
            new CommonCommand { CmdType = 1, Param = 20 },
            new RuneActivateCommand { Activate = 1 },
            new DartCommand { TargetId = 2, Open = true, LaunchConfirm = true },
            new SentryCtrlCommand { CommandId = 5 },
        };

        Assert.Equal(9, Rm2027Topics.UplinkTopics.Count);
        foreach (var msg in uplinks)
        {
            Assert.True(Rm2027Codec.TryEncodeUplink(msg, out var topic, out var payload, out var error), error);
            Assert.Contains(topic, Rm2027Topics.UplinkTopics);
            Assert.NotEmpty(payload);
        }

        var downlinks = new (string Topic, IMessage Message)[]
        {
            (Rm2027Topics.GameStatus, new GameStatus { CurrentRound = 1, TotalRounds = 3, RedScore = 10, BlueScore = 20, CurrentStage = 4, StageCountdownSec = 300 }),
            (Rm2027Topics.GlobalUnitStatus, new GlobalUnitStatus { BaseHealth = 5000, OutpostRHealth = 1500, RobotHealth = { 350, 225, 225, 400, 350, 225, 225, 400 } }),
            (Rm2027Topics.GlobalLogisticsStatus, new GlobalLogisticsStatus { RemainingEconomy = 500, TotalEconomyObtained = 1200, TechLevel = 2, EncryptionLevel = 1 }),
            (Rm2027Topics.GlobalSpecialMechanism, new GlobalSpecialMechanism { MechanismId = { 1, 3 }, MechanismTimeSec = { 12, -8 } }),
            (Rm2027Topics.Event, new Event { EventId = 5, Param = "2" }),
            (Rm2027Topics.RobotInjuryStat, new RobotInjuryStat { TotalDamage = 120, SmallProjectileDamage = 80, KillerId = 103 }),
            (Rm2027Topics.RobotRespawnStatus, new RobotRespawnStatus { IsPendingRespawn = true, CurrentRespawnProgress = 3, TotalRespawnProgress = 10 }),
            (Rm2027Topics.RobotStaticStatus, new RobotStaticStatus { ConnectionState = 1, RobotId = 3, Level = 2, MaxHealth = 250, MaxHeat = 240, MaxPower = 80 }),
            (Rm2027Topics.RobotDynamicStatus, new RobotDynamicStatus { CurrentHealth = 200, CurrentHeat = 55.5f, RemainingAmmo = 180, IsOutOfCombat = true }),
            (Rm2027Topics.RobotModuleStatus, new RobotModuleStatus { PowerManager = 1, Rfid = 1, SmallShooter = 1, Uwb = 1, MainController = 1 }),
            (Rm2027Topics.RobotPosition, new RobotPosition { X = 14.0f, Y = 7.5f, Yaw = 90.0f, RobotId = 3 }),
            (Rm2027Topics.Buff, new Buff { RobotId = 3, BuffType = 2, BuffLevel = 50, BuffMaxTime = 30, BuffLeftTime = 15 }),
            (Rm2027Topics.PenaltyInfo, new PenaltyInfo { PenaltyType = 1, PenaltyEffectSec = 5, TotalPenaltyNum = 1 }),
            (Rm2027Topics.RobotPathPlanInfo, new RobotPathPlanInfo { Intention = 1, StartPosX = 10, StartPosY = 20, OffsetX = { 1, -1 }, OffsetY = { 2, 3 }, SenderId = 7 }),
            (Rm2027Topics.MapClickInfo, new MapClickInfo { IsSendAll = 1, RobotId = ByteString.CopyFrom(new byte[7]), Mode = 2, Type = 1, MapX = 7f, MapY = 8f }),
            (Rm2027Topics.RadarInfoToClient, BuildNestedRadar()),
            (Rm2027Topics.CustomByteBlock, new CustomByteBlock { Data = ByteString.CopyFrom(new byte[] { 1, 2, 3 }) }),
            (Rm2027Topics.TechCoreMotionStateSync, new TechCoreMotionStateSync { MaximumDifficultyLevel = 4, RemainTimeAll = 60, RemainTimeStep = 10 }),
            (Rm2027Topics.RobotPerformanceSelectionSync, new RobotPerformanceSelectionSync { Shooter = 1, Chassis = 2, SentryControl = 0 }),
            (Rm2027Topics.RuneStatusSync, new RuneStatusSync { RuneStatus = 1, ActivatedArms = 3, AverageRings = 7.5f }),
            (Rm2027Topics.SentryStatusSync, new SentryStatusSync { PostureId = 2, IsWeakened = false, IsPowered = true }),
            (Rm2027Topics.DartSelectTargetStatusSync, new DartSelectTargetStatusSync { TargetId = 1, Open = 1 }),
            (Rm2027Topics.SentryCtrlResult, new SentryCtrlResult { CommandId = 5, ResultCode = 0 }),
        };

        Assert.Equal(23, Rm2027Topics.DownlinkTopics.Count);
        Assert.Equal(23, downlinks.Length);
        foreach (var (topic, msg) in downlinks)
        {
            var bytes = msg.ToByteArray();
            Assert.True(Rm2027Codec.TryDecodeDownlink(topic, bytes, RadarWireFormat.NestedMessage, out var decoded, out var error), error);
            Assert.NotNull(decoded);
            Assert.Equal(msg.GetType(), decoded!.GetType());
        }
    }

    [Fact]
    public void RadarDecodesBothNestedAndFlatPackedWireFormats()
    {
        var nested = BuildNestedRadar();
        Assert.True(Rm2027Codec.TryDecodeDownlink(
            Rm2027Topics.RadarInfoToClient,
            nested.ToByteArray(),
            RadarWireFormat.NestedMessage,
            out var decodedNested,
            out _));
        var nestedResult = Assert.IsType<RadarInfoToClient>(decodedNested);
        Assert.Equal(8, nestedResult.RadarSingleRobotInfo.Count);
        Assert.Equal(1400u, nestedResult.RadarSingleRobotInfo[0].TargetPosX);

        var flat = new RmRadarFlat.RadarInfoToClient();
        for (uint i = 0; i < 8; i++)
        {
            flat.RadarSingleRobotInfo.Add(1000u + i * 100u);
            flat.RadarSingleRobotInfo.Add(500u + i * 50u);
            flat.RadarSingleRobotInfo.Add(i % 2);
        }

        Assert.True(Rm2027Codec.TryDecodeDownlink(
            Rm2027Topics.RadarInfoToClient,
            flat.ToByteArray(),
            RadarWireFormat.FlatPackedUint32,
            out var decodedFlat,
            out var error), error);
        var flatResult = Assert.IsType<RadarInfoToClient>(decodedFlat);
        Assert.Equal(8, flatResult.RadarSingleRobotInfo.Count);
        Assert.Equal(1000u, flatResult.RadarSingleRobotInfo[0].TargetPosX);
        Assert.Equal(850u, flatResult.RadarSingleRobotInfo[7].TargetPosY);
        Assert.Equal(1u, flatResult.RadarSingleRobotInfo[7].IsHighLight);

        // Automatic fallback: Nested config receiving Flat payload.
        Assert.True(Rm2027Codec.TryDecodeDownlink(
            Rm2027Topics.RadarInfoToClient,
            flat.ToByteArray(),
            RadarWireFormat.NestedMessage,
            out var fallbackFromNested,
            out var nestedFallbackErr), nestedFallbackErr);
        var fallbackFlatResult = Assert.IsType<RadarInfoToClient>(fallbackFromNested);
        Assert.Equal(8, fallbackFlatResult.RadarSingleRobotInfo.Count);
        Assert.Equal(1000u, fallbackFlatResult.RadarSingleRobotInfo[0].TargetPosX);
        Assert.Equal(850u, fallbackFlatResult.RadarSingleRobotInfo[7].TargetPosY);

        // Automatic fallback: Flat config receiving Nested payload.
        Assert.True(Rm2027Codec.TryDecodeDownlink(
            Rm2027Topics.RadarInfoToClient,
            nested.ToByteArray(),
            RadarWireFormat.FlatPackedUint32,
            out var fallbackFromFlat,
            out var flatFallbackErr), flatFallbackErr);
        var fallbackNestedResult = Assert.IsType<RadarInfoToClient>(fallbackFromFlat);
        Assert.Equal(8, fallbackNestedResult.RadarSingleRobotInfo.Count);
        Assert.Equal(1400u, fallbackNestedResult.RadarSingleRobotInfo[0].TargetPosX);
        Assert.Equal(890u, fallbackNestedResult.RadarSingleRobotInfo[7].TargetPosY);
    }

    [Fact]
    public void MalformedPayloadReturnsFalseWithoutThrowing()
    {
        var corrupted = new byte[] { 0xFF, 0xFF, 0xFF, 0x01 };
        Assert.False(Rm2027Codec.TryDecodeDownlink(Rm2027Topics.GameStatus, corrupted, RadarWireFormat.NestedMessage, out var msg, out var error));
        Assert.Null(msg);
        Assert.Contains(Rm2027Topics.GameStatus, error);
        Assert.Contains("FFFFFF01", error);

        var longCorrupted = new byte[24];
        for (var i = 0; i < longCorrupted.Length; i++)
        {
            longCorrupted[i] = (byte)(0xA0 + i);
        }
        Assert.False(Rm2027Codec.TryDecodeDownlink(Rm2027Topics.GameStatus, longCorrupted, RadarWireFormat.NestedMessage, out _, out var longErr));
        Assert.Contains(Rm2027Topics.GameStatus, longErr);
        Assert.Contains("A0A1A2A3A4A5A6A7A8A9AAABACADAEAF...", longErr);

        Assert.False(Rm2027Codec.TryDecodeDownlink("UnknownTopic", Array.Empty<byte>(), RadarWireFormat.NestedMessage, out _, out var unknownErr));
        Assert.Contains("UnknownTopic", unknownErr);
        Assert.Contains("<empty>", unknownErr);
    }

    [Fact]
    public void ValidatorEnforcesRm2027ProtocolConstraintsAndBoundaries()
    {
        // CustomControl: 60B allowed, 61B rejected.
        Assert.True(Rm2027Validator.Validate(new CustomControl { Data = ByteString.CopyFrom(new byte[60]) }).IsValid);
        Assert.False(Rm2027Validator.Validate(new CustomControl { Data = ByteString.CopyFrom(new byte[61]) }).IsValid);

        // CustomByteBlock: 300B allowed, 301B rejected.
        Assert.True(Rm2027Validator.Validate(new CustomByteBlock { Data = ByteString.CopyFrom(new byte[300]) }).IsValid);
        Assert.False(Rm2027Validator.Validate(new CustomByteBlock { Data = ByteString.CopyFrom(new byte[301]) }).IsValid);

        // MapClickCmd: robot_id exactly 7 bytes.
        Assert.True(Rm2027Validator.Validate(new MapClickCmd { RobotId = ByteString.CopyFrom(new byte[7]), Mode = 1 }).IsValid);
        Assert.False(Rm2027Validator.Validate(new MapClickCmd { RobotId = ByteString.CopyFrom(new byte[6]), Mode = 1 }).IsValid);

        // KeyboardMouseControl: bit 0..15 only.
        Assert.True(Rm2027Validator.Validate(new KeyboardMouseControl { KeyboardValue = 0xFFFF }).IsValid);
        Assert.False(Rm2027Validator.Validate(new KeyboardMouseControl { KeyboardValue = 0x10000 }).IsValid);

        // CommonCommand: 17mm must be multiple of 10.
        Assert.True(Rm2027Validator.Validate(new CommonCommand { CmdType = 1, Param = 20 }).IsValid);
        Assert.False(Rm2027Validator.Validate(new CommonCommand { CmdType = 1, Param = 15 }).IsValid);

        // SentryCtrlCommand: 2 is skipped.
        Assert.True(Rm2027Validator.Validate(new SentryCtrlCommand { CommandId = 1 }).IsValid);
        Assert.False(Rm2027Validator.Validate(new SentryCtrlCommand { CommandId = 2 }).IsValid);
        Assert.True(Rm2027Validator.Validate(new SentryCtrlCommand { CommandId = 3 }).IsValid);

        // Downlink GlobalUnitStatus and MapClickInfo accept server boundary sizes.
        var partialUnit = new GlobalUnitStatus();
        partialUnit.RobotHealth.Add(100);
        Assert.True(Rm2027Validator.Validate(partialUnit).IsValid);
        Assert.True(Rm2027Validator.Validate(new MapClickInfo { RobotId = ByteString.CopyFrom(new byte[7]) }).IsValid);
        Assert.False(Rm2027Validator.Validate(new MapClickInfo { RobotId = ByteString.CopyFrom(new byte[8]) }).IsValid);

        // Rm2027Ids rejects reserved RM2027 robot IDs 2 and 102.
        Assert.True(Rm2027Ids.IsReservedRobotId(2));
        Assert.True(Rm2027Ids.IsReservedRobotId(102));
        Assert.False(Rm2027Ids.TryParseProtocolRobotId(2, out _, out _));
        Assert.False(Rm2027Ids.TryParseProtocolRobotId(102, out _, out _));
        Assert.False(Rm2027Ids.TryParseClientId("2", out _, out _));
        Assert.False(Rm2027Ids.TryParseClientId("102", out _, out _));
        Assert.Equal(0, Rm2027Ids.ToProtocolRobotId(TeamSide.Red, 2));
        Assert.Equal(0, Rm2027Ids.ToProtocolRobotId(TeamSide.Blue, 2));

        // UplinkBuilder accepts Ammo/Health and rejects undefined exchange kinds.
        Assert.False(Rm2027UplinkBuilder.TryBuildRemoteExchange((RemoteExchangeKind)99, out _, out _));
        Assert.True(Rm2027UplinkBuilder.TryBuildRemoteExchange(RemoteExchangeKind.Ammo, out var ammoCmd, out _));
        Assert.Equal(5u, ammoCmd.CmdType);
        Assert.True(Rm2027UplinkBuilder.TryBuildRemoteExchange(RemoteExchangeKind.Health, out var healthCmd, out _));
        Assert.Equal(6u, healthCmd.CmdType);

        // DartCommand valid target_id is 1..5.
        Assert.True(Rm2027Validator.Validate(new DartCommand { TargetId = 1, Open = true }).IsValid);
        Assert.True(Rm2027Validator.Validate(new DartCommand { TargetId = 5, Open = false }).IsValid);
        Assert.False(Rm2027Validator.Validate(new DartCommand { TargetId = 0, Open = true }).IsValid);
        Assert.False(Rm2027Validator.Validate(new DartCommand { TargetId = 6, Open = true }).IsValid);
        Assert.False(Rm2027UplinkBuilder.TryBuildDartCommand(0, true, false, out _, out _));
        Assert.True(Rm2027UplinkBuilder.TryBuildDartCommand(2, true, false, out var dartCmd, out _));
        Assert.Equal(2u, dartCmd.TargetId);

        // MapClickCmd custom mode=4 allows 'L' and rejects 'B', and converts enemy ID to opponent protocol ID.
        Assert.True(Rm2027Validator.Validate(new MapClickCmd
        {
            RobotId = ByteString.CopyFrom(new byte[7]),
            Mode = 4,
            Type = 2,
            EnemyId = 104,
            Ascii = (uint)'L',
        }).IsValid);
        Assert.False(Rm2027Validator.Validate(new MapClickCmd
        {
            RobotId = ByteString.CopyFrom(new byte[7]),
            Mode = 4,
            Type = 2,
            EnemyId = 104,
            Ascii = (uint)'B',
        }).IsValid);
        Assert.True(Rm2027UplinkBuilder.TryBuildMapClick(
            new NormalizedPoint(0.5f, 0.5f), MapMarkerKind.Attack, 3, TeamSide.Red,
            enemyId: 4, ascii: 'L', out var mapCmd, out _));
        Assert.Equal(4u, mapCmd.Mode);
        Assert.Equal(2u, mapCmd.Type);
        Assert.Equal(104u, mapCmd.EnemyId);
        Assert.Equal((uint)'L', mapCmd.Ascii);

        // RobotPerformanceSelectionCommand: Shooter/Chassis in 0..2 (0 = unchanged/N/A for non-infantry), SentryControl in 0..1.
        Assert.True(Rm2027Validator.Validate(new RobotPerformanceSelectionCommand { Shooter = 1, Chassis = 2, SentryControl = 0 }).IsValid);
        Assert.True(Rm2027Validator.Validate(new RobotPerformanceSelectionCommand { Shooter = 2, Chassis = 1, SentryControl = 1 }).IsValid);
        Assert.True(Rm2027Validator.Validate(new RobotPerformanceSelectionCommand { Shooter = 0, Chassis = 0, SentryControl = 1 }).IsValid);
        Assert.True(Rm2027Validator.Validate(new RobotPerformanceSelectionCommand { Shooter = 1, Chassis = 0, SentryControl = 0 }).IsValid);
        Assert.False(Rm2027Validator.Validate(new RobotPerformanceSelectionCommand { Shooter = 3, Chassis = 1, SentryControl = 0 }).IsValid);
        Assert.False(Rm2027Validator.Validate(new RobotPerformanceSelectionCommand { Shooter = 1, Chassis = 3, SentryControl = 0 }).IsValid);
        Assert.False(Rm2027Validator.Validate(new RobotPerformanceSelectionCommand { Shooter = 1, Chassis = 1, SentryControl = 2 }).IsValid);
        Assert.False(Rm2027UplinkBuilder.TryBuildPerformanceSelection(-1, 0, 0, out _, out _));
        Assert.False(Rm2027UplinkBuilder.TryBuildPerformanceSelection(3, 0, 0, out _, out _));
        Assert.False(Rm2027UplinkBuilder.TryBuildPerformanceSelection(0, 0, 2, out _, out _));
        Assert.True(Rm2027UplinkBuilder.TryBuildPerformanceSelection(0, 0, 1, out var sentryOnlyCmd, out _));
        Assert.Equal(0u, sentryOnlyCmd.Shooter);
        Assert.Equal(0u, sentryOnlyCmd.Chassis);
        Assert.Equal(1u, sentryOnlyCmd.SentryControl);
        Assert.True(Rm2027UplinkBuilder.TryBuildPerformanceSelection(2, 1, 1, out var perfCmd, out _));
        Assert.Equal(2u, perfCmd.Shooter);
        Assert.Equal(1u, perfCmd.Chassis);
        Assert.Equal(1u, perfCmd.SentryControl);
    }

    [Fact]
    public void TryBuildMapClickDistinguishesTeamWithAndWithoutSentry()
    {
        Assert.True(Rm2027UplinkBuilder.TryBuildMapClick(
            new NormalizedPoint(0.5f, 0.5f),
            MapMarkerKind.Attack,
            TerminalCommands.TeamReceiverExcludeSentry,
            TeamSide.Red,
            out var excludeSentryCmd,
            out var err1), err1);
        Assert.Equal(1u, excludeSentryCmd.IsSendAll);
        Assert.Equal(new byte[7], excludeSentryCmd.RobotId.ToByteArray());

        Assert.True(Rm2027UplinkBuilder.TryBuildMapClick(
            new NormalizedPoint(0.5f, 0.5f),
            MapMarkerKind.Defend,
            TerminalCommands.TeamReceiver,
            TeamSide.Red,
            out var includeSentryCmd,
            out var err2), err2);
        Assert.Equal(2u, includeSentryCmd.IsSendAll);
        Assert.Equal(new byte[7], includeSentryCmd.RobotId.ToByteArray());

        Assert.True(Rm2027UplinkBuilder.TryBuildMapClick(
            new NormalizedPoint(0.25f, 0.75f),
            MapMarkerKind.Alert,
            receiverId: 3,
            TeamSide.Blue,
            out var singleCmd,
            out var err3), err3);
        Assert.Equal(0u, singleCmd.IsSendAll);
        Assert.Equal(new byte[] { 103, 0, 0, 0, 0, 0, 0 }, singleCmd.RobotId.ToByteArray());
    }

    private static RadarInfoToClient BuildNestedRadar()
    {
        var msg = new RadarInfoToClient();
        for (uint i = 0; i < 8; i++)
        {
            msg.RadarSingleRobotInfo.Add(new RadarInfoToClient.Types.RadarSingleRobotInfo
            {
                TargetPosX = 1400u + i * 50u,
                TargetPosY = 750u + i * 20u,
                IsHighLight = i % 2,
            });
        }
        return msg;
    }
}
