using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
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
    public event Action<NormalizedPoint, int>? EnemyTargetClicked;
    public event Action? MarkersChanged;

    // Both views must make the same decision even if an echo arrives at the window boundary.
    private static readonly ConditionalWeakTable<TerminalStore, MarkerHistory> StoreMarkers = new();

    public const int MaxMarkers = 12;
    public const ulong MarkerTtlMs = 12_000;
    public const ulong RadarTimeoutMs = 5_000;
    private const ulong BaseHitPulseDurationMs = 2_500;
    internal const ulong EchoWindowMs = 500;
    internal Func<ulong> MarkerClock { get => _markers.NowMs; set => _markers.NowMs = value; }

    private readonly record struct RadarTrackEntry(NormalizedPoint Position, int HighlightState, ulong LastSeenMs);

    private enum MarkerSource { None, Local, Remote }
    private readonly record struct Marker(
        Vector2 Position,
        string Kind,
        MarkerSource Source,
        ulong AddedAt,
        int Mode = 0,
        int MarkType = 0,
        int AsciiCode = 0,
        int EnemyId = 0);

    private sealed class MarkerHistory
    {
        public readonly List<Marker> Items = new();
        public Func<ulong> NowMs = Time.GetTicksMsec;
        private event Action? Changed;
        private IDisposable? _local;
        private IDisposable? _remote;

        public void Attach(TerminalStore? store, Action onChanged)
        {
            Changed += onChanged;
            if (store is null || _local is not null) return;
            _local = store.Bus.Subscribe<MapMarkerSubmittedEvent>(e => Receive(
                e.Position,
                e.Kind,
                MarkerSource.Local,
                mode: e.AsciiCode != 0 ? 4 : 0,
                markType: e.EnemyId > 0 ? 2 : 1,
                asciiCode: e.AsciiCode,
                enemyId: e.EnemyId));
            _remote = store.Bus.Subscribe<RemoteMapMarkerReceivedEvent>(e => Receive(e.Position, e.Kind, MarkerSource.Remote, e.Mode, e.MarkType, e.AsciiCode, e.EnemyId));
        }

        public void Detach(Action onChanged)
        {
            Changed -= onChanged;
            if (Changed is not null) return;
            _local?.Dispose();
            _remote?.Dispose();
            _local = _remote = null;
        }

        private void Receive(NormalizedPoint position, MapMarkerKind kind, MarkerSource source, int mode, int markType, int asciiCode, int enemyId)
        {
            if (!position.IsInBounds) return;
            var point = new Vector2(position.X, position.Y);
            var code = kind.ToCode();
            var now = NowMs();
            var opposite = source == MarkerSource.Local ? MarkerSource.Remote : MarkerSource.Local;
            var match = -1;
            // Search only the recent suffix, preferring the oldest pending counterpart for repeated clicks.
            for (var i = Items.Count - 1; i >= 0; i--)
            {
                var marker = Items[i];
                if (now >= marker.AddedAt && now - marker.AddedAt > EchoWindowMs) break;
                if (marker.Source == opposite
                    && (marker.Kind == code || ((mode == 4 || marker.Mode == 4) && marker.AsciiCode != 0 && marker.AsciiCode == asciiCode))
                    && marker.Position.DistanceSquaredTo(point) < 0.005f * 0.005f)
                    match = i;
            }
            if (match >= 0)
            {
                var existing = Items[match];
                var nextMode = mode != 0 ? mode : existing.Mode;
                var nextMarkType = markType != 0 ? markType : existing.MarkType;
                var nextAscii = asciiCode != 0 ? asciiCode : existing.AsciiCode;
                var nextEnemy = enemyId != 0 ? enemyId : existing.EnemyId;
                var metadataChanged = nextMode != existing.Mode
                    || nextMarkType != existing.MarkType
                    || nextAscii != existing.AsciiCode
                    || nextEnemy != existing.EnemyId;
                Items[match] = existing with
                {
                    Source = MarkerSource.None,
                    Mode = nextMode,
                    MarkType = nextMarkType,
                    AsciiCode = nextAscii,
                    EnemyId = nextEnemy,
                };
                if (metadataChanged)
                {
                    Changed?.Invoke();
                }
                return;
            }
            Add(new Marker(point, code, source, now, mode, markType, asciiCode, enemyId));
        }

        public bool Add(Marker marker)
        {
            var p = marker.Position;
            var validKind = Array.IndexOf(MapMarkerIcon.Kinds, marker.Kind) >= 0
                || (marker.Mode == 4 && marker.AsciiCode is >= 33 and <= 126);
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || p.X < 0f || p.X > 1f || p.Y < 0f || p.Y > 1f || !validKind)
            {
                return false;
            }
            Items.Add(marker);
            if (Items.Count > MaxMarkers) Items.RemoveAt(0);
            Changed?.Invoke();
            return true;
        }

        public bool PruneExpired()
        {
            if (Items.Count == 0)
            {
                return false;
            }
            var now = NowMs();
            var removed = false;
            for (var i = Items.Count - 1; i >= 0; i--)
            {
                if (now >= Items[i].AddedAt && now - Items[i].AddedAt >= MarkerTtlMs)
                {
                    Items.RemoveAt(i);
                    removed = true;
                }
            }
            if (removed)
            {
                Changed?.Invoke();
            }
            return removed;
        }

        public bool Undo()
        {
            if (Items.Count == 0) return false;
            Items.RemoveAt(Items.Count - 1);
            Changed?.Invoke();
            return true;
        }

        public int Clear()
        {
            var removed = Items.Count;
            if (removed == 0) return 0;
            Items.Clear();
            Changed?.Invoke();
            return removed;
        }
    }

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
    private MarkerHistory _markers = new();
    private readonly Dictionary<(TeamSide Side, int RobotId), RadarTrackEntry> _radarEntries = new();
    private readonly HashSet<(TeamSide Side, int RobotId)> _radarLost = new();
    private int _lastAllyBaseHealth = -1;
    private ulong _baseHitPulseStartMs;
    private bool _hasGeometryHash;
    private ulong _geometryHash;
    private int _geometryAliveCount;

    private bool IsBlueView => _store is not null && _store.State.ActiveTeam == TeamSide.Blue;

    public ArenaMap() => _markers.Attach(null, OnMarkersChanged);

    public override void _Ready()
    {
        MapTexture ??= ResourceLoader.Load<Texture2D>("res://assets/reference/arena_map.png");
        MouseDefaultCursorShape = _interactive ? CursorShape.Cross : CursorShape.Arrow;
        MouseFilter = _interactive ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore;
        UpdateProcessState();
        Resized += OnMapResized;
        VisibilityChanged += OnVisibilityChanged;
    }

    public override void _Process(double delta)
    {
        var now = MarkerClock();
        if (_markers.Items.Count > 0)
        {
            _markers.PruneExpired();
        }
        var radarExpired = PruneExpiredRadarEntries(now);
        if (radarExpired)
        {
            RefreshGeometryIfChanged();
        }
        if (_baseHitPulseStartMs != 0)
        {
            if (now >= _baseHitPulseStartMs && now - _baseHitPulseStartMs < BaseHitPulseDurationMs)
            {
                if (IsVisibleInTree())
                {
                    QueueRedraw();
                }
            }
            else
            {
                _baseHitPulseStartMs = 0;
                if (IsVisibleInTree())
                {
                    QueueRedraw();
                }
            }
        }
        UpdateProcessState();
    }

    private void UpdateProcessState()
    {
        if (!IsNodeReady() || Engine.IsEditorHint())
        {
            return;
        }
        SetProcess(_markers.Items.Count > 0 || _radarEntries.Count > 0 || _baseHitPulseStartMs != 0);
    }

    private bool PruneExpiredRadarEntries(ulong now)
    {
        if (_radarEntries.Count == 0)
        {
            return false;
        }
        List<(TeamSide Side, int RobotId)>? expired = null;
        foreach (var kvp in _radarEntries)
        {
            if (now >= kvp.Value.LastSeenMs && now - kvp.Value.LastSeenMs >= RadarTimeoutMs)
            {
                expired ??= new List<(TeamSide Side, int RobotId)>();
                expired.Add(kvp.Key);
            }
        }
        if (expired is null)
        {
            return false;
        }
        foreach (var key in expired)
        {
            _radarEntries.Remove(key);
            _radarLost.Add(key);
        }
        return true;
    }

    public override void _ExitTree()
    {
        Resized -= OnMapResized;
        VisibilityChanged -= OnVisibilityChanged;
        ClearSubscriptions();
    }

    private void OnMapResized()
    {
        if (IsVisibleInTree())
        {
            QueueRedraw();
        }
    }

    public void Bind(TerminalStore store)
    {
        ClearSubscriptions();
        _store = store;
        var bus = store.Bus;
        _lastAllyBaseHealth = store.State.GetTeam(store.State.ActiveTeam).BaseHealth;
        _baseHitPulseStartMs = 0;
        _subscriptions.Add(bus.Subscribe<ActiveRobotChangedEvent>(_ =>
        {
            _lastAllyBaseHealth = store.State.GetTeam(store.State.ActiveTeam).BaseHealth;
            _baseHitPulseStartMs = 0;
            UpdateProcessState();
            RefreshGeometryIfChanged();
        }));
        _subscriptions.Add(bus.Subscribe<BaseHealthUpdatedEvent>(OnBaseHealthUpdated));
        _subscriptions.Add(bus.Subscribe<RobotHealthUpdatedEvent>(_ => RefreshGeometryIfChanged()));
        _subscriptions.Add(bus.Subscribe<RobotPositionUpdatedEvent>(e =>
        {
            _radarLost.Remove((e.Team, e.RobotId));
            RefreshGeometryIfChanged();
        }));
        _subscriptions.Add(bus.Subscribe<RobotYawUpdatedEvent>(_ => RefreshGeometryIfChanged()));
        _subscriptions.Add(bus.Subscribe<RadarPositionsUpdatedEvent>(OnRadarPositionsUpdated));
        _subscriptions.Add(bus.Subscribe<RobotPathPlanReceivedEvent>(_ =>
        {
            if (IsVisibleInTree())
            {
                QueueRedraw();
            }
        }));
        _subscriptions.Add(bus.Subscribe<RuneStatusUpdatedEvent>(_ =>
        {
            if (IsVisibleInTree())
            {
                QueueRedraw();
            }
        }));
        _markers = StoreMarkers.GetValue(store, static _ => new MarkerHistory());
        _markers.Attach(store, OnMarkersChanged);
        OnMarkersChanged();
        _subscriptions.Add(bus.Subscribe<DemoStateResetEvent>(_ =>
        {
            _radarEntries.Clear();
            _radarLost.Clear();
            _baseHitPulseStartMs = 0;
            _lastAllyBaseHealth = store.State.GetTeam(store.State.ActiveTeam).BaseHealth;
            _markers.Clear();
            UpdateProcessState();
            RefreshGeometryIfChanged();
        }));
        _radarEntries.Clear();
        _radarLost.Clear();
        _hasGeometryHash = false;
        UpdateProcessState();
        RefreshGeometryIfChanged();
    }

    private void OnBaseHealthUpdated(BaseHealthUpdatedEvent e)
    {
        if (_store is null || e.Side != _store.State.ActiveTeam)
        {
            return;
        }
        if (_lastAllyBaseHealth > 0 && e.BaseHealth < _lastAllyBaseHealth)
        {
            _baseHitPulseStartMs = MarkerClock();
            UpdateProcessState();
            if (IsVisibleInTree())
            {
                QueueRedraw();
            }
        }
        _lastAllyBaseHealth = e.BaseHealth;
    }

    private void OnRadarPositionsUpdated(RadarPositionsUpdatedEvent e)
    {
        var now = MarkerClock();
        foreach (var target in e.Targets)
        {
            var key = (target.Team, target.RobotId);
            if (target.IsValid)
            {
                _radarLost.Remove(key);
                _radarEntries[key] = new RadarTrackEntry(target.Position, target.HighlightState, now);
            }
            else
            {
                _radarEntries.Remove(key);
                _radarLost.Add(key);
            }
        }
        UpdateProcessState();
        RefreshGeometryIfChanged();
    }

    private void OnMarkersChanged()
    {
        if (!IsInstanceValid(this))
        {
            return;
        }
        UpdateProcessState();
        MarkersChanged?.Invoke();
        if (IsVisibleInTree())
        {
            QueueRedraw();
        }
    }

    private void ClearSubscriptions()
    {
        foreach (var sub in _subscriptions)
        {
            sub.Dispose();
        }
        _subscriptions.Clear();
        _markers.Detach(OnMarkersChanged);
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
                var dead = robot.IsDead;
                var isEnemy = side != state.ActiveTeam;
                if (isEnemy && _radarLost.Contains((side, robot.Id)))
                {
                    continue;
                }
                var hasRadar = _radarEntries.TryGetValue((side, robot.Id), out var radarEntry);
                var drawPos = isEnemy && hasRadar && radarEntry.Position.IsInBounds
                    ? radarEntry.Position
                    : robot.MapPosition;
                if ((dead || (!robot.Online && !robot.HasHealthSample)) && drawPos == NormalizedPoint.Zero)
                {
                    continue;
                }
                if (!dead)
                {
                    aliveCount++;
                }
                var qx = (int)MathF.Round(drawPos.X * 10000f);
                var qy = (int)MathF.Round(drawPos.Y * 10000f);
                var yawDeg = (int)MathF.Round(robot.YawDegrees);
                var highlightState = !dead && hasRadar ? (uint)radarEntry.HighlightState : 0U;
                hash = MixHash(hash, (uint)side);
                hash = MixHash(hash, (uint)robot.Id);
                hash = MixHash(hash, dead ? 0U : 1U);
                hash = MixHash(hash, unchecked((uint)qx));
                hash = MixHash(hash, unchecked((uint)qy));
                hash = MixHash(hash, unchecked((uint)yawDeg));
                hash = MixHash(hash, highlightState);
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
        if (Size.X <= 0f || Size.Y <= 0f)
        {
            return;
        }
        var bounds = new Rect2(Vector2.Zero, Size);
        var blueView = IsBlueView;
        DrawRect(bounds, new Color(0.031f, 0.047f, 0.071f, 0.78f));
        if (MapTexture is not null)
        {
            var mapTint = new Color(0.62f, 0.66f, 0.72f, 0.82f);
            if (blueView)
            {
                // Rotate 180 degrees around the map center so Blue team views its own base on the left.
                DrawSetTransform(Size, MathF.PI, Vector2.One);
                DrawTextureRect(MapTexture, bounds, false, mapTint);
                DrawSetTransform(Vector2.Zero, 0f, Vector2.One);
            }
            else
            {
                DrawTextureRect(MapTexture, bounds, false, mapTint);
            }
        }
        DrawRect(bounds, new Color(0.02f, 0.03f, 0.05f, 0.22f));
        DrawRect(bounds, UiKit.Line, false, 1f);
        UiKit.DrawBrackets(this, bounds.Grow(3f), UiKit.LineStrong, Size.X > 600f ? 14f : 10f, 1.5f);
        DrawRect(new Rect2(0f, -3f, MathF.Min(36f, Size.X * 0.2f), 2f), UiKit.Accent);

        var font = UiKit.Font();
        if (_store is not null)
        {
            var state = _store.State;
            var radius = Size.X > 600f ? 14f : 8f;
            var fontSize = Size.X > 600f ? 19 : 12;
            var labelOffset = new Vector2(-fontSize * 0.3f, fontSize * 0.38f);
            for (var s = 0; s < BothSides.Length; s++)
            {
                var side = BothSides[s];
                var isEnemy = side != state.ActiveTeam;
                var team = state.GetTeam(side);
                var color = side == TeamSide.Red ? UiKit.Red : UiKit.Blue;
                var robots = team.Robots;
                for (var i = 0; i < robots.Count; i++)
                {
                    var robot = robots[i];
                    var dead = robot.IsDead;
                    if (isEnemy && _radarLost.Contains((side, robot.Id)))
                    {
                        continue;
                    }
                    var hasRadar = _radarEntries.TryGetValue((side, robot.Id), out var radarEntry);
                    var drawPos = isEnemy && hasRadar && radarEntry.Position.IsInBounds
                        ? radarEntry.Position
                        : robot.MapPosition;
                    if (((dead || (!robot.Online && !robot.HasHealthSample)) && drawPos == NormalizedPoint.Zero)
                        || !drawPos.IsFinite)
                    {
                        continue;
                    }
                    var alpha = dead ? 0.35f : 0.92f;
                    var point = NormalizedToViewPixel(new Vector2(drawPos.X, drawPos.Y));
                    DrawCircle(point, radius + 2f, new Color(0.02f, 0.03f, 0.05f, dead ? 0.35f : 0.75f));
                    DrawCircle(point, radius, new Color(color, alpha));
                    var isActive = side == state.ActiveTeam && robot.Id == state.ActiveRobotId;
                    if (!dead && isActive && float.IsFinite(robot.YawDegrees))
                    {
                        var rad = Mathf.DegToRad(robot.YawDegrees);
                        var heading = new Vector2(MathF.Cos(rad), -MathF.Sin(rad)) * (radius + 9f);
                        if (blueView)
                        {
                            heading = -heading;
                        }
                        DrawLine(point, point + heading, UiKit.Cyan, 2.2f, true);
                    }
                    if (!dead && hasRadar && radarEntry.HighlightState > 0)
                    {
                        if (radarEntry.HighlightState >= 2)
                        {
                            var purple = new Color(0.76f, 0.36f, 1.0f, 0.96f);
                            DrawArc(point, radius + 6f, 0f, Mathf.Tau, 28, purple, 2.2f, true);
                            DrawArc(point, radius + 11f, 0f, Mathf.Tau, 28, new Color(purple, 0.72f), 1.8f, true);
                        }
                        else
                        {
                            DrawArc(point, radius + 7f, 0f, Mathf.Tau, 24, UiKit.Gold, 2.2f, true);
                        }
                    }
                    DrawString(font, point + labelOffset, GetRobotIdLabel(robot.Id), HorizontalAlignment.Left, -1, fontSize, new Color(Colors.White, dead ? 0.5f : 1f));
                    if (!dead && isActive)
                    {
                        DrawArc(point, radius + 5f, 0f, Mathf.Tau, 32, UiKit.Gold, 2f, true);
                    }
                }
            }

            DrawBaseHitPulse(state.ActiveTeam);
            DrawSentryPathPlan(state.SentryPathPlan);
            DrawRuneIndicator(font, state.Rune);
        }

        var markerRadius = Size.X > 600f ? 19f : 11f;
        foreach (var marker in _markers.Items)
        {
            var point = NormalizedToViewPixel(marker.Position);
            if (marker.Mode == 4 && marker.AsciiCode is >= 33 and <= 126)
            {
                DrawCustomAsciiMarker(font, point, markerRadius, (char)marker.AsciiCode);
            }
            else
            {
                MapMarkerIcon.DrawIcon(this, marker.Kind, point, markerRadius);
            }

            if (marker.MarkType == 2 && marker.EnemyId > 0)
            {
                DrawEnemyLockTag(font, point, markerRadius, marker.EnemyId);
            }
        }
    }

    private void DrawCustomAsciiMarker(Font font, Vector2 center, float radius, char letter)
    {
        var stroke = MathF.Max(2f, radius * 0.14f);
        DrawCircle(center, radius, new Color(0.031f, 0.047f, 0.071f, 0.94f));
        DrawArc(center, radius, 0f, Mathf.Tau, 32, UiKit.Cyan, stroke, true);
        var text = letter.ToString();
        var fontSize = Size.X > 600f ? 20 : 12;
        var textSize = font.GetStringSize(text, HorizontalAlignment.Left, -1, fontSize);
        DrawString(font, center + new Vector2(-textSize.X * 0.5f, fontSize * 0.36f), text, HorizontalAlignment.Left, -1, fontSize, UiKit.Cyan.Lightened(0.2f));
    }

    private void DrawEnemyLockTag(Font font, Vector2 center, float radius, int enemyId)
    {
        var localId = enemyId >= 100 ? enemyId - 100 : enemyId;
        var label = $"锁#{localId}";
        var fontSize = Size.X > 600f ? 13 : 10;
        var textSize = font.GetStringSize(label, HorizontalAlignment.Left, -1, fontSize);
        var tagW = textSize.X + 8f;
        var tagH = fontSize + 5f;
        var tagX = Math.Clamp(center.X - tagW * 0.5f, 2f, MathF.Max(2f, Size.X - tagW - 2f));
        var tagY = center.Y + radius + 3f;
        if (tagY + tagH > Size.Y - 2f)
        {
            tagY = MathF.Max(2f, center.Y - radius - 3f - tagH);
        }
        var tagPos = new Vector2(tagX, tagY);
        var tagRect = new Rect2(tagPos, new Vector2(tagW, tagH));
        DrawArc(center, radius + 3f, 0f, Mathf.Tau, 24, new Color(UiKit.Red, 0.85f), 1.5f, true);
        DrawRect(tagRect, new Color(0.24f, 0.05f, 0.05f, 0.92f));
        DrawRect(tagRect, new Color(UiKit.Red, 0.9f), false, 1f);
        DrawString(font, new Vector2(tagPos.X + 4f, tagPos.Y + fontSize + 1f), label, HorizontalAlignment.Left, -1, fontSize, Colors.White);
    }

    public static Color ResolveSentryIntentionColor(int intention) => intention switch
    {
        1 => UiKit.Red,
        2 => UiKit.Blue,
        3 => UiKit.Cyan,
        _ => UiKit.Cyan,
    };

    private void DrawSentryPathPlan(RobotPathPlanState plan)
    {
        if (plan.OffsetX.Length == 0 || plan.OffsetX.Length != plan.OffsetY.Length)
        {
            return;
        }
        var pathColor = ResolveSentryIntentionColor(plan.Intention);
        var points = new Vector2[plan.OffsetX.Length + 1];
        float curX = plan.StartX * 0.1f;
        float curY = plan.StartY * 0.1f;
        points[0] = ToMapPixel(curX, curY);
        for (var i = 0; i < plan.OffsetX.Length; i++)
        {
            curX += plan.OffsetX[i] * 0.1f;
            curY += plan.OffsetY[i] * 0.1f;
            points[i + 1] = ToMapPixel(curX, curY);
        }
        for (var i = 0; i < points.Length - 1; i++)
        {
            DrawLine(points[i], points[i + 1], new Color(pathColor, 0.82f), 2.2f, true);
        }

        var end = points[^1];
        var endRadius = Size.X > 600f ? 7f : 4.5f;
        DrawCircle(end, endRadius + 1.5f, new Color(0.02f, 0.03f, 0.05f, 0.85f));
        DrawArc(end, endRadius, 0f, Mathf.Tau, 20, pathColor, 2f, true);
        DrawCircle(end, endRadius * 0.45f, pathColor);
    }

    private Vector2 NormalizedToViewPixel(Vector2 normalized)
    {
        var vx = IsBlueView ? 1f - normalized.X : normalized.X;
        var vy = IsBlueView ? 1f - normalized.Y : normalized.Y;
        return new Vector2(vx * Size.X, vy * Size.Y);
    }

    private Vector2 ViewPixelToNormalized(Vector2 pixel)
    {
        var vx = pixel.X / Size.X;
        var vy = pixel.Y / Size.Y;
        return IsBlueView ? new Vector2(1f - vx, 1f - vy) : new Vector2(vx, vy);
    }

    private Vector2 ToMapPixel(float worldX, float worldY)
    {
        var nx = Math.Clamp(worldX / 28f, 0f, 1f);
        var ny = Math.Clamp(1f - worldY / 15f, 0f, 1f);
        return NormalizedToViewPixel(new Vector2(nx, ny));
    }

    private void DrawBaseHitPulse(TeamSide activeTeam)
    {
        if (_baseHitPulseStartMs == 0)
        {
            return;
        }
        var now = MarkerClock();
        if (now < _baseHitPulseStartMs || now - _baseHitPulseStartMs >= BaseHitPulseDurationMs)
        {
            return;
        }
        var t = (float)(now - _baseHitPulseStartMs) / BaseHitPulseDurationMs;
        var baseNormalized = activeTeam == TeamSide.Red
            ? new Vector2(0.075f, 0.50f)
            : new Vector2(0.925f, 0.50f);
        var center = NormalizedToViewPixel(baseNormalized);
        var minR = Size.X > 600f ? 22f : 12f;
        var maxR = Size.X > 600f ? 110f : 56f;
        var r1 = Mathf.Lerp(minR, maxR, t);
        var alpha1 = (1f - t) * 0.92f;
        DrawCircle(center, r1 * 0.45f, new Color(UiKit.Red, (1f - t) * 0.22f));
        DrawArc(center, r1, 0f, Mathf.Tau, 36, new Color(UiKit.Red, alpha1), Size.X > 600f ? 3.2f : 2.2f, true);
        if (t > 0.22f)
        {
            var t2 = (t - 0.22f) / 0.78f;
            var r2 = Mathf.Lerp(minR, maxR * 0.85f, t2);
            var alpha2 = (1f - t2) * 0.75f;
            DrawArc(center, r2, 0f, Mathf.Tau, 36, new Color(UiKit.Red.Lightened(0.18f), alpha2), Size.X > 600f ? 2.4f : 1.6f, true);
        }
    }

    private void DrawRuneIndicator(Font font, RuneState rune)
    {
        if (rune.RuneStatus <= 0)
        {
            return;
        }
        var color = rune.RuneStatus switch
        {
            3 => UiKit.Green,
            2 => UiKit.Gold,
            _ => UiKit.Cyan,
        };
        var large = Size.X > 600f;
        var label = rune.RuneStatus switch
        {
            3 => "机关已激活",
            2 => "机关激活中",
            _ => "机关待激活",
        };
        var fontSize = large ? 13 : 10;
        var textSize = font.GetStringSize(label, HorizontalAlignment.Left, -1, fontSize);
        var dotR = large ? 5f : 3.5f;
        var padX = large ? 10f : 6f;
        var pillW = textSize.X + dotR * 2f + padX * 2f + 6f;
        var pillH = large ? 24f : 18f;
        var pillPos = new Vector2((Size.X - pillW) * 0.5f, large ? 10f : 6f);
        var pillRect = new Rect2(pillPos, new Vector2(pillW, pillH));
        DrawRect(pillRect, new Color(0.031f, 0.047f, 0.071f, 0.88f));
        DrawRect(pillRect, new Color(color, 0.85f), false, 1.2f);
        var dotCenter = new Vector2(pillPos.X + padX + dotR, pillPos.Y + pillH * 0.5f);
        DrawArc(dotCenter, dotR, 0f, Mathf.Tau, 16, color, 1.8f, true);
        DrawString(
            font,
            new Vector2(dotCenter.X + dotR + 6f, pillPos.Y + (pillH + fontSize) * 0.5f - 2f),
            label,
            HorizontalAlignment.Left,
            -1,
            fontSize,
            color);
    }

    private bool TryPickEnemyRobot(Vector2 viewPixel, out int enemyId)
    {
        enemyId = 0;
        if (_store is null || Size.X <= 0f || Size.Y <= 0f)
        {
            return false;
        }
        var state = _store.State;
        var enemySide = state.ActiveTeam == TeamSide.Red ? TeamSide.Blue : TeamSide.Red;
        var enemyTeam = state.GetTeam(enemySide);
        var hitRadius = (Size.X > 600f ? 14f : 8f) + 10f;
        var bestDistSq = hitRadius * hitRadius;
        var found = false;

        var robots = enemyTeam.Robots;
        for (var i = 0; i < robots.Count; i++)
        {
            var robot = robots[i];
            if (robot.IsDead || _radarLost.Contains((enemySide, robot.Id)))
            {
                continue;
            }
            var hasRadar = _radarEntries.TryGetValue((enemySide, robot.Id), out var radarEntry);
            var drawPos = hasRadar && radarEntry.Position.IsInBounds ? radarEntry.Position : robot.MapPosition;
            if ((!robot.Online && !robot.HasHealthSample && drawPos == NormalizedPoint.Zero) || !drawPos.IsFinite)
            {
                continue;
            }
            var screenPos = NormalizedToViewPixel(new Vector2(drawPos.X, drawPos.Y));
            var distSq = screenPos.DistanceSquaredTo(viewPixel);
            if (distSq <= bestDistSq)
            {
                bestDistSq = distSq;
                enemyId = robot.Id >= 100 ? robot.Id - 100 : robot.Id;
                found = true;
            }
        }
        return found;
    }

    public int MarkerCount => _markers.Items.Count;

    public bool AddMarker(Vector2 position, string kind) =>
        _markers.Add(new Marker(position, kind, MarkerSource.None, _markers.NowMs()));

    public bool UndoLastMarker() => _markers.Undo();

    public int ClearMarkers() => _markers.Clear();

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
                var normalized = ViewPixelToNormalized(mouse.Position);
                if (EnemyTargetClicked is not null && TryPickEnemyRobot(mouse.Position, out var enemyId))
                {
                    EnemyTargetClicked.Invoke(new NormalizedPoint(normalized.X, normalized.Y), enemyId);
                }
                else
                {
                    MarkerRequested?.Invoke(normalized, MarkerKind);
                }
                AcceptEvent();
                break;
            case MouseButton.Right:
                UndoLastMarker();
                AcceptEvent();
                break;
        }
    }
}
