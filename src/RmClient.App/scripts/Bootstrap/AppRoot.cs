using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Settings;
using RmClient.App.Theme;
using RmClient.App.Ui.Components;
using RmClient.App.Ui.CustomProtocol;
using RmClient.App.Ui.Hud;
using RmClient.App.Ui.Panels;
using RmClient.App.Video;
using RmClient.Core.Commands;
using RmClient.Core.Events;
using RmClient.Core.Events.Commands;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Settings;
using RmClient.Core.State;
using RmClient.Transport.Abstractions;
using RmClient.Transport.Demo;
using RmClient.Transport.Mqtt;
using RmClient.Transport.Peripherals;
using RmClient.Transport.Protocol.Custom;
using RmClient.Transport.Protocol.Rm2027;

namespace RmClient.App.Bootstrap;

/// <summary>
/// Composition root mounted on scenes/main.tscn.
/// Wires EventBus, TerminalStore, TerminalCommands, DemoTelemetrySource, VideoLink,
/// PeripheralHub, BattleHud, and PanelHost, and owns global keyboard routing.
/// </summary>
public partial class AppRoot : Control
{
    public IEventBus Bus { get; private set; } = null!;
    public TerminalStore Store { get; private set; } = null!;
    public TerminalCommands Commands { get; private set; } = null!;
    public UserSettingsService Settings { get; private set; } = null!;
    public ITelemetrySource Telemetry { get; private set; } = null!;
    public VideoLink VideoStream { get; private set; } = null!;
    public PeripheralHub Peripherals { get; private set; } = null!;
    public CustomProtocolRenderer CustomProtocolRenderer { get; private set; } = null!;
    public InputUplinkBridge InputBridge => _inputBridge;

    private BattleHud _hud = null!;
    private PanelHost _panels = null!;
    private HudLayoutEditOverlay _layoutEditOverlay = null!;
    private VideoSurface _videoSurface = null!;
    private CustomUiLayer _customUiLayer = null!;
    private Label _toast = null!;
    private Timer _toastTimer = null!;
    private CustomByteBlockDemuxer _customDemuxer = null!;
    private InputUplinkBridge _inputBridge = null!;
    private CustomProtocolRenderer _customProtocolRenderer = null!;

    private readonly List<IDisposable> _subscriptions = new();
    private readonly List<string> _heldPanels = new();
    private string _persistentPanel = string.Empty;
    private bool _paused;

    private GodotMainThreadDispatcher _dispatcher = null!;
    private MqttConnectionConfig? _mqttConfig;

    private VideoStreamConfig? _videoConfig;
    private bool _videoRestartPending;
    private string _videoText = "图传 · 未启用";
    private bool _videoLive;
    private string _videoError = string.Empty;

