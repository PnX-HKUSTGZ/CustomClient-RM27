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
using RmClient.Core.Events.Tactical;
using RmClient.Core.Settings;
using RmClient.Core.State;
using RmClient.Transport.Abstractions;
using RmClient.Transport.MultiClient;
using RmClient.Transport.Peripherals;
using RmClient.Transport.Protocol.Custom;

namespace RmClient.App.Bootstrap;

/// <summary>
/// Composition root mounted on scenes/main.tscn.
/// Wires EventBus, TerminalStore, TerminalCommands, RuntimeSessionHost, TacticalUplinkPublisher,
/// GlobalHotkeyRouter, VideoLink, PeripheralHub, BattleHud, and PanelHost.
/// </summary>
public partial class AppRoot : Control
{
    public IEventBus Bus { get; private set; } = null!;
    public TerminalStore Store { get; private set; } = null!;
    public TerminalCommands Commands { get; private set; } = null!;
    public UserSettingsService Settings { get; private set; } = null!;
    public ITelemetrySource Telemetry => _sessionHost.Telemetry;
    public VideoLink VideoStream { get; private set; } = null!;
    public PeripheralHub Peripherals { get; private set; } = null!;
    public CustomProtocolRenderer CustomProtocolRenderer { get; private set; } = null!;
    public InputUplinkBridge InputBridge => _inputBridge;
    public ClientSessionIdentity? SessionIdentity => _sessionHost?.SessionIdentity;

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
    private GodotMainThreadDispatcher _dispatcher = null!;
    private RuntimeSessionHost _sessionHost = null!;
    private TacticalUplinkPublisher _tacticalPublisher = null!;
    private GlobalHotkeyRouter _hotkeyRouter = null!;
    private readonly List<IDisposable> _subscriptions = new();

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
        Settings = new UserSettingsService(Bus, new GodotSettingsRepository(StartupOptionsResolver.ResolveConfigPath()));
        Settings.Load();
        _customDemuxer = new CustomByteBlockDemuxer(Store) { PrivateProtocolEnabled = Settings.Current.CustomStreamEnabled };
        _inputBridge = new InputUplinkBridge(Commands, Settings);
        _sessionHost = new RuntimeSessionHost(
            Store, Commands, _dispatcher, ProjectVideo,
            id => (_panels?.GetPanel(PanelHost.Settings) as SettingsPanel)?.SetMultiClientIdentity(id),
            ShowFeedback);
        _tacticalPublisher = new TacticalUplinkPublisher(Store, Commands, ShowFeedback, _sessionHost.PublishLocalAim);

        _customProtocolRenderer = new CustomProtocolRenderer { Name = "CustomProtocolRenderer" };
        CustomProtocolRenderer = _customProtocolRenderer;
        _customUiLayer.AddChild(_customProtocolRenderer);
        _customUiLayer.MoveChild(_customProtocolRenderer, 0);
        _customProtocolRenderer.Bind(Bus);

        _toastTimer = new Timer { OneShot = true, IgnoreTimeScale = true, WaitTime = 3.8 };
        _toastTimer.Timeout += FadeFeedback;
        AddChild(_toastTimer);

        _hud.OverlayProfileChanged += OnOverlayProfileChanged;
        _hud.Bind(Store, Settings);
        _customUiLayer.SyncOverlayWidgets(_hud.CurrentOverlayWidgetIds, Store);
        UiMotion.AttachButtons(_hud);

        _panels.Show();
        _panels.Bind(Store, Commands, Settings);
        _panels.BindLayout(_hud.LayoutController);

        _layoutEditOverlay = new HudLayoutEditOverlay { Name = "HudLayoutEditOverlay" };
        AddChild(_layoutEditOverlay);
        MoveChild(_layoutEditOverlay, _panels.GetIndex() + 1);
        _hud.AttachLayoutEditOverlay(_layoutEditOverlay);
        _layoutEditOverlay.Initialize(_hud.LayoutController, Settings);
        UiMotion.AttachButtons(_layoutEditOverlay.Toolbar);

        _hotkeyRouter = new GlobalHotkeyRouter(
            _hud, _panels, _layoutEditOverlay, Settings, Commands,
            () => _sessionHost.Telemetry, _tacticalPublisher.TriggerAimFocusMacro, ShowFeedback,
            () => GetViewport()?.GuiGetFocusOwner());

        _panels.ClearRequested += OnClearCustomUi;
        _panels.LayoutEditRequested += _hotkeyRouter.EnterLayoutEdit;
        _panels.PanelChanged += _hotkeyRouter.OnPanelChanged;
        _hud.PanelRequested += _hotkeyRouter.TogglePanel;
        _layoutEditOverlay.PanelWakeRequested += _hotkeyRouter.WakeEditPanel;
        _layoutEditOverlay.EditClosed += _hotkeyRouter.ExitLayoutEdit;

