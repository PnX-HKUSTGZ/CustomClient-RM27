using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Runtime;
using RmClient.Core.State;

namespace RmClient.App.Ui.Components;

/// <summary>
/// Full-screen non-interactive edge vignette overlay for combat survival alerts:
/// low health pulse, transient damage flash, barrel overheat pulse, and critical hardware offline edge alert.
/// </summary>
public partial class CombatEdgeOverlay : Control
{
    private const float HitFlashDuration = 0.35f;
    private const float LowHealthThreshold = 0.25f;
    private const float OverheatThreshold = 0.90f;

    private static readonly Color OverheatOrangeRed = new("e85d30");
    private static readonly Color HardwareAlertRed = new("d94545");

    private static readonly (string Primary, string? Fallback)[] CriticalHardwareModules =
    {
        ("main_controller", "referee"),
        ("power_manager", "chassis"),
        ("small_shooter", "shooter"),
        ("big_shooter", null),
    };

    private TerminalStore? _store;
    private readonly List<IDisposable> _subscriptions = new();

    private TeamSide _trackedTeam;
    private int _trackedRobotId = -1;
    private int _lastHealth = -1;
    private float _hitFlashRemaining;
    private float _pulsePhase;

    private bool _lowHealthActive;
    private bool _overheatActive;
    private bool _hardwareOfflineActive;