    public override void _Ready()
    {
        _hud = GetNode<BattleHud>("%BattleHud");
        _panels = GetNode<PanelHost>("%PanelHost");
        _videoSurface = GetNode<VideoSurface>("%VideoSurface");
        _customUiLayer = GetNode<CustomUiLayer>("%CustomUiLayer");
        _toast = GetNode<Label>("%Toast");

        Bus = new EventBus((eventType, ex) =>
            GD.PushError($"[EventBus] Handler for {eventType.Name} failed: {ex}"));
        _dispatcher = new GodotMainThreadDispatcher();
        Store = new TerminalStore(Bus, DemoScenario.CreateInitialState);
        Commands = new TerminalCommands(Store);
        Settings = new UserSettingsService(Bus, new GodotSettingsRepository());
        Settings.Load();
        _customDemuxer = new CustomByteBlockDemuxer(Store);
        _customDemuxer.PrivateProtocolEnabled = Settings.Current.CustomStreamEnabled;
        _inputBridge = new InputUplinkBridge(Commands, Settings);
        Telemetry = new DemoTelemetrySource(Store);

        _customProtocolRenderer = new CustomProtocolRenderer { Name = "CustomProtocolRenderer" };
        CustomProtocolRenderer = _customProtocolRenderer;
        _customUiLayer.AddChild(_customProtocolRenderer);
        _customUiLayer.MoveChild(_customProtocolRenderer, 0);
        _customProtocolRenderer.Bind(Bus);

        _toastTimer = new Timer
        {
            OneShot = true,
            IgnoreTimeScale = true,
            WaitTime = 3.8,
        };
        _toastTimer.Timeout += FadeFeedback;
        AddChild(_toastTimer);

        _hud.OverlayProfileChanged += OnOverlayProfileChanged;
        _hud.Bind(Store, Settings);
        _customUiLayer.SyncOverlayWidgets(_hud.CurrentOverlayWidgetIds, Store);
        UiMotion.AttachButtons(_hud);

        _panels.Show();
        _panels.Bind(Store, Commands, Settings);
        _panels.BindLayout(_hud.LayoutController);
        _panels.ClearRequested += OnClearCustomUi;
        _panels.LayoutEditRequested += OnLayoutEditRequested;
        _panels.PanelChanged += OnPanelChanged;
        _hud.PanelRequested += TogglePanel;

        _layoutEditOverlay = new HudLayoutEditOverlay { Name = "HudLayoutEditOverlay" };
        AddChild(_layoutEditOverlay);
        MoveChild(_layoutEditOverlay, _panels.GetIndex() + 1);
        _hud.AttachLayoutEditOverlay(_layoutEditOverlay);
        _layoutEditOverlay.Initialize(_hud.LayoutController, Settings);
        _layoutEditOverlay.PanelWakeRequested += OnEditOverlayPanelWakeRequested;
        _layoutEditOverlay.EditClosed += OnEditOverlayClosed;
        UiMotion.AttachButtons(_layoutEditOverlay.Toolbar);

        _subscriptions.Add(Bus.Subscribe<CommandFeedbackEvent>(e => ShowFeedback(e.Message)));
        _subscriptions.Add(Bus.Subscribe<SettingsChangedEvent>(_ => ApplySettings()));
        _subscriptions.Add(Bus.Subscribe<DemoStateResetEvent>(_ => ProjectVideo()));

        SetupVideo();
        SetupPeripherals();
        ApplySettings();

        if (HasCmdlineArg("--self-test"))
        {
            Callable.From(() => AppSelfTest.RunAndQuit(this)).CallDeferred();
            return;
        }

        if (AppLiveVerify.TryParseArgs(out var liveVerifyTimeout))
        {
            AddChild(new AppLiveVerify(this, liveVerifyTimeout, IsVideoAllowed()));
        }

        if (!HasCmdlineArg("--static-demo") && !Telemetry.IsRunning)
        {
            Telemetry.Start();
        }

        if (DisplayServer.GetName() != "headless")
        {
            DisplayServer.WindowSetTitle("RoboMaster · 自定义选手端");
            Callable.From(() => DisplayServer.WindowSetTitle("RoboMaster · 自定义选手端")).CallDeferred();
        }
    }

    public override void _Process(double delta)
    {
        Telemetry?.Tick(delta);
        _inputBridge?.Tick(delta, IsCombatInputAllowed());
    }

    public override void _ExitTree()
    {
        _dispatcher?.BeginShutdown();

        if (VideoStream is not null && IsInstanceValid(VideoStream))
        {
            VideoStream.StatusChanged -= OnVideoStatus;
            VideoStream.Stop();
        }
        if (_hud is not null && IsInstanceValid(_hud))
        {
            _hud.PanelRequested -= TogglePanel;
            _hud.OverlayProfileChanged -= OnOverlayProfileChanged;
        }
        if (_panels is not null && IsInstanceValid(_panels))
        {
            _panels.ClearRequested -= OnClearCustomUi;
            _panels.LayoutEditRequested -= OnLayoutEditRequested;
            _panels.PanelChanged -= OnPanelChanged;
        }
        if (_layoutEditOverlay is not null && IsInstanceValid(_layoutEditOverlay))
        {
            _layoutEditOverlay.PanelWakeRequested -= OnEditOverlayPanelWakeRequested;
            _layoutEditOverlay.EditClosed -= OnEditOverlayClosed;
        }
        if (_toastTimer is not null && IsInstanceValid(_toastTimer))
        {
            _toastTimer.Timeout -= FadeFeedback;
        }
        if (_toast is not null && IsInstanceValid(_toast))
        {
            UiMotion.Cancel(_toast, "toast_exit");
        }

        Telemetry?.Stop();
        (Telemetry as IDisposable)?.Dispose();
        _customDemuxer?.Dispose();
        _inputBridge?.Dispose();
        if (_customProtocolRenderer is not null && IsInstanceValid(_customProtocolRenderer))
        {
            _customProtocolRenderer.Unbind();
        }
        Peripherals?.Dispose();
        foreach (var sub in _subscriptions)
        {
            sub.Dispose();
        }
        _subscriptions.Clear();
    }

