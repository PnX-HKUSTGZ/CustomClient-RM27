using System;
using System.Collections.Generic;
using Godot;
using RmClient.Core.State;

namespace RmClient.App.Ui.Components;

/// <summary>
/// Centralized loader and cache for robot icon tiers:
/// 3D portraits (HUD and Scoreboard) and simplified pixel icons (Squad cards).
/// </summary>
public static class RobotIconCatalog
{
    private static readonly Dictionary<string, Texture2D?> Cache = new(StringComparer.Ordinal);
    private static readonly string[] PrewarmPaths =
    {
        "res://assets/portraits/heavy_red.png",
        "res://assets/portraits/heavy_blue.png",
        "res://assets/portraits/infantry_red.png",
        "res://assets/portraits/infantry_blue.png",
        "res://assets/portraits/aerial_red.png",
        "res://assets/portraits/aerial_blue.png",
        "res://assets/portraits/sentry_red.png",
        "res://assets/portraits/sentry_blue.png",
        "res://assets/portraits/dart_red.png",
        "res://assets/portraits/dart_blue.png",
        "res://assets/portraits/radar_red.png",
        "res://assets/portraits/radar_blue.png",
        "res://assets/icons/squad/heavy_red.png",
        "res://assets/icons/squad/heavy_blue.png",
        "res://assets/icons/squad/infantry_red.png",
        "res://assets/icons/squad/infantry_blue.png",
        "res://assets/icons/squad/aerial_red.png",
        "res://assets/icons/squad/aerial_blue.png",
        "res://assets/icons/squad/sentry_red.png",
        "res://assets/icons/squad/sentry_blue.png",
        "res://assets/icons/squad/dart_red.png",
        "res://assets/icons/squad/dart_blue.png",
        "res://assets/icons/squad/radar_red.png",
        "res://assets/icons/squad/radar_blue.png",
    };

    public static int PrewarmCount => PrewarmPaths.Length;

    public static void PrewarmAt(int index)
    {
        if (index < 0 || index >= PrewarmPaths.Length)
        {
            return;
        }
        var texture = LoadCached(PrewarmPaths[index]);
        _ = texture?.GetRid();
    }

    public static string ResolveKind(int robotId) => (robotId >= 100 ? robotId - 100 : robotId) switch
    {
        1 => "heavy",
        3 or 4 or 5 => "infantry",
        6 => "aerial",
        7 => "sentry",
        8 => "dart",
        9 => "radar",
        _ => "infantry",
    };

    public static Texture2D? GetPortrait(int robotId, TeamSide side) =>
        GetPortrait(robotId, side.ToCode());

    public static Texture2D? GetPortrait(int robotId, string sideCode)
    {
        var kind = ResolveKind(robotId);
        var side = NormalizeSide(sideCode);
        return LoadCached($"res://assets/portraits/{kind}_{side}.png");
    }

    public static Texture2D? GetScoreboardIcon(int robotId, TeamSide side) =>
        GetPortrait(robotId, side);

    public static Texture2D? GetSquadPixelIcon(int robotId, TeamSide side) =>
        GetSquadPixelIcon(robotId, side.ToCode());

    public static Texture2D? GetSquadPixelIcon(int robotId, string sideCode)
    {
        var kind = ResolveKind(robotId);
        var side = NormalizeSide(sideCode);
        return LoadCached($"res://assets/icons/squad/{kind}_{side}.png");
    }

    private static string NormalizeSide(string sideCode) =>
        string.Equals(sideCode, "blue", StringComparison.OrdinalIgnoreCase) ? "blue" : "red";

    private static Texture2D? LoadCached(string path)
    {
        if (!Cache.TryGetValue(path, out var texture))
        {
            texture = ResourceLoader.Exists(path) ? ResourceLoader.Load<Texture2D>(path) : null;
            Cache[path] = texture;
        }
        return texture;
    }
}
