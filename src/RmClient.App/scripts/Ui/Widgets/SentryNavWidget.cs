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
/// Sentry-specific HUD widget showing autonomous navigation state, target waypoint, and decision code.
/// </summary>
public partial class SentryNavWidget : Control, IHudWidget
{
    public const double PrivateStreamTimeoutSeconds = 2.0;

    public string WidgetId => VehicleProfileRegistry.WidgetSentryNav;

    private TerminalStore? _store;
    private readonly List<IDisposable> _subscriptions = new();

    private Label _titleLabel = null!;
    private Label _primaryValue = null!;
    private BeveledBar _navBar = null!;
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
        _secondsSinceCustomUpdate = custom.HasData && custom.Sentry is not null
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
        _subscriptions.Add(bus.Subscribe<SentryStatusUpdatedEvent>(_ => Refresh()));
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
            EdgeColor = new Color(0.3804f, 0.6000f, 0.8000f, 0.75f),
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

        _navBar = new BeveledBar
        {
            Tint = UiKit.Blue,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(_navBar);
        _navBar.AnchorLeft = 0f;
        _navBar.AnchorRight = 1f;
        _navBar.OffsetLeft = 18f;
        _navBar.OffsetTop = 78f;
        _navBar.OffsetRight = -18f;
        _navBar.OffsetBottom = 88f;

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
            _titleLabel.Text = "哨兵自主 · 未选择机体";
            _primaryValue.Text = "--";
            _navBar.Ratio = 0f;
            _secondaryLabel.Text = string.Empty;
            return;
        }

        var isFresh = custom.HasData && custom.Sentry is not null && _secondsSinceCustomUpdate < PrivateStreamTimeoutSeconds;
        if (!isFresh)
        {
            _titleLabel.Text = $"哨兵 #{robot.Id} · 导航与决策";
            _primaryValue.Text = $"余弹 {robot.Ammo} · 血量 {robot.Health}/{robot.MaxHealth}";
            _navBar.Tint = UiKit.Blue;
            _navBar.Ratio = Mathf.Clamp((float)robot.Health / Math.Max(1, robot.MaxHealth), 0f, 1f);
            _secondaryLabel.Text = "私有流超时/未接入 · 等待决策链路";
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

        _titleLabel.Text = $"哨兵 #{robot.Id} · 自主导航与双云台";
        _primaryValue.Text = $"{navLabel} · 决策 0x{sentry.DecisionCode:X4}";
        _navBar.Tint = sentry.SubGimbalLocked ? UiKit.Green : UiKit.Blue;
        _navBar.Ratio = sentry.SubGimbalLocked ? 1f : 0.45f;
        _secondaryLabel.Text = $"目标点 ({sentry.NavTargetXMeters:0.00}, {sentry.NavTargetYMeters:0.00}) m · 副云台 {(sentry.SubGimbalLocked ? "已锁定" : "搜索中")}";
    }
}