    public override void _Input(InputEvent @event)
    {
        _inputBridge?.OnInputEvent(@event, IsCombatInputAllowed());

        if (@event is not InputEventKey keyEvent || keyEvent.Echo)
        {
            return;
        }

        var key = keyEvent.PhysicalKeycode != Key.None ? keyEvent.PhysicalKeycode : keyEvent.Keycode;
        if (_hud.IsLayoutEditMode)
        {
            if (!keyEvent.Pressed)
            {
                if (key is Key.Tab or Key.Quoteleft or Key.F12 or Key.P or Key.M or Key.O or Key.I or Key.H or Key.F or Key.K or Key.F8)
                {
                    GetViewport().SetInputAsHandled();
                }
                return;
            }
            if (key == Key.Escape)
            {
                if (_layoutEditOverlay.ActivePanelId is not null)
                {
                    OnEditOverlayPanelWakeRequested(null);
                }
                else
                {
                    _hud.SetLayoutEditMode(false);
                    OnEditOverlayClosed();
                    Settings?.Save();
                }
                GetViewport().SetInputAsHandled();
                return;
            }
            if (_layoutEditOverlay.HandleNudgeKey(key, keyEvent.ShiftPressed))
            {
                GetViewport().SetInputAsHandled();
                return;
            }
            var editPanelId = key switch
            {
                Key.Tab => PanelHost.Scoreboard,
                Key.Quoteleft => PanelHost.Modules,
                Key.F12 => PanelHost.Help,
                Key.P => PanelHost.Settings,
                Key.M => PanelHost.Map,
                Key.O => PanelHost.Supply17,
                Key.I => PanelHost.Supply42,
                Key.H => PanelHost.Exchange,
                Key.F => PanelHost.Rune,
                Key.K => PanelHost.Deployment,
                Key.F8 => PanelHost.Settlement,
                _ => string.Empty,
            };
            if (!string.IsNullOrEmpty(editPanelId))
            {
                var nextId = _layoutEditOverlay.ActivePanelId == editPanelId ? null : editPanelId;
                OnEditOverlayPanelWakeRequested(nextId);
                GetViewport().SetInputAsHandled();
                return;
            }
            return;
        }

        var focusOwner = GetViewport()?.GuiGetFocusOwner();
        if (focusOwner is LineEdit or TextEdit)
        {
            if (key == Key.Escape && keyEvent.Pressed)
            {
                if (_panels.TryDismissActiveConfirmation())
                {
                    GetViewport().SetInputAsHandled();
                    return;
                }
                (focusOwner as Control)?.ReleaseFocus();
                _persistentPanel = string.Empty;
                _heldPanels.Clear();
                _panels.CloseAll();
                GetViewport().SetInputAsHandled();
            }
            return;
        }
        var heldId = key switch
        {
            Key.Tab => PanelHost.Scoreboard,
            Key.Quoteleft => PanelHost.Modules,
            Key.F12 => PanelHost.Help,
            _ => string.Empty,
        };

        if (!string.IsNullOrEmpty(heldId))
        {
            SetHeldPanel(heldId, keyEvent.Pressed);
            GetViewport().SetInputAsHandled();
            return;
        }

        if (!keyEvent.Pressed)
        {
            return;
        }

        var requested = string.Empty;
        var handled = false;
        switch (key)
        {
            case Key.P:
                requested = PanelHost.Settings;
                break;
            case Key.M:
                requested = PanelHost.Map;
                break;
            case Key.O:
                requested = PanelHost.Supply17;
                break;
            case Key.I:
                if (_panels.CurrentPanel == PanelHost.Map)
                {
                    return;
                }
                requested = PanelHost.Supply42;
                break;
            case Key.H:
                requested = PanelHost.Exchange;
                break;
            case Key.F:
                requested = PanelHost.Rune;
                break;
            case Key.K:
                requested = PanelHost.Deployment;
                break;
            case Key.Escape:
                if (_panels.TryDismissActiveConfirmation())
                {
                    handled = true;
                    break;
                }
                _persistentPanel = string.Empty;
                _heldPanels.Clear();
                _panels.CloseAll();
                handled = true;
                break;
            case Key.F5:
                if (Commands.IsLiveTransport)
                {
                    Commands.ResetDemo();
                    handled = true;
                    break;
                }
                Telemetry.Stop();
                Commands.ResetDemo();
                if (!HasCmdlineArg("--static-demo"))
                {
                    Telemetry.Start();
                }
                handled = true;
                break;
            case Key.F6:
                if (Commands.IsLiveTransport)
                {
                    ShowFeedback("MQTT 实时模式下比赛时间由裁判系统同步");
                    handled = true;
                    break;
                }
                _paused = !_paused;
                Telemetry.SetPaused(_paused);
                ShowFeedback(_paused ? "计时已暂停" : "计时已继续");
                handled = true;
                break;
            case Key.F8:
                requested = PanelHost.Settlement;
                break;
            case Key.F11:
                if (Settings is not null)
                {
                    Settings.Current.Fullscreen = !Settings.Current.Fullscreen;
                    Settings.NotifyChanged();
                    Settings.Save();
                }
                handled = true;
                break;
        }

        if (!string.IsNullOrEmpty(requested))
        {
            TogglePanel(requested);
            handled = true;
        }

        if (handled)
        {
            GetViewport().SetInputAsHandled();
        }
    }

