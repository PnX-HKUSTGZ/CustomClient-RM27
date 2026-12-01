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
/// Built-in vehicle-specific HUD widget using the existing HudPlate and BeveledBar visual style.
/// </summary>
public partial class VehicleTelemetryWidget : Control, IHudWidget
{
    public string WidgetId { get; }

    private TerminalStore? _store;
    private readonly List<IDisposable> _subscriptions = new();

    private Label _titleLabel = null!;
    private Label _primaryValue = null!;
    private BeveledBar _primaryBar = null!;
    private Label _secondaryLabel = null!;
    private bool _built;

    public VehicleTelemetryWidget() : this(VehicleProfileRegistry.WidgetChassisTelemetry)
    {
    }

    public VehicleTelemetryWidget(string widgetId)
    {
        WidgetId = widgetId;
    }

    public override void _Ready()
    {
        EnsureBuilt();
    }

    public override void _ExitTree()
    {
        Unbind();
    }

    public void Bind(TerminalStore store)
    {
        EnsureBuilt();
        Unbind();
        _store = store;
        var bus = store.Bus;
        _subscriptions.Add(bus.Subscribe<ActiveRobotChangedEvent>(_ => Refresh()));
        _subscriptions.Add(bus.Subscribe<RobotEnergyUpdatedEvent>(_ => Refresh()));
        _subscriptions.Add(bus.Subscribe<RobotCombatStateUpdatedEvent>(_ => Refresh()));
        _subscriptions.Add(bus.Subscribe<RobotAmmoUpdatedEvent>(_ => Refresh()));
        _subscriptions.Add(bus.Subscribe<RobotHeatPowerUpdatedEvent>(_ => Refresh()));
        _subscriptions.Add(bus.Subscribe<DemoStateResetEvent>(_ => Refresh()));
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
            EdgeColor = WidgetId == VehicleProfileRegistry.WidgetChassisTelemetry
                ? new Color(0.4902f, 0.7137f, 0.7608f, 0.7f)
                : new Color(0.7686f, 0.5412f, 0.3216f, 0.75f),
            Cut = 14f,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        plate.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(plate);

        _titleLabel = UiKit.CreateLabel(this, string.Empty, new Rect2(18, 12, 100, 22), 14, UiKit.Muted);
        _titleLabel.AnchorLeft = 0f;
        _titleLabel.AnchorRight = 1f;
        _titleLabel.OffsetLeft = 18f;
        _titleLabel.OffsetRight = -18f;
        _titleLabel.ClipText = true;

        _primaryValue = UiKit.CreateLabel(this, string.Empty, new Rect2(18, 38, 100, 32), 22, UiKit.Text);
        _primaryValue.AnchorLeft = 0f;
        _primaryValue.AnchorRight = 1f;
        _primaryValue.OffsetLeft = 18f;
        _primaryValue.OffsetRight = -18f;
        _primaryValue.ClipText = true;

        _primaryBar = new BeveledBar
        {
            Tint = WidgetId == VehicleProfileRegistry.WidgetChassisTelemetry ? UiKit.Cyan : UiKit.Accent,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(_primaryBar);
        _primaryBar.AnchorLeft = 0f;
        _primaryBar.AnchorRight = 1f;
        _primaryBar.OffsetLeft = 18f;
        _primaryBar.OffsetTop = 78f;
        _primaryBar.OffsetRight = -18f;
        _primaryBar.OffsetBottom = 88f;

        _secondaryLabel = UiKit.CreateLabel(this, string.Empty, new Rect2(18, 96, 100, 24), 14, UiKit.Dim);
        _secondaryLabel.AnchorLeft = 0f;
        _secondaryLabel.AnchorRight = 1f;
        _secondaryLabel.OffsetLeft = 18f;
        _secondaryLabel.OffsetRight = -18f;
        _secondaryLabel.ClipText = true;
    }

    private void Refresh()
    {
        if (!_built || _store is null)
        {
            return;
        }

        var robot = _store.State.GetActiveRobot();
        if (robot is null)
        {
            _titleLabel.Text = "未选择机体";
            _primaryValue.Text = "--";
            _primaryBar.Ratio = 0f;
            _secondaryLabel.Text = string.Empty;
            return;
        }

        var kindLabel = VehicleProfileRegistry.ResolveVehicleKind(robot.Id) switch
        {
            VehicleKind.Hero => "英雄",
            VehicleKind.Engineer => "工程",
            VehicleKind.Infantry => "步兵",
            VehicleKind.Aerial => "空中",
            VehicleKind.Sentry => "哨兵",
            VehicleKind.Dart => "飞镖",
            _ => "机体",
        };

        if (WidgetId == VehicleProfileRegistry.WidgetChassisTelemetry)
        {
            var bufLimit = Math.Max(1f, robot.BufferEnergyLimit);
            var chassisLimit = Math.Max(1f, robot.ChassisEnergyLimit);
            _titleLabel.Text = $"{kindLabel} #{robot.Id} · 底盘与缓冲能量";
            _primaryValue.Text = $"缓冲能量 {robot.BufferEnergy:0} J";
            _primaryBar.Ratio = Mathf.Clamp(robot.BufferEnergy / bufLimit, 0f, 1f);
            _secondaryLabel.Text = $"底盘能量 {robot.ChassisEnergy:0} / {chassisLimit:0} J";
            return;
        }

        var heatLimit = Math.Max(1f, robot.HeatLimit);
        _titleLabel.Text = $"{kindLabel} #{robot.Id} · 火力与热量";
        _primaryValue.Text = $"余弹 {robot.Ammo} · {robot.MuzzleSpeed:0.0} m/s";
        _primaryBar.Ratio = Mathf.Clamp(robot.Heat / heatLimit, 0f, 1f);
        _secondaryLabel.Text = $"枪口热量 {robot.Heat:0} / {heatLimit:0}";
    }
}
