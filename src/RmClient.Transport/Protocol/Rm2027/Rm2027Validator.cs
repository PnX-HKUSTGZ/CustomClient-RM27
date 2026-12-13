using Google.Protobuf;
using RmClientDown;
using RmClientUp;

namespace RmClient.Transport.Protocol.Rm2027;

public readonly record struct ValidationResult(bool IsValid, string Error)
{
    public static ValidationResult Ok() => new(true, string.Empty);
    public static ValidationResult Fail(string error) => new(false, error);
}

/// <summary>
/// Pre-send protocol constraint validator matching RM2027 V1.0.0 PDF §2.2 and rm2027-comm-backend/src/api/validate.cpp.
/// </summary>
public static class Rm2027Validator
{
    public const int CustomControlMaxBytes = 60;
    public const int CustomByteBlockMaxBytes = 300;
    public const int MapClickRobotIdBytes = 7;
    public const int GlobalUnitRobotHealthCount = 8;
    public const int RadarTargetCount = 8;

    public static ValidationResult Validate(IMessage message)
    {
        switch (message)
        {
            case CustomControl m:
                if (m.Data.Length > CustomControlMaxBytes)
                {
                    return ValidationResult.Fail($"CustomControl.data length {m.Data.Length} exceeds {CustomControlMaxBytes} bytes (§2.2.2)");
                }
                return ValidationResult.Ok();

            case CustomByteBlock m:
                if (m.Data.Length > CustomByteBlockMaxBytes)
                {
                    return ValidationResult.Fail($"CustomByteBlock.data length {m.Data.Length} exceeds {CustomByteBlockMaxBytes} bytes (§2.2.20)");
                }
                return ValidationResult.Ok();

            case MapClickCmd m:
                if (m.RobotId.Length != MapClickRobotIdBytes)
                {
                    return ValidationResult.Fail($"MapClickCmd.robot_id 长度 {m.RobotId.Length} 必须为 {MapClickRobotIdBytes} 字节 (§2.2.18)");
                }
                if (m.Mode is < 1 or > 4)
                {
                    return ValidationResult.Fail($"MapClickCmd.mode {m.Mode} 必须在 1..4 之间 (§2.2.18)");
                }
                if (m.Mode == 4 && m.Ascii != 0 && !IsAllowedMapClickAscii((int)m.Ascii))
                {
                    return ValidationResult.Fail($"MapClickCmd.ascii {(int)m.Ascii} 不在协议允许字母表内 (§2.2.18)");
                }
                if (!float.IsFinite(m.MapX) || !float.IsFinite(m.MapY))
                {
                    return ValidationResult.Fail("MapClickCmd 地图坐标必须是有限数 (§2.2.18)");
                }
                return ValidationResult.Ok();

            case MapClickInfo m:
                if (m.RobotId.Length != MapClickRobotIdBytes && !(m.IsSendAll != 0 && m.RobotId.Length == 0))
                {
                    return ValidationResult.Fail($"MapClickInfo.robot_id length {m.RobotId.Length} must be {MapClickRobotIdBytes} bytes (§2.2.17)");
                }
                return ValidationResult.Ok();

            case KeyboardMouseControl m:
                if (m.KeyboardValue > 0xFFFFu)
                {
                    return ValidationResult.Fail($"KeyboardMouseControl.keyboard_value {m.KeyboardValue} exceeds 0xFFFF (§2.2.1)");
                }
                return ValidationResult.Ok();

            case CommonCommand m:
                if (m.CmdType < 1 || m.CmdType > 6)
                {
                    return ValidationResult.Fail($"CommonCommand.cmd_type {m.CmdType} must be in 1..6 (§2.2.25)");
                }
                if (m.CmdType == 1 && (m.Param == 0 || m.Param % 10 != 0))
                {
                    return ValidationResult.Fail("CommonCommand cmd_type=1 (17mm ammo) param must be a positive multiple of 10 (§2.2.25)");
                }
                if (m.CmdType == 2 && m.Param == 0)
                {
                    return ValidationResult.Fail("CommonCommand cmd_type=2 (42mm ammo) param must be > 0 (§2.2.25)");
                }
                return ValidationResult.Ok();

            case RuneActivateCommand m:
                if (m.Activate != 1)
                {
                    return ValidationResult.Fail("RuneActivateCommand.activate must be 1 (§2.2.26)");
                }
                return ValidationResult.Ok();

            case AssemblyCommand m:
                if (m.Operation > 2)
                {
                    return ValidationResult.Fail($"AssemblyCommand.operation {m.Operation} 必须在 0..2 之间 (§2.2.21)");
                }
                if (m.Operation == 1 ? m.Difficulty is < 1 or > 4 : m.Difficulty > 4)
                {
                    return ValidationResult.Fail($"AssemblyCommand.difficulty {m.Difficulty} 必须在 1..4 之间 (§2.2.21)");
                }
                return ValidationResult.Ok();

            case RobotPerformanceSelectionCommand m:
                if (m.Shooter is < 1 or > 2 || m.Chassis is < 1 or > 2 || m.SentryControl > 1)
                {
                    return ValidationResult.Fail("RobotPerformanceSelectionCommand values exceed RM2027 ranges (§2.2.23)");
                }
                return ValidationResult.Ok();

            case SentryCtrlCommand m:
                if (m.CommandId != 1 && (m.CommandId < 3 || m.CommandId > 12))
                {
                    return ValidationResult.Fail($"SentryCtrlCommand.command_id {m.CommandId} must be 1 or 3..12 (§2.2.31)");
                }
                return ValidationResult.Ok();

            case GlobalSpecialMechanism m when m.MechanismId.Count != m.MechanismTimeSec.Count:
                return ValidationResult.Fail("GlobalSpecialMechanism IDs and times must be paired (§2.2.6)");

            case GlobalUnitStatus m:
                if (m.RobotHealth.Count != 0 && m.RobotHealth.Count != GlobalUnitRobotHealthCount)
                {
                    return ValidationResult.Fail($"GlobalUnitStatus.robot_health count {m.RobotHealth.Count} must be 0 or {GlobalUnitRobotHealthCount} (§2.2.4)");
                }
                return ValidationResult.Ok();

            case RadarInfoToClient m:
                if (m.RadarSingleRobotInfo.Count != 0 && m.RadarSingleRobotInfo.Count != RadarTargetCount)
                {
                    return ValidationResult.Fail($"RadarInfoToClient.radar_single_robot_info count {m.RadarSingleRobotInfo.Count} must be 0 or {RadarTargetCount} (§2.2.19)");
                }
                return ValidationResult.Ok();

            case DartCommand m:
                if (m.TargetId is < 1 or > 5)
                {
                    return ValidationResult.Fail($"DartCommand.target_id {m.TargetId} 必须在 1..5 之间 (§2.2.29)");
                }
                return ValidationResult.Ok();

            default:
                return ValidationResult.Ok();
        }
    }

    public static bool IsAllowedMapClickAscii(int ascii) =>
        RmClient.Core.State.DomainLabels.IsAllowedMapClickAscii(ascii);
}
