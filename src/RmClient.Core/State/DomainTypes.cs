using System;

namespace RmClient.Core.State;

public enum TeamSide
{
    Red,
    Blue,
}

public enum MapMarkerKind
{
    Attack,
    Defend,
    Alert,
}

public enum RemoteExchangeKind
{
    Ammo,
    Health,
}

public enum ModuleConnectionState
{
    Unknown = 0,
    Online = 1,
    Offline = 2,
    NonstandardOnline = 3,
    Fault = 4,
    NotApplicable = 5,
}

/// <summary>
/// Normalized arena coordinate in [0, 1] x [0, 1], independent of engine vector types.
/// </summary>
public readonly record struct NormalizedPoint(float X, float Y)
{
    public static NormalizedPoint Zero => new(0f, 0f);

    public bool IsFinite => float.IsFinite(X) && float.IsFinite(Y);

    public bool IsInBounds => IsFinite && X >= 0f && X <= 1f && Y >= 0f && Y <= 1f;

    public NormalizedPoint Mirrored() => new(1f - X, 1f - Y);
}

/// <summary>
/// Per-source damage breakdown and killer identifier reported by RobotInjuryStat.
/// </summary>
public readonly record struct RobotInjurySummary(
    int TotalDamage,
    int CollisionDamage,
    int SmallProjectileDamage,
    int LargeProjectileDamage,
    int DartSplashDamage,
    int ModuleOfflineDamage,
    int OfflineDamage,
    int PenaltyDamage,
    int ServerKillDamage,
    int KillerId)
{
    public static RobotInjurySummary Empty => default;
}

/// <summary>
/// Single robot target entry reported by RadarInfoToClient.
/// </summary>
public readonly record struct RadarTargetSample(
    TeamSide Team,
    int RobotId,
    NormalizedPoint Position,
    int HighlightState,
    bool IsValid)
{
    public bool IsHighlighted => HighlightState != 0;

    public RadarTargetSample(
        TeamSide team,
        int robotId,
        NormalizedPoint position,
        bool isHighlighted,
        bool isValid)
        : this(team, robotId, position, isHighlighted ? 1 : 0, isValid)
    {
    }
}

public readonly record struct RobotBuffEntry(
    int BuffType,
    int BuffLevel,
    int MaxTimeSeconds,
    int LeftTimeSeconds);

public readonly record struct SpecialMechanismEntry(
    int MechanismId,
    int TimeSeconds);

public readonly record struct PenaltyState(
    int PenaltyType,
    int EffectSeconds,
    int TotalPenaltyCount)
{
    public static PenaltyState Empty => default;
}

public readonly record struct TechCoreMotionState(
    int MaxDifficultyLevel,
    int BasicState,
    int PutInState,
    int MoveState,
    int RotateState,
    int EnemyCoreStatus,
    int RemainTimeAllSeconds,
    int RemainTimeStepSeconds)
{
    public static TechCoreMotionState Empty => default;
}

public readonly record struct PerformanceSelectionState(
    int Shooter,
    int Chassis,
    int SentryControl)
{
    public static PerformanceSelectionState Empty => default;
}

public readonly record struct RuneState(
    int RuneStatus,
    int ActivatedArms,
    float AverageRings)
{
    public static RuneState Empty => default;
}

public readonly record struct SentryState(
    int PostureId,
    bool IsWeakened,
    bool IsPowered,
    int LastCommandId,
    int LastResultCode)
{
    public static SentryState Empty => default;
}

public sealed record RobotPathPlanState(
    int Intention,
    int StartX,
    int StartY,
    int[] OffsetX,
    int[] OffsetY,
    int SenderId)
{
    public static RobotPathPlanState Empty { get; } = new(0, 0, 0, Array.Empty<int>(), Array.Empty<int>(), 0);
}

public readonly record struct DartState(
    int TargetId,
    int GateState)
{
    public bool IsOpen => GateState is 1 or 2;

    public DartState(int targetId, bool isOpen)
        : this(targetId, isOpen ? 2 : 0)
    {
    }

    public static DartState Empty => default;
}

public enum FloatingEventTone
{
    Neutral,
    Positive,
    Negative,
    Red,
    Blue,
}

