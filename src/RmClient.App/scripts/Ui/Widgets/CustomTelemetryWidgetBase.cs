using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.App.Ui.Components;
using RmClient.Core.Events;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.State;

namespace RmClient.App.Ui.Widgets;

/// <summary>
/// Base class for vehicle-specific custom telemetry HUD widgets sharing card chrome,
/// 2.0 s private-stream timeout tracking, and EventBus subscription lifecycle.
/// </summary>
public abstract partial class CustomTelemetryWidgetBase : Control, IHudWidget
{
    public const double PrivateStreamTimeoutSeconds = 2.0;

    public abstract string WidgetId { get; }

    protected TerminalStore? _store;
    protected readonly List<IDisposable> _subscriptions = new();

    protected HudPlate Plate = null!;
    protected Label TitleLabel = null!;
    protected Label PrimaryValueLabel = null!;
    protected BeveledBar MetricBar = null!;
    protected Label SecondaryLabel = null!;

    private double _secondsSinceCustomUpdate = PrivateStreamTimeoutSeconds + 1.0;
    private bool _built;

    protected virtual Color EdgeColor => new(0.4902f, 0.7137f, 0.7608f, 0.75f);
    protected virtual Color BarTint => UiKit.Cyan;
    protected virtual float ContentRightInset => -18f;

    public override void _Ready()
    {
        EnsureBuilt();
        SetProcess(false);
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
                SetProcess(false);
                Refresh();
            }
        }
        else
        {
            SetProcess(false);
        }
    }

    public void Bind(TerminalStore store)
    {
        EnsureBuilt();
        Unbind();
        _store = store;
        var custom = store.State.VehicleCustom;
        if (custom.HasData && HasSectionData(custom))
        {
            _secondsSinceCustomUpdate = custom.LastUpdatedUnixSeconds > 0.0
                ? Math.Max(0.0, store.NowUnixSeconds() - custom.LastUpdatedUnixSeconds)
                : 0.0;
        }
        else
        {
            _secondsSinceCustomUpdate = PrivateStreamTimeoutSeconds + 1.0;
        }
        SetProcess(_secondsSinceCustomUpdate < PrivateStreamTimeoutSeconds);

        var bus = store.Bus;
        _subscriptions.Add(bus.Subscribe<ActiveRobotChangedEvent>(_ => Refresh()));
        _subscriptions.Add(bus.Subscribe<RobotLimitsUpdatedEvent>(_ => Refresh()));
        _subscriptions.Add(bus.Subscribe<VehicleCustomStateUpdatedEvent>(e =>
        {
            if (HasSectionData(e.State))
            {
                _secondsSinceCustomUpdate = 0.0;
                SetProcess(true);
            }
            Refresh();
        }));
        _subscriptions.Add(bus.Subscribe<DemoStateResetEvent>(_ =>
        {
            _secondsSinceCustomUpdate = PrivateStreamTimeoutSeconds + 1.0;
            SetProcess(false);
            Refresh();
        }));
        RegisterExtraSubscriptions(bus);
        Refresh();
    }

    public void Unbind()
    {
        foreach (var sub in _subscriptions)
        {
            sub.Dispose();
        }
        _subscriptions.Clear();
        _store = null;
        SetProcess(false);
    }

    protected virtual void RegisterExtraSubscriptions(IEventBus bus)
    {
    }

    protected virtual void BuildExtraContent()
    {
    }

    protected abstract bool HasSectionData(VehicleCustomState custom);

    protected abstract void RefreshContent(TerminalStore store, RobotState? robot, VehicleCustomState custom, bool isFresh);

    protected void Refresh()
    {
        if (!_built || _store is null)
        {
            return;
        }

        var custom = _store.State.VehicleCustom;
        var isFresh = custom.HasData && HasSectionData(custom) && _secondsSinceCustomUpdate < PrivateStreamTimeoutSeconds;
        RefreshContent(_store, _store.State.GetActiveRobot(), custom, isFresh);
    }

    private void EnsureBuilt()
    {
        if (_built)
        {
            return;
        }
        _built = true;

        Plate = new HudPlate
        {
            FillColor = new Color(0.031f, 0.047f, 0.071f, 0.78f),
            EdgeColor = EdgeColor,
            Cut = 14f,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Plate.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(Plate);

        TitleLabel = UiKit.CreateLabel(this, string.Empty, new Rect2(18, 12, 100, 22), 14, UiKit.Muted);
        TitleLabel.AnchorLeft = 0f;
        TitleLabel.AnchorRight = 1f;
        TitleLabel.OffsetLeft = 18f;
        TitleLabel.OffsetRight = ContentRightInset;
        TitleLabel.ClipText = true;

        PrimaryValueLabel = UiKit.CreateLabel(this, string.Empty, new Rect2(18, 38, 100, 32), 21, UiKit.Text);
        PrimaryValueLabel.AnchorLeft = 0f;
        PrimaryValueLabel.AnchorRight = 1f;
        PrimaryValueLabel.OffsetLeft = 18f;
        PrimaryValueLabel.OffsetRight = ContentRightInset;
        PrimaryValueLabel.ClipText = true;

        MetricBar = new BeveledBar
        {
            Tint = BarTint,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(MetricBar);
        MetricBar.AnchorLeft = 0f;
        MetricBar.AnchorRight = 1f;
        MetricBar.OffsetLeft = 18f;
        MetricBar.OffsetTop = 78f;
        MetricBar.OffsetRight = ContentRightInset;
        MetricBar.OffsetBottom = 88f;

        SecondaryLabel = UiKit.CreateLabel(this, string.Empty, new Rect2(18, 96, 100, 24), 13, UiKit.Dim);
        SecondaryLabel.AnchorLeft = 0f;
        SecondaryLabel.AnchorRight = 1f;
        SecondaryLabel.OffsetLeft = 18f;
        SecondaryLabel.OffsetRight = ContentRightInset;
        SecondaryLabel.ClipText = true;

        BuildExtraContent();
    }
}
