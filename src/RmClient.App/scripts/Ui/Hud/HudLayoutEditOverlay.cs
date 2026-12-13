using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Settings;

namespace RmClient.App.Ui.Hud;

/// <summary>
/// Interactive HUD & secondary panel layout editor overlay allowing operators to drag,
/// proportionally scale (30%-250%, 1% step), adjust opacity (5%-100%, 1% step),
/// wake up secondary panels by shortcut or quick-bar buttons, and nudge with arrow keys.
/// </summary>
public partial class HudLayoutEditOverlay : Control
{
    public event Action? EditClosed;
    public event Action<string?>? PanelWakeRequested;

    private const float HandleSize = 14f;
    private const float HandleHitMargin = 6f;
    private const float CenterSnapThreshold = 12f;

    private HudLayoutController? _controller;
    private UserSettingsService? _settings;
    private string _selectedId = HudElementIds.TopBar;
    private string? _activePanelId;
    private string? _hoveredId;
    private bool _hoveredHandle;

    private string? _draggingId;
    private bool _scalingMode;
    private Vector2 _dragStartMouse;
    private Vector2 _dragStartOrigin;
    private Vector2 _dragBaseSize;
    private float _startOffsetX;
    private float _startOffsetY;
    private bool _snappedCenterX;
    private bool _snappedCenterY;

    private Panel _panelQuickBar = null!;
    private readonly List<(string? PanelId, Button Button)> _quickButtons = new();
    private readonly List<Button> _panelQuickButtons = new();
    private StyleBoxFlat _quickNormalStyle = null!;
    private StyleBoxFlat _quickHoverStyle = null!;
    private StyleBoxFlat _quickActiveStyle = null!;

    private Panel _toolbar = null!;
    private Label _selectedLabel = null!;
    private Label _metricsLabel = null!;
    private HSlider _scaleSlider = null!;
    private Label _scaleText = null!;
    private HSlider _opacitySlider = null!;
    private Label _opacityText = null!;
    private CheckButton _visibleToggle = null!;
    private readonly List<Control> _toolbarRow1 = new();
    private readonly List<Control> _toolbarRow2 = new();
    private bool _syncingToolbar;
    private bool _pendingLayoutSave;

    public string? ActivePanelId => _activePanelId;
    public string SelectedId => _selectedId;
    public bool IsSnappedCenterX => _snappedCenterX;
    public bool IsSnappedCenterY => _snappedCenterY;
    public Panel PanelQuickBar => _panelQuickBar;
    public IReadOnlyList<Button> PanelQuickButtons => _panelQuickButtons;
    public Panel Toolbar => _toolbar;
    public HSlider ScaleSlider => _scaleSlider;
    public HSlider OpacitySlider => _opacitySlider;
    public IReadOnlyList<Control> ToolbarRow1Controls => _toolbarRow1;
    public IReadOnlyList<Control> ToolbarRow2Controls => _toolbarRow2;

