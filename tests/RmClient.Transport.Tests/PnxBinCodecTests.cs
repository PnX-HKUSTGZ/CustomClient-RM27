using System;
using System.Buffers.Binary;
using RmClient.Core.State;
using RmClient.Transport.Protocol.Custom;
using Xunit;

namespace RmClient.Transport.Tests;

public sealed class PnxBinCodecTests
{
    [Fact]
    public void RoundTripAllVehicleSchemasAndAimSection()
    {
        var common = new CommonVehicleExtension(23650, 88, 2, -1450, 825, 0xA5A50001u);
        var mpc = new AimMpcTelemetry(5180, 4050, 620, (byte)((2 << 4) | 2), 0x07);
        var aim = new AimOverlayFrame(2, 4, 5000, 4200, 32, 44, 415, 7, 12.5, mpc);
        Assert.Equal(0.5f, aim.CenterXNormalized, 4);
        Assert.Equal(0.42f, aim.CenterYNormalized, 4);
        Assert.True(mpc.IsControlActive);
        Assert.True(mpc.CanFire);
        Assert.True(mpc.IsHighSpeedSpin);
        Assert.Equal(6.2f, mpc.TargetOmegaRadPerSec, 2);

        var hero = new HeroCustomTelemetry(2680, 4950, 4960, true, 3, -12, 18);
        Assert.True(PnxBinCodec.TryEncodeDownlink(PnxBinCodec.SchemaHero, 7, common, aim, hero, null, null, null, null, out var heroFrame, out var err));
        Assert.Equal(string.Empty, err);
        Assert.True(PnxBinCodec.TryDecodeDownlink(heroFrame, out var decodedHero, out err, 12.5));
        Assert.Equal(common, decodedHero.Common);
        Assert.Equal(aim, decodedHero.Aim);
        Assert.Equal(mpc, decodedHero.AimMpc);
        Assert.Equal(hero, decodedHero.Hero);
        Assert.Null(decodedHero.Infantry);

        var infantry = new InfantryCustomTelemetry(-420, 94, 22, 51);
        Assert.True(PnxBinCodec.TryEncodeDownlink(PnxBinCodec.SchemaInfantry, 8, common, aim, null, infantry, null, null, null, out var infFrame, out err));
        Assert.True(PnxBinCodec.TryDecodeDownlink(infFrame, out var decodedInf, out err));
        Assert.Equal(infantry, decodedInf.Infantry);

        var sentry = new SentryCustomTelemetry(3, 1450, 820, true, 0x0209);
        Assert.True(PnxBinCodec.TryEncodeDownlink(PnxBinCodec.SchemaSentry, 9, common, null, null, null, sentry, null, null, out var sentryFrame, out err));
        Assert.True(PnxBinCodec.TryDecodeDownlink(sentryFrame, out var decodedSentry, out err));
        Assert.Equal(sentry, decodedSentry.Sentry);
        Assert.Null(decodedSentry.Aim);

        var engineer = new EngineerCustomTelemetry(-150, 1200, -850, 430, -210, 960, 0x05, 86, 0x03, 2);
        Assert.True(PnxBinCodec.TryEncodeDownlink(PnxBinCodec.SchemaEngineer, 10, null, null, null, null, null, engineer, null, out var engFrame, out err));
        Assert.True(PnxBinCodec.TryDecodeDownlink(engFrame, out var decodedEng, out err));
        Assert.Equal(engineer, decodedEng.Engineer);

        var dart = new DartCustomTelemetry(325, 3, -14, 2);
        Assert.True(PnxBinCodec.TryEncodeDownlink(PnxBinCodec.SchemaDart, 11, null, null, null, null, null, null, dart, out var dartFrame, out err));
        Assert.True(PnxBinCodec.TryDecodeDownlink(dartFrame, out var decodedDart, out err));
        Assert.Equal(dart, decodedDart.Dart);
    }

