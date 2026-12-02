using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.App.Ui.Components;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Profiles;
using RmClient.Core.State;

namespace RmClient.App.Ui.Widgets;

/// <summary>
/// Upper-HUD widget showing supercapacitor voltage/capacity, chassis relative yaw mini compass,
/// and optional PNX-Bin drop statistics.
/// </summary>
public partial class SuperCapCompassWidget : Control, IHudWidget
{
    public const double PrivateStreamTimeoutSeconds = 2.0;

    public string WidgetId => VehicleProfileRegistry.WidgetSuperCapCompass;

    private TerminalStore? _store;
    private readonly List<IDisposable> _subscriptions = new();

    private Label _titleLabel = null!;
    private Label _primaryValue = null!;
    private BeveledBar _capBar = null!;
    private Label _secondaryLabel = null!;
    private Control _compassCanvas = null!;
    private float _relYawDegrees;
    private bool _hasPrivateData;
    private bool _showDropStats;
    private double _secondsSinceCustomUpdate = PrivateStreamTimeoutSeconds + 1.0;
    private bool _built;

    public override void _Ready()
    {
        EnsureBuilt();
    }

    public override void _ExitTree()
    {
        Unbind();
    }

    public override void _Process(double delta)
    {
        if (_store is null || !double.IsFinite(delta) || delta <= 0.0)
        {
            return;
        }
        if (_secondsSinceCustomUpdate < PrivateStreamTimeoutSeconds)
        {
            _secondsSinceCustomUpdate += delta;
            if (_secondsSinceCustomUpdate >= PrivateStreamTimeoutSeconds)
            {
                Refresh();
            }
        }
    }

    public void Bind(TerminalStore store)
    {
        EnsureBuilt();
        Unbind();
        _store = store;
        var custom = store.State.VehicleCustom;
        _secondsSinceCustomUpdate = custom.HasData && custom.Common is not null
            && (custom.LastUpdatedUnixSeconds <= 0.0 || (store.NowUnixSeconds() - custom.LastUpdatedUnixSeconds) < PrivateStreamTimeoutSeconds)
            ? 0.0
            : PrivateStreamTimeoutSeconds + 1.0;
        var bus = store.Bus;
        _subscriptions.Add(bus.Subscribe<ActiveRobotChangedEvent>(_ => Refresh()));
        _subscriptions.Add(bus.Subscribe<VehicleCustomStateUpdatedEvent>(_ =>
        {
            _secondsSinceCustomUpdate = 0.0;
            Refresh();
        }));
        _subscriptions.Add(bus.Subscribe<RobotEnergyUpdatedEvent>(_ => Refresh()));
        _subscriptions.Add(bus.Subscribe<SettingsChangedEvent>(e =>
        {
            _showDropStats = e.Settings.CustomStreamShowDropStats;
            Refresh();
        }));
        _subscriptions.Add(bus.Subscribe<DemoStateResetEvent>(_ =>
        {
            _secondsSinceCustomUpdate = PrivateStreamTimeoutSeconds + 1.0;
            Refresh();
        }));
        Refresh();
    }

    public void Unbind()
    {
        foreach (var sub in _subscriptions)
        {
            sub.Dispose();
        }
        _subscriptions.Clear();
    }

