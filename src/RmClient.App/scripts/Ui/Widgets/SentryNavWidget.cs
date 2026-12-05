using Godot;
using RmClient.App.Theme;
using RmClient.Core.Events;
using RmClient.Core.Events.Robot;
using RmClient.Core.Profiles;
using RmClient.Core.State;

namespace RmClient.App.Ui.Widgets;

/// <summary>
/// Sentry-specific HUD widget displaying autonomous navigation state, decision code, and sub-gimbal lock status.
/// </summary>
public partial class SentryNavWidget : CustomTelemetryWidgetBase
{
    public override string WidgetId => VehicleProfileRegistry.WidgetSentryNav;

    protected override Color EdgeColor => new(0.4275f, 0.5686f, 0.7255f, 0.78f);
    protected override Color BarTint => UiKit.Blue;

    protected override bool HasSectionData(VehicleCustomState custom) => custom.Sentry is not null;

    protected override void RegisterExtraSubscriptions(IEventBus bus)
    {
        _subscriptions.Add(bus.Subscribe<RobotHealthUpdatedEvent>(_ => Refresh()));
        _subscriptions.Add(bus.Subscribe<RobotAmmoUpdatedEvent>(_ => Refresh()));
    }

    protected override void RefreshContent(TerminalStore store, RobotState? robot, VehicleCustomState custom, bool isFresh)
    {
        if (robot is null)
        {
            TitleLabel.Text = "哨兵自主 · 未选择机体";
            PrimaryValueLabel.Text = "--";
            MetricBar.Ratio = 0f;
            SecondaryLabel.Text = string.Empty;
            return;
        }

        if (!isFresh)
        {
            TitleLabel.Text = $"哨兵 #{robot.Id} · 导航与决策";
            PrimaryValueLabel.Text = $"余弹 {robot.Ammo} · 血量 {robot.Health}/{robot.MaxHealth}";
            MetricBar.Tint = UiKit.Blue;
            MetricBar.Ratio = Mathf.Clamp((float)robot.Health / Mathf.Max(1, robot.MaxHealth), 0f, 1f);
            SecondaryLabel.Text = "私有流超时/未接入 · 等待决策链路";
            return;
        }

        var sentry = custom.Sentry!;
        var navLabel = sentry.NavState switch
        {
            1 => "巡航移动",
            2 => "定点防守",
            3 => "主动追击",
            4 => "回血补给",
            _ => $"导航 #{sentry.NavState}",
        };

        TitleLabel.Text = $"哨兵 #{robot.Id} · 自主导航与双云台";
        PrimaryValueLabel.Text = $"{navLabel} · 决策 0x{sentry.DecisionCode:X4}";
        MetricBar.Tint = sentry.SubGimbalLocked ? UiKit.Green : UiKit.Blue;
        MetricBar.Ratio = sentry.SubGimbalLocked ? 1f : 0.45f;
        SecondaryLabel.Text = $"目标点 ({sentry.NavTargetXMeters:0.00}, {sentry.NavTargetYMeters:0.00}) m · 副云台 {(sentry.SubGimbalLocked ? "已锁定" : "搜索中")}";
    }
}
