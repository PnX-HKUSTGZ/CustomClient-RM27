using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using RmClient.App.Ui.Widgets;
using RmClient.Core.State;

namespace RmClient.App.Ui.Hud;

/// <summary>
/// Host layer for local extension widget scenes and vehicle-specific fullscreen overlays.
/// Also provides the bottom mount slot for CustomProtocolRenderer.
/// </summary>
public partial class CustomUiLayer : Control
{
    private readonly Dictionary<string, Control> _widgets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (IHudWidget Widget, Control Control)> _overlayWidgets = new(StringComparer.Ordinal);

    public override void _ExitTree()
    {
        ClearOverlayWidgets();
    }

    public Control? RegisterWidget(string id, PackedScene? scene)
    {
        if (string.IsNullOrEmpty(id) || _widgets.ContainsKey(id) || scene is null)
        {
            return null;
        }
        var instance = scene.Instantiate();
        if (instance is not Control widget)
        {
            instance.Free();
            return null;
        }
        AddChild(widget);
        _widgets[id] = widget;
        return widget;
    }

    public bool RegisterHudWidget(string id, IHudWidget widget, TerminalStore store)
    {
        if (string.IsNullOrWhiteSpace(id) || widget is not Control control || store is null)
        {
            return false;
        }
        if (_overlayWidgets.ContainsKey(id))
        {
            return true;
        }

        control.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        control.MouseFilter = MouseFilterEnum.Ignore;
        AddChild(control);
        widget.Bind(store);
        _overlayWidgets[id] = (widget, control);
        return true;
    }

    public void RemoveHudWidget(string id)
    {
        if (!_overlayWidgets.Remove(id, out var entry))
        {
            return;
        }
        entry.Widget.Unbind();
        if (IsInstanceValid(entry.Control))
        {
            RemoveChild(entry.Control);
            entry.Control.QueueFree();
        }
    }

    public void SyncOverlayWidgets(IReadOnlyList<string> widgetIds, TerminalStore store)
    {
        if (store is null)
        {
            return;
        }

        var wanted = new HashSet<string>(widgetIds ?? Array.Empty<string>(), StringComparer.Ordinal);
        foreach (var existingId in _overlayWidgets.Keys.ToList())
        {
            if (!wanted.Contains(existingId))
            {
                RemoveHudWidget(existingId);
            }
        }

        foreach (var id in wanted)
        {
            if (_overlayWidgets.ContainsKey(id))
            {
                continue;
            }
            var widget = HudWidgetRegistry.Create(id);
            if (widget is not null)
            {
                RegisterHudWidget(id, widget, store);
            }
        }
    }

    public void ClearOverlayWidgets()
    {
        foreach (var id in _overlayWidgets.Keys.ToList())
        {
            RemoveHudWidget(id);
        }
    }

    public bool HasOverlayWidget(string id) => _overlayWidgets.ContainsKey(id);

    public int OverlayWidgetCount => _overlayWidgets.Count;

    public void RemoveWidget(string id)
    {
        if (_widgets.Remove(id, out var widget) && IsInstanceValid(widget))
        {
            widget.QueueFree();
        }
    }

    public void ClearWidgets()
    {
        foreach (var id in _widgets.Keys.ToList())
        {
            RemoveWidget(id);
        }
    }

    public int WidgetCount => _widgets.Count;
}
