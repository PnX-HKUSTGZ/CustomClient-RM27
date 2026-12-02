using System;
using System.Collections.Generic;
using System.Net;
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
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Events.Tactical;
using RmClient.Core.Settings;
using RmClient.Core.State;
using RmClient.Transport.Abstractions;
using RmClient.Transport.Demo;
using RmClient.Transport.Mqtt;
using RmClient.Transport.MultiClient;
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
    public ClientSessionIdentity? SessionIdentity => _sessionIdentity;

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
    private MultiClientConfig? _multiClientConfig;
    private ClientSessionIdentity? _sessionIdentity;
    private LocalRelayServer? _relayServer;
    private CommandArbiter? _commandArbiter;
    private Rm2027MqttTelemetrySource? _activeMqttSource;
    private ICoordinationTransport? _coordinationTransport;
    private AimOverlayFrame? _latestAimFrame;
    private double _latestAimReceivedUnix;
    private double _tacticalSyncTimer;
    private double _peerAimPublishTimer;
    private long _lastPublishedMacroClock;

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
        _subscriptions.Add(Bus.Subscribe<DemoStateResetEvent>(_ =>
        {
            _latestAimFrame = null;
            _latestAimReceivedUnix = 0.0;
            ProjectVideo();
        }));
        _subscriptions.Add(Bus.Subscribe<AimOverlayFrameReceivedEvent>(OnAimOverlayFrameReceived));
        _subscriptions.Add(Bus.Subscribe<TacticalMacroReceivedEvent>(OnTacticalMacroReceived));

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

        if (double.IsFinite(delta) && delta > 0.0 && Store is not null)
        {
            _tacticalSyncTimer += delta;
            _peerAimPublishTimer += delta;
            if (_tacticalSyncTimer >= 0.2)
            {
                _tacticalSyncTimer = 0.0;
                var now = Store.NowUnixSeconds();
                Store.RefreshEnemyInvincibleMask(now);

                if (_inputBridge is not null)
                {
                    var tc = Store.State.TeamCoordination;
                    var focus = tc.ActiveFocus;
                    byte focusId = 0;
                    byte focusTtlDs = 0;
                    ushort tacticalFlags = 0;
                    if (focus is not null && focus.ExpiresAtUnixSeconds > now)
                    {
                        focusId = (byte)Math.Clamp(focus.EnemyId, 0, 255);
                        focusTtlDs = (byte)Math.Clamp((int)Math.Ceiling((focus.ExpiresAtUnixSeconds - now) * 10.0), 0, 255);
                        if (focus.IsHighSpeedSpin)
                        {
                            tacticalFlags |= 0x0001;
                        }
                    }
                    _inputBridge.UpdateTacticalUplink(new TacticalUplinkPayload(
                        FocusTargetId: focusId,
                        FocusPolicy: TacticalUplinkPayload.PolicyBoostPriority,
                        InvincibleMask: tc.EnemyInvincibleMask,
                        AimModeHint: 0,
                        FocusTtlDs: focusTtlDs,
                        TacticalFlags: tacticalFlags));
                }
            }
        }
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

        StopCoordinationTransport();
        StopRelayAndMqtt();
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
            case Key.F7:
                TriggerAimFocusMacro();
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

    private MultiClientConfig GetWantedMultiClientConfig()
    {
        var cfg = Settings.Current.ToMultiClientConfig();
        var role = cfg.Role;
        var relayHost = cfg.RelayHost;
        var relayPort = cfg.RelayPort;
        var syncMode = cfg.TeamSyncMode;

        foreach (var arg in OS.GetCmdlineUserArgs())
        {
            if (arg.StartsWith("--role=", StringComparison.Ordinal))
            {
                var roleCode = arg["--role=".Length..].Trim();
                if (UserSettingsData.TryParseClientRole(roleCode, out var parsedRole))
                {
                    role = parsedRole;
                }
            }
            else if (arg.StartsWith("--relay-host=", StringComparison.Ordinal))
            {
                var candidate = arg["--relay-host=".Length..].Trim();
                if (UserSettingsData.IsValidHost(candidate))
                {
                    relayHost = candidate;
                }
            }
            else if (arg.StartsWith("--relay-port=", StringComparison.Ordinal)
                     && int.TryParse(arg["--relay-port=".Length..], out var parsedPort)
                     && parsedPort is >= 1 and <= 65535)
            {
                relayPort = parsedPort;
            }
        }

        if (HasCmdlineArg("--static-demo") || HasCmdlineArg("--self-test"))
        {
            role = ClientRole.Standalone;
            syncMode = TeamSyncMode.Off;
        }

        return new MultiClientConfig(
            role,
            relayHost,
            relayPort,
            syncMode,
            cfg.LanHubHost,
            cfg.LanHubPort,
            cfg.LanHubIsHost);
    }

    private void SyncTelemetry()
    {
        var wanted = GetWantedMqttConfig();
        var wantedMulti = GetWantedMultiClientConfig();
        if (_mqttConfig == wanted && _multiClientConfig == wantedMulti)
        {
            return;
        }
        _mqttConfig = wanted;
        _multiClientConfig = wantedMulti;

        SyncCoordinationTransport(wantedMulti);
        StopRelayAndMqtt();
        Telemetry?.Stop();
        (Telemetry as IDisposable)?.Dispose();

        var initialSide = TeamSide.Red;
        var initialId = 3;
        if (Rm2027Ids.TryParseClientId(wanted.ClientId, out var parsedSide, out var parsedId))
        {
            initialSide = parsedSide;
            initialId = parsedId;
        }

        var session = ClientSessionIdentity.Create(wanted.ClientId, initialSide, wantedMulti.Role);
        _sessionIdentity = session;
        (_panels?.GetPanel(PanelHost.Settings) as SettingsPanel)?.SetMultiClientIdentity(session.InstanceId);

        if (wantedMulti.Role == ClientRole.Secondary)
        {
            Store.LoadSnapshot(LiveScenario.CreateInitialState(initialSide, initialId));
            ProjectVideo();

            var radarFormat = RadarWireFormatExtensions.Parse(wanted.RadarWireFormat);
            var replica = new ReplicaTelemetrySource(
                Store,
                _dispatcher,
                session,
                wantedMulti.RelayHost,
                wantedMulti.RelayPort,
                radarFormat,
                onLeaseChanged: (ownerId, isLocal) =>
                {
                    Bus.Publish(new MultiClientControlLeaseChangedEvent(Rm2027Topics.CustomControl, ownerId, isLocal));
                    Bus.Publish(new MultiClientTopologyChangedEvent(ClientRole.Secondary, 0, ownerId));
                });
            Telemetry = replica;
            Commands.SetTransport(replica);
            Bus.Publish(new MultiClientTopologyChangedEvent(ClientRole.Secondary, 0, string.Empty));
            Bus.Publish(new MultiClientControlLeaseChangedEvent(Rm2027Topics.CustomControl, string.Empty, false));
            replica.Start();
            return;
        }

        if (wantedMulti.Role == ClientRole.Primary)
        {
            if (wanted.Enabled)
            {
                Store.LoadSnapshot(LiveScenario.CreateInitialState(initialSide, initialId));
                ProjectVideo();

                var mqttSource = new Rm2027MqttTelemetrySource(
                    Store,
                    _dispatcher,
                    MqttTransportOptions.FromSettings(wanted));
                var arbiter = new CommandArbiter(mqttSource, session.InstanceId);
                var arbitratedTransport = new ArbitratedCommandTransport(arbiter, session.InstanceId);
                var relayServer = new LocalRelayServer(
                    arbiter,
                    wantedMulti.RelayPort,
                    IPAddress.Loopback,
                    (replicas, ownerId) => _dispatcher.Post(() =>
                    {
                        Bus.Publish(new MultiClientTopologyChangedEvent(ClientRole.Primary, replicas, ownerId));
                        Bus.Publish(new MultiClientControlLeaseChangedEvent(
                            Rm2027Topics.CustomControl,
                            ownerId,
                            string.Equals(ownerId, session.InstanceId, StringComparison.Ordinal)));
                    }));

                mqttSource.RawFrameObserved += relayServer.BroadcastDownlink;
                _activeMqttSource = mqttSource;
                _commandArbiter = arbiter;
                _relayServer = relayServer;

                TryStartRelayServer(relayServer, wantedMulti.RelayPort);

                Telemetry = mqttSource;
                Commands.SetTransport(arbitratedTransport);
                Bus.Publish(new MultiClientTopologyChangedEvent(ClientRole.Primary, 0, arbiter.CustomControlOwnerId));
                Bus.Publish(new MultiClientControlLeaseChangedEvent(Rm2027Topics.CustomControl, arbiter.CustomControlOwnerId, true));
                mqttSource.Start();
                return;
            }

            var offlineArbiter = new CommandArbiter(new OfflineRelayCommandTransport(), session.InstanceId);
            var offlineRelay = new LocalRelayServer(
                offlineArbiter,
                wantedMulti.RelayPort,
                IPAddress.Loopback,
                (replicas, ownerId) => _dispatcher.Post(() =>
                    Bus.Publish(new MultiClientTopologyChangedEvent(ClientRole.Primary, replicas, ownerId))));
            _commandArbiter = offlineArbiter;
            _relayServer = offlineRelay;
            TryStartRelayServer(offlineRelay, wantedMulti.RelayPort);

            Commands.SetTransport(null);
            if (Telemetry is not DemoTelemetrySource)
            {
                Store.LoadSnapshot(DemoScenario.CreateInitialState());
                ProjectVideo();
                Telemetry = new DemoTelemetrySource(Store);
            }
            if (!HasCmdlineArg("--static-demo") && !Telemetry.IsRunning)
            {
                Telemetry.Start();
            }
            Store.AppendSystemEvent($"主控主机已在 127.0.0.1:{wantedMulti.RelayPort} 监听，请启用 MQTT 实时通信以转发实况遥测。");
            Bus.Publish(new MultiClientTopologyChangedEvent(ClientRole.Primary, 0, offlineArbiter.CustomControlOwnerId));
            return;
        }

        Bus.Publish(new MultiClientTopologyChangedEvent(ClientRole.Standalone, 0, session.InstanceId));

        if (wanted.Enabled)
        {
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

    private void StopRelayAndMqtt()
    {
        if (_activeMqttSource is not null && _relayServer is not null)
        {
            _activeMqttSource.RawFrameObserved -= _relayServer.BroadcastDownlink;
        }
        _activeMqttSource = null;

        if (_relayServer is not null)
        {
            _relayServer.Stop();
            _relayServer.Dispose();
            _relayServer = null;
        }
        _commandArbiter = null;
    }

    private void SyncCoordinationTransport(MultiClientConfig cfg)
    {
        StopCoordinationTransport();
        _coordinationTransport = cfg.TeamSyncMode switch
        {
            TeamSyncMode.MapClickMacro => new MapClickCoordinationTransport(Store),
            TeamSyncMode.LanHub => new LanHubCoordinationTransport(
                Store,
                _dispatcher,
                cfg.LanHubHost,
                cfg.LanHubPort,
                cfg.LanHubIsHost),
            _ => null,
        };
        if (_coordinationTransport is not null)
        {
            try
            {
                _coordinationTransport.Start();
            }
            catch (Exception ex)
            {
                Store.AppendSystemEvent($"跨车协同传输启动失败：{ex.Message}");
                ShowFeedback($"跨车协同启动失败：{ex.Message}");
            }
        }
    }

    private void StopCoordinationTransport()
    {
        if (_coordinationTransport is null)
        {
            return;
        }
        _coordinationTransport.Stop();
        _coordinationTransport.Dispose();
        _coordinationTransport = null;
    }

    private void OnAimOverlayFrameReceived(AimOverlayFrameReceivedEvent e)
    {
        var frame = e.Frame;
        if (frame.AimState == 0)
        {
            _latestAimFrame = null;
            _latestAimReceivedUnix = 0.0;
            return;
        }
        var now = Store.NowUnixSeconds();
        _latestAimFrame = frame;
        _latestAimReceivedUnix = now;

        if (_coordinationTransport?.Mode == TeamSyncMode.LanHub && _peerAimPublishTimer >= 0.15)
        {
            _peerAimPublishTimer = 0.0;
            _coordinationTransport.PublishLocalAim(new PeerAimSummary(
                RobotId: Store.State.ActiveRobotId,
                LockedEnemyId: frame.TargetId,
                TargetOmegaRadS: frame.Mpc?.TargetOmegaRadPerSec ?? 0f,
                IsFiring: frame.Mpc?.CanFire ?? false,
                UpdatedUnixSeconds: now));
        }
    }

    private void OnTacticalMacroReceived(TacticalMacroReceivedEvent e)
    {
        if (_coordinationTransport?.Mode == TeamSyncMode.LanHub
            && e.Signal.SenderRobotId == Store.State.ActiveRobotId
            && e.Signal.LogicalClock > _lastPublishedMacroClock)
        {
            _lastPublishedMacroClock = e.Signal.LogicalClock;
            _coordinationTransport.PublishMacro(e.Signal);
        }
    }

    private void TriggerAimFocusMacro()
    {
        var now = Store.NowUnixSeconds();
        if (_latestAimFrame is null
            || _latestAimFrame.AimState == 0
            || _latestAimFrame.TargetId == 0
            || (now - _latestAimReceivedUnix) > 0.5)
        {
            ShowFeedback("当前无有效自瞄锁定目标");
            return;
        }

        var enemySide = Store.State.ActiveTeam == TeamSide.Red ? TeamSide.Blue : TeamSide.Red;
        var enemyRobot = Store.State.GetTeam(enemySide).FindRobot(_latestAimFrame.TargetId);
        var activeRobot = Store.State.GetActiveRobot();
        var pos = enemyRobot is not null && enemyRobot.MapPosition.IsInBounds
            ? enemyRobot.MapPosition
            : (activeRobot is not null && activeRobot.MapPosition.IsInBounds
                ? activeRobot.MapPosition
                : new NormalizedPoint(0.5f, 0.5f));
        var isSpin = _latestAimFrame.Mpc?.IsHighSpeedSpin ?? false;
        if (Commands.SendTacticalMacro(TacticalMacroKind.FocusTarget, pos, _latestAimFrame.TargetId, isHighSpeedSpin: isSpin))
        {
            ShowFeedback($"已发送集火目标 #{_latestAimFrame.TargetId}{(isSpin ? " [陀螺]" : string.Empty)}");
        }
    }

    private void TryStartRelayServer(LocalRelayServer server, int port)
    {
        try
        {
            server.Start();
        }
        catch (Exception ex)
        {
            Store.AppendSystemEvent($"多端中继服务监听 127.0.0.1:{port} 失败：{ex.Message}");
            ShowFeedback($"多端中继端口 {port} 启动失败：{ex.Message}");
        }
    }

    private sealed class OfflineRelayCommandTransport : ICommandTransport
    {
        private static readonly CommandDispatchResult Unavailable = new(false, "主端未启用 MQTT 实时通信");

        public bool IsLive => false;
        public CommandDispatchResult PurchaseAmmo(int amount, int caliber) => Unavailable;
        public CommandDispatchResult RemoteExchange(RemoteExchangeKind kind) => Unavailable;
        public CommandDispatchResult SubmitMapMarker(NormalizedPoint position, MapMarkerKind kind, int receiverId, TeamSide activeTeam) => Unavailable;
        public CommandDispatchResult TriggerRune() => Unavailable;
        public CommandDispatchResult RequestRespawn(bool paid) => Unavailable;
        public CommandDispatchResult SendAssembly(int operation, int difficulty) => Unavailable;
        public CommandDispatchResult SendPerformanceSelection(int shooter, int chassis, int sentryControl) => Unavailable;
        public CommandDispatchResult SendSentryControl(int commandId) => Unavailable;
        public CommandDispatchResult SendDartCommand(int targetId, bool open, bool launchConfirm) => Unavailable;
        public CommandDispatchResult SendKeyboardMouse(int mouseX, int mouseY, int mouseZ, bool leftDown, bool rightDown, uint keyboardValue, bool midDown) => Unavailable;
        public CommandDispatchResult SendCustomControl(byte[] data) => Unavailable;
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