    private void EnsureBuilt()
    {
        if (_built)
        {
            return;
        }
        _built = true;

        var plate = new HudPlate
        {
            FillColor = new Color(0.031f, 0.047f, 0.071f, 0.78f),
            EdgeColor = new Color(0.4902f, 0.7137f, 0.7608f, 0.75f),
            Cut = 14f,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        plate.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(plate);

        _titleLabel = UiKit.CreateLabel(this, string.Empty, new Rect2(18, 12, 220, 22), 14, UiKit.Muted);
        _titleLabel.AnchorLeft = 0f;
        _titleLabel.AnchorRight = 1f;
        _titleLabel.OffsetLeft = 18f;
        _titleLabel.OffsetRight = -94f;
        _titleLabel.ClipText = true;

        _primaryValue = UiKit.CreateLabel(this, string.Empty, new Rect2(18, 38, 220, 32), 21, UiKit.Text);
        _primaryValue.AnchorLeft = 0f;
        _primaryValue.AnchorRight = 1f;
        _primaryValue.OffsetLeft = 18f;
        _primaryValue.OffsetRight = -94f;
        _primaryValue.ClipText = true;

        _capBar = new BeveledBar
        {
            Tint = UiKit.Cyan,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(_capBar);
        _capBar.AnchorLeft = 0f;
        _capBar.AnchorRight = 1f;
        _capBar.OffsetLeft = 18f;
        _capBar.OffsetTop = 78f;
        _capBar.OffsetRight = -94f;
        _capBar.OffsetBottom = 88f;

        _secondaryLabel = UiKit.CreateLabel(this, string.Empty, new Rect2(18, 96, 220, 24), 13, UiKit.Dim);
        _secondaryLabel.AnchorLeft = 0f;
        _secondaryLabel.AnchorRight = 1f;
        _secondaryLabel.OffsetLeft = 18f;
        _secondaryLabel.OffsetRight = -94f;
        _secondaryLabel.ClipText = true;

        _compassCanvas = new Control
        {
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _compassCanvas.AnchorLeft = 1f;
        _compassCanvas.AnchorRight = 1f;
        _compassCanvas.OffsetLeft = -84f;
        _compassCanvas.OffsetTop = 18f;
        _compassCanvas.OffsetRight = -16f;
        _compassCanvas.OffsetBottom = 114f;
        _compassCanvas.Draw += DrawCompass;
        AddChild(_compassCanvas);
    }

    private void Refresh()
    {
        if (!_built || _store is null)
        {
            return;
        }

        var state = _store.State;
        var robot = state.GetActiveRobot();
        var custom = state.VehicleCustom;

        if (robot is null)
        {
            _titleLabel.Text = "超电 · 未选择机体";
            _primaryValue.Text = "--";
            _capBar.Ratio = 0f;
            _secondaryLabel.Text = "等待选择机器人";
            _hasPrivateData = false;
            _compassCanvas.QueueRedraw();
            return;
        }

        var kindLabel = FormatVehicleKind(robot.Id);
        var isFresh = custom.HasData && custom.Common is not null && _secondsSinceCustomUpdate < PrivateStreamTimeoutSeconds;
        if (!isFresh)
        {
            var bufLimit = Math.Max(1f, robot.BufferEnergyLimit);
            _titleLabel.Text = $"{kindLabel} #{robot.Id} · 超电与姿态";
            _primaryValue.Text = $"缓冲 {robot.BufferEnergy:0} J";
            _capBar.Tint = UiKit.Muted;
            _capBar.Ratio = Mathf.Clamp(robot.BufferEnergy / bufLimit, 0f, 1f);
            _secondaryLabel.Text = "私有流超时/未接入 · 基础遥测";
            _hasPrivateData = false;
            _relYawDegrees = 0f;
            _compassCanvas.QueueRedraw();
            return;
        }

        var common = custom.Common!;
        _hasPrivateData = true;
        _relYawDegrees = common.ChassisRelYawDegrees;

        var capPct = Math.Clamp((int)common.CapEnergyPct, 0, 100);
        _titleLabel.Text = $"{kindLabel} #{robot.Id} · 超级电容";
        _primaryValue.Text = $"{common.CapVoltageVolts:0.0} V · {capPct}%";
        _capBar.Tint = capPct <= 25 ? UiKit.Red : (capPct <= 50 ? UiKit.Gold : UiKit.Cyan);
        _capBar.Ratio = capPct / 100f;

        if (_showDropStats)
        {
            var total = custom.ReceivedFrames + custom.DroppedFrames;
            var dropRate = total > 0 ? (double)custom.DroppedFrames * 100.0 / total : 0.0;
            _secondaryLabel.Text = $"偏角 {_relYawDegrees:+0.0;-0.0;0.0}° · 丢包 {dropRate:0.0}% ({custom.DroppedFrames})";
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
            _secondaryLabel.Text = $"模式 {modeText} · 底盘偏角 {_relYawDegrees:+0.0;-0.0;0.0}°";
        }

        _compassCanvas.QueueRedraw();
    }

    private void DrawCompass()
    {
        var size = _compassCanvas.Size;
        var center = size * 0.5f;
        var radius = MathF.Max(16f, MathF.Min(size.X, size.Y) * 0.42f);

        _compassCanvas.DrawArc(center, radius, 0f, Mathf.Tau, 32, UiKit.LineStrong, 1.5f);
        // Gimbal forward reference tick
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