    public override void _Ready()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        Visible = false;
        BuildPanelQuickBar();
        BuildToolbar();
        UpdateQuickBarSelection();
        Resized += OnOverlayResized;
    }

    public void Initialize(HudLayoutController controller, UserSettingsService settings)
    {
        _controller = controller;
        _settings = settings;
    }

    public override void _ExitTree()
    {
        Resized -= OnOverlayResized;
        FlushPendingLayoutSave();
    }

    public override void _Notification(int what)
    {
        if (what == MainLoop.NotificationApplicationFocusOut && _draggingId is not null)
        {
            _draggingId = null;
            _snappedCenterX = false;
            _snappedCenterY = false;
            MouseDefaultCursorShape = CursorShape.Arrow;
            QueueRedraw();
        }
    }

    private void OnOverlayResized()
    {
        if (Visible)
        {
            RefreshChromeWidth();
            QueueRedraw();
        }
    }

    public void SetActive(bool active)
    {
        Visible = active;
        _draggingId = null;
        _hoveredId = null;
        _hoveredHandle = false;
        _snappedCenterX = false;
        _snappedCenterY = false;
        MouseDefaultCursorShape = CursorShape.Arrow;
        if (!active)
        {
            FlushPendingLayoutSave();
            _activePanelId = null;
            _selectedId = HudElementIds.TopBar;
        }
        UpdateQuickBarSelection();
        if (active)
        {
            RefreshChromeWidth();
            RefreshQuickBarLabels();
            SyncToolbar();
            QueueRedraw();
        }
    }

    public void SetEditingPanel(string? panelId)
    {
        _activePanelId = string.IsNullOrEmpty(panelId) ? null : panelId;
        _selectedId = _activePanelId is null
            ? HudElementIds.TopBar
            : HudElementIds.PanelIdToLayoutId(_activePanelId);
        _draggingId = null;
        _hoveredId = null;
        _hoveredHandle = false;
        _snappedCenterX = false;
        _snappedCenterY = false;
        MouseDefaultCursorShape = CursorShape.Arrow;
        UpdateQuickBarSelection();
        if (Visible)
        {
            SyncToolbar();
            QueueRedraw();
        }
    }

    public void RefreshFromSettings()
    {
        if (!Visible)
        {
            return;
        }
        RefreshChromeWidth();
        RefreshQuickBarLabels();
        SyncToolbar();
        QueueRedraw();
    }

    public bool HandleNudgeKey(Key key, bool fast)
    {
        if (!Visible || _controller is null || _settings is null)
        {
            return false;
        }

        var step = fast ? 10f : 1f;
        var delta = key switch
        {
            Key.Left => new Vector2(-step, 0f),
            Key.Right => new Vector2(step, 0f),
            Key.Up => new Vector2(0f, -step),
            Key.Down => new Vector2(0f, step),
            _ => Vector2.Zero,
        };
        if (delta == Vector2.Zero)
        {
            return false;
        }

        var layout = _settings.Current.GetHudLayout(_selectedId);
        var clamped = _controller.ClampOffsetToViewport(_selectedId, layout.OffsetX + delta.X, layout.OffsetY + delta.Y, layout.Scale);
        layout.OffsetX = clamped.X;
        layout.OffsetY = clamped.Y;
        layout.Clamp();
        ApplyAndRefresh();
        _settings.Save();
        return true;
    }

    public override void _Draw()
    {
        if (!Visible || _controller is null || _settings is null)
        {
            return;
        }

        DrawRect(new Rect2(Vector2.Zero, Size), new Color(0.02f, 0.03f, 0.05f, _activePanelId is null ? 0.28f : 0.36f));

        if (_activePanelId is not null)
        {
            var panelLayoutId = HudElementIds.PanelIdToLayoutId(_activePanelId);
            DrawZoneBox(panelLayoutId, FindZoneLabel(panelLayoutId), isSelected: true, isHovered: _hoveredId == panelLayoutId);
        }
        else
        {
            foreach (var (id, label) in HudElementIds.HudZones)
            {
                if (id != _selectedId && id != _hoveredId)
                {
                    DrawZoneBox(id, label, isSelected: false, isHovered: false);
                }
            }
            if (!string.IsNullOrEmpty(_hoveredId) && _hoveredId != _selectedId && !HudElementIds.IsPanelZone(_hoveredId))
            {
                DrawZoneBox(_hoveredId, FindZoneLabel(_hoveredId), isSelected: false, isHovered: true);
            }
            DrawZoneBox(_selectedId, FindZoneLabel(_selectedId), isSelected: true, isHovered: _hoveredId == _selectedId);
        }

        if (_draggingId is not null && !_scalingMode && (_snappedCenterX || _snappedCenterY))
        {
            DrawCenterSnapGuides();
        }
    }

    private void DrawCenterSnapGuides()
    {
        var guideColor = new Color(0.30f, 0.85f, 1.0f, 0.92f);
        var center = Size * 0.5f;
        var font = UiKit.Font();
        const int fontSize = 12;

        if (_snappedCenterX)
        {
            DrawDashedLine(new Vector2(center.X, 0f), new Vector2(center.X, Size.Y), guideColor, width: 1.8f, dash: 10f);
            const string xText = "水平居中";
            var textW = font.GetStringSize(xText, HorizontalAlignment.Left, -1, fontSize).X;
            var pill = new Rect2(center.X + 8f, 10f, textW + 14f, 20f);
            DrawRect(pill, new Color(0.03f, 0.05f, 0.08f, 0.92f));
            DrawRect(pill, guideColor, filled: false, width: 1.0f);
            DrawString(font, pill.Position + new Vector2(7f, 15f), xText, HorizontalAlignment.Left, -1, fontSize, guideColor);
        }

        if (_snappedCenterY)
        {
            DrawDashedLine(new Vector2(0f, center.Y), new Vector2(Size.X, center.Y), guideColor, width: 1.8f, dash: 10f);
            const string yText = "垂直居中";
            var textW = font.GetStringSize(yText, HorizontalAlignment.Left, -1, fontSize).X;
            var pill = new Rect2(10f, center.Y + 8f, textW + 14f, 20f);
            DrawRect(pill, new Color(0.03f, 0.05f, 0.08f, 0.92f));
            DrawRect(pill, guideColor, filled: false, width: 1.0f);
            DrawString(font, pill.Position + new Vector2(7f, 15f), yText, HorizontalAlignment.Left, -1, fontSize, guideColor);
        }

        if (_snappedCenterX && _snappedCenterY)
        {
            const float r = 6f;
            var diamond = new[]
            {
                new Vector2(center.X, center.Y - r),
                new Vector2(center.X + r, center.Y),
                new Vector2(center.X, center.Y + r),
                new Vector2(center.X - r, center.Y),
            };
            DrawColoredPolygon(diamond, guideColor);
        }
    }

    private void DrawZoneBox(string id, string label, bool isSelected, bool isHovered)
    {
        if (_controller is null || _settings is null)
        {
            return;
        }

        var rect = _controller.GetZoneBounds(id, _settings.Current);
        var layout = _settings.Current.GetHudLayout(id);
        var effectiveVisible = _controller.IsZoneEffectivelyVisible(id, _settings.Current);

        Color border;
        Color fill;
        if (isSelected)
        {
            border = effectiveVisible ? UiKit.Gold : new Color(UiKit.Gold, 0.65f);
            fill = new Color(UiKit.Gold, effectiveVisible ? 0.10f : 0.05f);
        }
        else if (isHovered)
        {
            border = effectiveVisible ? new Color(0.65f, 0.90f, 0.96f, 1f) : new Color(UiKit.Muted, 0.8f);
            fill = new Color(UiKit.Cyan, effectiveVisible ? 0.10f : 0.04f);
        }
        else if (!effectiveVisible)
        {
            border = new Color(UiKit.Dim, 0.65f);
            fill = new Color(UiKit.Dim, 0.04f);
        }
        else
        {
            border = new Color(UiKit.Cyan, 0.85f);
            fill = new Color(UiKit.Cyan, 0.05f);
        }

        DrawRect(rect, fill);
        DrawRect(rect, border, filled: false, width: isSelected ? 2.5f : (isHovered ? 2.0f : 1.5f));

        var handle = new Rect2(rect.End - new Vector2(HandleSize, HandleSize), new Vector2(HandleSize, HandleSize));
        DrawRect(handle, border);
        var grip = new Color(0.03f, 0.05f, 0.08f, 0.9f);
        DrawLine(handle.Position + new Vector2(4f, HandleSize - 3f), handle.Position + new Vector2(HandleSize - 3f, 4f), grip, 1.5f);
        DrawLine(handle.Position + new Vector2(8f, HandleSize - 3f), handle.Position + new Vector2(HandleSize - 3f, 8f), grip, 1.5f);

        var statusTag = !effectiveVisible
            ? " · 已隐藏"
            : (isSelected || MathF.Abs(layout.Scale - 1f) > 0.005f ? $" · {layout.Scale * 100f:F0}%" : string.Empty);
        var pillText = $"{label}{statusTag}";
        var font = UiKit.Font();
        const int fontSize = 13;
        var textWidth = font.GetStringSize(pillText, HorizontalAlignment.Left, -1, fontSize).X;
        var pillW = textWidth + 14f;
        const float pillH = 20f;
        var pillX = Mathf.Clamp(rect.Position.X, 2f, Mathf.Max(2f, Size.X - pillW - 2f));
        var pillY = id == HudElementIds.UpperRightSlot
            ? rect.End.Y + 2f
            : (rect.Position.Y >= pillH + 4f ? rect.Position.Y - pillH - 2f : rect.End.Y + 2f);
        var pillRect = new Rect2(pillX, pillY, pillW, pillH);

        DrawRect(pillRect, new Color(0.03f, 0.05f, 0.08f, 0.90f));
        DrawRect(pillRect, border, filled: false, width: 1.0f);
        DrawString(font, pillRect.Position + new Vector2(7f, 15f), pillText, HorizontalAlignment.Left, -1, fontSize, border);
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (!Visible || _controller is null || _settings is null)
        {
            return;
        }

        if (@event is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (mb.Pressed)
                {
                    var hit = HitTestZone(mb.Position, out var isHandle);
                    if (hit is not null)
                    {
                        _selectedId = hit;
                        _draggingId = hit;
                        _scalingMode = isHandle;
                        _dragStartMouse = mb.Position;
                        var layout = _settings.Current.GetHudLayout(hit);
                        _startOffsetX = layout.OffsetX;
                        _startOffsetY = layout.OffsetY;
                        _dragStartOrigin = _controller.GetZoneBounds(hit, _settings.Current).Position;
                        _dragBaseSize = _controller.GetBaseBounds(hit).Size;
                        SyncToolbar();
                        QueueRedraw();
                    }
                    AcceptEvent();
                }
                else if (_draggingId is not null)
                {
                    _draggingId = null;
                    _snappedCenterX = false;
                    _snappedCenterY = false;
                    _settings.NotifyChanged();
                    _settings.Save();
                    UpdateHoverState(mb.Position);
                    QueueRedraw();
                    AcceptEvent();
                }
            }
            else if (mb.Pressed && (mb.ButtonIndex == MouseButton.WheelUp || mb.ButtonIndex == MouseButton.WheelDown))
            {
                var hit = HitTestZone(mb.Position, out _) ?? _selectedId;
                _selectedId = hit;
                var layout = _settings.Current.GetHudLayout(hit);
                var wheelStep = mb.ShiftPressed ? 0.05f : 0.01f;
                layout.Opacity += mb.ButtonIndex == MouseButton.WheelUp ? wheelStep : -wheelStep;
                layout.Opacity = MathF.Round(layout.Opacity * 100f) / 100f;
                layout.Clamp();
                ApplyAndRefresh();
                _settings.Save();
                AcceptEvent();
            }
        }
        else if (@event is InputEventMouseMotion mm)
        {
            if (_draggingId is not null)
            {
                var layout = _settings.Current.GetHudLayout(_draggingId);
                if (_scalingMode)
                {
                    var target = mm.Position - _dragStartOrigin;
                    var lenSq = MathF.Max(_dragBaseSize.LengthSquared(), 1f);
                    var projected = target.Dot(_dragBaseSize) / lenSq;
                    layout.Scale = MathF.Round(projected * 100f) / 100f;
                    layout.Clamp();
                    var clamped = _controller.ClampOffsetToViewport(_draggingId, layout.OffsetX, layout.OffsetY, layout.Scale);
                    layout.OffsetX = clamped.X;
                    layout.OffsetY = clamped.Y;
                }
                else
                {
                    var delta = mm.Position - _dragStartMouse;
                    var clamped = _controller.ClampOffsetToViewport(_draggingId, _startOffsetX + delta.X, _startOffsetY + delta.Y, layout.Scale);
                    _snappedCenterX = false;
                    _snappedCenterY = false;
                    if (!mm.AltPressed)
                    {
                        var baseRect = _controller.GetBaseBounds(_draggingId);
                        var zoneSize = baseRect.Size * layout.Scale;
                        var viewportCenter = _controller.HostSize * 0.5f;
                        var zoneCenter = baseRect.Position + clamped + zoneSize * 0.5f;
                        var snapTargetX = clamped.X;
                        var snapTargetY = clamped.Y;
                        if (MathF.Abs(zoneCenter.X - viewportCenter.X) <= CenterSnapThreshold)
                        {
                            snapTargetX = viewportCenter.X - baseRect.Position.X - zoneSize.X * 0.5f;
                            _snappedCenterX = true;
                        }
                        if (MathF.Abs(zoneCenter.Y - viewportCenter.Y) <= CenterSnapThreshold)
                        {
                            snapTargetY = viewportCenter.Y - baseRect.Position.Y - zoneSize.Y * 0.5f;
                            _snappedCenterY = true;
                        }
                        if (_snappedCenterX || _snappedCenterY)
                        {
                            clamped = _controller.ClampOffsetToViewport(_draggingId, snapTargetX, snapTargetY, layout.Scale);
                        }
                    }
                    layout.OffsetX = clamped.X;
                    layout.OffsetY = clamped.Y;
                    layout.Clamp();
                }
                ApplyZoneImmediate(_draggingId);
                AcceptEvent();
            }
            else
            {
                UpdateHoverState(mm.Position);
            }
        }
    }

    private void UpdateHoverState(Vector2 point)
    {
        var hit = HitTestZone(point, out var isHandle);
        var nextCursor = hit is null ? CursorShape.Arrow : (isHandle ? CursorShape.Fdiagsize : CursorShape.Move);
        if (MouseDefaultCursorShape != nextCursor)
        {
            MouseDefaultCursorShape = nextCursor;
        }
        if (hit != _hoveredId || isHandle != _hoveredHandle)
        {
            _hoveredId = hit;
            _hoveredHandle = isHandle;
            QueueRedraw();
        }
    }

    private string? HitTestZone(Vector2 point, out bool isScaleHandle)
    {
        isScaleHandle = false;
        if (_controller is null || _settings is null)
        {
            return null;
        }

        if (_activePanelId is not null)
        {
            var panelLayoutId = HudElementIds.PanelIdToLayoutId(_activePanelId);
            var rect = _controller.GetZoneBounds(panelLayoutId, _settings.Current);
            if (GetHandleHitRect(rect).HasPoint(point))
            {
                isScaleHandle = true;
                return panelLayoutId;
            }
            return rect.HasPoint(point) ? panelLayoutId : null;
        }

        if (!HudElementIds.IsPanelZone(_selectedId)
            && GetHandleHitRect(_controller.GetZoneBounds(_selectedId, _settings.Current)).HasPoint(point))
        {
            isScaleHandle = true;
            return _selectedId;
        }

        string? bestHandleId = null;
        var bestHandleArea = float.MaxValue;
        foreach (var (id, _) in HudElementIds.HudZones)
        {
            var rect = _controller.GetZoneBounds(id, _settings.Current);
            if (GetHandleHitRect(rect).HasPoint(point))
            {
                var area = rect.Size.X * rect.Size.Y;
                if (area < bestHandleArea)
                {
                    bestHandleArea = area;
                    bestHandleId = id;
                }
            }
        }
        if (bestHandleId is not null)
        {
            isScaleHandle = true;
            return bestHandleId;
        }

        string? bestBodyId = null;
        var bestBodyArea = float.MaxValue;
        foreach (var (id, _) in HudElementIds.HudZones)
        {
            var rect = _controller.GetZoneBounds(id, _settings.Current);
            if (!rect.HasPoint(point))
            {
                continue;
            }
            var area = rect.Size.X * rect.Size.Y;
            if (area < bestBodyArea - 0.5f || (MathF.Abs(area - bestBodyArea) <= 0.5f && id == _selectedId))
            {
                bestBodyArea = area;
                bestBodyId = id;
            }
        }
        return bestBodyId;
    }

    private static Rect2 GetHandleHitRect(Rect2 zoneRect)
    {
        var hitSide = HandleSize + HandleHitMargin;
        return new Rect2(zoneRect.End - new Vector2(hitSide, hitSide), new Vector2(hitSide + 4f, hitSide + 4f));
    }

    private void BuildPanelQuickBar()
    {
        _panelQuickBar = new Panel
        {
            Name = "PanelQuickBar",
            MouseFilter = MouseFilterEnum.Stop,
        };
        _panelQuickBar.AddThemeStyleboxOverride(
            "panel",
            UiKit.CreateStyle(new Color(0.031f, 0.047f, 0.071f, 0.58f), new Color(UiKit.Cyan, 0.45f), 4));
        _panelQuickBar.SetAnchorsAndOffsetsPreset(LayoutPreset.CenterBottom);
        _panelQuickBar.OffsetLeft = -620f;
        _panelQuickBar.OffsetRight = 620f;
        _panelQuickBar.OffsetTop = -158f;
        _panelQuickBar.OffsetBottom = -116f;
        AddChild(_panelQuickBar);

        _quickNormalStyle = UiKit.CreateStyle(new Color(0.06f, 0.09f, 0.13f, 0.50f), new Color(UiKit.Cyan, 0.35f), 3);
        _quickNormalStyle.ContentMarginLeft = 6;
        _quickNormalStyle.ContentMarginRight = 6;
        _quickNormalStyle.ContentMarginTop = 3;
        _quickNormalStyle.ContentMarginBottom = 3;

        _quickHoverStyle = UiKit.CreateStyle(new Color(0.10f, 0.15f, 0.21f, 0.72f), new Color(UiKit.Cyan, 0.80f), 3);
        _quickHoverStyle.ContentMarginLeft = 6;
        _quickHoverStyle.ContentMarginRight = 6;
        _quickHoverStyle.ContentMarginTop = 3;
        _quickHoverStyle.ContentMarginBottom = 3;

        _quickActiveStyle = UiKit.CreateStyle(new Color(0.18f, 0.14f, 0.07f, 0.86f), UiKit.Gold, 3);
        _quickActiveStyle.ContentMarginLeft = 6;
        _quickActiveStyle.ContentMarginRight = 6;
        _quickActiveStyle.ContentMarginTop = 3;
        _quickActiveStyle.ContentMarginBottom = 3;

        var row = new Control
        {
            Name = "QuickButtons",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        row.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _panelQuickBar.AddChild(row);

        const float padX = 8f;
        const float padY = 6f;
        const float gap = 6f;
        const float barWidth = 1240f;
        const float btnHeight = 30f;
        var totalCount = 1 + HudElementIds.PanelZones.Length;
        var btnWidth = (barWidth - padX * 2f - gap * (totalCount - 1)) / totalCount;

        AddQuickButton(row, null, "主 HUD", "返回编辑主 HUD 区域", new Rect2(padX, padY, btnWidth, btnHeight));
        for (var i = 0; i < HudElementIds.PanelZones.Length; i++)
        {
            var zone = HudElementIds.PanelZones[i];
            var x = padX + (i + 1) * (btnWidth + gap);
            AddQuickButton(
                row,
                zone.PanelId,
                $"{zone.Hotkey} {zone.ShortLabel}",
                $"唤醒并编辑「{zone.Label}」",
                new Rect2(x, padY, btnWidth, btnHeight));
        }
    }

    private void AddQuickButton(Control parent, string? panelId, string text, string tooltip, Rect2 bounds)
    {
        var btn = new Button
        {
            Text = text,
            TooltipText = tooltip,
            FocusMode = FocusModeEnum.None,
            ClipText = true,
        };
        btn.AddThemeFontOverride("font", UiKit.Font());
        btn.AddThemeFontSizeOverride("font_size", 12);
        btn.Pressed += () =>
        {
            var next = panelId is not null && _activePanelId == panelId ? null : panelId;
            PanelWakeRequested?.Invoke(next);
        };
        parent.AddChild(btn);
        UiKit.SetRect(btn, bounds.Position.X, bounds.Position.Y, bounds.Size.X, bounds.Size.Y);
        _quickButtons.Add((panelId, btn));
        _panelQuickButtons.Add(btn);
    }

    private void UpdateQuickBarSelection()
    {
        foreach (var (panelId, btn) in _quickButtons)
        {
            var isActive = panelId == _activePanelId;
            var style = isActive ? _quickActiveStyle : _quickNormalStyle;
            btn.AddThemeStyleboxOverride("normal", style);
            btn.AddThemeStyleboxOverride("hover", isActive ? _quickActiveStyle : _quickHoverStyle);
            btn.AddThemeStyleboxOverride("pressed", _quickActiveStyle);
            btn.AddThemeColorOverride("font_color", isActive ? UiKit.Gold : new Color(UiKit.Text, 0.85f));
            btn.AddThemeColorOverride("font_hover_color", Colors.White);
        }
    }

    private void BuildToolbar()
    {
        _toolbar = new Panel
        {
            Name = "LayoutToolbar",
            MouseFilter = MouseFilterEnum.Stop,
        };
        _toolbar.AddThemeStyleboxOverride("panel", UiKit.CreateStyle(UiKit.Panel, UiKit.Gold, 4));
        _toolbar.SetAnchorsAndOffsetsPreset(LayoutPreset.CenterBottom);
        _toolbar.OffsetLeft = -530f;
        _toolbar.OffsetRight = 530f;
        _toolbar.OffsetTop = -108f;
        _toolbar.OffsetBottom = -16f;
        AddChild(_toolbar);

        _selectedLabel = UiKit.CreateLabel(_toolbar, "当前：顶部比赛条", new Rect2(16f, 8f, 600f, 26f), 15, UiKit.Gold);
        _selectedLabel.ClipText = true;
        _toolbarRow1.Add(_selectedLabel);

        _metricsLabel = UiKit.CreateLabel(_toolbar, "偏移 (+0, +0) · 缩放 100% · 透明度 100%", new Rect2(628f, 8f, 416f, 26f), 14, UiKit.Cyan, HorizontalAlignment.Right);
        _metricsLabel.ClipText = true;
        _toolbarRow1.Add(_metricsLabel);

        var scaleTitle = UiKit.CreateLabel(_toolbar, "缩放", new Rect2(16f, 48f, 40f, 26f), 14, UiKit.Text);
        _toolbarRow2.Add(scaleTitle);

        _scaleSlider = new HSlider
        {
            MinValue = Math.Round(HudElementLayout.MinScale * 100f),
            MaxValue = Math.Round(HudElementLayout.MaxScale * 100f),
            Step = 1,
            Value = 100,
            FocusMode = FocusModeEnum.All,
        };
        _scaleSlider.ValueChanged += v =>
        {
            if (_syncingToolbar || _settings is null || _controller is null) return;
            var l = _settings.Current.GetHudLayout(_selectedId);
            l.Scale = (float)(v / 100.0);
            l.Clamp();
            var clamped = _controller.ClampOffsetToViewport(_selectedId, l.OffsetX, l.OffsetY, l.Scale);
            l.OffsetX = clamped.X;
            l.OffsetY = clamped.Y;
            ApplyZoneImmediate(_selectedId);
            _pendingLayoutSave = true;
        };
        _scaleSlider.DragEnded += _ => FlushPendingLayoutSave();
        _scaleSlider.FocusExited += FlushPendingLayoutSave;
        _toolbar.AddChild(_scaleSlider);
        UiKit.SetRect(_scaleSlider, 60f, 49f, 150f, 24f);
        _toolbarRow2.Add(_scaleSlider);

        _scaleText = UiKit.CreateLabel(_toolbar, "100%", new Rect2(216f, 48f, 52f, 26f), 14, UiKit.Cyan);
        _toolbarRow2.Add(_scaleText);

        var opacityTitle = UiKit.CreateLabel(_toolbar, "透明度", new Rect2(282f, 48f, 54f, 26f), 14, UiKit.Text);
        _toolbarRow2.Add(opacityTitle);

        _opacitySlider = new HSlider
        {
            MinValue = Math.Round(HudElementLayout.MinOpacity * 100f),
            MaxValue = Math.Round(HudElementLayout.MaxOpacity * 100f),
            Step = 1,
            Value = 100,
            FocusMode = FocusModeEnum.All,
        };
        _opacitySlider.ValueChanged += v =>
        {
            if (_syncingToolbar || _settings is null) return;
            var l = _settings.Current.GetHudLayout(_selectedId);
            l.Opacity = (float)(v / 100.0);
            l.Clamp();
            ApplyZoneImmediate(_selectedId);
            _pendingLayoutSave = true;
        };
        _opacitySlider.DragEnded += _ => FlushPendingLayoutSave();
        _opacitySlider.FocusExited += FlushPendingLayoutSave;
        _toolbar.AddChild(_opacitySlider);
        UiKit.SetRect(_opacitySlider, 340f, 49f, 150f, 24f);
        _toolbarRow2.Add(_opacitySlider);

        _opacityText = UiKit.CreateLabel(_toolbar, "100%", new Rect2(496f, 48f, 52f, 26f), 14, UiKit.Cyan);
        _toolbarRow2.Add(_opacityText);

        _visibleToggle = new CheckButton { Text = "显示", ButtonPressed = true, FocusMode = FocusModeEnum.All };
        _visibleToggle.AddThemeFontOverride("font", UiKit.Font());
        _visibleToggle.AddThemeFontSizeOverride("font_size", 14);
        _visibleToggle.Toggled += pressed =>
        {
            if (_syncingToolbar || _settings is null || HudElementIds.IsPanelZone(_selectedId)) return;
            _settings.Current.GetHudLayout(_selectedId).Visible = pressed;
            if (_selectedId == HudElementIds.Minimap)
            {
                _settings.Current.ShowMinimap = pressed;
            }
            ApplyAndRefresh();
            _settings.Save();
        };
        _toolbar.AddChild(_visibleToggle);
        UiKit.SetRect(_visibleToggle, 562f, 44f, 96f, 34f);
        _toolbarRow2.Add(_visibleToggle);

        var resetBtn = new Button { Text = "重置当前", FocusMode = FocusModeEnum.All };
        resetBtn.Pressed += () =>
        {
            if (_settings is null) return;
            _settings.Current.ResetHudLayout(_selectedId);
            if (_selectedId == HudElementIds.Minimap)
            {
                _settings.Current.ShowMinimap = true;
            }
            ApplyAndRefresh();
            _settings.Save();
        };
        _toolbar.AddChild(resetBtn);
        UiKit.SetRect(resetBtn, 670f, 44f, 112f, 34f);
        _toolbarRow2.Add(resetBtn);

        var resetAllBtn = new Button { Text = "全部重置", FocusMode = FocusModeEnum.All };
        resetAllBtn.Pressed += () =>
        {
            if (_settings is null) return;
            _settings.Current.ResetAllHudLayouts();
            _settings.Current.ShowMinimap = true;
            ApplyAndRefresh();
            _settings.Save();
        };
        _toolbar.AddChild(resetAllBtn);
        UiKit.SetRect(resetAllBtn, 792f, 44f, 112f, 34f);
        _toolbarRow2.Add(resetAllBtn);

        var doneBtn = new Button { Text = "完成编辑", FocusMode = FocusModeEnum.All };
        doneBtn.Pressed += () =>
        {
            SetActive(false);
            EditClosed?.Invoke();
        };
        _toolbar.AddChild(doneBtn);
        UiKit.SetRect(doneBtn, 914f, 44f, 130f, 34f);
        _toolbarRow2.Add(doneBtn);
    }

    private void RefreshChromeWidth()
    {
        var maxHalf = MathF.Max(320f, (Size.X - 32f) * 0.5f);
        var quickHalf = MathF.Min(620f, maxHalf);
        _panelQuickBar.OffsetLeft = -quickHalf;
        _panelQuickBar.OffsetRight = quickHalf;
        var toolbarHalf = MathF.Min(530f, maxHalf);
        _toolbar.OffsetLeft = -toolbarHalf;
        _toolbar.OffsetRight = toolbarHalf;
    }

    private void RefreshQuickBarLabels()
    {
        if (_settings is null)
        {
            return;
        }
        foreach (var (panelId, btn) in _quickButtons)
        {
            if (panelId is null)
            {
                continue;
            }
            for (var i = 0; i < HudElementIds.PanelZones.Length; i++)
            {
                var zone = HudElementIds.PanelZones[i];
                if (zone.PanelId == panelId)
                {
                    var key = Panels.Settings.HotkeyFormatter.ToDisplayLabel(_settings.Current.GetHotkey(panelId));
                    btn.Text = $"{(string.IsNullOrEmpty(key) ? zone.Hotkey : key)} {zone.ShortLabel}";
                    break;
                }
            }
        }
    }

    private void SyncToolbar()
    {
        if (_settings is null)
        {
            return;
        }
        _syncingToolbar = true;
        var label = FindZoneLabel(_selectedId);
        var layout = _settings.Current.GetHudLayout(_selectedId);
        var isPanel = HudElementIds.IsPanelZone(_selectedId);
        var isVisible = isPanel
            ? true
            : (_selectedId == HudElementIds.Minimap
                ? (_settings.Current.ShowMinimap && layout.Visible)
                : layout.Visible);

        _selectedLabel.Text = isPanel
            ? $"编辑二级面板：{label}  ·  拖拽移动 / 右下角缩放 / Esc 返回主HUD"
            : $"当前选中：{label}  ·  拖拽移动 / 右下角缩放 / 按快捷键或点上方按钮编辑面板";
        _metricsLabel.Text = $"偏移 ({layout.OffsetX:+0;-0;0}, {layout.OffsetY:+0;-0;0}) · 缩放 {layout.Scale * 100f:F0}% · 透明度 {layout.Opacity * 100f:F0}%";
        _scaleSlider.SetValueNoSignal(Math.Round(layout.Scale * 100f));
        _scaleText.Text = $"{layout.Scale * 100f:F0}%";
        _opacitySlider.SetValueNoSignal(Math.Round(layout.Opacity * 100f));
        _opacityText.Text = $"{layout.Opacity * 100f:F0}%";
        _visibleToggle.Disabled = isPanel;
        _visibleToggle.TooltipText = isPanel ? "二级面板通过快捷键或按钮唤醒，无需常驻开关" : string.Empty;
        _visibleToggle.SetPressedNoSignal(isVisible);
        _syncingToolbar = false;
    }

    private void ApplyZoneImmediate(string id)
    {
        if (_settings is null || _controller is null)
        {
            return;
        }
        _controller.ApplyZone(id, _settings.Current);
        SyncToolbar();
        QueueRedraw();
    }

    private void FlushPendingLayoutSave()
    {
        if (!_pendingLayoutSave || _settings is null)
        {
            _pendingLayoutSave = false;
            return;
        }
        _pendingLayoutSave = false;
        _settings.NotifyChanged();
        _settings.Save();
    }

    private void ApplyAndRefresh()
    {
        if (_settings is null)
        {
            return;
        }
        SyncToolbar();
        _settings.NotifyChanged();
        QueueRedraw();
    }

    private static string FindZoneLabel(string id)
    {
        foreach (var item in HudElementIds.All)
        {
            if (item.Id == id)
            {
                return item.Label;
            }
        }
        return id;
    }
}
