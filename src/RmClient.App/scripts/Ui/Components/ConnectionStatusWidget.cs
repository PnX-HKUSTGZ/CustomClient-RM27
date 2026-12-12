using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Runtime;
using RmClient.Core.State;

namespace RmClient.App.Ui.Components;

/// <summary>
/// Official-style top-right connection and link status strip (server/MQTT, video, robot, peripherals, relay).
/// </summary>
public partial class ConnectionStatusWidget : Control
{
    private TerminalStore? _store;
    private readonly List<IDisposable> _subscriptions = new();

    private readonly record struct IndicatorSlot(string Key, string Label, Label Dot, Label Caption);
    private readonly List<IndicatorSlot> _slots = new();
    private Label _relayBadge = null!;
    private Core.Settings.ClientRole _role = Core.Settings.ClientRole.Standalone;
    private int _connectedReplicas;
    private RelayRuntimeState _relayState = RelayRuntimeState.Stopped;
    private string _relayError = string.Empty;
    private string _relaySummary = "单机";
    private bool _built;

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Pass;
        BuildUi();
    }

    public override void _ExitTree()
    {
        ClearSubscriptions();
    }

    public void Bind(TerminalStore store)
    {
        ClearSubscriptions();
        _store = store;
        BuildUi();

        var bus = store.Bus;
        _subscriptions.Add(bus.Subscribe<ConnectionStatusChangedEvent>(_ => Refresh()));
        _subscriptions.Add(bus.Subscribe<TelemetryTopicStalenessChangedEvent>(_ => Refresh()));
        _subscriptions.Add(bus.Subscribe<VideoStatusUpdatedEvent>(_ => Refresh()));
        _subscriptions.Add(bus.Subscribe<ModuleStatusUpdatedEvent>(_ => Refresh()));
        _subscriptions.Add(bus.Subscribe<DemoStateResetEvent>(_ => Refresh()));
        _subscriptions.Add(bus.Subscribe<MultiClientTopologyChangedEvent>(OnTopologyChanged));
        Refresh();
    }

    private void ClearSubscriptions()
    {
        foreach (var sub in _subscriptions)
        {
            sub.Dispose();
        }
        _subscriptions.Clear();
    }

    private void BuildUi()
    {
        if (_built)
        {
            return;
        }
        _built = true;

        var plate = new HudPlate
        {
            Name = "Plate",
            FillColor = new Color(0.031f, 0.047f, 0.071f, 0.78f),
            EdgeColor = new Color(0.490f, 0.714f, 0.761f, 0.45f),
            Cut = 8f,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(plate);
        plate.SetAnchorsPreset(LayoutPreset.FullRect);

        var items = new (string Key, string Label, float X, float W)[]
        {
            ("mqtt", "服务", 10f, 54f),
            ("video", "图传", 66f, 54f),
            ("robot", "本体", 122f, 54f),
            ("ctrl", "键鼠", 178f, 54f),
        };

        foreach (var (key, label, x, w) in items)
        {
            var dot = UiKit.CreateLabel(this, "●", new Rect2(x, 6f, 16f, 24f), 12, UiKit.Dim, HorizontalAlignment.Center);
            var cap = UiKit.CreateLabel(this, label, new Rect2(x + 15f, 6f, w - 15f, 24f), 13, UiKit.Text);
            _slots.Add(new IndicatorSlot(key, label, dot, cap));
        }

        _relayBadge = UiKit.CreateLabel(this, "单机", new Rect2(236f, 6f, 96f, 24f), 12, UiKit.Muted, HorizontalAlignment.Right);
    }

    private void OnTopologyChanged(MultiClientTopologyChangedEvent e)
    {
        _role = e.Role;
        _connectedReplicas = e.ConnectedReplicas;
        _relayState = e.RelayState;
        _relayError = e.RelayError;
        _relaySummary = e.Role switch
        {
            Core.Settings.ClientRole.Primary => e.RelayState == RelayRuntimeState.Failed
                ? "中继失败"
                : $"主机 +{e.ConnectedReplicas}",
            Core.Settings.ClientRole.Secondary => "副屏模式",
            _ => "单机",
        };
        Refresh();
    }

    public void Refresh()
    {
        if (_store is null || !_built)
        {
            return;
        }

        var state = _store.State;
        var staleCount = state.CountStaleTopics();

        var mqttColor = !state.IsLiveMode
            ? UiKit.Muted
            : staleCount > 0
                ? UiKit.Gold
                : (state.IsConnected ? UiKit.Green : UiKit.Red);
        var videoOnline = (state.Modules.TryGetValue("video_transmission", out var vtOn) && vtOn)
                          || (state.Modules.TryGetValue("video", out var vOn) && vOn);
        var relayConnected = _role switch
        {
            Core.Settings.ClientRole.Primary => _connectedReplicas > 0,
            Core.Settings.ClientRole.Secondary => state.IsConnected,
            _ => false,
        };
        var robotOnline = (state.Modules.TryGetValue("referee", out var rOn) && rOn)
                          || (state.Modules.TryGetValue("main_controller", out var mOn) && mOn);
        var ctrlOnline = (state.Modules.TryGetValue("remote_controller", out var rcOn) && rcOn)
                         || (state.Modules.TryGetValue("custom_terminal", out var ctOn) && ctOn)
                         || state.IsConnected;

        foreach (var slot in _slots)
        {
            var color = slot.Key switch
            {
                "mqtt" => mqttColor,
                "video" => videoOnline ? UiKit.Green : UiKit.Dim,
                "robot" => robotOnline ? UiKit.Green : UiKit.Red,
                "ctrl" => ctrlOnline ? UiKit.Cyan : UiKit.Dim,
                _ => UiKit.Dim,
            };
            slot.Dot.AddThemeColorOverride("font_color", color);
        }

        var relayFailed = _role == Core.Settings.ClientRole.Primary && _relayState == RelayRuntimeState.Failed;
        _relayBadge.Text = _relaySummary;
        _relayBadge.AddThemeColorOverride("font_color", relayFailed ? UiKit.Red : (relayConnected ? UiKit.Cyan : UiKit.Muted));
        var relayTooltip = relayFailed && !string.IsNullOrWhiteSpace(_relayError)
            ? $"{_relaySummary}（{_relayError}）"
            : _relaySummary;
        TooltipText = $"连接状态：{state.ConnectionLabel}\n图传：{state.VideoLabel}\n多端：{relayTooltip}";
    }
}
