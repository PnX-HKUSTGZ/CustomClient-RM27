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
/// Hero-specific HUD widget displaying lobbing pitch angle, dual friction-wheel RPM, and jam warning.
/// </summary>
public partial class HeroLobWidget : Control, IHudWidget
{
    public const double PrivateStreamTimeoutSeconds = 2.0;

    public string WidgetId => VehicleProfileRegistry.WidgetHeroLob;

    private TerminalStore? _store;
    private readonly List<IDisposable> _subscriptions = new();

    private HudPlate _plate = null!;
    private Label _titleLabel = null!;
    private Label _primaryValue = null!;
    private BeveledBar _pitchBar = null!;
    private Label _secondaryLabel = null!;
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
        _secondsSinceCustomUpdate = custom.HasData && custom.Hero is not null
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
        _subscriptions.Add(bus.Subscribe<RobotAmmoUpdatedEvent>(_ => Refresh()));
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

        _plate = new HudPlate
        {
            FillColor = new Color(0.031f, 0.047f, 0.071f, 0.78f),
            EdgeColor = new Color(0.7686f, 0.5412f, 0.3216f, 0.78f),
            Cut = 14f,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _plate.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_plate);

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

        _pitchBar = new BeveledBar
        {
            Tint = UiKit.Accent,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(_pitchBar);
        _pitchBar.AnchorLeft = 0f;
        _pitchBar.AnchorRight = 1f;
        _pitchBar.OffsetLeft = 18f;
        _pitchBar.OffsetTop = 78f;
        _pitchBar.OffsetRight = -18f;
        _pitchBar.OffsetBottom = 88f;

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
            _titleLabel.Text = "英雄吊射 · 未选择机体";
            _primaryValue.Text = "--";
            _pitchBar.Ratio = 0f;
            _secondaryLabel.Text = string.Empty;
            return;
        }

        var isFresh = custom.HasData && custom.Hero is not null && _secondsSinceCustomUpdate < PrivateStreamTimeoutSeconds;
        if (!isFresh)
        {
            _plate.EdgeColor = new Color(0.7686f, 0.5412f, 0.3216f, 0.75f);
            _titleLabel.Text = $"英雄 #{robot.Id} · 吊射与发射机构";
            _primaryValue.Text = $"余弹 {robot.Ammo} · {robot.MuzzleSpeed:0.0} m/s";
            _pitchBar.Tint = UiKit.Accent;
            _pitchBar.Ratio = Mathf.Clamp(robot.Heat / Math.Max(1f, robot.HeatLimit), 0f, 1f);
            _secondaryLabel.Text = "私有流超时/未接入 · 仅显示基础弹道";
            _secondaryLabel.AddThemeColorOverride("font_color", UiKit.Dim);
            return;
        }

        var hero = custom.Hero!;
        _titleLabel.Text = $"英雄 #{robot.Id} · 吊射解算 ({hero.ZoomLevel}x)";
        _primaryValue.Text = hero.FeederJammed
            ? $"Pitch {hero.LobPitchDegrees:0.0}° · 拨弹堵转!"
            : $"Pitch {hero.LobPitchDegrees:0.00}°";
        _pitchBar.Tint = hero.FeederJammed ? UiKit.Red : UiKit.Accent;
        _pitchBar.Ratio = Mathf.Clamp((hero.LobPitchDegrees + 15f) / 60f, 0f, 1f);
        _plate.EdgeColor = hero.FeederJammed ? UiKit.Red : new Color(0.7686f, 0.5412f, 0.3216f, 0.78f);

        _secondaryLabel.Text = hero.FeederJammed
            ? $"告警：供弹堵转 · 摩擦轮 {hero.FricLeftRpm}/{hero.FricRightRpm} RPM"
            : $"摩擦轮 {hero.FricLeftRpm} / {hero.FricRightRpm} RPM · 偏移 ({hero.BallisticOffsetX},{hero.BallisticOffsetY})";
        _secondaryLabel.AddThemeColorOverride("font_color", hero.FeederJammed ? UiKit.Red : UiKit.Dim);
    }
}
