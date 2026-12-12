using System;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Events;
using RmClient.Core.Events.Robot;
using RmClient.Core.Profiles;
using RmClient.Core.State;

namespace RmClient.App.Ui.Widgets;

/// <summary>
/// Heavy robot HUD widget displaying modular 42mm lobbing pitch angle, dual friction-wheel RPM, and jam warning.
/// </summary>
public partial class HeavyLobWidget : CustomTelemetryWidgetBase
{
    public override string WidgetId => VehicleProfileRegistry.WidgetHeavyLob;

    protected override Color EdgeColor => new(0.7686f, 0.5412f, 0.3216f, 0.78f);
    protected override Color BarTint => UiKit.Accent;

    protected override bool HasSectionData(VehicleCustomState custom) => custom.Heavy is not null;

    protected override void RegisterExtraSubscriptions(IEventBus bus)
    {
        _subscriptions.Add(bus.Subscribe<RobotAmmoUpdatedEvent>(_ => Refresh()));
        _subscriptions.Add(bus.Subscribe<RobotHeatPowerUpdatedEvent>(_ => Refresh()));
    }

    protected override void RefreshContent(TerminalStore store, RobotState? robot, VehicleCustomState custom, bool isFresh)
    {
        if (robot is null)
        {
            TitleLabel.Text = "重装吊射 · 未选择机体";
            PrimaryValueLabel.Text = "--";
            MetricBar.Ratio = 0f;
            SecondaryLabel.Text = string.Empty;
            return;
        }

        if (!isFresh)
        {
            Plate.EdgeColor = new Color(0.7686f, 0.5412f, 0.3216f, 0.75f);
            TitleLabel.Text = $"重装 #{robot.Id} · 模块化 42mm 弹道";
            PrimaryValueLabel.Text = $"余弹 {robot.Ammo} · {robot.MuzzleSpeed:0.0} m/s";
            MetricBar.Tint = UiKit.Accent;
            MetricBar.Ratio = Mathf.Clamp(robot.Heat / Math.Max(1f, robot.HeatLimit), 0f, 1f);
            SecondaryLabel.Text = "私有流超时/未接入 · 仅显示基础弹道";
            SecondaryLabel.AddThemeColorOverride("font_color", UiKit.Dim);
            return;
        }

        var heavy = custom.Heavy!;
        TitleLabel.Text = $"重装 #{robot.Id} · 吊射解算 ({heavy.ZoomLevel}x)";
        PrimaryValueLabel.Text = heavy.FeederJammed
            ? $"Pitch {heavy.LobPitchDegrees:0.0}° · 拨弹堵转!"
            : $"Pitch {heavy.LobPitchDegrees:0.00}°";
        MetricBar.Tint = heavy.FeederJammed ? UiKit.Red : UiKit.Accent;
        MetricBar.Ratio = Mathf.Clamp((heavy.LobPitchDegrees + 15f) / 60f, 0f, 1f);
        Plate.EdgeColor = heavy.FeederJammed ? UiKit.Red : new Color(0.7686f, 0.5412f, 0.3216f, 0.78f);

        SecondaryLabel.Text = heavy.FeederJammed
            ? $"告警：供弹堵转 · 摩擦轮 {heavy.FricLeftRpm}/{heavy.FricRightRpm} RPM"
            : $"摩擦轮 {heavy.FricLeftRpm} / {heavy.FricRightRpm} RPM · 偏移 ({heavy.BallisticOffsetX},{heavy.BallisticOffsetY})";
        SecondaryLabel.AddThemeColorOverride("font_color", heavy.FeederJammed ? UiKit.Red : UiKit.Dim);
    }
}
