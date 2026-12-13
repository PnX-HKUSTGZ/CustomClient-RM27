using System;
using Godot;
using RmClient.App.Ui.Hud;
using RmClient.Core.Settings;

namespace RmClient.App.Ui.Components;

/// <summary>
/// Draggable and collapsible container for the tactical minimap (%MiniMap).
/// Dragging updates HudElementIds.Minimap offsets so live combat drag and layout edit mode share one source of truth.
/// </summary>
public partial class MinimapDock : Control
{
    public const float HeaderHeight = 28f;
    public const float ExpandedHeight = 224f;
    public const float DockWidth = 360f;

    public event Action? LayoutMetricsChanged;

    private HudPlate _frame = null!;
    private Control _dragHandle = null!;
    private Label _titleLabel = null!;
    private Button _collapseButton = null!;
    private ArenaMap _minimap = null!;

    private UserSettingsService? _settings;
    private HudLayoutController? _layoutController;
    private bool _collapsed;
    private bool _showMinimap = true;
    private bool _dragging;
    private Vector2 _dragStartMouse;
    private float _startOffsetX;
    private float _startOffsetY;

    public bool IsCollapsed => _collapsed;
    public Vector2 EffectiveSize => new(DockWidth, _collapsed ? HeaderHeight : ExpandedHeight);

    public override void _Ready()
    {
        _frame = GetNode<HudPlate>("Frame");
        _dragHandle = GetNode<Control>("DragHandle");
        _titleLabel = GetNode<Label>("DragHandle/Title");
        _collapseButton = GetNode<Button>("DragHandle/CollapseButton");
        _minimap = GetNode<ArenaMap>("%MiniMap");

        _dragHandle.GuiInput += OnHeaderGuiInput;
        _collapseButton.Pressed += ToggleCollapsed;
        UpdateVisualState();
    }

    public override void _ExitTree()
    {
        if (IsInstanceValid(_dragHandle))
        {
            _dragHandle.GuiInput -= OnHeaderGuiInput;
        }
        if (IsInstanceValid(_collapseButton))
        {
            _collapseButton.Pressed -= ToggleCollapsed;
        }
    }

    public override void _Notification(int what)
    {
        if (what == MainLoop.NotificationApplicationFocusOut)
        {
            _dragging = false;
        }
    }

    public void BindSettings(UserSettingsService settings, HudLayoutController? layoutController = null)
    {
        _settings = settings;
        _layoutController = layoutController;
        ApplySettings(settings.Current);
    }

    public void ApplySettings(UserSettingsData data)
    {
        _showMinimap = data.ShowMinimap && data.GetHudLayout(HudElementIds.Minimap).Visible;
        _collapsed = data.MinimapCollapsed;
        UpdateVisualState();
    }

    public void SetCollapsed(bool collapsed, bool persist = true)
    {
        if (_collapsed == collapsed)
        {
            return;
        }
        _collapsed = collapsed;
        UpdateVisualState();
        LayoutMetricsChanged?.Invoke();

        if (_settings is not null)
        {
            _settings.Current.MinimapCollapsed = _collapsed;
            _settings.NotifyChanged();
            if (persist)
            {
                _settings.Save();
            }
        }
    }

    private void ToggleCollapsed()
    {
        SetCollapsed(!_collapsed, persist: true);
    }

    private void OnHeaderGuiInput(InputEvent @event)
    {
        if (@event is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left)
        {
            if (mb.DoubleClick && mb.Pressed)
            {
                if (_settings is not null)
                {
                    var layout = _settings.Current.GetHudLayout(HudElementIds.Minimap);
                    layout.OffsetX = 0f;
                    layout.OffsetY = 0f;
                    _settings.NotifyChanged();
                    _settings.Save();
                }
                AcceptEvent();
                return;
            }

            if (mb.Pressed)
            {
                _dragging = true;
                _dragStartMouse = GetParentLocalMousePosition();
                if (_settings is not null)
                {
                    var layout = _settings.Current.GetHudLayout(HudElementIds.Minimap);
                    _startOffsetX = layout.OffsetX;
                    _startOffsetY = layout.OffsetY;
                }
                AcceptEvent();
            }
            else if (_dragging)
            {
                _dragging = false;
                _settings?.NotifyChanged();
                _settings?.Save();
                AcceptEvent();
            }
        }
        else if (@event is InputEventMouseMotion && _dragging && _settings is not null)
        {
            var delta = GetParentLocalMousePosition() - _dragStartMouse;
            var layout = _settings.Current.GetHudLayout(HudElementIds.Minimap);
            var targetX = _startOffsetX + delta.X;
            var targetY = _startOffsetY + delta.Y;
            if (_layoutController is not null)
            {
                var clamped = _layoutController.ClampOffsetToViewport(HudElementIds.Minimap, targetX, targetY, layout.Scale);
                layout.OffsetX = clamped.X;
                layout.OffsetY = clamped.Y;
                _layoutController.ApplyZone(HudElementIds.Minimap, _settings.Current);
            }
            else
            {
                layout.OffsetX = targetX;
                layout.OffsetY = targetY;
                layout.Clamp();
                _settings.NotifyChanged();
            }
            AcceptEvent();
        }
    }

    private Vector2 GetParentLocalMousePosition()
    {
        var parentControl = GetParentControl();
        return parentControl is not null ? parentControl.GetLocalMousePosition() : GetGlobalMousePosition();
    }

    private void UpdateVisualState()
    {
        var size = EffectiveSize;
        Size = size;
        if (_frame is not null)
        {
            _frame.QueueRedraw();
        }
        if (_minimap is not null)
        {
            _minimap.Visible = _showMinimap && !_collapsed;
        }
        if (_collapseButton is not null)
        {
            _collapseButton.Text = _collapsed ? "展开" : "收起";
        }
        if (_titleLabel is not null)
        {
            _titleLabel.Text = _collapsed ? "战术小地图 (已折叠 · 拖拽移动)" : "战术小地图 · 拖拽移动";
        }
    }
}