        _subscriptions.Add(Bus.Subscribe<CommandFeedbackEvent>(e => ShowFeedback(e.Message)));
        _subscriptions.Add(Bus.Subscribe<SettingsChangedEvent>(_ => ApplySettings()));
        _subscriptions.Add(Bus.Subscribe<DemoStateResetEvent>(_ => ProjectVideo()));
        _subscriptions.Add(Bus.Subscribe<TacticalMacroReceivedEvent>(e => _sessionHost.PublishLocalMacro(e.Signal)));

        SetupVideo();
        SetupPeripherals();
        ApplySettings();

        if (StartupOptionsResolver.HasCmdlineArg("--self-test"))
        {
            Callable.From(() => AppSelfTest.RunAndQuit(this)).CallDeferred();
            return;
        }
        if (StartupOptionsResolver.HasCmdlineArg("--relay-verify"))
        {
            var config = StartupOptionsResolver.ResolveMultiClientConfig(Settings.Current);
            if (DisplayServer.GetName() != "headless" || config.Role != ClientRole.Secondary || config.RelayHost != "127.0.0.1")
            {
                GD.PushError("[RelayVerify] FAIL: requires a headless secondary on loopback");
                GetTree().Quit(1);
                return;
            }
            AddChild(new AppRelayVerify(this));
        }
        else if (AppLiveVerify.TryParseArgs(out var liveVerifyTimeout))
        {
            AddChild(new AppLiveVerify(this, liveVerifyTimeout, IsVideoAllowed()));
        }
        if (DisplayServer.GetName() != "headless")
        {
            DisplayServer.WindowSetTitle("RoboMaster · 自定义选手端");
            Callable.From(() => DisplayServer.WindowSetTitle("RoboMaster · 自定义选手端")).CallDeferred();
        }
    }

    public override void _Process(double delta)
    {
        _sessionHost?.Tick(delta);
        _inputBridge?.Tick(delta, IsCombatInputAllowed());
        _tacticalPublisher?.Tick(delta);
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
            _hud.PanelRequested -= _hotkeyRouter.TogglePanel;
            _hud.OverlayProfileChanged -= OnOverlayProfileChanged;
        }
        if (_panels is not null && IsInstanceValid(_panels))
        {
            _panels.ClearRequested -= OnClearCustomUi;
            _panels.LayoutEditRequested -= _hotkeyRouter.EnterLayoutEdit;
            _panels.PanelChanged -= _hotkeyRouter.OnPanelChanged;
        }
        if (_layoutEditOverlay is not null && IsInstanceValid(_layoutEditOverlay))
        {
            _layoutEditOverlay.PanelWakeRequested -= _hotkeyRouter.WakeEditPanel;
            _layoutEditOverlay.EditClosed -= _hotkeyRouter.ExitLayoutEdit;
        }
        if (_toastTimer is not null && IsInstanceValid(_toastTimer))
        {
            _toastTimer.Timeout -= FadeFeedback;
        }
        if (_toast is not null && IsInstanceValid(_toast))
        {
            UiMotion.Cancel(_toast, "toast_exit");
        }

        _tacticalPublisher?.Dispose();
        _sessionHost?.Dispose();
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
        if (@event is InputEventKey keyEvent && _hotkeyRouter.HandleKeyEvent(keyEvent))
        {
            GetViewport().SetInputAsHandled();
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
        _sessionHost.Sync(
            StartupOptionsResolver.ResolveMqttConfig(cfg),
            StartupOptionsResolver.ResolveMultiClientConfig(cfg),
            StartupOptionsResolver.HasCmdlineArg("--static-demo"));
        SyncVideo();
    }

    private void SetupPeripherals()
    {
        Peripherals = new PeripheralHub(Bus, _dispatcher);
        _subscriptions.Add(Bus.Subscribe<PeripheralConnectionChangedEvent>(e =>
            Store.AppendSystemEvent($"外设 {e.PeripheralId} {(e.Connected ? "已连接" : "已断开")}")));
        _subscriptions.Add(Bus.Subscribe<PeripheralFaultEvent>(e =>
            Store.AppendSystemEvent($"外设 {e.PeripheralId}：{e.Message}")));
        _subscriptions.Add(Bus.Subscribe<PeripheralInputReceivedEvent>(e => _inputBridge?.EnqueuePeripheralInput(e)));
        Peripherals.StartAll();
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

    private bool IsVideoAllowed() =>
        Settings.Current.VideoEnabled
        && VideoLink.IsAvailable()
        && !StartupOptionsResolver.HasCmdlineArg("--no-video")
        && DisplayServer.GetName() != "headless";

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

        var wanted = StartupOptionsResolver.ResolveVideoConfig(Settings.Current);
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

    private void ProjectVideo() => Store.SetVideoStatus(_videoText, _videoLive, _videoError);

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
}
