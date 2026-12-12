using Godot;
using RmClient.Core.Profiles;
using RmClient.Core.State;

namespace RmClient.App.Ui.Widgets;

/// <summary>
/// Modular HUD slot container for upper-left and upper-right vehicle-specific widgets.
/// </summary>
public partial class HudSlotContainer : Control
{
    [Export]
    public int SlotIndex { get; set; }

    public HudSlotId SlotId => SlotIndex == (int)HudSlotId.UpperRight ? HudSlotId.UpperRight : HudSlotId.UpperLeft;

    private string? _mountedWidgetId;
    private IHudWidget? _mountedWidget;
    private TerminalStore? _boundStore;

    public string? MountedWidgetId => _mountedWidgetId;
    public IHudWidget? MountedWidget => _mountedWidget;
    public bool HasMountedWidget => _mountedWidget is not null;

    public override void _ExitTree()
    {
        ClearWidget();
    }

    public void Mount(string? widgetId, TerminalStore store)
    {
        if (string.IsNullOrWhiteSpace(widgetId))
        {
            ClearWidget();
            Visible = false;
            return;
        }

        if (_mountedWidgetId == widgetId && _mountedWidget is not null)
        {
            if (!ReferenceEquals(_boundStore, store))
            {
                _mountedWidget.Bind(store);
                _boundStore = store;
            }
            Visible = true;
            return;
        }

        ClearWidget();
        var widget = HudWidgetRegistry.Create(widgetId);
        if (widget is null || widget is not Control control)
        {
            Visible = false;
            return;
        }

        control.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        control.MouseFilter = MouseFilterEnum.Ignore;
        AddChild(control);
        widget.Bind(store);
        _mountedWidgetId = widgetId;
        _mountedWidget = widget;
        _boundStore = store;
        Visible = true;
    }

    public void ClearWidget()
    {
        if (_mountedWidget is not null)
        {
            _mountedWidget.Unbind();
            _mountedWidget = null;
        }
        _mountedWidgetId = null;
        _boundStore = null;

        foreach (var child in GetChildren())
        {
            RemoveChild(child);
            child.QueueFree();
        }
    }
}
