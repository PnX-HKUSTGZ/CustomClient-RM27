using System;
using Google.Protobuf;
using RmClient.Core.Commands;
using RmClient.Core.State;
using RmClientUp;

namespace RmClient.Transport.Protocol.Rm2027;

/// <summary>
/// Builds validated RM2027 V1.0.0 uplink protobuf messages from domain commands.
/// </summary>
public static class Rm2027UplinkBuilder
{
    public static bool TryBuildPurchaseAmmo(int amount, int caliber, out CommonCommand command, out string error)
    {
        command = new CommonCommand();
        if (amount <= 0 || amount > TerminalCommands.MaxPurchaseAmount)
        {
            error = $"弹量须在 1..{TerminalCommands.MaxPurchaseAmount}";
            return false;
        }
        if (caliber == 17)
        {
            if (amount % 10 != 0)
            {
                error = "17 mm 补弹数量必须是 10 的倍数";
                return false;
            }
            command.CmdType = 1;
            command.Param = (uint)amount;
        }
        else if (caliber == 42)
        {
            command.CmdType = 2;
            command.Param = (uint)amount;
        }
        else
        {
            error = "口径仅支持 17 或 42";
            return false;
        }

        var validation = Rm2027Validator.Validate(command);
        error = validation.Error;
        return validation.IsValid;
    }

    public static bool TryBuildRemoteExchange(RemoteExchangeKind kind, out CommonCommand command, out string error)
    {
        command = new CommonCommand();
        switch (kind)
        {
            case RemoteExchangeKind.Ammo:
                command.CmdType = 5;
                command.Param = 1;
                break;
            case RemoteExchangeKind.Health:
                command.CmdType = 6;
                command.Param = 1;
                break;
            case RemoteExchangeKind.AirSupport:
                error = "RM2027 协议已移除空中支援指令";
                return false;
            case RemoteExchangeKind.Energy:
                error = "RM2027 协议不支持远程兑换底盘能量";
                return false;
            default:
                error = "不支持的远程兑换类型";
                return false;
        }

        var validation = Rm2027Validator.Validate(command);
        error = validation.Error;
        return validation.IsValid;
    }

    public static CommonCommand BuildRespawn(bool paid) => new()
    {
        CmdType = paid ? 4u : 3u,
        Param = 1,
    };

    public static bool TryBuildMapClick(
        NormalizedPoint position,
        MapMarkerKind kind,
        int receiverId,
        TeamSide activeTeam,
        out MapClickCmd command,
        out string error) =>
        TryBuildMapClick(position, kind, receiverId, activeTeam, 0, 0, out command, out error);

    public static bool TryBuildMapClick(
        NormalizedPoint position,
        MapMarkerKind kind,
        int receiverId,
        TeamSide activeTeam,
        int enemyId,
        int ascii,
        out MapClickCmd command,
        out string error)
    {
        command = new MapClickCmd();
        if (!position.IsInBounds)
        {
            error = "地图坐标必须在 [0, 1] 范围内";
            return false;
        }

        var robotBytes = new byte[Rm2027Validator.MapClickRobotIdBytes];
        uint isSendAll;
        if (receiverId == TerminalCommands.TeamReceiver)
        {
            isSendAll = 2;
        }
        else
        {
            isSendAll = 0;
            var protoId = Rm2027Ids.ToProtocolRobotId(activeTeam, receiverId);
            if (protoId < 1 || protoId > byte.MaxValue)
            {
                error = $"无效接收机器人 ID: {receiverId}";
                return false;
            }
            robotBytes[0] = (byte)protoId;
        }

        var (xMeters, yMeters) = Rm2027Ids.NormalizedToWorldMeters(position);
        command.IsSendAll = isSendAll;
        command.RobotId = ByteString.CopyFrom(robotBytes);
        // Note: RM2027 proto defines mode (field 3) for marker kind and type (field 6) for map/robot mode.
        command.Mode = kind switch
        {
            MapMarkerKind.Attack => 1u,
            MapMarkerKind.Defend => 2u,
            MapMarkerKind.Alert => 3u,
            _ => 1u,
        };
        command.EnemyId = (uint)Math.Clamp(enemyId, 0, 255);
        command.Ascii = (uint)Math.Clamp(ascii, 0, 255);
        command.Type = 1;
        command.MapX = xMeters;
        command.MapY = yMeters;

        var validation = Rm2027Validator.Validate(command);
        error = validation.Error;
        return validation.IsValid;
    }

    public static RuneActivateCommand BuildRuneActivate() => new() { Activate = 1 };

    public static bool TryBuildAssembly(int operation, int difficulty, out AssemblyCommand command, out string error)
    {
        command = new AssemblyCommand
        {
            Operation = (uint)Math.Max(0, operation),
            Difficulty = (uint)Math.Max(0, difficulty),
        };
        var validation = Rm2027Validator.Validate(command);
        error = validation.Error;
        return validation.IsValid;
    }

    public static bool TryBuildPerformanceSelection(
        int shooter,
        int chassis,
        int sentryControl,
        out RobotPerformanceSelectionCommand command,
        out string error)
    {
        command = new RobotPerformanceSelectionCommand
        {
            Shooter = (uint)Math.Max(0, shooter),
            Chassis = (uint)Math.Max(0, chassis),
            SentryControl = (uint)Math.Max(0, sentryControl),
        };
        var validation = Rm2027Validator.Validate(command);
        error = validation.Error;
        return validation.IsValid;
    }

    public static bool TryBuildSentryControl(int commandId, out SentryCtrlCommand command, out string error)
    {
        command = new SentryCtrlCommand { CommandId = (uint)Math.Max(0, commandId) };
        var validation = Rm2027Validator.Validate(command);
        error = validation.Error;
        return validation.IsValid;
    }

    public static DartCommand BuildDartCommand(int targetId, bool open, bool launchConfirm) => new()
    {
        TargetId = (uint)Math.Max(0, targetId),
        Open = open,
        LaunchConfirm = launchConfirm,
    };

    public static bool TryBuildKeyboardMouse(
        int mouseX,
        int mouseY,
        int mouseZ,
        bool leftDown,
        bool rightDown,
        uint keyboardValue,
        bool midDown,
        out KeyboardMouseControl command,
        out string error)
    {
        command = new KeyboardMouseControl
        {
            MouseX = mouseX,
            MouseY = mouseY,
            MouseZ = mouseZ,
            LeftButtonDown = leftDown,
            RightButtonDown = rightDown,
            KeyboardValue = keyboardValue,
            MidButtonDown = midDown,
        };
        var validation = Rm2027Validator.Validate(command);
        error = validation.Error;
        return validation.IsValid;
    }

    public static bool TryBuildCustomControl(byte[] data, out CustomControl command, out string error)
    {
        ArgumentNullException.ThrowIfNull(data);
        command = new CustomControl { Data = ByteString.CopyFrom(data) };
        var validation = Rm2027Validator.Validate(command);
        error = validation.Error;
        return validation.IsValid;
    }
}
