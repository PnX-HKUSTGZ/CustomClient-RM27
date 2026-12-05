using System;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Events;
using RmClient.Core.Events.Robot;
using RmClient.Core.Profiles;
using RmClient.Core.State;

namespace RmClient.App.Ui.Widgets;

/// <summary>
/// Hero-specific HUD widget displaying lobbing pitch angle, dual friction-wheel RPM, and jam warning.
/// </summary>
public partial class HeroLobWidget : CustomTelemetryWidgetBase
{
    public override string WidgetId => VehicleProfileRegistry.WidgetHeroLob;

    protected override Color EdgeColor => new(0.7686f, 0.5412f, 0.3216f, 0.78f);
    protected override Color BarTint => UiKit.Accent;

    protected override bool HasSectionData(VehicleCustomState custom) => custom.Hero is not null;

    protected override void RegisterExtraSubscriptions(IEventBus bus)
    {
        _subscriptions.Add(bus.Subscribe<RobotAmmoUpdatedEvent>(_ => Refresh()));
    }

    protected override void RefreshContent(TerminalStore store, RobotState? robot, VehicleCustomState custom, bool isFresh)
    {
        if (robot is null)
        {
            TitleLabel.Text = "英雄吊射 · 未选择机体";
            PrimaryValueLabel.Text = "--";
            MetricBar.Ratio = 0f;
            SecondaryLabel.Text = string.Empty;
            return;
        }

        if (!isFresh)
        {
            Plate.EdgeColor = new Color(0.7686f, 0.5412f, 0.3216f, 0.75f);
            TitleLabel.Text = $"英雄 #{robot.Id} · 吊射与发射机构";
            PrimaryValueLabel.Text = $"余弹 {robot.Ammo} · {robot.MuzzleSpeed:0.0} m/s";
            MetricBar.Tint = UiKit.Accent;
            MetricBar.Ratio = Mathf.Clamp(robot.Heat / Math.Max(1f, robot.HeatLimit), 0f, 1f);
            SecondaryLabel.Text = "私有流超时/未接入 · 仅显示基础弹道";
            SecondaryLabel.AddThemeColorOverride("font_color", UiKit.Dim);
            return;
        }

        var hero = custom.Hero!;
        TitleLabel.Text = $"英雄 #{robot.Id} · 吊射解算 ({hero.ZoomLevel}x)";
        PrimaryValueLabel.Text = hero.FeederJammed
            ? $"Pitch {hero.LobPitchDegrees:0.0}° · 拨弹堵转!"
            : $"Pitch {hero.LobPitchDegrees:0.00}°";
        MetricBar.Tint = hero.FeederJammed ? UiKit.Red : UiKit.Accent;
        MetricBar.Ratio = Mathf.Clamp((hero.LobPitchDegrees + 15f) / 60f, 0f, 1f);
        Plate.EdgeColor = hero.FeederJammed ? UiKit.Red : new Color(0.7686f, 0.5412f, 0.3216f, 0.78f);

        SecondaryLabel.Text = hero.FeederJammed
            ? $"告警：供弹堵转 · 摩擦轮 {hero.FricLeftRpm}/{hero.FricRightRpm} RPM"
            : $"摩擦轮 {hero.FricLeftRpm} / {hero.FricRightRpm} RPM · 偏移 ({hero.BallisticOffsetX},{hero.BallisticOffsetY})";
        SecondaryLabel.AddThemeColorOverride("font_color", hero.FeederJammed ? UiKit.Red : UiKit.Dim);
    }
}
