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
        if (!TryParseDownlink(topic, payload, radarWireFormat, out message, out error) || message is null)
        {
            return false;
        }
        var validation = Rm2027Validator.Validate(message);
        if (validation.IsValid)
        {
            return true;
        }
        error = validation.Error;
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
                    error = $"Unknown downlink topic: {topic}";
                    return false;
            }
        }
        catch (InvalidProtocolBufferException ex)
        {
            error = topic == Rm2027Topics.RadarInfoToClient
                ? $"Protobuf parse failed for {topic} (check nested/flat radar wire format): {ex.Message}"
                : $"Protobuf parse failed for {topic}: {ex.Message}";
            return false;
        }
    }

    private static bool TryDecodeRadar(
        ReadOnlySpan<byte> payload,
        RadarWireFormat radarWireFormat,
        out IMessage? message,
        out string error)
    {
        error = string.Empty;
        if (radarWireFormat == RadarWireFormat.NestedMessage)
        {
            message = RadarInfoToClient.Parser.ParseFrom(payload);
            return true;
        }

        var flat = RmRadarFlat.RadarInfoToClient.Parser.ParseFrom(payload);
        var values = flat.RadarSingleRobotInfo;
        if (values.Count % 3 != 0)
        {
            message = null;
            error = $"Protobuf parse failed for {Rm2027Topics.RadarInfoToClient} (check nested/flat radar wire format): Flat uint32 count {values.Count} is not a multiple of 3.";
            return false;
        }

        var nested = new RadarInfoToClient();
        var count = values.Count / 3;
        for (var i = 0; i < count; i++)
        {
            var offset = i * 3;
            nested.RadarSingleRobotInfo.Add(new RadarInfoToClient.Types.RadarSingleRobotInfo
            {
                TargetPosX = values[offset],
                TargetPosY = values[offset + 1],
                IsHighLight = values[offset + 2],
            });
        }
        message = nested;
        return true;
    }
}
