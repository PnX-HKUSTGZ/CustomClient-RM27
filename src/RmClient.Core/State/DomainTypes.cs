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
    AirSupport,
    Energy,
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

public static class DomainLabels
{
    public static string ToCode(this TeamSide side) => side == TeamSide.Red ? "red" : "blue";

    public static string ToDisplayTitle(this TeamSide side) => side == TeamSide.Red ? "红方" : "蓝方";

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

    public static bool TryParseTeamSide(string? value, out TeamSide side)
    {
        if (string.Equals(value, "red", StringComparison.Ordinal))
        {
            side = TeamSide.Red;
            return true;
        }
        if (string.Equals(value, "blue", StringComparison.Ordinal))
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
        switch (value)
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
        RemoteExchangeKind.AirSupport => "air_support",
        RemoteExchangeKind.Energy => "energy",
        _ => "ammo",
    };

    public static bool TryParseExchangeKind(string? value, out RemoteExchangeKind kind)
    {
        switch (value)
        {
            case "ammo":
                kind = RemoteExchangeKind.Ammo;
                return true;
            case "health":
                kind = RemoteExchangeKind.Health;
                return true;
            case "air_support":
                kind = RemoteExchangeKind.AirSupport;
                return true;
            case "energy":
                kind = RemoteExchangeKind.Energy;
                return true;
            default:
                kind = default;
                return false;
        }
    }
}
