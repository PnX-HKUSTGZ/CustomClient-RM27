using System;
using System.Collections.Generic;
using RmClient.Core.Profiles;

namespace RmClient.App.Ui.Widgets;

/// <summary>
/// Central factory registry for modular HUD slot and overlay widgets.
/// </summary>
public static class HudWidgetRegistry
{
    private static readonly Dictionary<string, Func<IHudWidget>> Factories = new(StringComparer.Ordinal)
    {
        [VehicleProfileRegistry.WidgetChassisTelemetry] = () => new VehicleTelemetryWidget(VehicleProfileRegistry.WidgetChassisTelemetry),
        [VehicleProfileRegistry.WidgetCombatTelemetry] = () => new VehicleTelemetryWidget(VehicleProfileRegistry.WidgetCombatTelemetry),
        [VehicleProfileRegistry.WidgetSuperCapCompass] = () => new SuperCapCompassWidget(),
        [VehicleProfileRegistry.WidgetHeavyLob] = () => new HeavyLobWidget(),
        [VehicleProfileRegistry.WidgetInfantrySpinRune] = () => new InfantrySpinRuneWidget(),
        [VehicleProfileRegistry.WidgetSentryNav] = () => new SentryNavWidget(),
        [VehicleProfileRegistry.OverlayAimBox] = () => new AimOverlayWidget(),
    };

    public static void Register(string widgetId, Func<IHudWidget> factory)
    {
        if (string.IsNullOrWhiteSpace(widgetId))
        {
            throw new ArgumentException("Widget ID cannot be empty.", nameof(widgetId));
        }
        ArgumentNullException.ThrowIfNull(factory);
        Factories[widgetId] = factory;
    }

    public static bool IsRegistered(string widgetId) =>
        !string.IsNullOrWhiteSpace(widgetId) && Factories.ContainsKey(widgetId);

    public static IHudWidget? Create(string widgetId)
    {
        if (string.IsNullOrWhiteSpace(widgetId))
        {
            return null;
        }
        return Factories.TryGetValue(widgetId, out var factory) ? factory() : null;
    }
}
