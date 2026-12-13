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
    bool IsHighlighted,
    bool IsValid);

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
    public bool IsOpen => GateState != 0;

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
