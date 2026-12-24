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
        if (receiverId == TerminalCommands.TeamReceiverExcludeSentry)
        {
            isSendAll = 1;
        }
        else if (receiverId == TerminalCommands.TeamReceiver)
        {
            isSendAll = 2;
        }
        else
        {
            isSendAll = 0;
            var protoId = Rm2027Ids.ToProtocolRobotId(activeTeam, receiverId);
            if (protoId > byte.MaxValue || !Rm2027Ids.TryParseProtocolRobotId(protoId, out _, out _))
            {
                error = $"无效接收机器人 ID: {receiverId}";
                return false;
            }
            robotBytes[0] = (byte)protoId;
        }

        var (xMeters, yMeters) = Rm2027Ids.NormalizedToWorldMeters(position);
        command.IsSendAll = isSendAll;
        command.RobotId = ByteString.CopyFrom(robotBytes);
        var safeAscii = Math.Clamp(ascii, 0, 255);
        if (safeAscii != 0 && !Rm2027Validator.IsAllowedMapClickAscii(safeAscii))
        {
            error = $"自定义地图标记字符 {(char)safeAscii} 不符合 RM2027 协议规范";
            return false;
        }
        // Note: RM2027 proto defines mode (field 3) for marker kind (4=custom ASCII) and type (field 6) for map/robot mode.
        command.Mode = safeAscii != 0
            ? 4u
            : kind switch
            {
                MapMarkerKind.Attack => 1u,
                MapMarkerKind.Defend => 2u,
                MapMarkerKind.Alert => 3u,
                _ => 1u,
            };
        var safeEnemyId = Math.Clamp(enemyId, 0, 255);
        if (safeEnemyId > 0)
        {
            var opponentSide = Rm2027Ids.OpponentOf(activeTeam);
            var protoEnemyId = Rm2027Ids.ToProtocolRobotId(opponentSide, safeEnemyId);
            if (protoEnemyId <= 0)
            {
                error = $"无效敌方机器人 ID: {enemyId}";
                return false;
            }
            command.EnemyId = (uint)protoEnemyId;
            command.Type = 2u;
        }
        else
        {
            command.EnemyId = 0u;
            command.Type = 1u;
        }
        command.Ascii = (uint)safeAscii;
        command.MapX = xMeters;
        command.MapY = yMeters;

        var validation = Rm2027Validator.Validate(command);
        error = validation.Error;
        return validation.IsValid;
    }

    public static RuneActivateCommand BuildRuneActivate() => new() { Activate = 1 };

    public static bool TryBuildAssembly(int operation, int difficulty, out AssemblyCommand command, out string error)
    {
        if (operation < 0 || difficulty < 1)
        {
            command = new AssemblyCommand();
            error = "装配操作码须 >= 0 且难度须在 1..4";
            return false;
        }
        command = new AssemblyCommand
        {
            Operation = (uint)operation,
            Difficulty = (uint)difficulty,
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
        if (shooter is < 0 or > 2 || chassis is < 0 or > 2 || sentryControl is < 0 or > 1)
        {
            command = new RobotPerformanceSelectionCommand();
            error = "发射/底盘性能体系须为 0..2，哨兵控制须为 0 或 1";
            return false;
        }
        command = new RobotPerformanceSelectionCommand
        {
            Shooter = (uint)shooter,
            Chassis = (uint)chassis,
            SentryControl = (uint)sentryControl,
        };
        var validation = Rm2027Validator.Validate(command);
        error = validation.Error;
        return validation.IsValid;
    }

    public static bool TryBuildSentryControl(int commandId, out SentryCtrlCommand command, out string error)
    {
        if (commandId < 0)
        {
            command = new SentryCtrlCommand();
            error = "哨兵控制指令 ID 不能为负数";
            return false;
        }
        command = new SentryCtrlCommand { CommandId = (uint)commandId };
        var validation = Rm2027Validator.Validate(command);
        error = validation.Error;
        return validation.IsValid;
    }

    public static bool TryBuildDartCommand(int targetId, bool open, bool launchConfirm, out DartCommand command, out string error)
    {
        if (targetId < 1 || targetId > 5)
        {
            command = new DartCommand();
            error = "飞镖目标 ID 必须在 1..5";
            return false;
        }
        command = new DartCommand
        {
            TargetId = (uint)targetId,
            Open = open,
            LaunchConfirm = launchConfirm,
        };
        var validation = Rm2027Validator.Validate(command);
        error = validation.Error;
        return validation.IsValid;
    }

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