    [Fact]
    public void RejectsCrcErrorVersionMismatchAndInvalidBoundaries()
    {
        var common = new CommonVehicleExtension(22000, 70, 1, 0, 0, 0);
        Assert.True(PnxBinCodec.TryEncodeDownlink(PnxBinCodec.SchemaCommon, 1, common, null, null, null, null, null, null, out var validFrame, out _));

        // Corrupt CRC byte
        var badCrc = (byte[])validFrame.Clone();
        badCrc[^1] ^= 0xFF;
        Assert.False(PnxBinCodec.TryDecodeDownlink(badCrc, out _, out var err));
        Assert.Contains("CRC-8", err);

        // Wrong protocol version (recompute CRC so version check triggers)
        var badVer = (byte[])validFrame.Clone();
        badVer[2] = 0x02;
        badVer[^1] = PnxBinCodec.ComputeCrc8Maxim(badVer.AsSpan(0, badVer.Length - 1));
        Assert.False(PnxBinCodec.TryDecodeDownlink(badVer, out _, out err));
        Assert.Contains("version", err, StringComparison.OrdinalIgnoreCase);

        // Empty and undersized
        Assert.False(PnxBinCodec.TryDecodeDownlink(ReadOnlySpan<byte>.Empty, out _, out _));
        Assert.False(PnxBinCodec.TryDecodeDownlink(new byte[8], out _, out _));

        // Exact 300-byte valid frame boundary vs 301-byte rejection
        var maxPayload = PnxBinCodec.DownlinkMaxPayloadBytes; // 291
        var maxFrame = new byte[PnxBinCodec.DownlinkMaxFrameBytes]; // 300
        BinaryPrimitives.WriteUInt16LittleEndian(maxFrame.AsSpan(0, 2), PnxBinCodec.DownlinkMagic);
        maxFrame[2] = PnxBinCodec.ProtocolVersion;
        maxFrame[3] = PnxBinCodec.SchemaCommon;
        maxFrame[4] = PnxBinCodec.FlagCommon;
        maxFrame[5] = 42;
        BinaryPrimitives.WriteUInt16LittleEndian(maxFrame.AsSpan(6, 2), (ushort)maxPayload);
        maxFrame[^1] = PnxBinCodec.ComputeCrc8Maxim(maxFrame.AsSpan(0, maxFrame.Length - 1));
        Assert.True(PnxBinCodec.TryDecodeDownlink(maxFrame, out var maxPkt, out err));
        Assert.Equal(42, maxPkt.Sequence);

        var oversize = new byte[PnxBinCodec.DownlinkMaxFrameBytes + 1];
        Assert.False(PnxBinCodec.TryDecodeDownlink(oversize, out _, out _));

        // Truncated payload (flags promise Common 12 B, payload_len=6)
        var trunc = new byte[PnxBinCodec.DownlinkMinFrameBytes + 6];
        BinaryPrimitives.WriteUInt16LittleEndian(trunc.AsSpan(0, 2), PnxBinCodec.DownlinkMagic);
        trunc[2] = PnxBinCodec.ProtocolVersion;
        trunc[3] = PnxBinCodec.SchemaCommon;
        trunc[4] = PnxBinCodec.FlagCommon;
        trunc[5] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(trunc.AsSpan(6, 2), 6);
        trunc[^1] = PnxBinCodec.ComputeCrc8Maxim(trunc.AsSpan(0, trunc.Length - 1));
        Assert.False(PnxBinCodec.TryDecodeDownlink(trunc, out _, out err));
        Assert.Contains("truncated", err, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UplinkEncoderEnforces60ByteLimitAndAppendsCrc8()
    {
        var maxPayload = new byte[PnxBinCodec.UplinkMaxPayloadBytes];
        for (var i = 0; i < maxPayload.Length; i++)
        {
            maxPayload[i] = (byte)i;
        }

        Assert.True(PnxBinCodec.TryEncodeUplink(0x01, 99, maxPayload, out var frame, out var err));
        Assert.Equal(string.Empty, err);
        Assert.Equal(PnxBinCodec.UplinkMaxFrameBytes, frame.Length);
        Assert.Equal(PnxBinCodec.UplinkMagic, frame[0]);
        Assert.Equal(0x01, frame[1]);
        Assert.Equal(99, frame[2]);
        Assert.Equal(PnxBinCodec.UplinkMaxPayloadBytes, frame[3]);
        Assert.Equal(PnxBinCodec.ComputeCrc8Maxim(frame.AsSpan(0, frame.Length - 1)), frame[^1]);

        var tooLarge = new byte[PnxBinCodec.UplinkMaxPayloadBytes + 1];
        Assert.False(PnxBinCodec.TryEncodeUplink(0x01, 100, tooLarge, out var rejected, out err));
        Assert.Empty(rejected);
        Assert.Contains("exceeds", err, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RoundTripTacticalUplinkAndRejectTruncatedAimMpc()
    {
        var tactical = new TacticalUplinkPayload(
            FocusTargetId: 3,
            FocusPolicy: TacticalUplinkPayload.PolicyBoostPriority,
            InvincibleMask: (ushort)(1 << 4),
            AimModeHint: 1,
            FocusTtlDs: 85,
            TacticalFlags: 0x0001);

        Assert.True(PnxBinCodec.TryEncodeTacticalUplink(23, tactical, out var uplinkFrame, out var err));
        Assert.Equal(string.Empty, err);
        Assert.Equal(PnxBinCodec.UplinkMinFrameBytes + PnxBinCodec.TacticalUplinkPayloadBytes, uplinkFrame.Length);
        Assert.True(PnxBinCodec.TryDecodeTacticalUplink(uplinkFrame, out var decodedSeq, out var decodedTactical, out err));
        Assert.Equal(23, decodedSeq);
        Assert.Equal(tactical, decodedTactical);

        // Truncated tactical uplink payload
        var truncUplink = new byte[PnxBinCodec.UplinkMinFrameBytes + 4];
        truncUplink[0] = PnxBinCodec.UplinkMagic;
        truncUplink[1] = PnxBinCodec.SchemaTacticalUplink;
        truncUplink[2] = 1;
        truncUplink[3] = 4;
        truncUplink[^1] = PnxBinCodec.ComputeCrc8Maxim(truncUplink.AsSpan(0, truncUplink.Length - 1));
        Assert.False(PnxBinCodec.TryDecodeTacticalUplink(truncUplink, out _, out _, out _));

        // Truncated Aim MPC section (flags promises FlagAim + FlagAimMpc, payload has only AimSectionBytes + 2)
        const int truncPayloadLen = PnxBinCodec.AimSectionBytes + 2;
        var truncMpc = new byte[PnxBinCodec.DownlinkMinFrameBytes + truncPayloadLen];
        BinaryPrimitives.WriteUInt16LittleEndian(truncMpc.AsSpan(0, 2), PnxBinCodec.DownlinkMagic);
        truncMpc[2] = PnxBinCodec.ProtocolVersion;
        truncMpc[3] = PnxBinCodec.SchemaCommon;
        truncMpc[4] = (byte)(PnxBinCodec.FlagAim | PnxBinCodec.FlagAimMpc);
        truncMpc[5] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(truncMpc.AsSpan(6, 2), truncPayloadLen);
        truncMpc[^1] = PnxBinCodec.ComputeCrc8Maxim(truncMpc.AsSpan(0, truncMpc.Length - 1));
        Assert.False(PnxBinCodec.TryDecodeDownlink(truncMpc, out _, out err));
        Assert.Contains("MPC", err, StringComparison.OrdinalIgnoreCase);
    }
}
