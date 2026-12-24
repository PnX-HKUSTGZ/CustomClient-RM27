using System;
using Google.Protobuf;
using RmClientDown;
using RmClientUp;

namespace RmClient.Transport.Protocol.Rm2027;

/// <summary>
/// Protobuf serializer/deserializer for all 32 RM2027 V1.0.0 protocol messages.
/// Supports both nested and flat packed uint32 wire formats for RadarInfoToClient.
/// </summary>
public static class Rm2027Codec
{
    public static bool TryEncodeUplink(IMessage message, out string topic, out byte[] payload, out string error)
    {
        ArgumentNullException.ThrowIfNull(message);

        topic = message switch
        {
            KeyboardMouseControl => Rm2027Topics.KeyboardMouseControl,
            CustomControl => Rm2027Topics.CustomControl,
            MapClickCmd => Rm2027Topics.MapClickCmd,
            AssemblyCommand => Rm2027Topics.AssemblyCommand,
            RobotPerformanceSelectionCommand => Rm2027Topics.RobotPerformanceSelectionCommand,
            CommonCommand => Rm2027Topics.CommonCommand,
            RuneActivateCommand => Rm2027Topics.RuneActivateCommand,
            DartCommand => Rm2027Topics.DartCommand,
            SentryCtrlCommand => Rm2027Topics.SentryCtrlCommand,
            _ => string.Empty,
        };

        if (topic.Length == 0)
        {
            payload = Array.Empty<byte>();
            error = $"Unsupported uplink message type: {message.GetType().Name}";
            return false;
        }

        var validation = Rm2027Validator.Validate(message);
        if (!validation.IsValid)
        {
            payload = Array.Empty<byte>();
            error = validation.Error;
            return false;
        }

        payload = message.ToByteArray();
        error = string.Empty;
        return true;
    }

    public static bool TryDecodeDownlink(
        string topic,
        ReadOnlySpan<byte> payload,
        RadarWireFormat radarWireFormat,
        out IMessage? message,
        out string error)
    {
        if (!TryParseDownlink(topic, payload, radarWireFormat, out message, out var parseError) || message is null)
        {
            error = FormatDownlinkError(topic, parseError, payload);
            return false;
        }
        var validation = Rm2027Validator.Validate(message);
        if (validation.IsValid)
        {
            error = string.Empty;
            return true;
        }
        error = FormatDownlinkError(topic, validation.Error, payload);
        message = null;
        return false;
    }

    private static bool TryParseDownlink(
        string topic, ReadOnlySpan<byte> payload, RadarWireFormat radarWireFormat,
        out IMessage? message, out string error)
    {
        message = null;
        error = string.Empty;

        try
        {
            switch (topic)
            {
                case Rm2027Topics.GameStatus:
                    message = GameStatus.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.GlobalUnitStatus:
                    message = GlobalUnitStatus.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.GlobalLogisticsStatus:
                    message = GlobalLogisticsStatus.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.GlobalSpecialMechanism:
                    message = GlobalSpecialMechanism.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.Event:
                    message = Event.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.RobotInjuryStat:
                    message = RobotInjuryStat.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.RobotRespawnStatus:
                    message = RobotRespawnStatus.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.RobotStaticStatus:
                    message = RobotStaticStatus.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.RobotDynamicStatus:
                    message = RobotDynamicStatus.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.RobotModuleStatus:
                    message = RobotModuleStatus.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.RobotPosition:
                    message = RobotPosition.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.Buff:
                    message = Buff.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.PenaltyInfo:
                    message = PenaltyInfo.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.RobotPathPlanInfo:
                    message = RobotPathPlanInfo.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.MapClickInfo:
                    message = MapClickInfo.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.RadarInfoToClient:
                    return TryDecodeRadar(payload, radarWireFormat, out message, out error);
                case Rm2027Topics.CustomByteBlock:
                    message = CustomByteBlock.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.TechCoreMotionStateSync:
                    message = TechCoreMotionStateSync.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.RobotPerformanceSelectionSync:
                    message = RobotPerformanceSelectionSync.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.RuneStatusSync:
                    message = RuneStatusSync.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.SentryStatusSync:
                    message = SentryStatusSync.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.DartSelectTargetStatusSync:
                    message = DartSelectTargetStatusSync.Parser.ParseFrom(payload);
                    return true;
                case Rm2027Topics.SentryCtrlResult:
                    message = SentryCtrlResult.Parser.ParseFrom(payload);
                    return true;
                default:
                    error = "Unknown downlink topic";
                    return false;
            }
        }
        catch (InvalidProtocolBufferException ex)
        {
            error = $"Protobuf parse failed: {ex.Message}";
            return false;
        }
    }

