using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Tactical;
using RmClient.Core.State;

namespace RmClient.App.Ui.Components;

/// <summary>
/// Tactical arena map supporting robot positions and local operator markers.
/// Subscribes only to relevant map/robot domain events and avoids redundant redraws when hidden.
/// </summary>
[Tool]
public partial class ArenaMap : Control
{
    public event Action<Vector2, string>? MarkerRequested;
    public event Action? MarkersChanged;

    private static event Action<TerminalStore, ArenaMap, IReadOnlyList<(Vector2 Position, string Kind)>>? StoreMarkersSynced;

    public const int MaxMarkers = 12;

    private static readonly string[] CachedIdLabels =
    {
        "0", "1", "2", "3", "4", "5", "6", "7", "8", "9", "10", "11", "12", "13", "14", "15",
    };

    private bool _interactive;

    [Export]
    public bool Interactive
    {
        get => _interactive;
        set
        {
            _interactive = value;
            if (IsNodeReady())
            {
                MouseDefaultCursorShape = _interactive ? CursorShape.Cross : CursorShape.Arrow;
                MouseFilter = _interactive ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore;
            }
        }
    }

    [Export]
    public string MarkerKind { get; set; } = "attack";

    [Export]
    public Texture2D? MapTexture { get; set; }

    private static readonly TeamSide[] BothSides = { TeamSide.Red, TeamSide.Blue };

    private TerminalStore? _store;
    private readonly List<IDisposable> _subscriptions = new();
    private readonly List<(Vector2 Position, string Kind)> _markers = new();
    private readonly HashSet<(TeamSide Side, int RobotId)> _radarHighlighted = new();
    private bool _hasGeometryHash;
    private ulong _geometryHash;
    private int _geometryAliveCount;
    private bool _syncedSubscribed;

    public override void _Ready()
    {
        MapTexture ??= ResourceLoader.Load<Texture2D>("res://assets/reference/arena_map.png");
        MouseDefaultCursorShape = _interactive ? CursorShape.Cross : CursorShape.Arrow;
        MouseFilter = _interactive ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore;
        Resized += () =>
        {
            if (IsVisibleInTree())
            {
                QueueRedraw();
            }
        };
        VisibilityChanged += OnVisibilityChanged;
    }

    public override void _ExitTree()
    {
        ClearSubscriptions();
    }

    public void Bind(TerminalStore store)
    {
        ClearSubscriptions();
        _store = store;
        var bus = store.Bus;
        _subscriptions.Add(bus.Subscribe<ActiveRobotChangedEvent>(_ => RefreshGeometryIfChanged()));
        _subscriptions.Add(bus.Subscribe<RobotHealthUpdatedEvent>(_ => RefreshGeometryIfChanged()));
        _subscriptions.Add(bus.Subscribe<RobotPositionUpdatedEvent>(_ => RefreshGeometryIfChanged()));
        _subscriptions.Add(bus.Subscribe<RobotYawUpdatedEvent>(_ => RefreshGeometryIfChanged()));
        _subscriptions.Add(bus.Subscribe<RadarPositionsUpdatedEvent>(OnRadarPositionsUpdated));
        _subscriptions.Add(bus.Subscribe<MapMarkerSubmittedEvent>(OnLocalMarkerSubmitted));
        _subscriptions.Add(bus.Subscribe<RemoteMapMarkerReceivedEvent>(OnRemoteMarkerReceived));
        _subscriptions.Add(bus.Subscribe<DemoStateResetEvent>(_ =>
        {
            _radarHighlighted.Clear();
            RefreshGeometryIfChanged();
        }));
        if (!_syncedSubscribed)
        {
            StoreMarkersSynced += OnStoreMarkersSynced;
            _syncedSubscribed = true;
        }
        _radarHighlighted.Clear();
        _hasGeometryHash = false;
        RefreshGeometryIfChanged();
    }

    private void OnRadarPositionsUpdated(RadarPositionsUpdatedEvent e)
    {
        _radarHighlighted.Clear();
        foreach (var target in e.Targets)
        {
            if (target.IsValid && target.IsHighlighted)
            {
                _radarHighlighted.Add((target.Team, target.RobotId));
            }
        }
        RefreshGeometryIfChanged();
    }

    private void OnLocalMarkerSubmitted(MapMarkerSubmittedEvent e)
    {
        if (!e.Position.IsInBounds)
        {
            return;
        }
        AddMarkerInternal(new Vector2(e.Position.X, e.Position.Y), e.Kind.ToCode(), broadcast: false);
    }