    private void SetHeldPanel(string id, bool pressed)
    {
        if (pressed)
        {
            if (_heldPanels.Count == 0)
            {
                _persistentPanel = _panels.CurrentPanel;
            }
            if (!_heldPanels.Contains(id))
            {
                _heldPanels.Add(id);
            }
            _panels.ShowPanel(id);
        }
        else
        {
            _heldPanels.Remove(id);
            if (_heldPanels.Count > 0)
            {
                _panels.ShowPanel(_heldPanels[^1]);
            }
            else if (!string.IsNullOrEmpty(_persistentPanel))
            {
                _panels.ShowPanel(_persistentPanel);
            }
            else
            {
                _panels.CloseAll();
            }
        }
    }

    private void TogglePanel(string id)
    {
        _heldPanels.Clear();
        _persistentPanel = _panels.CurrentPanel == id ? string.Empty : id;
        _panels.TogglePanel(id);
    }

    private void OnPanelChanged(string currentPanel)
    {
        if (string.IsNullOrEmpty(currentPanel))
        {
            _persistentPanel = string.Empty;
            _heldPanels.Clear();
        }
    }

    private void OnClearCustomUi()
    {
        if (_customUiLayer is not null && IsInstanceValid(_customUiLayer))
        {
            _customUiLayer.ClearWidgets();
        }
        if (_customProtocolRenderer is not null && IsInstanceValid(_customProtocolRenderer))
        {
            _customProtocolRenderer.ClearAll();
        }
    }

    private void OnOverlayProfileChanged(IReadOnlyList<string> overlayWidgetIds)
    {
        if (_customUiLayer is not null && IsInstanceValid(_customUiLayer) && Store is not null)
        {
            _customUiLayer.SyncOverlayWidgets(overlayWidgetIds, Store);
        }
    }

    public bool IsCombatInputAllowed()
    {
        if (_hud is null || _panels is null || Commands is null)
        {
            return false;
        }
        if (_hud.IsLayoutEditMode || !string.IsNullOrEmpty(_panels.CurrentPanel) || !Commands.IsLiveTransport)
        {
            return false;
        }
        var focusOwner = GetViewport()?.GuiGetFocusOwner();
        if (focusOwner is LineEdit or TextEdit)
        {
            return false;
        }
        return DisplayServer.GetName() == "headless" || GetWindow().HasFocus();
    }

