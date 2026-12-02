using System;
using System.Buffers.Binary;
using RmClient.Core.State;

namespace RmClient.Transport.Protocol.Custom;

public sealed record PnxDownlinkPacket(
    byte Version,
    byte SchemaId,
    byte Flags,
    byte Sequence,
    ushort PayloadLength,
    CommonVehicleExtension? Common,
    AimOverlayFrame? Aim,
    HeroCustomTelemetry? Hero,
    InfantryCustomTelemetry? Infantry,
    SentryCustomTelemetry? Sentry,
    EngineerCustomTelemetry? Engineer,
    DartCustomTelemetry? Dart,
    AimMpcTelemetry? AimMpc = null);

/// <summary>
/// Pure C# little-endian encoder/decoder for the PNX-Bin v1 private telemetry and uplink framing.
/// </summary>
public static class PnxBinCodec
{
    public const byte DownlinkMagicByte0 = 0x50; // 'P'
    public const byte DownlinkMagicByte1 = 0x58; // 'X'
    public const ushort DownlinkMagic = 0x5850;
    public const byte SideChannelMagicByte0 = 0x50; // 'P'
    public const byte SideChannelMagicByte1 = 0x56; // 'V'
    public const byte UplinkMagic = 0xA5;
    public const byte ProtocolVersion = 0x01;

    public const int DownlinkHeaderBytes = 8;
    public const int DownlinkMinFrameBytes = 9;
    public const int DownlinkMaxFrameBytes = 300;
    public const int DownlinkMaxPayloadBytes = DownlinkMaxFrameBytes - DownlinkMinFrameBytes;

    public const int UplinkHeaderBytes = 4;
    public const int UplinkMinFrameBytes = 5;
    public const int UplinkMaxFrameBytes = 60;
    public const int UplinkMaxPayloadBytes = UplinkMaxFrameBytes - UplinkMinFrameBytes;

    public const byte SchemaCommon = 0x00;
    public const byte SchemaHero = 0x01;
    public const byte SchemaEngineer = 0x02;
    public const byte SchemaInfantry = 0x03;
    public const byte SchemaSentry = 0x07;
    public const byte SchemaDart = 0x08;
    public const byte SchemaTacticalUplink = 0x10;

    public const byte FlagCommon = 0x01;
    public const byte FlagAim = 0x02;
    public const byte FlagVehicleSpecific = 0x04;
    public const byte FlagAimMpc = 0x08;

    public const int CommonSectionBytes = 12;
    public const int AimSectionBytes = 10;
    public const int AimMpcSectionBytes = 8;
    public const int HeroSectionBytes = 12;
    public const int EngineerSectionBytes = 16;
    public const int InfantrySectionBytes = 8;
    public const int SentrySectionBytes = 12;
    public const int DartSectionBytes = 8;
    public const int TacticalUplinkPayloadBytes = 10;