    private void OnRemoteMarkerReceived(RemoteMapMarkerReceivedEvent e)
    {
        if (!e.Position.IsInBounds)
        {
            return;
        }
        var nextPos = new Vector2(e.Position.X, e.Position.Y);
        var kindCode = e.Kind.ToCode();
        if (_markers.Count > 0)
        {
            var last = _markers[^1];
            if (last.Kind == kindCode && last.Position.DistanceSquaredTo(nextPos) < 0.005f * 0.005f)
            {
                return;
            }
        }
        AddMarkerInternal(nextPos, kindCode, broadcast: false);
    }

    private void OnStoreMarkersSynced(TerminalStore store, ArenaMap source, IReadOnlyList<(Vector2 Position, string Kind)> markers)
    {
        if (!ReferenceEquals(store, _store) || ReferenceEquals(source, this))
        {
            return;
        }
        _markers.Clear();
        for (var i = 0; i < markers.Count; i++)
        {
            _markers.Add(markers[i]);
        }
        MarkersChanged?.Invoke();
        QueueRedraw();
    }

    private void ClearSubscriptions()
    {
        foreach (var sub in _subscriptions)
        {
            sub.Dispose();
        }
        _subscriptions.Clear();
        if (_syncedSubscribed)
        {
            StoreMarkersSynced -= OnStoreMarkersSynced;
            _syncedSubscribed = false;
        }
    }

    private void RefreshGeometryIfChanged()
    {
        if (_store is null || !IsVisibleInTree())
        {
            return;
        }
        var state = _store.State;
        const ulong fnvOffset = 14695981039346656037UL;
        var hash = fnvOffset;
        hash = MixHash(hash, (uint)state.ActiveTeam);
        hash = MixHash(hash, (uint)state.ActiveRobotId);

        var aliveCount = 0;
        for (var s = 0; s < BothSides.Length; s++)
        {
            var side = BothSides[s];
            var robots = state.GetTeam(side).Robots;
            for (var i = 0; i < robots.Count; i++)
            {
                var robot = robots[i];
                if (robot.Health > 0)
                {
                    aliveCount++;
                    var qx = (int)MathF.Round(robot.MapPosition.X * 10000f);
                    var qy = (int)MathF.Round(robot.MapPosition.Y * 10000f);
                    var yawDeg = (int)MathF.Round(robot.YawDegrees);
                    var highlighted = _radarHighlighted.Contains((side, robot.Id)) ? 1U : 0U;
                    hash = MixHash(hash, (uint)side);
                    hash = MixHash(hash, (uint)robot.Id);
                    hash = MixHash(hash, unchecked((uint)qx));
                    hash = MixHash(hash, unchecked((uint)qy));
                    hash = MixHash(hash, unchecked((uint)yawDeg));
                    hash = MixHash(hash, highlighted);
                }
            }
        }

        if (!_hasGeometryHash || hash != _geometryHash || aliveCount != _geometryAliveCount)
        {
            _hasGeometryHash = true;
            _geometryHash = hash;
            _geometryAliveCount = aliveCount;
            QueueRedraw();
        }
    }

    private static ulong MixHash(ulong hash, uint value)
    {
        const ulong fnvPrime = 1099511628211UL;
        hash ^= value;
        return hash * fnvPrime;
    }

    private static string GetRobotIdLabel(int robotId)
    {
        return (uint)robotId < (uint)CachedIdLabels.Length
            ? CachedIdLabels[robotId]
            : robotId.ToString();
    }

    private void OnVisibilityChanged()
    {
        if (IsVisibleInTree())
        {
            _hasGeometryHash = false;
            RefreshGeometryIfChanged();
            QueueRedraw();
        }
    }