    private void OnLayoutEditRequested()
    {
        _persistentPanel = string.Empty;
        _heldPanels.Clear();
        _panels.CloseAll();
        _panels.SetPreviewMode(true);
        _hud.SetLayoutEditMode(true);
    }

    private void OnEditOverlayPanelWakeRequested(string? panelId)
    {
        _persistentPanel = string.Empty;
        _heldPanels.Clear();
        if (string.IsNullOrEmpty(panelId))
        {
            _panels.CloseAll();
            _layoutEditOverlay.SetEditingPanel(null);
            return;
        }
        _panels.SetPreviewMode(true);
        _panels.ShowPanel(panelId);
        _layoutEditOverlay.SetEditingPanel(panelId);
    }

    private void OnEditOverlayClosed()
    {
        _panels.SetPreviewMode(false);
        _panels.CloseAll();
    }

    private void ApplySettings()
    {
        var cfg = Settings.Current;
        if (_customDemuxer is not null)
        {
            _customDemuxer.PrivateProtocolEnabled = cfg.CustomStreamEnabled;
        }
        _customUiLayer.Visible = cfg.ShowCustomUi;
        _videoSurface.SetReversed(cfg.ReverseVideo);
        _panels.ApplyLayouts();
        Engine.MaxFps = cfg.FpsLimit;
        if (DisplayServer.GetName() != "headless")
        {
            var currentMode = DisplayServer.WindowGetMode();
            if (cfg.Fullscreen && currentMode != DisplayServer.WindowMode.Fullscreen)
            {
                DisplayServer.WindowSetMode(DisplayServer.WindowMode.Fullscreen);
            }
            else if (!cfg.Fullscreen &&
                (currentMode == DisplayServer.WindowMode.Fullscreen || currentMode == DisplayServer.WindowMode.ExclusiveFullscreen))
            {
                DisplayServer.WindowSetMode(DisplayServer.WindowMode.Windowed);
            }
        }
        if (AudioServer.BusCount > 0)
        {
            AudioServer.SetBusVolumeDb(0, Mathf.LinearToDb(MathF.Max(cfg.Volume / 100f, 0.0001f)));
        }
        var effectsBus = AudioServer.GetBusIndex("SFX");
        if (effectsBus >= 0)
        {
            AudioServer.SetBusVolumeDb(effectsBus, Mathf.LinearToDb(MathF.Max(cfg.EffectVolume / 100f, 0.0001f)));
        }
        SyncTelemetry();
        SyncVideo();
    }

    private MqttConnectionConfig GetWantedMqttConfig()
    {
        var cfg = Settings.Current.ToMqttConfig();
        var enabled = cfg.Enabled;
        var host = cfg.Host;
        var port = cfg.Port;
        var clientId = cfg.ClientId;
        var radarFormat = cfg.RadarWireFormat;

        foreach (var arg in OS.GetCmdlineUserArgs())
        {
            if (arg == "--mqtt")
            {
                enabled = true;
            }
            else if (arg == "--demo" || arg == "--static-demo")
            {
                enabled = false;
            }
            else if (arg.StartsWith("--mqtt-host=", StringComparison.Ordinal))
            {
                var candidate = arg["--mqtt-host=".Length..].Trim();
                if (UserSettingsData.IsValidHost(candidate))
                {
                    host = candidate;
                }
            }
            else if (arg.StartsWith("--mqtt-port=", StringComparison.Ordinal)
                     && int.TryParse(arg["--mqtt-port=".Length..], out var parsedPort)
                     && parsedPort is >= 1 and <= 65535)
            {
                port = parsedPort;
            }
            else if (arg.StartsWith("--mqtt-client-id=", StringComparison.Ordinal))
            {
                var cid = arg["--mqtt-client-id=".Length..].Trim();
                if (cid.Length > 0 && cid.Length <= 64)
                {
                    clientId = cid;
                }
            }
            else if (arg.StartsWith("--mqtt-radar-format=", StringComparison.Ordinal))
            {
                var fmt = arg["--mqtt-radar-format=".Length..].Trim();
                if (fmt == "nested" || fmt == "flat")
                {
                    radarFormat = fmt;
                }
            }
        }

        if (HasCmdlineArg("--static-demo") || HasCmdlineArg("--self-test"))
        {
            enabled = false;
        }

        return new MqttConnectionConfig(enabled, host, port, clientId, radarFormat);
    }