    private static bool TryDecodeRadar(
        ReadOnlySpan<byte> payload,
        RadarWireFormat preferredFormat,
        out IMessage? message,
        out string error)
    {
        if (payload.IsEmpty)
        {
            message = new RadarInfoToClient();
            error = string.Empty;
            return true;
        }

        if (TryDecodeRadarWithFormat(payload, preferredFormat, out var decoded, out var primaryError))
        {
            message = decoded;
            error = string.Empty;
            return true;
        }

        var fallbackFormat = preferredFormat == RadarWireFormat.NestedMessage
            ? RadarWireFormat.FlatPackedUint32
            : RadarWireFormat.NestedMessage;
        if (TryDecodeRadarWithFormat(payload, fallbackFormat, out decoded, out var fallbackError))
        {
            message = decoded;
            error = string.Empty;
            return true;
        }

        message = null;
        error = $"Radar decode failed for {preferredFormat} ({primaryError}) and fallback {fallbackFormat} ({fallbackError})";
        return false;
    }

    private static bool TryDecodeRadarWithFormat(
        ReadOnlySpan<byte> payload,
        RadarWireFormat wireFormat,
        out RadarInfoToClient? message,
        out string error)
    {
        return wireFormat == RadarWireFormat.NestedMessage
            ? TryDecodeRadarNested(payload, out message, out error)
            : TryDecodeRadarFlat(payload, out message, out error);
    }

    private static bool TryDecodeRadarNested(
        ReadOnlySpan<byte> payload,
        out RadarInfoToClient? message,
        out string error)
    {
        message = null;
        error = string.Empty;
        try
        {
            if (!HasStrictNestedRadarWireShape(payload))
            {
                error = "payload wire tags do not match nested RadarSingleRobotInfo structure";
                return false;
            }
            var parsed = RadarInfoToClient.Parser.ParseFrom(payload);
            if (parsed.RadarSingleRobotInfo.Count == 0)
            {
                error = "nested format produced 0 entries from non-empty payload";
                return false;
            }
            message = parsed;
            return true;
        }
        catch (InvalidProtocolBufferException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool TryDecodeRadarFlat(
        ReadOnlySpan<byte> payload,
        out RadarInfoToClient? message,
        out string error)
    {
        message = null;
        error = string.Empty;
        try
        {
            if (CountField1LengthDelimitedChunks(payload) > 1)
            {
                error = "multiple field-1 length-delimited chunks indicate nested format";
                return false;
            }
            var flat = RmRadarFlat.RadarInfoToClient.Parser.ParseFrom(payload);
            var values = flat.RadarSingleRobotInfo;
            if (values.Count == 0)
            {
                error = "flat format produced 0 uint32 values from non-empty payload";
                return false;
            }
            if (values.Count % 3 != 0)
            {
                error = $"flat uint32 count {values.Count} is not a multiple of 3";
                return false;
            }

            var nested = new RadarInfoToClient();
            var count = values.Count / 3;
            for (var i = 0; i < count; i++)
            {
                var offset = i * 3;
                var highlight = values[offset + 2];
                if (highlight > 2u)
                {
                    error = $"flat highlight value {highlight} at index {i} exceeds expected range 0..2";
                    return false;
                }
                nested.RadarSingleRobotInfo.Add(new RadarInfoToClient.Types.RadarSingleRobotInfo
                {
                    TargetPosX = values[offset],
                    TargetPosY = values[offset + 1],
                    IsHighLight = highlight,
                });
            }
            message = nested;
            return true;
        }
        catch (InvalidProtocolBufferException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool HasStrictNestedRadarWireShape(ReadOnlySpan<byte> payload)
    {
        var input = new CodedInputStream(payload.ToArray());
        var foundEntry = false;
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            var fieldNumber = WireFormat.GetTagFieldNumber(tag);
            var wireType = WireFormat.GetTagWireType(tag);
            if (fieldNumber != 1)
            {
                input.SkipLastField();
                continue;
            }
            if (wireType != WireFormat.WireType.LengthDelimited)
            {
                return false;
            }
            foundEntry = true;
            var entryBytes = input.ReadBytes();
            var subInput = new CodedInputStream(entryBytes.ToByteArray());
            uint subTag;
            while ((subTag = subInput.ReadTag()) != 0)
            {
                var subField = WireFormat.GetTagFieldNumber(subTag);
                var subWire = WireFormat.GetTagWireType(subTag);
                if (subField is < 1 or > 3 || subWire != WireFormat.WireType.Varint)
                {
                    return false;
                }
                _ = subInput.ReadUInt32();
            }
        }
        return foundEntry;
    }

    private static int CountField1LengthDelimitedChunks(ReadOnlySpan<byte> payload)
    {
        var input = new CodedInputStream(payload.ToArray());
        var count = 0;
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (WireFormat.GetTagFieldNumber(tag) == 1
                && WireFormat.GetTagWireType(tag) == WireFormat.WireType.LengthDelimited)
            {
                count++;
            }
            input.SkipLastField();
        }
        return count;
    }

    private static string FormatDownlinkError(string topic, string reason, ReadOnlySpan<byte> payload)
    {
        var preview = FormatPayloadHexPreview(payload);
        return $"[{topic}] {reason} (len={payload.Length}, hex={preview})";
    }

    private static string FormatPayloadHexPreview(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            return "<empty>";
        }
        var count = Math.Min(payload.Length, 16);
        var hex = Convert.ToHexString(payload[..count]);
        return payload.Length > count ? $"{hex}..." : hex;
    }
}
