using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Ui.Components;
using RmClient.App.Ui.Widgets;
using RmClient.Core.Settings;

namespace RmClient.App.Ui.Hud;

/// <summary>
/// Applies user-customized position offset, uniform scale, opacity, and visibility
/// across logical HUD zones using each member's original anchors and offsets so
/// bounds and positions stay exact across viewport resizes and scale changes.
/// </summary>
public sealed class HudLayoutController
{
    private static readonly Vector2 ReferenceHostSize = new(2560f, 1440f);

    private sealed record MemberSnapshot(
        Control Node,
        float AnchorLeft,
        float AnchorTop,
        float AnchorRight,
        float AnchorBottom,
        float OffsetLeft,
        float OffsetTop,
        float OffsetRight,
        float OffsetBottom,
        bool BaseVisible,
        bool IncludeInBounds);

    private sealed class ZoneEntry
    {
        public string Id { get; }
        public List<MemberSnapshot> Members { get; } = new();

        public ZoneEntry(string id) => Id = id;
    }

    private readonly Dictionary<string, ZoneEntry> _zones = new(StringComparer.Ordinal);
    private readonly HashSet<Control> _dynamicVisibilityNodes = new();
    private Control? _host;

    public void MarkDynamicVisibility(Control? node)
    {
        if (node is not null)
        {
            _dynamicVisibilityNodes.Add(node);
        }
    }

    public void BindHost(Control host)
    {
        _host = host;
    }

    public Vector2 HostSize
    {
        get
        {
            if (_host is not null && GodotObject.IsInstanceValid(_host))
            {
                var size = _host.Size;
                if (size.X > 0f && size.Y > 0f)
                {
                    return size;
                }
            }
            return ReferenceHostSize;
        }
    }

    public void RegisterZone(string id, IEnumerable<Control?> nodes, bool? forceIncludeInBounds = null)
    {
        var entry = new ZoneEntry(id);
        foreach (var node in nodes)
        {
            if (node is null)
            {
                continue;
            }
            entry.Members.Add(new MemberSnapshot(
                node,
                node.AnchorLeft,
                node.AnchorTop,
                node.AnchorRight,
                node.AnchorBottom,
                node.OffsetLeft,
                node.OffsetTop,
                node.OffsetRight,
                node.OffsetBottom,
                node.Visible,
                forceIncludeInBounds ?? node.Visible));
        }
        _zones[id] = entry;
    }

    public Rect2 GetBaseBounds(string id)
    {
        if (!_zones.TryGetValue(id, out var entry) || entry.Members.Count == 0)
        {
            return new Rect2(0f, 0f, 120f, 60f);
        }

        var parentSize = HostSize;
        var hasRect = false;
        var union = new Rect2();

        foreach (var m in entry.Members)
        {
            if (!m.IncludeInBounds)
            {
                continue;
            }
            var visualRect = ComputeVisualBaseRect(m, parentSize);
            union = hasRect ? union.Merge(visualRect) : visualRect;
            hasRect = true;
        }

        if (!hasRect)
        {
            foreach (var m in entry.Members)
            {
                var visualRect = ComputeVisualBaseRect(m, parentSize);
                union = hasRect ? union.Merge(visualRect) : visualRect;
                hasRect = true;
            }
        }

        return hasRect ? union : new Rect2(0f, 0f, 120f, 60f);
    }

    public Rect2 GetZoneBounds(string id, UserSettingsData settings)
    {
        var baseRect = GetBaseBounds(id);
        var layout = settings.GetHudLayout(id);
        var pos = baseRect.Position + new Vector2(layout.OffsetX, layout.OffsetY);
        var size = baseRect.Size * layout.Scale;
        if (size.X <= 0f) size.X = 1f;
        if (size.Y <= 0f) size.Y = 1f;
        return new Rect2(pos, size);
    }

    public bool IsZoneEffectivelyVisible(string id, UserSettingsData settings)
    {
        if (HudElementIds.IsPanelZone(id))
        {
            return true;
        }
        var layout = settings.GetHudLayout(id);
        if (!layout.Visible)
        {
            return false;
        }
        if (id == HudElementIds.Minimap)
        {
            return settings.ShowMinimap;
        }
        if ((id == HudElementIds.UpperLeftSlot || id == HudElementIds.UpperRightSlot)
            && _zones.TryGetValue(id, out var entry))
        {
            foreach (var m in entry.Members)
            {
                if (m.Node is HudSlotContainer slot)
                {
                    return slot.HasMountedWidget;
                }
            }
        }
        return true;
    }

