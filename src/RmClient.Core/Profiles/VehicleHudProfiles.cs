using System;
using System.Collections.Generic;

namespace RmClient.Core.Profiles;

public enum VehicleKind
{
    Unknown = 0,
    Heavy = 1,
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
    string? UpperRightWidgetId,
    IReadOnlyList<string> OverlayWidgetIds);

/// <summary>
/// Maps RoboMaster robot IDs to vehicle kinds, upper-HUD slot bindings, and overlay widgets.
/// </summary>
public static class VehicleProfileRegistry
{
    public const string WidgetChassisTelemetry = "vehicle.chassis_telemetry";
    public const string WidgetCombatTelemetry = "vehicle.combat_telemetry";
    public const string WidgetSuperCapCompass = "vehicle.supercap_compass";
    public const string WidgetHeavyLob = "vehicle.heavy_lob";
    public const string WidgetInfantrySpinRune = "vehicle.infantry_spin_rune";
    public const string WidgetSentryNav = "vehicle.sentry_nav";
    public const string OverlayAimBox = "overlay.aim_box";

    private static readonly string[] AimOverlayList = { OverlayAimBox };
    private static readonly string[] EmptyOverlays = Array.Empty<string>();

    private static readonly Dictionary<VehicleKind, VehicleHudProfile> Defaults = new()
    {
        [VehicleKind.Heavy] = new(VehicleKind.Heavy, WidgetSuperCapCompass, WidgetHeavyLob, AimOverlayList),
        [VehicleKind.Infantry] = new(VehicleKind.Infantry, WidgetSuperCapCompass, WidgetInfantrySpinRune, AimOverlayList),
        [VehicleKind.Aerial] = new(VehicleKind.Aerial, WidgetCombatTelemetry, null, AimOverlayList),
        [VehicleKind.Sentry] = new(VehicleKind.Sentry, WidgetSuperCapCompass, WidgetSentryNav, AimOverlayList),
        [VehicleKind.Dart] = new(VehicleKind.Dart, WidgetCombatTelemetry, null, EmptyOverlays),
        [VehicleKind.Unknown] = new(VehicleKind.Unknown, WidgetChassisTelemetry, null, EmptyOverlays),
    };

    public static VehicleKind ResolveVehicleKind(int robotId)
    {
        var localId = robotId >= 100 ? robotId - 100 : robotId;
        return localId switch
        {
            1 => VehicleKind.Heavy,
            3 or 4 or 5 => VehicleKind.Infantry,
            6 => VehicleKind.Aerial,
            7 => VehicleKind.Sentry,
            8 => VehicleKind.Dart,
            _ => VehicleKind.Unknown,
        };
    }

    public static VehicleHudProfile GetDefaultProfile(int robotId)
    {
        var kind = ResolveVehicleKind(robotId);
        return Defaults.TryGetValue(kind, out var profile) ? profile : Defaults[VehicleKind.Unknown];
    }

    public static VehicleHudProfile ResolveProfile(int robotId, IReadOnlyDictionary<string, string>? slotOverrides = null)
    {
        var baseProfile = GetDefaultProfile(robotId);
        if (slotOverrides is null || slotOverrides.Count == 0)
        {
            return baseProfile;
        }

        var localId = robotId >= 100 ? robotId - 100 : robotId;
        var left = baseProfile.UpperLeftWidgetId;
        var right = baseProfile.UpperRightWidgetId;

        if ((slotOverrides.TryGetValue($"{robotId}.upper_left", out var leftOverride)
                || (localId != robotId && slotOverrides.TryGetValue($"{localId}.upper_left", out leftOverride)))
            && !string.IsNullOrWhiteSpace(leftOverride))
        {
            var trimmed = leftOverride.Trim();
            left = string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase) ? null : trimmed;
        }
        if ((slotOverrides.TryGetValue($"{robotId}.upper_right", out var rightOverride)
                || (localId != robotId && slotOverrides.TryGetValue($"{localId}.upper_right", out rightOverride)))
            && !string.IsNullOrWhiteSpace(rightOverride))
        {
            var trimmed = rightOverride.Trim();
            right = string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase) ? null : trimmed;
        }

        return baseProfile with
        {
            UpperLeftWidgetId = left,
            UpperRightWidgetId = right,
        };
    }
}
