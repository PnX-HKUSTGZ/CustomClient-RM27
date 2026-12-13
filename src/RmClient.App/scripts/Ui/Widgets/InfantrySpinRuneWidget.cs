using System;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Events;
using RmClient.Core.Events.Robot;
using RmClient.Core.Profiles;
using RmClient.Core.State;

namespace RmClient.App.Ui.Widgets;

/// <summary>
/// Infantry-specific HUD widget showing spin RPM/direction, rune confidence, and booster telemetry.
/// </summary>
public partial class InfantrySpinRuneWidget : CustomTelemetryWidgetBase
{
    public override string WidgetId => VehicleProfileRegistry.WidgetInfantrySpinRune;

    protected override Color EdgeColor => new(0.4902f, 0.7137f, 0.7608f, 0.75f);
    protected override Color BarTint => UiKit.Cyan;

    protected override bool HasSectionData(VehicleCustomState custom) => custom.Infantry is not null;

    protected override void RegisterExtraSubscriptions(IEventBus bus)
    {
        _subscriptions.Add(bus.Subscribe<RobotAmmoUpdatedEvent>(_ => Refresh()));
        _subscriptions.Add(bus.Subscribe<RobotHeatPowerUpdatedEvent>(_ => Refresh()));
    }

    protected override void RefreshContent(TerminalStore store, RobotState? robot, VehicleCustomState custom, bool isFresh)
    {
        if (robot is null)
        {
            TitleLabel.Text = "步兵专有 · 未选择机体";
            PrimaryValueLabel.Text = "--";
            MetricBar.Ratio = 0f;
            SecondaryLabel.Text = string.Empty;
            return;
        }

        if (!isFresh)
        {
            TitleLabel.Text = $"步兵 #{robot.Id} · 陀螺与打符";
            MetricBar.Tint = UiKit.Accent;
            if (robot.HeatLimit > 0f)
            {
                PrimaryValueLabel.Text = $"余弹 {robot.Ammo} · 热量 {robot.Heat:0}/{robot.HeatLimit:0}";
                MetricBar.Ratio = Mathf.Clamp(robot.Heat / robot.HeatLimit, 0f, 1f);
            }
            else
            {
                PrimaryValueLabel.Text = $"余弹 {robot.Ammo} · 热量 —";
                MetricBar.Ratio = 0f;
            }
            SecondaryLabel.Text = "私有流超时/未接入 · 仅显示基础火力";
            return;
        }

        var inf = custom.Infantry!;
        var modeText = custom.Common?.ChassisMode switch
        {
            1 => "随动",
            2 => "小陀螺",
            _ => "常规",
        };
        var dir = inf.SpinRpm > 0 ? "CW" : (inf.SpinRpm < 0 ? "CCW" : "IDLE");
        var conf = Math.Clamp((int)inf.RuneConfidence, 0, 100);

        TitleLabel.Text = $"步兵 #{robot.Id} · {modeText} / 打符置信度";
        PrimaryValueLabel.Text = $"陀螺 {Math.Abs((int)inf.SpinRpm)} RPM ({dir})";
        MetricBar.Tint = conf >= 80 ? UiKit.Green : (conf >= 50 ? UiKit.Cyan : UiKit.Gold);
        MetricBar.Ratio = conf / 100f;
        SecondaryLabel.Text = $"打符 {conf}% · 射频 {inf.ShootFreqHz} Hz · 摩擦轮 {inf.BoosterTempC}℃";
    }
}