public readonly record struct FloatingEventEntry(
    int EventId,
    string Text,
    FloatingEventTone Tone,
    double TimestampUnixSeconds);

public static class DomainLabels
{
    public static string ToCode(this TeamSide side) => side == TeamSide.Red ? "red" : "blue";

    public static string ToDisplayTitle(this TeamSide side) => side == TeamSide.Red ? "红方" : "蓝方";

    public static string ToBuffDisplayName(int buffType) => buffType switch
    {
        1 => "攻击",
        2 => "防御",
        3 => "冷却",
        4 => "底盘功率",
        5 => "回血",
        6 => "可兑换弹丸",
        7 => "地形跨越（预备）",
        _ => $"增益#{buffType}",
    };

    public static string MatchStageLabel(int stage) => stage switch
    {
        0 => "未开始",
        1 => "准备阶段",
        2 => "15s 自检",
        3 => "5s 倒计时",
        4 => "比赛进行中",
        5 => "结算中",
        _ => "状态未知",
    };

    public static string FormatPenaltyType(int penaltyType) => penaltyType switch
    {
        0 => "无判罚",
        1 => "黄牌警告",
        2 => "双黄牌警告",
        3 => "红牌罚下",
        4 => "判负",
        5 => "超功率/热量判罚",
        6 => "其他违规判罚",
        _ => $"未知判罚 (#{penaltyType})",
    };

    public static string FormatSentryResultCode(int resultCode) => resultCode switch
    {
        0 => "指令执行成功",
        1 => "指令无效（代码 1）",
        2 => "哨兵离线或不可用（代码 2）",
        3 => "指令冷却中（代码 3）",
        4 => "经济或条件不足（代码 4）",
        _ => $"执行失败（代码 {resultCode}）",
    };

    public static string FormatRobotProtocolId(int protocolId)
    {
        if (protocolId == 0)
        {
            return "无";
        }
        string side;
        int localId;
        if (protocolId is >= 1 and <= 11)
        {
            side = "红方";
            localId = protocolId;
        }
        else if (protocolId is >= 101 and <= 111)
        {
            side = "蓝方";
            localId = protocolId - 100;
        }
        else
        {
            return $"未知单位 #{protocolId}";
        }

        return localId switch
        {
            10 => $"{side} 基地",
            11 => $"{side} 前哨站",
            2 => $"{side} 2号 预留",
            _ => $"{side} {localId}号 {LiveScenario.RobotTitle(localId)}",
        };
    }

    public static bool IsAllowedMapClickAscii(int ascii) =>
        ascii is (>= 'C' and <= 'L') or 'N' or 'O' or (>= 'Q' and <= 'Z');

    public static bool TryParseTeamSide(string? value, out TeamSide side)
    {
        var trimmed = value?.Trim();
        if (string.Equals(trimmed, "red", StringComparison.OrdinalIgnoreCase))
        {
            side = TeamSide.Red;
            return true;
        }
        if (string.Equals(trimmed, "blue", StringComparison.OrdinalIgnoreCase))
        {
            side = TeamSide.Blue;
            return true;
        }
        side = default;
        return false;
    }

    public static string ToCode(this MapMarkerKind kind) => kind switch
    {
        MapMarkerKind.Attack => "attack",
        MapMarkerKind.Defend => "defend",
        MapMarkerKind.Alert => "alert",
        _ => "attack",
    };

    public static bool TryParseMarkerKind(string? value, out MapMarkerKind kind)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "attack":
                kind = MapMarkerKind.Attack;
                return true;
            case "defend":
                kind = MapMarkerKind.Defend;
                return true;
            case "alert":
                kind = MapMarkerKind.Alert;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    public static string ToCode(this RemoteExchangeKind kind) => kind switch
    {
        RemoteExchangeKind.Ammo => "ammo",
        RemoteExchangeKind.Health => "health",
        _ => "ammo",
    };

    public static bool TryParseExchangeKind(string? value, out RemoteExchangeKind kind)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "ammo":
                kind = RemoteExchangeKind.Ammo;
                return true;
            case "health":
                kind = RemoteExchangeKind.Health;
                return true;
            default:
                kind = default;
                return false;
        }
    }
}
