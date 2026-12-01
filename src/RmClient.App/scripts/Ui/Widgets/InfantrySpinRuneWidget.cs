using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.App.Ui.Components;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Profiles;
using RmClient.Core.State;

namespace RmClient.App.Ui.Widgets;

/// <summary>
/// Infantry-specific HUD widget displaying spin RPM/direction, chassis mode, and rune confidence.
/// </summary>
public partial class InfantrySpinRuneWidget : Control, IHudWidget
{
    public string WidgetId => VehicleProfileRegistry.WidgetInfantrySpinRune;

    private TerminalStore? _store;
    private readonly List<IDisposable> _subscriptions = new();

    private Label _titleLabel = null!;
    private Label _primaryValue = null!;
    private BeveledBar _runeBar = null!;
    private Label _secondaryLabel = null!;
    private bool _built;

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
        _subscriptions.Add(bus.Subscribe<VehicleCustomStateUpdatedEvent>(_ => Refresh()));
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
            EdgeColor = new Color(0.4196f, 0.7412f, 0.5922f, 0.75f),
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

        _primaryValue = UiKit.CreateLabel(this, string.Empty, new Rect2(18, 38, 100, 32), 21, UiKit.Text);
        _primaryValue.AnchorLeft = 0f;
        _primaryValue.AnchorRight = 1f;
        _primaryValue.OffsetLeft = 18f;
        _primaryValue.OffsetRight = -18f;
        _primaryValue.ClipText = true;

        _runeBar = new BeveledBar
        {
            Tint = UiKit.Green,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(_runeBar);
        _runeBar.AnchorLeft = 0f;
        _runeBar.AnchorRight = 1f;
        _runeBar.OffsetLeft = 18f;
        _runeBar.OffsetTop = 78f;
        _runeBar.OffsetRight = -18f;
        _runeBar.OffsetBottom = 88f;

        _secondaryLabel = UiKit.CreateLabel(this, string.Empty, new Rect2(18, 96, 100, 24), 13, UiKit.Dim);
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
        var custom = _store.State.VehicleCustom;
        if (robot is null)
        {
            _titleLabel.Text = "步兵专有 · 未选择机体";
            _primaryValue.Text = "--";
            _runeBar.Ratio = 0f;
            _secondaryLabel.Text = string.Empty;
            return;
        }

        if (!custom.HasData || custom.Infantry is null)
        {
            var heatLimit = Math.Max(1f, robot.HeatLimit);
            _titleLabel.Text = $"步兵 #{robot.Id} · 陀螺与打符";
            _primaryValue.Text = $"余弹 {robot.Ammo} · 热量 {robot.Heat:0}/{heatLimit:0}";
            _runeBar.Tint = UiKit.Accent;
            _runeBar.Ratio = Mathf.Clamp(robot.Heat / heatLimit, 0f, 1f);
            _secondaryLabel.Text = "私有流未接入 · 仅显示基础火力";
            return;
        }

        var inf = custom.Infantry;
        var modeText = custom.Common?.ChassisMode switch
        {
            1 => "随动",
            2 => "小陀螺",
            _ => "常规",
        };
        var dir = inf.SpinRpm > 0 ? "CW" : (inf.SpinRpm < 0 ? "CCW" : "IDLE");
        var conf = Math.Clamp((int)inf.RuneConfidence, 0, 100);

        _titleLabel.Text = $"步兵 #{robot.Id} · {modeText} / 打符置信度";
        _primaryValue.Text = $"陀螺 {Math.Abs((int)inf.SpinRpm)} RPM ({dir})";
        _runeBar.Tint = conf >= 80 ? UiKit.Green : (conf >= 50 ? UiKit.Cyan : UiKit.Gold);
        _runeBar.Ratio = conf / 100f;
        _secondaryLabel.Text = $"打符 {conf}% · 射频 {inf.ShootFreqHz} Hz · 摩擦轮 {inf.BoosterTempC}℃";
    }
}
