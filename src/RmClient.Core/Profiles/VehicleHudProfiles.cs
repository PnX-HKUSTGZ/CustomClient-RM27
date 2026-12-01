using System.Collections.Generic;

namespace RmClient.Core.Profiles;

public enum VehicleKind
{
    Unknown = 0,
    Hero = 1,
    Engineer = 2,
    Infantry = 3,
    Aerial = 4,
    Sentry = 5,
    Dart = 6,
}

public enum HudSlotId
{
    UpperLeft = 0,
    UpperRight = 1,
}

public sealed record VehicleHudProfile(
    VehicleKind Vehicle,
    string? UpperLeftWidgetId,
    string? UpperRightWidgetId);

/// <summary>
/// Maps RoboMaster robot IDs to vehicle kinds and default upper-HUD slot widget bindings.
/// </summary>
public static class VehicleProfileRegistry
{
    public const string WidgetChassisTelemetry = "vehicle.chassis_telemetry";
    public const string WidgetCombatTelemetry = "vehicle.combat_telemetry";

    private static readonly Dictionary<VehicleKind, VehicleHudProfile> Defaults = new()
    {
        [VehicleKind.Hero] = new(VehicleKind.Hero, WidgetChassisTelemetry, WidgetCombatTelemetry),
        [VehicleKind.Engineer] = new(VehicleKind.Engineer, WidgetChassisTelemetry, WidgetCombatTelemetry),
        [VehicleKind.Infantry] = new(VehicleKind.Infantry, WidgetChassisTelemetry, WidgetCombatTelemetry),
        [VehicleKind.Aerial] = new(VehicleKind.Aerial, WidgetCombatTelemetry, null),
        [VehicleKind.Sentry] = new(VehicleKind.Sentry, WidgetChassisTelemetry, WidgetCombatTelemetry),
        [VehicleKind.Dart] = new(VehicleKind.Dart, WidgetCombatTelemetry, null),
        [VehicleKind.Unknown] = new(VehicleKind.Unknown, WidgetChassisTelemetry, null),
    };

    public static VehicleKind ResolveVehicleKind(int robotId) => robotId switch
    {
        1 => VehicleKind.Hero,
        2 => VehicleKind.Engineer,
        3 or 4 or 5 => VehicleKind.Infantry,
        6 => VehicleKind.Aerial,
        7 => VehicleKind.Sentry,
        8 => VehicleKind.Dart,
        _ => VehicleKind.Unknown,
    };

    public static VehicleHudProfile GetDefaultProfile(int robotId)
    {
        var kind = ResolveVehicleKind(robotId);
        return Defaults.TryGetValue(kind, out var profile) ? profile : Defaults[VehicleKind.Unknown];
    }
}