    private void SyncTelemetry()
    {
        var wanted = GetWantedMqttConfig();
        if (_mqttConfig == wanted)
        {
            return;
        }
        _mqttConfig = wanted;

        Telemetry?.Stop();
        (Telemetry as IDisposable)?.Dispose();

        if (wanted.Enabled)
        {
            var initialSide = TeamSide.Red;
            var initialId = 3;
            if (Rm2027Ids.TryParseClientId(wanted.ClientId, out var parsedSide, out var parsedId))
            {
                initialSide = parsedSide;
                initialId = parsedId;
            }

            Store.LoadSnapshot(LiveScenario.CreateInitialState(initialSide, initialId));
            ProjectVideo();

            var mqttSource = new Rm2027MqttTelemetrySource(
                Store,
                _dispatcher,
                MqttTransportOptions.FromSettings(wanted));
            Telemetry = mqttSource;
            Commands.SetTransport(mqttSource);
            mqttSource.Start();
            return;
        }

        if (Commands.IsLiveTransport || Telemetry is not DemoTelemetrySource)
        {
            Commands.SetTransport(null);
            Store.LoadSnapshot(DemoScenario.CreateInitialState());
            ProjectVideo();
            Telemetry = new DemoTelemetrySource(Store);
            if (!HasCmdlineArg("--static-demo"))
            {
                Telemetry.Start();
            }
        }
    }

    private void SetupPeripherals()
    {
        Peripherals = new PeripheralHub(Bus, _dispatcher);
        _subscriptions.Add(Bus.Subscribe<PeripheralConnectionChangedEvent>(e =>
            Store.AppendSystemEvent($"外设 {e.PeripheralId} {(e.Connected ? "已连接" : "已断开")}")));
        _subscriptions.Add(Bus.Subscribe<PeripheralFaultEvent>(e =>
            Store.AppendSystemEvent($"外设 {e.PeripheralId}：{e.Message}")));
        _subscriptions.Add(Bus.Subscribe<PeripheralInputReceivedEvent>(OnPeripheralInput));
        // Extension point: register concrete IPeripheralSource adapters here.
        Peripherals.StartAll();
    }

    /// <summary>
    /// Extension point: map normalized peripheral inputs to TerminalCommands.
    /// Unmapped channels are ignored on purpose; never forward raw device data to UI.
    /// </summary>
    private void OnPeripheralInput(PeripheralInputReceivedEvent e)
    {
        _inputBridge?.EnqueuePeripheralInput(e);
    }

    private void SetupVideo()
    {
        VideoStream = new VideoLink();
        AddChild(VideoStream);
        VideoStream.StatusChanged += OnVideoStatus;

        if (VideoLink.IsAvailable() && DisplayServer.GetName() != "headless")
        {
            var nativeSurface = VideoStream.CreateSurface();
            if (nativeSurface is not null)
            {
                _videoSurface.AttachNativeSurface(nativeSurface);
            }
        }
        else if (!VideoLink.IsAvailable())
        {
            SetVideoText("图传 · 视频组件未加载", false);
        }
    }

    private bool IsVideoAllowed()
    {
        return Settings.Current.VideoEnabled
               && VideoLink.IsAvailable()
               && !HasCmdlineArg("--no-video")
               && DisplayServer.GetName() != "headless";
    }