    public static byte ComputeCrc8Maxim(ReadOnlySpan<byte> data)
    {
        byte crc = 0x00;
        for (var i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x01) != 0 ? (byte)((crc >> 1) ^ 0x8C) : (byte)(crc >> 1);
            }
        }
        return crc;
    }

    public static bool HasDownlinkMagic(ReadOnlySpan<byte> frame) =>
        frame.Length >= 2 && frame[0] == DownlinkMagicByte0 && frame[1] == DownlinkMagicByte1;

    public static bool HasSideChannelMagic(ReadOnlySpan<byte> frame) =>
        frame.Length >= 2 && frame[0] == SideChannelMagicByte0 && frame[1] == SideChannelMagicByte1;

    public static int GetVehicleSectionLength(byte schemaId) => schemaId switch
    {
        SchemaHero => HeroSectionBytes,
        SchemaEngineer => EngineerSectionBytes,
        SchemaInfantry => InfantrySectionBytes,
        SchemaSentry => SentrySectionBytes,
        SchemaDart => DartSectionBytes,
        _ => 0,
    };

    public static bool TryDecodeDownlink(
        ReadOnlySpan<byte> frame,
        out PnxDownlinkPacket packet,
        out string error,
        double receivedUnixSeconds = 0.0)
    {
        packet = default!;

        if (frame.Length < DownlinkMinFrameBytes)
        {
            error = $"PNX downlink frame length {frame.Length} < {DownlinkMinFrameBytes}";
            return false;
        }
        if (frame.Length > DownlinkMaxFrameBytes)
        {
            error = $"PNX downlink frame length {frame.Length} > {DownlinkMaxFrameBytes}";
            return false;
        }

        var magic = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(0, 2));
        if (magic != DownlinkMagic)
        {
            error = $"Invalid PNX magic 0x{magic:X4}";
            return false;
        }

        var version = frame[2];
        if (version != ProtocolVersion)
        {
            error = $"Unsupported PNX version 0x{version:X2}";
            return false;
        }

        var schemaId = frame[3];
        var flags = frame[4];
        var seq = frame[5];
        var payloadLen = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(6, 2));

        var expectedFrameLen = DownlinkMinFrameBytes + payloadLen;
        if (expectedFrameLen > frame.Length)
        {
            error = $"PNX payload_len {payloadLen} exceeds frame length {frame.Length}";
            return false;
        }
        if (expectedFrameLen > DownlinkMaxFrameBytes)
        {
            error = $"PNX total length {expectedFrameLen} exceeds {DownlinkMaxFrameBytes}";
            return false;
        }

        var expectedCrc = ComputeCrc8Maxim(frame.Slice(0, DownlinkHeaderBytes + payloadLen));
        var actualCrc = frame[DownlinkHeaderBytes + payloadLen];
        if (expectedCrc != actualCrc)
        {
            error = $"PNX CRC-8 mismatch (expected 0x{expectedCrc:X2}, actual 0x{actualCrc:X2})";
            return false;
        }

        var payload = frame.Slice(DownlinkHeaderBytes, payloadLen);
        var cursor = 0;

        CommonVehicleExtension? common = null;
        if ((flags & FlagCommon) != 0)
        {
            if (cursor + CommonSectionBytes > payload.Length)
            {
                error = "PNX common extension section truncated";
                return false;
            }
            var s = payload.Slice(cursor, CommonSectionBytes);
            common = new CommonVehicleExtension(
                CapVoltageMv: BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(0, 2)),
                CapEnergyPct: s[2],
                ChassisMode: s[3],
                ChassisRelYawCdeg: BinaryPrimitives.ReadInt16LittleEndian(s.Slice(4, 2)),
                GimbalPitchCdeg: BinaryPrimitives.ReadInt16LittleEndian(s.Slice(6, 2)),
                StatusBits: BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(8, 4)));
            cursor += CommonSectionBytes;
        }

        AimOverlayFrame? aim = null;
        if ((flags & FlagAim) != 0)
        {
            if (cursor + AimSectionBytes > payload.Length)
            {
                error = "PNX aim visual section truncated";
                return false;
            }
            var s = payload.Slice(cursor, AimSectionBytes);
            aim = new AimOverlayFrame(
                AimState: s[0],
                TargetId: s[1],
                BoxCxNorm: BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(2, 2)),
                BoxCyNorm: BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(4, 2)),
                BoxWNorm: s[6],
                BoxHNorm: s[7],
                DistanceCm: BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(8, 2)),
                Sequence: seq,
                ReceivedUnixSeconds: receivedUnixSeconds);
            cursor += AimSectionBytes;
        }

        HeroCustomTelemetry? hero = null;
        InfantryCustomTelemetry? infantry = null;
        SentryCustomTelemetry? sentry = null;
        EngineerCustomTelemetry? engineer = null;
        DartCustomTelemetry? dart = null;

        if ((flags & FlagVehicleSpecific) != 0)
        {
            var required = GetVehicleSectionLength(schemaId);
            if (required == 0)
            {
                error = $"PNX vehicle-specific flag set for schema 0x{schemaId:X2} which has no vehicle section";
                return false;
            }
            if (cursor + required > payload.Length)
            {
                error = $"PNX vehicle-specific section for schema 0x{schemaId:X2} truncated";
                return false;
            }

            var s = payload.Slice(cursor, required);
            switch (schemaId)
            {
                case SchemaHero:
                    hero = new HeroCustomTelemetry(
                        LobPitchCdeg: BinaryPrimitives.ReadInt16LittleEndian(s.Slice(0, 2)),
                        FricLeftRpm: BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(2, 2)),
                        FricRightRpm: BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(4, 2)),
                        FeederJammed: s[6] != 0,
                        ZoomLevel: s[7],
                        BallisticOffsetX: BinaryPrimitives.ReadInt16LittleEndian(s.Slice(8, 2)),
                        BallisticOffsetY: BinaryPrimitives.ReadInt16LittleEndian(s.Slice(10, 2)));
                    break;
                case SchemaInfantry:
                    infantry = new InfantryCustomTelemetry(
                        SpinRpm: BinaryPrimitives.ReadInt16LittleEndian(s.Slice(0, 2)),
                        RuneConfidence: s[2],
                        ShootFreqHz: s[3],
                        BoosterTempC: s[4]);
                    break;
                case SchemaSentry:
                    sentry = new SentryCustomTelemetry(
                        NavState: s[0],
                        NavTargetXCm: BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(1, 2)),
                        NavTargetYCm: BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(3, 2)),
                        SubGimbalLocked: s[5] != 0,
                        DecisionCode: BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(6, 2)));
                    break;
                case SchemaEngineer:
                    engineer = new EngineerCustomTelemetry(
                        Joint1Cdeg: BinaryPrimitives.ReadInt16LittleEndian(s.Slice(0, 2)),
                        Joint2Cdeg: BinaryPrimitives.ReadInt16LittleEndian(s.Slice(2, 2)),
                        Joint3Cdeg: BinaryPrimitives.ReadInt16LittleEndian(s.Slice(4, 2)),
                        Joint4Cdeg: BinaryPrimitives.ReadInt16LittleEndian(s.Slice(6, 2)),
                        Joint5Cdeg: BinaryPrimitives.ReadInt16LittleEndian(s.Slice(8, 2)),
                        Joint6Cdeg: BinaryPrimitives.ReadInt16LittleEndian(s.Slice(10, 2)),
                        LimitAlarmBits: s[12],
                        PumpVacuumKpa: s[13],
                        OreSlotBits: s[14],
                        ExchangeFsmStage: s[15]);
                    break;
                case SchemaDart:
                    dart = new DartCustomTelemetry(
                        TensionPosMm: BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(0, 2)),
                        DartRemaining: s[2],
                        GuideOffsetPx: BinaryPrimitives.ReadInt16LittleEndian(s.Slice(3, 2)),
                        GateState: s[5]);
                    break;
            }
            cursor += required;
        }

        AimMpcTelemetry? aimMpc = null;
        if ((flags & FlagAimMpc) != 0)
        {
            if (cursor + AimMpcSectionBytes > payload.Length)
            {
                error = "PNX aim MPC section truncated";
                return false;
            }
            var s = payload.Slice(cursor, AimMpcSectionBytes);
            aimMpc = new AimMpcTelemetry(
                PredXNorm: BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(0, 2)),
                PredYNorm: BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(2, 2)),
                TargetOmegaCradS: BinaryPrimitives.ReadInt16LittleEndian(s.Slice(4, 2)),
                TrackerMeta: s[6],
                FireFlags: s[7]);
            if (aim is not null)
            {
                aim = aim with { Mpc = aimMpc };
            }
            cursor += AimMpcSectionBytes;
        }

        packet = new PnxDownlinkPacket(
            Version: version,
            SchemaId: schemaId,
            Flags: flags,
            Sequence: seq,
            PayloadLength: payloadLen,
            Common: common,
            Aim: aim,
            Hero: hero,
            Infantry: infantry,
            Sentry: sentry,
            Engineer: engineer,
            Dart: dart,
            AimMpc: aimMpc);
        error = string.Empty;
        return true;
    }

    public static bool TryEncodeDownlink(
        byte schemaId,
        byte seq,
        CommonVehicleExtension? common,
        AimOverlayFrame? aim,
        HeroCustomTelemetry? hero,
        InfantryCustomTelemetry? infantry,
        SentryCustomTelemetry? sentry,
        EngineerCustomTelemetry? engineer,
        DartCustomTelemetry? dart,
        out byte[] frame,
        out string error)
    {
        frame = Array.Empty<byte>();
        byte flags = 0;
        var payloadLen = 0;

        if (common is not null)
        {
            flags |= FlagCommon;
            payloadLen += CommonSectionBytes;
        }
        if (aim is not null)
        {
            flags |= FlagAim;
            payloadLen += AimSectionBytes;
        }

        var hasVehicle = hero is not null || infantry is not null || sentry is not null || engineer is not null || dart is not null;
        var vehicleLen = 0;
        if (hasVehicle)
        {
            vehicleLen = GetVehicleSectionLength(schemaId);
            if (vehicleLen == 0)
            {
                error = $"Unsupported vehicle schema 0x{schemaId:X2}";
                return false;
            }
            flags |= FlagVehicleSpecific;
            payloadLen += vehicleLen;
        }

        var aimMpc = aim?.Mpc;
        if (aimMpc is not null)
        {
            flags |= FlagAimMpc;
            payloadLen += AimMpcSectionBytes;
        }

        if (payloadLen > DownlinkMaxPayloadBytes)
        {
            error = $"PNX downlink payload length {payloadLen} exceeds {DownlinkMaxPayloadBytes}";
            return false;
        }

        var buffer = new byte[DownlinkMinFrameBytes + payloadLen];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(0, 2), DownlinkMagic);
        buffer[2] = ProtocolVersion;
        buffer[3] = schemaId;
        buffer[4] = flags;
        buffer[5] = seq;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(6, 2), (ushort)payloadLen);

        var cursor = DownlinkHeaderBytes;
        if (common is not null)
        {
            var s = buffer.AsSpan(cursor, CommonSectionBytes);
            BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(0, 2), common.CapVoltageMv);
            s[2] = common.CapEnergyPct;
            s[3] = common.ChassisMode;
            BinaryPrimitives.WriteInt16LittleEndian(s.Slice(4, 2), common.ChassisRelYawCdeg);
            BinaryPrimitives.WriteInt16LittleEndian(s.Slice(6, 2), common.GimbalPitchCdeg);
            BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(8, 4), common.StatusBits);
            cursor += CommonSectionBytes;
        }

        if (aim is not null)
        {
            var s = buffer.AsSpan(cursor, AimSectionBytes);
            s[0] = aim.AimState;
            s[1] = aim.TargetId;
            BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(2, 2), aim.BoxCxNorm);
            BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(4, 2), aim.BoxCyNorm);
            s[6] = aim.BoxWNorm;
            s[7] = aim.BoxHNorm;
            BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(8, 2), aim.DistanceCm);
            cursor += AimSectionBytes;
        }

        if (hasVehicle)
        {
            switch (schemaId)
            {
                case SchemaHero when hero is not null:
                {
                    var s = buffer.AsSpan(cursor, HeroSectionBytes);
                    BinaryPrimitives.WriteInt16LittleEndian(s.Slice(0, 2), hero.LobPitchCdeg);
                    BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(2, 2), hero.FricLeftRpm);
                    BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(4, 2), hero.FricRightRpm);
                    s[6] = hero.FeederJammed ? (byte)1 : (byte)0;
                    s[7] = hero.ZoomLevel;
                    BinaryPrimitives.WriteInt16LittleEndian(s.Slice(8, 2), hero.BallisticOffsetX);
                    BinaryPrimitives.WriteInt16LittleEndian(s.Slice(10, 2), hero.BallisticOffsetY);
                    break;
                }
                case SchemaInfantry when infantry is not null:
                {
                    var s = buffer.AsSpan(cursor, InfantrySectionBytes);
                    BinaryPrimitives.WriteInt16LittleEndian(s.Slice(0, 2), infantry.SpinRpm);
                    s[2] = infantry.RuneConfidence;
                    s[3] = infantry.ShootFreqHz;
                    s[4] = infantry.BoosterTempC;
                    break;
                }
                case SchemaSentry when sentry is not null:
                {
                    var s = buffer.AsSpan(cursor, SentrySectionBytes);
                    s[0] = sentry.NavState;
                    BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(1, 2), sentry.NavTargetXCm);
                    BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(3, 2), sentry.NavTargetYCm);
                    s[5] = sentry.SubGimbalLocked ? (byte)1 : (byte)0;
                    BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(6, 2), sentry.DecisionCode);
                    break;
                }
                case SchemaEngineer when engineer is not null:
                {
                    var s = buffer.AsSpan(cursor, EngineerSectionBytes);
                    BinaryPrimitives.WriteInt16LittleEndian(s.Slice(0, 2), engineer.Joint1Cdeg);
                    BinaryPrimitives.WriteInt16LittleEndian(s.Slice(2, 2), engineer.Joint2Cdeg);
                    BinaryPrimitives.WriteInt16LittleEndian(s.Slice(4, 2), engineer.Joint3Cdeg);
                    BinaryPrimitives.WriteInt16LittleEndian(s.Slice(6, 2), engineer.Joint4Cdeg);
                    BinaryPrimitives.WriteInt16LittleEndian(s.Slice(8, 2), engineer.Joint5Cdeg);
                    BinaryPrimitives.WriteInt16LittleEndian(s.Slice(10, 2), engineer.Joint6Cdeg);
                    s[12] = engineer.LimitAlarmBits;
                    s[13] = engineer.PumpVacuumKpa;
                    s[14] = engineer.OreSlotBits;
                    s[15] = engineer.ExchangeFsmStage;
                    break;
                }
                case SchemaDart when dart is not null:
                {
                    var s = buffer.AsSpan(cursor, DartSectionBytes);
                    BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(0, 2), dart.TensionPosMm);
                    s[2] = dart.DartRemaining;
                    BinaryPrimitives.WriteInt16LittleEndian(s.Slice(3, 2), dart.GuideOffsetPx);
                    s[5] = dart.GateState;
                    s[6] = 0;
                    s[7] = 0;
                    break;
                }
                default:
                    error = $"Vehicle telemetry instance does not match schema 0x{schemaId:X2}";
                    return false;
            }
            cursor += vehicleLen;
        }

        if (aimMpc is not null)
        {
            var s = buffer.AsSpan(cursor, AimMpcSectionBytes);
            BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(0, 2), aimMpc.PredXNorm);
            BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(2, 2), aimMpc.PredYNorm);
            BinaryPrimitives.WriteInt16LittleEndian(s.Slice(4, 2), aimMpc.TargetOmegaCradS);
            s[6] = aimMpc.TrackerMeta;
            s[7] = aimMpc.FireFlags;
        }

        buffer[DownlinkHeaderBytes + payloadLen] = ComputeCrc8Maxim(buffer.AsSpan(0, DownlinkHeaderBytes + payloadLen));
        frame = buffer;
        error = string.Empty;
        return true;
    }

    public static bool TryEncodeUplink(
        byte schemaId,
        byte seq,
        ReadOnlySpan<byte> payload,
        out byte[] frame,
        out string error)
    {
        if (payload.Length > UplinkMaxPayloadBytes)
        {
            frame = Array.Empty<byte>();
            error = $"PNX uplink payload length {payload.Length} exceeds {UplinkMaxPayloadBytes}";
            return false;
        }

        var buffer = new byte[UplinkMinFrameBytes + payload.Length];
        buffer[0] = UplinkMagic;
        buffer[1] = schemaId;
        buffer[2] = seq;
        buffer[3] = (byte)payload.Length;
        if (!payload.IsEmpty)
        {
            payload.CopyTo(buffer.AsSpan(UplinkHeaderBytes));
        }
        buffer[UplinkHeaderBytes + payload.Length] = ComputeCrc8Maxim(buffer.AsSpan(0, UplinkHeaderBytes + payload.Length));
        frame = buffer;
        error = string.Empty;
        return true;
    }

    public static bool TryEncodeTacticalUplink(
        byte seq,
        TacticalUplinkPayload tactical,
        out byte[] frame,
        out string error)
    {
        ArgumentNullException.ThrowIfNull(tactical);
        Span<byte> payload = stackalloc byte[TacticalUplinkPayloadBytes];
        payload[0] = tactical.FocusTargetId;
        payload[1] = tactical.FocusPolicy;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.Slice(2, 2), tactical.InvincibleMask);
        payload[4] = tactical.AimModeHint;
        payload[5] = tactical.FocusTtlDs;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.Slice(6, 2), tactical.TacticalFlags);
        payload[8] = 0;
        payload[9] = 0;
        return TryEncodeUplink(SchemaTacticalUplink, seq, payload, out frame, out error);
    }

    public static bool TryDecodeTacticalUplink(
        ReadOnlySpan<byte> frame,
        out byte seq,
        out TacticalUplinkPayload tactical,
        out string error)
    {
        seq = 0;
        tactical = default!;

        if (frame.Length < UplinkMinFrameBytes || frame.Length > UplinkMaxFrameBytes)
        {
            error = $"PNX uplink frame length {frame.Length} out of range [{UplinkMinFrameBytes}..{UplinkMaxFrameBytes}]";
            return false;
        }
        if (frame[0] != UplinkMagic)
        {
            error = $"Invalid PNX uplink magic 0x{frame[0]:X2}";
            return false;
        }
        var schemaId = frame[1];
        if (schemaId != SchemaTacticalUplink)
        {
            error = $"Unexpected PNX uplink schema 0x{schemaId:X2}";
            return false;
        }
        seq = frame[2];
        var payloadLen = frame[3];
        if (payloadLen != TacticalUplinkPayloadBytes)
        {
            error = $"Unexpected tactical uplink payload length {payloadLen}, expected {TacticalUplinkPayloadBytes}";
            return false;
        }
        if (frame.Length < UplinkMinFrameBytes + payloadLen)
        {
            error = $"PNX uplink frame length {frame.Length} shorter than declared payload {payloadLen}";
            return false;
        }
        var expectedCrc = ComputeCrc8Maxim(frame.Slice(0, UplinkHeaderBytes + payloadLen));
        var actualCrc = frame[UplinkHeaderBytes + payloadLen];
        if (expectedCrc != actualCrc)
        {
            error = $"PNX uplink CRC-8 mismatch (expected 0x{expectedCrc:X2}, actual 0x{actualCrc:X2})";
            return false;
        }

        var p = frame.Slice(UplinkHeaderBytes, payloadLen);
        tactical = new TacticalUplinkPayload(
            FocusTargetId: p[0],
            FocusPolicy: p[1],
            InvincibleMask: BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(2, 2)),
            AimModeHint: p[4],
            FocusTtlDs: p[5],
            TacticalFlags: BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(6, 2)));
        error = string.Empty;
        return true;
    }
}
