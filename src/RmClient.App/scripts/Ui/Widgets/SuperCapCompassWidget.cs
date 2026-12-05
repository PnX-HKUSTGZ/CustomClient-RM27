using System;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Events;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Profiles;
using RmClient.Core.State;

namespace RmClient.App.Ui.Widgets;

/// <summary>
/// Upper-HUD widget showing supercapacitor voltage/capacity, chassis relative yaw mini compass,
/// and optional PNX-Bin drop statistics.
/// </summary>
public partial class SuperCapCompassWidget : CustomTelemetryWidgetBase
{
    public override string WidgetId => VehicleProfileRegistry.WidgetSuperCapCompass;

    protected override float ContentRightInset => -94f;

    private Control _compassCanvas = null!;
    private float _relYawDegrees;
    private bool _hasPrivateData;
    private bool _showDropStats;

    public void SetShowDropStats(bool show)
    {
        if (_showDropStats == show)
        {
            return;
        }
        _showDropStats = show;
        Refresh();
    }

    protected override bool HasSectionData(VehicleCustomState custom) => custom.Common is not null;

    protected override void RegisterExtraSubscriptions(IEventBus bus)
    {
        _subscriptions.Add(bus.Subscribe<RobotEnergyUpdatedEvent>(_ => Refresh()));
        _subscriptions.Add(bus.Subscribe<SettingsChangedEvent>(e => SetShowDropStats(e.Settings.CustomStreamShowDropStats)));
    }

    protected override void BuildExtraContent()
    {
        _compassCanvas = new Control { MouseFilter = MouseFilterEnum.Ignore };
        _compassCanvas.AnchorLeft = 1f;
        _compassCanvas.AnchorRight = 1f;
        _compassCanvas.OffsetLeft = -84f;
        _compassCanvas.OffsetTop = 18f;
        _compassCanvas.OffsetRight = -16f;
        _compassCanvas.OffsetBottom = 114f;
        _compassCanvas.Draw += DrawCompass;
        AddChild(_compassCanvas);
    }

    protected override void RefreshContent(TerminalStore store, RobotState? robot, VehicleCustomState custom, bool isFresh)
    {
        if (robot is null)
        {
            TitleLabel.Text = "超电 · 未选择机体";
            PrimaryValueLabel.Text = "--";
            MetricBar.Ratio = 0f;
            SecondaryLabel.Text = "等待选择机器人";
            _hasPrivateData = false;
            _compassCanvas.QueueRedraw();
            return;
        }

        var kindLabel = FormatVehicleKind(robot.Id);
        if (!isFresh)
        {
            var bufLimit = Math.Max(1f, robot.BufferEnergyLimit);
            TitleLabel.Text = $"{kindLabel} #{robot.Id} · 超电与姿态";
            PrimaryValueLabel.Text = $"缓冲 {robot.BufferEnergy:0} J";
            MetricBar.Tint = UiKit.Muted;
            MetricBar.Ratio = Mathf.Clamp(robot.BufferEnergy / bufLimit, 0f, 1f);
            SecondaryLabel.Text = "私有流超时/未接入 · 基础遥测";
            _hasPrivateData = false;
            _relYawDegrees = 0f;
            _compassCanvas.QueueRedraw();
            return;
        }

        var common = custom.Common!;
        _hasPrivateData = true;
        _relYawDegrees = common.ChassisRelYawDegrees;

        var capPct = Math.Clamp((int)common.CapEnergyPct, 0, 100);
        TitleLabel.Text = $"{kindLabel} #{robot.Id} · 超级电容";
        PrimaryValueLabel.Text = $"{common.CapVoltageVolts:0.0} V · {capPct}%";
        MetricBar.Tint = capPct <= 25 ? UiKit.Red : (capPct <= 50 ? UiKit.Gold : UiKit.Cyan);
        MetricBar.Ratio = capPct / 100f;

        if (_showDropStats)
        {
            var total = custom.ReceivedFrames + custom.DroppedFrames;
            var dropRate = total > 0 ? (double)custom.DroppedFrames * 100.0 / total : 0.0;
            SecondaryLabel.Text = $"偏角 {_relYawDegrees:+0.0;-0.0;0.0}° · 丢包 {dropRate:0.0}% ({custom.DroppedFrames})";
        }
        else
        {
            var modeText = common.ChassisMode switch
            {
                1 => "随动",
                2 => "小陀螺",
                3 => "吊射/部署",
                4 => "自主",
                _ => "常规",
            };
            SecondaryLabel.Text = $"模式 {modeText} · 底盘偏角 {_relYawDegrees:+0.0;-0.0;0.0}°";
        }

        _compassCanvas.QueueRedraw();
    }

    private void DrawCompass()
    {
        var size = _compassCanvas.Size;
        var center = size * 0.5f;
        var radius = MathF.Max(16f, MathF.Min(size.X, size.Y) * 0.42f);

        _compassCanvas.DrawArc(center, radius, 0f, Mathf.Tau, 32, UiKit.LineStrong, 1.5f);
        _compassCanvas.DrawLine(
            center + new Vector2(0f, -radius - 3f),
            center + new Vector2(0f, -radius + 5f),
            UiKit.Accent,
            2f);

        if (!_hasPrivateData)
        {
            _compassCanvas.DrawCircle(center, 3f, UiKit.Dim);
            return;
        }

        var rad = Mathf.DegToRad(_relYawDegrees);
        var sin = MathF.Sin(rad);
        var cos = MathF.Cos(rad);
        var halfW = radius * 0.42f;
        var halfH = radius * 0.62f;

        Vector2 Rotate(float x, float y) => center + new Vector2(x * cos - y * sin, x * sin + y * cos);

        var chassisOutline = new[]
        {
            Rotate(-halfW, -halfH),
            Rotate(halfW, -halfH),
            Rotate(halfW, halfH),
            Rotate(-halfW, halfH),
            Rotate(-halfW, -halfH),
        };
        _compassCanvas.DrawPolyline(chassisOutline, UiKit.Cyan, 2f, true);
        _compassCanvas.DrawLine(center, Rotate(0f, -halfH * 0.9f), UiKit.Green, 2f);
    }

    private static string FormatVehicleKind(int robotId) => VehicleProfileRegistry.ResolveVehicleKind(robotId) switch
    {
        VehicleKind.Hero => "英雄",
        VehicleKind.Engineer => "工程",
        VehicleKind.Infantry => "步兵",
        VehicleKind.Aerial => "空中",
        VehicleKind.Sentry => "哨兵",
        VehicleKind.Dart => "飞镖",
        _ => "机体",
    };
}
