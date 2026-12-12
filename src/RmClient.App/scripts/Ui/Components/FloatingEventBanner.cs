using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Tactical;
using RmClient.Core.State;

namespace RmClient.App.Ui.Components;

/// <summary>
/// Top-center floating event toast stack matching official match event banners (up to 3 simultaneous items).
/// </summary>
public partial class FloatingEventBanner : Control
{
    private const int MaxVisibleItems = 3;
    private const double ItemDurationSeconds = 3.5;

    private sealed class BannerItem
    {
        public Panel Container { get; init; } = null!;
        public double RemainingSeconds { get; set; }
    }

    private readonly List<BannerItem> _items = new();
    private IDisposable? _sub;
    private IDisposable? _resetSub;

    public int VisibleCount => _items.Count;

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        Resized += Relayout;
        SetProcess(false);
    }

    public override void _ExitTree()
    {
        Resized -= Relayout;
        _sub?.Dispose();
        _sub = null;
        _resetSub?.Dispose();
        _resetSub = null;
    }

    public void Bind(TerminalStore store)
    {
        _sub?.Dispose();
        _resetSub?.Dispose();
        _sub = store.Bus.Subscribe<FloatingEventReceivedEvent>(e => PushEntry(e.Entry));
        _resetSub = store.Bus.Subscribe<DemoStateResetEvent>(_ => ClearAll());
    }

    public void ClearAll()
    {
        foreach (var item in _items)
        {
            if (IsInstanceValid(item.Container))
            {
                item.Container.QueueFree();
            }
        }
        _items.Clear();
        SetProcess(false);
    }

    public void PushEntry(FloatingEventEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Text))
        {
            return;
        }
        var (bg, border, fg) = entry.Tone switch
        {
            FloatingEventTone.Red => (new Color(0.28f, 0.08f, 0.08f, 0.88f), UiKit.Red, UiKit.Text),
            FloatingEventTone.Blue => (new Color(0.08f, 0.16f, 0.28f, 0.88f), UiKit.Blue, UiKit.Text),
            FloatingEventTone.Positive => (new Color(0.07f, 0.22f, 0.14f, 0.88f), UiKit.Green, UiKit.Green),
            FloatingEventTone.Negative => (new Color(0.26f, 0.09f, 0.08f, 0.88f), UiKit.Red, UiKit.Red.Lightened(0.2f)),
            _ => (new Color(0.05f, 0.08f, 0.11f, 0.88f), UiKit.Green, UiKit.Text),
        };

        var panel = new Panel();
        AddChild(panel);
        UiKit.SetRect(panel, 0f, 0f, 520f, 32f);
        panel.AddThemeStyleboxOverride("panel", UiKit.CreateStyle(bg, border));
        panel.MouseFilter = MouseFilterEnum.Ignore;
        var label = UiKit.CreateLabel(panel, entry.Text, new Rect2(12f, 2f, 496f, 28f), 16, fg, HorizontalAlignment.Center);
        label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;

        _items.Add(new BannerItem { Container = panel, RemainingSeconds = ItemDurationSeconds });
        SetProcess(true);
        while (_items.Count > MaxVisibleItems)
        {
            var oldest = _items[0];
            _items.RemoveAt(0);
            oldest.Container.QueueFree();
        }
        Relayout();
    }

    public override void _Process(double delta)
    {
        if (_items.Count == 0)
        {
            SetProcess(false);
            return;
        }
        var removed = false;
        for (var i = _items.Count - 1; i >= 0; i--)
        {
            _items[i].RemainingSeconds -= delta;
            if (_items[i].RemainingSeconds <= 0.4 && _items[i].RemainingSeconds > 0.0)
            {
                _items[i].Container.Modulate = new Color(1f, 1f, 1f, (float)(_items[i].RemainingSeconds / 0.4));
            }
            if (_items[i].RemainingSeconds <= 0.0)
            {
                _items[i].Container.QueueFree();
                _items.RemoveAt(i);
                removed = true;
            }
        }
        if (removed)
        {
            Relayout();
        }
        if (_items.Count == 0)
        {
            SetProcess(false);
        }
    }

    private void Relayout()
    {
        for (var i = 0; i < _items.Count; i++)
        {
            _items[i].Container.Position = new Vector2((Size.X - 520f) * 0.5f, i * 36f);
        }
    }
}