    public Vector2 ClampOffsetToViewport(string id, float offsetX, float offsetY, float scale)
    {
        var baseRect = GetBaseBounds(id);
        var hostSize = HostSize;
        var scaledSize = baseRect.Size * scale;

        float minX;
        float maxX;
        if (scaledSize.X <= hostSize.X)
        {
            minX = -baseRect.Position.X;
            maxX = hostSize.X - scaledSize.X - baseRect.Position.X;
        }
        else
        {
            minX = 64f - scaledSize.X - baseRect.Position.X;
            maxX = hostSize.X - 64f - baseRect.Position.X;
        }

        float minY;
        float maxY;
        if (scaledSize.Y <= hostSize.Y)
        {
            minY = -baseRect.Position.Y;
            maxY = hostSize.Y - scaledSize.Y - baseRect.Position.Y;
        }
        else
        {
            minY = 32f - scaledSize.Y - baseRect.Position.Y;
            maxY = hostSize.Y - 32f - baseRect.Position.Y;
        }

        var clampedX = Mathf.Clamp(offsetX, MathF.Min(minX, maxX), MathF.Max(minX, maxX));
        var clampedY = Mathf.Clamp(offsetY, MathF.Min(minY, maxY), MathF.Max(minY, maxY));
        return new Vector2(
            Math.Clamp(clampedX, HudElementLayout.MinOffset, HudElementLayout.MaxOffset),
            Math.Clamp(clampedY, HudElementLayout.MinOffset, HudElementLayout.MaxOffset));
    }

    public void ApplyAll(UserSettingsData settings)
    {
        foreach (var id in _zones.Keys)
        {
            ApplyZone(id, settings);
        }
    }

    public void ApplyZone(string id, UserSettingsData settings)
    {
        if (!_zones.TryGetValue(id, out var entry))
        {
            return;
        }

        var parentSize = HostSize;
        var layout = settings.GetHudLayout(id);
        var baseRect = GetBaseBounds(id);
        var delta = new Vector2(layout.OffsetX, layout.OffsetY);
        var scale = new Vector2(layout.Scale, layout.Scale);
        var isPanel = HudElementIds.IsPanelZone(id);

        foreach (var m in entry.Members)
        {
            if (!GodotObject.IsInstanceValid(m.Node))
            {
                continue;
            }

            var memberRect = ComputeMemberBaseRect(m, parentSize);
            var rel = memberRect.Position - baseRect.Position;
            var targetPos = baseRect.Position + rel * layout.Scale + delta;

            if (!m.Node.PivotOffset.IsEqualApprox(Vector2.Zero))
            {
                m.Node.PivotOffset = Vector2.Zero;
            }
            if (!m.Node.Scale.IsEqualApprox(scale))
            {
                m.Node.Scale = scale;
            }
            if (!m.Node.Position.IsEqualApprox(targetPos))
            {
                m.Node.Position = targetPos;
            }
            if (!m.Node.Size.IsEqualApprox(memberRect.Size))
            {
                m.Node.Size = memberRect.Size;
            }

            var mod = m.Node.Modulate;
            if (MathF.Abs(mod.A - layout.Opacity) > 0.001f)
            {
                mod.A = layout.Opacity;
                m.Node.Modulate = mod;
            }

            if (isPanel)
            {
                continue;
            }
            if (id == HudElementIds.Minimap)
            {
                m.Node.Visible = settings.ShowMinimap && layout.Visible;
            }
            else if (id == HudElementIds.UpperLeftSlot || id == HudElementIds.UpperRightSlot)
            {
                var mounted = m.Node is not HudSlotContainer slot || slot.HasMountedWidget;
                m.Node.Visible = mounted && layout.Visible;
            }
            else if (_dynamicVisibilityNodes.Contains(m.Node))
            {
                if (!layout.Visible)
                {
                    m.Node.Visible = false;
                }
            }
            else
            {
                m.Node.Visible = m.BaseVisible && layout.Visible;
            }
        }
    }

    private static Rect2 ComputeMemberBaseRect(MemberSnapshot m, Vector2 parentSize)
    {
        var left = m.AnchorLeft * parentSize.X + m.OffsetLeft;
        var top = m.AnchorTop * parentSize.Y + m.OffsetTop;
        var right = m.AnchorRight * parentSize.X + m.OffsetRight;
        var bottom = m.AnchorBottom * parentSize.Y + m.OffsetBottom;
        Vector2 size;
        if (m.Node is MinimapDock dock && GodotObject.IsInstanceValid(dock))
        {
            size = dock.EffectiveSize;
        }
        else
        {
            var rawW = MathF.Max(0f, right - left);
            var rawH = MathF.Max(0f, bottom - top);
            if (GodotObject.IsInstanceValid(m.Node))
            {
                var minSize = m.Node.GetCombinedMinimumSize();
                rawW = MathF.Max(rawW, minSize.X);
                rawH = MathF.Max(rawH, minSize.Y);
            }
            size = new Vector2(rawW, rawH);
        }
        return new Rect2(left, top, size.X, size.Y);
    }

    private static Rect2 ComputeVisualBaseRect(MemberSnapshot m, Vector2 parentSize)
    {
        var memberRect = ComputeMemberBaseRect(m, parentSize);
        var localBounds = new Rect2(Vector2.Zero, memberRect.Size);

        // Expand bounds for visible child labels anchored outside parent edges (e.g. button captions)
        // without scaling or moving those children separately.
        if (GodotObject.IsInstanceValid(m.Node) && m.Node is not MinimapDock && m.Node is not HudSlotContainer)
        {
            foreach (var child in m.Node.GetChildren())
            {
                if (child is Control childControl && childControl.Visible)
                {
                    var childRect = new Rect2(childControl.Position, childControl.Size);
                    localBounds = localBounds.Merge(childRect);
                }
            }
        }

        return new Rect2(memberRect.Position + localBounds.Position, localBounds.Size);
    }
}