    public override void _Draw()
    {
        var bounds = new Rect2(Vector2.Zero, Size);
        DrawRect(bounds, new Color(0.031f, 0.047f, 0.071f, 0.78f));
        if (MapTexture is not null)
        {
            DrawTextureRect(MapTexture, bounds, false, new Color(0.62f, 0.66f, 0.72f, 0.82f));
        }
        DrawRect(bounds, new Color(0.02f, 0.03f, 0.05f, 0.22f));
        DrawRect(bounds, UiKit.Line, false, 1f);
        UiKit.DrawBrackets(this, bounds.Grow(3f), UiKit.LineStrong, Size.X > 600f ? 14f : 10f, 1.5f);
        DrawRect(new Rect2(0f, -3f, MathF.Min(36f, Size.X * 0.2f), 2f), UiKit.Accent);

        if (_store is not null)
        {
            var state = _store.State;
            var font = UiKit.Font();
            var radius = Size.X > 600f ? 14f : 8f;
            var fontSize = Size.X > 600f ? 19 : 12;
            var labelOffset = new Vector2(-fontSize * 0.3f, fontSize * 0.38f);
            for (var s = 0; s < BothSides.Length; s++)
            {
                var side = BothSides[s];
                var team = state.GetTeam(side);
                var color = side == TeamSide.Red ? UiKit.Red : UiKit.Blue;
                var robots = team.Robots;
                for (var i = 0; i < robots.Count; i++)
                {
                    var robot = robots[i];
                    if (robot.Health <= 0)
                    {
                        continue;
                    }
                    var point = new Vector2(robot.MapPosition.X * Size.X, robot.MapPosition.Y * Size.Y);
                    DrawCircle(point, radius + 2f, new Color(0.02f, 0.03f, 0.05f, 0.75f));
                    DrawCircle(point, radius, new Color(color, 0.9f));
                    var isActive = side == state.ActiveTeam && robot.Id == state.ActiveRobotId;
                    if (isActive && float.IsFinite(robot.YawDegrees))
                    {
                        var rad = Mathf.DegToRad(robot.YawDegrees);
                        var heading = new Vector2(MathF.Cos(rad), -MathF.Sin(rad)) * (radius + 9f);
                        DrawLine(point, point + heading, UiKit.Cyan, 2.2f, true);
                    }
                    if (_radarHighlighted.Contains((side, robot.Id)))
                    {
                        DrawArc(point, radius + 8f, 0f, Mathf.Tau, 24, UiKit.Accent, 2f, true);
                    }
                    DrawString(font, point + labelOffset, GetRobotIdLabel(robot.Id), HorizontalAlignment.Left, -1, fontSize, Colors.White);
                    if (isActive)
                    {
                        DrawArc(point, radius + 5f, 0f, Mathf.Tau, 32, UiKit.Gold, 2f, true);
                    }
                }
            }
        }

        var markerRadius = Size.X > 600f ? 19f : 11f;
        for (var i = 0; i < _markers.Count; i++)
        {
            var marker = _markers[i];
            var point = marker.Position * Size;
            MapMarkerIcon.DrawIcon(this, marker.Kind, point, markerRadius);
        }
    }

    public int MarkerCount => _markers.Count;

    public bool AddMarker(Vector2 position, string kind)
    {
        return AddMarkerInternal(position, kind, broadcast: true);
    }

    private bool AddMarkerInternal(Vector2 position, string kind, bool broadcast)
    {
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y)
            || position.X < 0f || position.X > 1f || position.Y < 0f || position.Y > 1f
            || Array.IndexOf(MapMarkerIcon.Kinds, kind) < 0)
        {
            return false;
        }
        _markers.Add((position, kind));
        if (_markers.Count > MaxMarkers)
        {
            _markers.RemoveAt(0);
        }
        MarkersChanged?.Invoke();
        QueueRedraw();
        if (broadcast && _store is not null)
        {
            StoreMarkersSynced?.Invoke(_store, this, _markers);
        }
        return true;
    }

    public bool UndoLastMarker()
    {
        if (_markers.Count == 0)
        {
            return false;
        }
        _markers.RemoveAt(_markers.Count - 1);
        MarkersChanged?.Invoke();
        QueueRedraw();
        if (_store is not null)
        {
            StoreMarkersSynced?.Invoke(_store, this, _markers);
        }
        return true;
    }

    public int ClearMarkers()
    {
        var removed = _markers.Count;
        if (removed > 0)
        {
            _markers.Clear();
            MarkersChanged?.Invoke();
            QueueRedraw();
            if (_store is not null)
            {
                StoreMarkersSynced?.Invoke(_store, this, _markers);
            }
        }
        return removed;
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (!_interactive || !IsVisibleInTree() || @event is not InputEventMouseButton mouse || !mouse.Pressed)
        {
            return;
        }
        if (!new Rect2(Vector2.Zero, Size).HasPoint(mouse.Position))
        {
            return;
        }

        switch (mouse.ButtonIndex)
        {
            case MouseButton.Left:
                if (Size.X <= 0f || Size.Y <= 0f)
                {
                    return;
                }
                MarkerRequested?.Invoke(mouse.Position / Size, MarkerKind);
                AcceptEvent();
                break;
            case MouseButton.Right:
                UndoLastMarker();
                AcceptEvent();
                break;
        }
    }
}