    public bool IsLowHealthActive => _lowHealthActive;
    public bool IsHitFlashActive => _hitFlashRemaining > 0f;
    public bool IsOverheatActive => _overheatActive;
    public bool IsHardwareOfflineActive => _hardwareOfflineActive;

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SetProcess(false);
        Resized += QueueRedraw;
    }

    public override void _ExitTree()
    {
        Resized -= QueueRedraw;
        ClearSubscriptions();
    }

    public void Bind(TerminalStore store)
    {
        ClearSubscriptions();
        _store = store;

        var bus = store.Bus;
        _subscriptions.Add(bus.Subscribe<RobotHealthUpdatedEvent>(OnRobotHealthUpdated));
        _subscriptions.Add(bus.Subscribe<RobotHeatPowerUpdatedEvent>(_ => RefreshStates()));
        _subscriptions.Add(bus.Subscribe<RobotLimitsUpdatedEvent>(_ => RefreshStates()));
        _subscriptions.Add(bus.Subscribe<ModuleStatusUpdatedEvent>(_ => RefreshStates()));
        _subscriptions.Add(bus.Subscribe<ActiveRobotChangedEvent>(_ => ResetTrackingAndRefresh()));
        _subscriptions.Add(bus.Subscribe<DemoStateResetEvent>(_ => ResetTrackingAndRefresh()));

        ResetTrackingAndRefresh();
    }

    public void TriggerHitFlash()
    {
        _hitFlashRemaining = HitFlashDuration;
        SyncProcessing();
        QueueRedraw();
    }

    private void ClearSubscriptions()
    {
        foreach (var sub in _subscriptions)
        {
            sub.Dispose();
        }
        _subscriptions.Clear();
    }

    private void ResetTrackingAndRefresh()
    {
        _hitFlashRemaining = 0f;
        if (_store is not null)
        {
            var state = _store.State;
            var robot = state.GetActiveRobot();
            _trackedTeam = state.ActiveTeam;
            _trackedRobotId = state.ActiveRobotId;
            _lastHealth = robot is { HasHealthSample: true } ? robot.Health : -1;
        }
        else
        {
            _trackedRobotId = -1;
            _lastHealth = -1;
        }
        RefreshStates();
    }

    private void OnRobotHealthUpdated(RobotHealthUpdatedEvent e)
    {
        if (_store is null)
        {
            return;
        }
        var state = _store.State;
        if (e.Team != state.ActiveTeam || e.RobotId != state.ActiveRobotId)
        {
            return;
        }

        var robot = state.GetActiveRobot();
        if (robot is { HasHealthSample: true })
        {
            var sameRobot = _trackedTeam == state.ActiveTeam && _trackedRobotId == state.ActiveRobotId;
            if (sameRobot && _lastHealth > 0 && robot.Health < _lastHealth)
            {
                _hitFlashRemaining = HitFlashDuration;
            }
            _trackedTeam = state.ActiveTeam;
            _trackedRobotId = state.ActiveRobotId;
            _lastHealth = robot.Health;
        }
        RefreshStates();
    }

    private void RefreshStates()
    {
        if (_store is null)
        {
            _lowHealthActive = false;
            _overheatActive = false;
            _hardwareOfflineActive = false;
            SyncProcessing();
            QueueRedraw();
            return;
        }

        var state = _store.State;
        var robot = state.GetActiveRobot();
        var alive = robot is { HasHealthSample: true, IsDead: false, MaxHealth: > 0 } && (!state.IsLiveMode || robot.Online);

        _lowHealthActive = alive && (float)robot!.Health / robot.MaxHealth < LowHealthThreshold;
        _overheatActive = alive && robot!.HeatLimit > 0f && (robot.Heat / robot.HeatLimit) >= OverheatThreshold;
        _hardwareOfflineActive = state.IsLiveMode && HasCriticalHardwareOffline(state);

        SyncProcessing();
        QueueRedraw();
    }

    private static bool HasCriticalHardwareOffline(MatchState state)
    {
        foreach (var (primary, fallback) in CriticalHardwareModules)
        {
            if (!LiveScenario.IsModuleApplicableToRobot(primary, state.ActiveRobotId))
            {
                continue;
            }
            if (IsModuleExplicitlyOffline(state, primary, fallback))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsModuleExplicitlyOffline(MatchState state, string primary, string? fallback)
    {
        if (state.ModuleStates.TryGetValue(primary, out var primaryState))
        {
            return primaryState == ModuleConnectionState.Offline;
        }
        if (fallback is not null && state.ModuleStates.TryGetValue(fallback, out var fallbackState))
        {
            return fallbackState == ModuleConnectionState.Offline;
        }
        if (state.Modules.TryGetValue(primary, out var primaryOnline))
        {
            return !primaryOnline;
        }
        if (fallback is not null && state.Modules.TryGetValue(fallback, out var fallbackOnline))
        {
            return !fallbackOnline;
        }
        return false;
    }

    private void SyncProcessing()
    {
        var anyActive = _lowHealthActive || _hitFlashRemaining > 0f || _overheatActive || _hardwareOfflineActive;
        SetProcess(anyActive);
        if (!anyActive)
        {
            _pulsePhase = 0f;
        }
    }

    public override void _Process(double delta)
    {
        var dt = (float)delta;
        _pulsePhase += dt;
        if (_hitFlashRemaining > 0f)
        {
            _hitFlashRemaining = MathF.Max(0f, _hitFlashRemaining - dt);
        }
        SyncProcessing();
        QueueRedraw();
    }

    public override void _Draw()
    {
        var w = Size.X;
        var h = Size.Y;
        if (w <= 0f || h <= 0f)
        {
            return;
        }

        if (_lowHealthActive)
        {
            var breath = 0.45f + 0.55f * (0.5f + 0.5f * MathF.Sin(_pulsePhase * 4.2f));
            DrawAllEdgeVignette(w, h, UiKit.Red, 0.24f * breath, thickness: 46f, layers: 5);
        }

        if (_overheatActive)
        {
            var pulse = 0.5f + 0.5f * MathF.Sin(_pulsePhase * 6.5f);
            var alpha = 0.22f * (0.55f + 0.45f * pulse);
            DrawEdgeStrip(w, h, EdgeSide.Top, OverheatOrangeRed, alpha, thickness: 36f, layers: 4);
            DrawEdgeStrip(w, h, EdgeSide.Left, OverheatOrangeRed, alpha * 0.85f, thickness: 32f, layers: 4);
            DrawEdgeStrip(w, h, EdgeSide.Right, OverheatOrangeRed, alpha * 0.85f, thickness: 32f, layers: 4);
        }

        if (_hitFlashRemaining > 0f)
        {
            var t = _hitFlashRemaining / HitFlashDuration;
            var alpha = 0.38f * t * t;
            DrawAllEdgeVignette(w, h, new Color(0.95f, 0.22f, 0.18f), alpha, thickness: 60f, layers: 5);
        }

        if (_hardwareOfflineActive)
        {
            var pulse = 0.55f + 0.45f * (0.5f + 0.5f * MathF.Sin(_pulsePhase * 5.0f));
            DrawEdgeStrip(w, h, EdgeSide.Bottom, HardwareAlertRed, 0.34f * pulse, thickness: 18f, layers: 3);
            DrawRect(new Rect2(0f, h - 3f, w, 3f), new Color(HardwareAlertRed, 0.88f * pulse));
        }
    }

    private enum EdgeSide
    {
        Top,
        Bottom,
        Left,
        Right,
    }

    private void DrawAllEdgeVignette(float w, float h, Color color, float maxAlpha, float thickness, int layers)
    {
        DrawEdgeStrip(w, h, EdgeSide.Top, color, maxAlpha, thickness, layers);
        DrawEdgeStrip(w, h, EdgeSide.Bottom, color, maxAlpha, thickness, layers);
        DrawEdgeStrip(w, h, EdgeSide.Left, color, maxAlpha, thickness, layers);
        DrawEdgeStrip(w, h, EdgeSide.Right, color, maxAlpha, thickness, layers);
    }

    private void DrawEdgeStrip(float w, float h, EdgeSide side, Color color, float maxAlpha, float thickness, int layers)
    {
        var step = thickness / layers;
        for (var i = 0; i < layers; i++)
        {
            var ratio = 1f - (float)i / layers;
            var alpha = maxAlpha * ratio * ratio;
            if (alpha < 0.004f)
            {
                continue;
            }
            var offset = i * step;
            var rect = side switch
            {
                EdgeSide.Top => new Rect2(0f, offset, w, step),
                EdgeSide.Bottom => new Rect2(0f, h - offset - step, w, step),
                EdgeSide.Left => new Rect2(offset, 0f, step, h),
                _ => new Rect2(w - offset - step, 0f, step, h),
            };
            DrawRect(rect, new Color(color, alpha));
        }
    }
}