    private VideoStreamConfig GetWantedVideoConfig()
    {
        var cfg = Settings.Current.ToVideoConfig();
        var port = cfg.Port;
        var bind = cfg.BindAddress;
        var source = cfg.SourceAddress;
        var decoder = cfg.Decoder;
        var transfer = cfg.Transfer;
        foreach (var arg in OS.GetCmdlineUserArgs())
        {
            if (arg.StartsWith("--video-port=", StringComparison.Ordinal)
                && int.TryParse(arg["--video-port=".Length..], out var parsedPort))
            {
                port = parsedPort;
            }
            else if (arg.StartsWith("--video-bind=", StringComparison.Ordinal))
            {
                bind = arg["--video-bind=".Length..];
            }
            else if (arg.StartsWith("--video-source=", StringComparison.Ordinal))
            {
                source = arg["--video-source=".Length..];
            }
            else if (arg.StartsWith("--video-decoder=", StringComparison.Ordinal))
            {
                var candidate = arg["--video-decoder=".Length..].Trim();
                if (Array.IndexOf(UserSettingsData.ValidVideoDecoders, candidate) >= 0)
                {
                    decoder = candidate;
                }
            }
            else if (arg.StartsWith("--video-transfer=", StringComparison.Ordinal))
            {
                var candidate = arg["--video-transfer=".Length..].Trim();
                if (Array.IndexOf(UserSettingsData.ValidVideoTransfers, candidate) >= 0)
                {
                    transfer = candidate;
                }
            }
        }
        return cfg with { Port = port, BindAddress = bind, SourceAddress = source, Decoder = decoder, Transfer = transfer };
    }

    private void SyncVideo()
    {
        if (VideoStream is null)
        {
            return;
        }
        if (!IsVideoAllowed())
        {
            _videoRestartPending = false;
            if (VideoStream.IsRunning)
            {
                VideoStream.Stop();
            }
            else if (!VideoStream.IsStopping && VideoLink.IsAvailable())
            {
                SetVideoText("图传 · 未启用", false);
            }
            return;
        }

        var wanted = GetWantedVideoConfig();
        if (VideoStream.IsRunning)
        {
            if (wanted == _videoConfig)
            {
                return;
            }
            _videoRestartPending = true;
            VideoStream.Stop();
            return;
        }
        if (VideoStream.IsStopping)
        {
            _videoRestartPending = true;
            return;
        }

        _videoRestartPending = false;
        _videoConfig = wanted;
        if (!VideoStream.Start(wanted))
        {
            ShowFeedback($"图传启动失败：{VideoStream.CurrentStatus.Error}");
        }
    }

    private void OnVideoStatus(VideoLinkStatus status)
    {
        var text = status.Live
            ? $"图传 · {status.Width}×{status.Height} · {status.Fps:F0} fps · {(string.IsNullOrEmpty(status.Mode) ? status.Decoder : $"{status.Decoder}/{status.Mode}")}"
            : $"图传 · {status.Label}";

        if (status.Live != _videoLive)
        {
            var started = $"开始显示 {status.Width}×{status.Height} · {status.Decoder} 解码";
            Store.AppendSystemEvent($"图传：{(status.Live ? started : "信号中断，等待恢复")}");
        }
        if (!string.IsNullOrEmpty(status.Error) && status.Error != _videoError)
        {
            var trimmed = status.Error.Length > 80 ? status.Error[..80] : status.Error;
            Store.AppendSystemEvent($"图传错误：{trimmed}");
        }

        _videoError = status.Error;
        _videoSurface.SetLive(status.Live);
        SetVideoText(text, status.Live, status.Error);

        if (_videoRestartPending && !VideoStream.IsRunning && !VideoStream.IsStopping)
        {
            SyncVideo();
        }
    }

    private void SetVideoText(string text, bool live, string error = "")
    {
        _videoText = text;
        _videoLive = live;
        Store.SetVideoStatus(text, live, error);
    }

    private void ProjectVideo()
    {
        Store.SetVideoStatus(_videoText, _videoLive, _videoError);
    }

    private void ShowFeedback(string message)
    {
        UiMotion.Cancel(_toast, "toast_exit");
        _toast.Text = message;
        UiMotion.Present(_toast);
        _toastTimer.Start();
    }

    private void FadeFeedback()
    {
        var tween = UiMotion.Animate(_toast, new NodePath("modulate:a"), Variant.From(0f), 0.15f, "toast_exit");
        if (tween is not null)
        {
            tween.Finished += FinishFeedback;
        }
        else
        {
            FinishFeedback();
        }
    }

    private void FinishFeedback()
    {
        _toast.Text = string.Empty;
        UiMotion.Dismiss(_toast);
    }

    private static bool HasCmdlineArg(string flag)
    {
        foreach (var arg in OS.GetCmdlineUserArgs())
        {
            if (arg == flag)
            {
                return true;
            }
        }
        return false;
    }
}
