using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Audio;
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
    public VideoViewportFrame VideoFrame => _videoFrame;

    private BattleHud _hud = null!;
    private PanelHost _panels = null!;
    private HudLayoutEditOverlay _layoutEditOverlay = null!;
    private VideoViewportFrame _videoFrame = null!;
    private VideoSurface _videoSurface = null!;
    private CustomUiLayer _customUiLayer = null!;
    private Label _toast = null!;
    private Timer _toastTimer = null!;
    private CustomByteBlockDemuxer _customDemuxer = null!;
    private InputUplinkBridge _inputBridge = null!;
    private GodotMainThreadDispatcher _dispatcher = null!;
    private RuntimeSessionHost _sessionHost = null!;
    private TacticalUplinkPublisher _tacticalPublisher = null!;
    private GlobalHotkeyRouter _hotkeyRouter = null!;
    private EventSoundPlayer _soundPlayer = null!;
    private Control? _quitDialog;
    private Button? _quitCancelBtn;
    private Button? _quitConfirmBtn;
    private readonly HashSet<string> _connectedPeripherals = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _subscriptions = new();

    internal bool IsQuitConfirmationOpen => _quitDialog is not null && IsInstanceValid(_quitDialog);

    private VideoStreamConfig? _videoConfig;
    private VideoStreamConfig? _failedVideoConfig;
    private bool _videoRestartPending;
    private string _videoText = "图传 · 未启用";
    private bool _videoLive;
    private bool _mouseCapturePausedByEscape;
    private string _videoError = string.Empty;
    private double _expirationTickAccum;

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        _videoFrame = GetNode<VideoViewportFrame>("%VideoViewportFrame");
        _hud = GetNode<BattleHud>("%BattleHud");
        _panels = GetNode<PanelHost>("%PanelHost");
        _videoSurface = GetNode<VideoSurface>("%VideoSurface");
        _videoFrame.BindVideoSurface(_videoSurface);
        _customUiLayer = GetNode<CustomUiLayer>("%CustomUiLayer");
        _toast = GetNode<Label>("%Toast");

        Bus = new EventBus((eventType, ex) =>
            GD.PushError($"[EventBus] Handler for {eventType.Name} failed: {ex}"));
        _dispatcher = new GodotMainThreadDispatcher();
        Store = new TerminalStore(Bus, DemoScenario.CreateInitialState);
        Commands = new TerminalCommands(Store);
        var runSelfTest = StartupOptionsResolver.HasCmdlineArg("--self-test");
        Settings = new UserSettingsService(
            Bus,
            runSelfTest ? null : new GodotSettingsRepository(StartupOptionsResolver.ResolveConfigPath()));
        Settings.Load();
        _customDemuxer = new CustomByteBlockDemuxer(Store) { PrivateProtocolEnabled = Settings.Current.CustomStreamEnabled };
        _inputBridge = new InputUplinkBridge(Commands, Settings);
        _sessionHost = new RuntimeSessionHost(
            Store, Commands, _dispatcher,
            id => (_panels?.GetPanel(PanelHost.Settings) as SettingsPanel)?.SetMultiClientIdentity(id),
            ShowFeedback);
        _tacticalPublisher = new TacticalUplinkPublisher(Store, Commands, ShowFeedback, _sessionHost.PublishLocalAim);

        CustomProtocolRenderer = new CustomProtocolRenderer { Name = "CustomProtocolRenderer" };
        _customUiLayer.AddChild(CustomProtocolRenderer);
        _customUiLayer.MoveChild(CustomProtocolRenderer, 0);
        CustomProtocolRenderer.Bind(Bus, Store);

        _toastTimer = new Timer { OneShot = true, IgnoreTimeScale = true, WaitTime = 3.8 };
        _toastTimer.Timeout += FadeFeedback;
        AddChild(_toastTimer);

        _hud.OverlayProfileChanged += OnOverlayProfileChanged;
        _hud.Bind(Store, Settings, Commands);
        _customUiLayer.SyncOverlayWidgets(_hud.CurrentOverlayWidgetIds, Store);
        UiMotion.AttachButtons(_hud);

        _panels.Show();
        _panels.Bind(Store, Commands, Settings);
        _panels.BindLayout(_hud.LayoutController);

        _layoutEditOverlay = new HudLayoutEditOverlay { Name = "HudLayoutEditOverlay" };
        _videoFrame.AddChild(_layoutEditOverlay);
        _videoFrame.MoveChild(_layoutEditOverlay, _panels.GetIndex() + 1);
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
        _panels.PanelChanged += OnPanelChangedForMouseCapture;
        _hud.PanelRequested += _hotkeyRouter.TogglePanel;
        _layoutEditOverlay.PanelWakeRequested += _hotkeyRouter.WakeEditPanel;
        _layoutEditOverlay.EditClosed += _hotkeyRouter.ExitLayoutEdit;

        _subscriptions.Add(Bus.Subscribe<CommandFeedbackEvent>(e => ShowFeedback(e.Message)));
        _subscriptions.Add(Bus.Subscribe<SettingsChangedEvent>(_ => ApplySettings()));
        _subscriptions.Add(Bus.Subscribe<DemoStateResetEvent>(_ =>
        {
            ProjectVideo();
            ProjectCustomController();
        }));
        _subscriptions.Add(Bus.Subscribe<TacticalMacroReceivedEvent>(e =>
        {
            if (e.IsLocalOrigin)
            {
                _sessionHost.PublishLocalMacro(e.Signal);
            }
        }));

        SetupVideo();
        SetupPeripherals();
        _soundPlayer = new EventSoundPlayer { Name = "EventSoundPlayer" };
        AddChild(_soundPlayer);
        _soundPlayer.Bind(Bus, Store, Settings);
        ApplySettings();

        if (runSelfTest)
        {
            Callable.From(() => AppSelfTest.RunAndQuit(this)).CallDeferred();
            return;
        }
        if (DisplayServer.GetName() != "headless")
        {
            GetTree().AutoAcceptQuit = false;
        }
#if DEBUG || RM_VERIFY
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
#endif
        if (DisplayServer.GetName() != "headless")
        {
            Callable.From(() => DisplayServer.WindowSetTitle("RoboMaster · 自定义终端")).CallDeferred();
        }
    }

    public override void _Process(double delta)
    {
        SyncMouseCaptureMode();
        _expirationTickAccum += delta;
        if (_expirationTickAccum >= 0.25)
        {
            _expirationTickAccum = 0.0;
            Store?.TickExpirations();
        }
        _sessionHost?.Tick(delta);
        _inputBridge?.Tick(delta, IsCombatInputAllowed());
        _tacticalPublisher?.Tick(delta);
        if (_hud is not null && _inputBridge is not null)
        {
            _hud.UpdateInputSnapshot(_inputBridge.ActiveTriggerRatio, _inputBridge.ActiveControlRatio, _inputBridge.ActiveKeySummary);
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
            if (_hotkeyRouter is not null)
            {
                _hud.PanelRequested -= _hotkeyRouter.TogglePanel;
            }
            _hud.OverlayProfileChanged -= OnOverlayProfileChanged;
        }
        if (_panels is not null && IsInstanceValid(_panels))
        {
            _panels.ClearRequested -= OnClearCustomUi;
            if (_hotkeyRouter is not null)
            {
                _panels.LayoutEditRequested -= _hotkeyRouter.EnterLayoutEdit;
                _panels.PanelChanged -= _hotkeyRouter.OnPanelChanged;
            }
            _panels.PanelChanged -= OnPanelChangedForMouseCapture;
        }
        if (_layoutEditOverlay is not null && IsInstanceValid(_layoutEditOverlay))
        {
            if (_hotkeyRouter is not null)
            {
                _layoutEditOverlay.PanelWakeRequested -= _hotkeyRouter.WakeEditPanel;
                _layoutEditOverlay.EditClosed -= _hotkeyRouter.ExitLayoutEdit;
            }
        }
        if (_toastTimer is not null && IsInstanceValid(_toastTimer))
        {
            _toastTimer.Timeout -= FadeFeedback;
        }
        if (_toast is not null && IsInstanceValid(_toast))
        {
            UiMotion.Cancel(_toast, "toast_exit");
        }

        foreach (var sub in _subscriptions)
        {
            sub.Dispose();
        }
        _subscriptions.Clear();
        _tacticalPublisher?.Dispose();
        _sessionHost?.Dispose();
        _customDemuxer?.Dispose();
        _inputBridge?.Dispose();
        if (CustomProtocolRenderer is not null && IsInstanceValid(CustomProtocolRenderer))
        {
            CustomProtocolRenderer.Unbind();
        }
        if (_soundPlayer is not null && IsInstanceValid(_soundPlayer))
        {
            _soundPlayer.Unbind();
        }
        DismissQuitConfirmation();
        Peripherals?.Dispose();
    }

    public override void _Notification(int what)
    {
        if (DisplayServer.GetName() == "headless")
        {
            return;
        }
        if (what == NotificationWMCloseRequest)
        {
            ShowQuitConfirmation();
            return;
        }
        if (what == MainLoop.NotificationApplicationFocusOut)
        {
            _hotkeyRouter?.ReleaseHeldPanels();
            if (Input.MouseMode != Input.MouseModeEnum.Visible)
            {
                Input.MouseMode = Input.MouseModeEnum.Visible;
            }
        }
        else if (what == MainLoop.NotificationApplicationFocusIn)
        {
            SyncMouseCaptureMode();
        }
    }

    public override void _Input(InputEvent @event)
    {
        if (IsQuitConfirmationOpen)
        {
            if (@event is InputEventKey quitKey)
            {
                if (quitKey.Pressed && !quitKey.Echo)
                {
                    var key = quitKey.PhysicalKeycode != Key.None ? quitKey.PhysicalKeycode : quitKey.Keycode;
                    switch (key)
                    {
                        case Key.Escape:
                            DismissQuitConfirmation();
                            break;
                        case Key.Enter or Key.KpEnter or Key.Space:
                            if (_quitConfirmBtn is not null && IsInstanceValid(_quitConfirmBtn) && _quitConfirmBtn.HasFocus())
                            {
                                ConfirmQuit();
                            }
                            else
                            {
                                DismissQuitConfirmation();
                            }
                            break;
                        case Key.Tab or Key.Left or Key.Right:
                            if (_quitCancelBtn is not null && IsInstanceValid(_quitCancelBtn)
                                && _quitConfirmBtn is not null && IsInstanceValid(_quitConfirmBtn))
                            {
                                if (_quitCancelBtn.HasFocus())
                                {
                                    _quitConfirmBtn.GrabFocus();
                                }
                                else
                                {
                                    _quitCancelBtn.GrabFocus();
                                }
                            }
                            break;
                    }
                }
                GetViewport().SetInputAsHandled();
            }
            return;
        }

        if (@event is InputEventKey { Pressed: true, Echo: false } escKey
            && (escKey.PhysicalKeycode != Key.None ? escKey.PhysicalKeycode : escKey.Keycode) == Key.Escape
            && !escKey.CtrlPressed && !escKey.AltPressed && !escKey.ShiftPressed && !escKey.MetaPressed
            && _panels is not null
            && _hud is not null
            && string.IsNullOrEmpty(_panels.CurrentPanel)
            && !_hud.IsLayoutEditMode
            && !_hud.StatusOverlay.IsRespawnVisible
            && !_hud.StatusOverlay.IsSettlementVisible
            && !_panels.HasActiveConfirmation)
        {
            _mouseCapturePausedByEscape = true;
            SyncMouseCaptureMode();
            GetViewport().SetInputAsHandled();
            return;
        }

        if (@event is InputEventKey keyEvent && _hotkeyRouter.HandleKeyEvent(keyEvent))
        {
            GetViewport().SetInputAsHandled();
            return;
        }
        _inputBridge?.OnInputEvent(@event, IsCombatInputAllowed());
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true }
            && _mouseCapturePausedByEscape
            && _panels is not null
            && _hud is not null
            && string.IsNullOrEmpty(_panels.CurrentPanel)
            && !_hud.IsLayoutEditMode
            && !_hud.StatusOverlay.IsRespawnVisible
            && !_hud.StatusOverlay.IsSettlementVisible)
        {
            _mouseCapturePausedByEscape = false;
            SyncMouseCaptureMode();
            GetViewport().SetInputAsHandled();
        }
    }

    public bool ShouldCaptureMouse()
    {
        if (_hud is null || _panels is null)
        {
            return false;
        }
        if (IsQuitConfirmationOpen
            || _hud.IsLayoutEditMode
            || !string.IsNullOrEmpty(_panels.CurrentPanel)
            || _mouseCapturePausedByEscape
            || _hud.StatusOverlay.IsRespawnVisible
            || _hud.StatusOverlay.IsSettlementVisible)
        {
            return false;
        }
        if (DisplayServer.GetName() == "headless")
        {
            return true;
        }
        return !Input.IsPhysicalKeyPressed(Key.Alt) && GetWindow().HasFocus();
    }

    private void OnPanelChangedForMouseCapture(string panelId)
    {
        if (string.IsNullOrEmpty(panelId))
        {
            _mouseCapturePausedByEscape = false;
        }
        SyncMouseCaptureMode();
    }

    private void SyncMouseCaptureMode()
    {
        if (DisplayServer.GetName() == "headless")
        {
            return;
        }
        var desired = ShouldCaptureMouse() ? Input.MouseModeEnum.Captured : Input.MouseModeEnum.Visible;
        if (Input.MouseMode != desired)
        {
            Input.MouseMode = desired;
        }
    }

    public bool IsCombatInputAllowed()
    {
        if (_hud is null || _panels is null || Commands is null)
        {
            return false;
        }
        if (IsQuitConfirmationOpen
            || _hud.IsLayoutEditMode
            || !string.IsNullOrEmpty(_panels.CurrentPanel)
            || !Commands.IsLiveTransport
            || _mouseCapturePausedByEscape
            || _hud.StatusOverlay.IsRespawnVisible
            || _hud.StatusOverlay.IsSettlementVisible)
        {
            return false;
        }
        var focusOwner = GetViewport()?.GuiGetFocusOwner();
        if (focusOwner is LineEdit or TextEdit)
        {
            return false;
        }
        return DisplayServer.GetName() == "headless" || (!Input.IsPhysicalKeyPressed(Key.Alt) && GetWindow().HasFocus());
    }

    private void OnClearCustomUi()
    {
        if (CustomProtocolRenderer is not null && IsInstanceValid(CustomProtocolRenderer))
        {
            CustomProtocolRenderer.ClearAll();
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
        _hotkeyRouter?.RefreshBindings();
        if (_customDemuxer is not null)
        {
            _customDemuxer.PrivateProtocolEnabled = cfg.CustomStreamEnabled;
        }
        _customUiLayer.Visible = cfg.ShowCustomUi;
        _videoSurface.SetReversed(cfg.ReverseVideo);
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
            var desiredVsync = cfg.VSync ? DisplayServer.VSyncMode.Enabled : DisplayServer.VSyncMode.Disabled;
            if (DisplayServer.WindowGetVsyncMode() != desiredVsync)
            {
                DisplayServer.WindowSetVsyncMode(desiredVsync);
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
        {
            if (e.Connected)
            {
                _connectedPeripherals.Add(e.PeripheralId);
            }
            else
            {
                _connectedPeripherals.Remove(e.PeripheralId);
            }
            Store.AppendSystemEvent($"外设 {e.PeripheralId} {(e.Connected ? "已连接" : "已断开")}");
            ProjectCustomController();
        }));
        _subscriptions.Add(Bus.Subscribe<PeripheralFaultEvent>(e =>
            Store.AppendSystemEvent($"外设 {e.PeripheralId}：{e.Message}")));
        _subscriptions.Add(Bus.Subscribe<PeripheralInputReceivedEvent>(e =>
        {
            if (!string.IsNullOrWhiteSpace(e.PeripheralId))
            {
                _connectedPeripherals.Add(e.PeripheralId);
            }
            ProjectCustomController();
            _inputBridge?.EnqueuePeripheralInput(e);
        }));
        Peripherals.StartAll();
        ProjectCustomController();
    }

    private void ProjectCustomController()
    {
        Store?.SetModuleState(
            "custom_controller",
            _connectedPeripherals.Count > 0 ? ModuleConnectionState.Online : ModuleConnectionState.Unknown);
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
            _failedVideoConfig = null;
            _videoConfig = null;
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
            _failedVideoConfig = null;
            _videoConfig = null;
            _videoRestartPending = true;
            VideoStream.Stop();
            return;
        }
        if (VideoStream.IsStopping)
        {
            _failedVideoConfig = null;
            _videoRestartPending = true;
            return;
        }

        _videoRestartPending = false;
        if (_failedVideoConfig == wanted)
        {
            return;
        }
        if (VideoStream.Start(wanted))
        {
            _videoConfig = wanted;
            _failedVideoConfig = null;
        }
        else
        {
            _videoConfig = null;
            _failedVideoConfig = wanted;
            ShowFeedback($"图传启动失败：{VideoStream.CurrentStatus.Error}");
        }
    }

    private void OnVideoStatus(VideoLinkStatus status)
    {
        var text = status.Live
            ? $"图传 · {status.Width}×{status.Height} · {status.Fps:F0}fps · {status.Decoder}"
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
        _videoSurface.SetLiveState(status.Live, status.Width, status.Height);
        SetVideoText(text, status.Live, status.Error);

        if (_videoRestartPending && !VideoStream.IsRunning && !VideoStream.IsStopping && !VideoStream.HasStopTimedOut)
        {
            _videoRestartPending = false;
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
        if (!IsInsideTree() || _toast is null || !IsInstanceValid(_toast))
        {
            return;
        }
        UiMotion.Cancel(_toast, "toast_exit");
        _toast.Text = message;
        UiMotion.Present(_toast);
        if (_toastTimer is not null && IsInstanceValid(_toastTimer))
        {
            _toastTimer.Start();
        }
    }

    private void FadeFeedback()
    {
        if (!IsInsideTree() || _toast is null || !IsInstanceValid(_toast))
        {
            return;
        }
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
        if (_toast is null || !IsInstanceValid(_toast))
        {
            return;
        }
        _toast.Text = string.Empty;
        UiMotion.Dismiss(_toast);
    }

    internal void ShowQuitConfirmation()
    {
        if (IsQuitConfirmationOpen || !IsInsideTree())
        {
            return;
        }

        _hotkeyRouter?.ReleaseHeldPanels();
        var blocker = new ColorRect
        {
            Name = "QuitConfirmBlocker",
            Color = new Color(0.02f, 0.03f, 0.045f, 0.82f),
            MouseFilter = MouseFilterEnum.Stop,
            ZIndex = 100,
        };
        AddChild(blocker);
        blocker.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _quitDialog = blocker;

        var viewportSize = GetViewportRect().Size;
        var boxWidth = MathF.Min(MathF.Max(viewportSize.X - 48f, 360f), 540f);
        const float boxHeight = 220f;
        var box = UiKit.CreatePanel(
            blocker,
            new Rect2((viewportSize.X - boxWidth) * 0.5f, (viewportSize.Y - boxHeight) * 0.5f, boxWidth, boxHeight),
            new Color(0.04f, 0.055f, 0.08f, 1f));

        var stripe = new ColorRect
        {
            Color = UiKit.Gold,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        box.AddChild(stripe);
        UiKit.SetRect(stripe, 0f, 0f, boxWidth, 3f);

        UiKit.CreateLabel(box, "退出确认", new Rect2(22f, 14f, boxWidth - 44f, 30f), 22, UiKit.Gold);
        var promptText = Store?.State.IsLiveMode == true && Store.State.IsConnected
            ? "确认退出 RoboMaster 自定义终端？\n当前已连接裁判系统，退出将中断操控与遥测接收。"
            : "确认退出 RoboMaster 自定义终端？";
        var prompt = UiKit.CreateLabel(box, promptText, new Rect2(22f, 54f, boxWidth - 44f, 88f), 17, UiKit.Text);
        prompt.AutowrapMode = TextServer.AutowrapMode.WordSmart;

        var btnWidth = (boxWidth - 56f) * 0.5f;
        var cancelBtn = UiKit.CreateButton(box, "取消 (Esc)", new Rect2(22f, 158f, btnWidth, 42f), DismissQuitConfirmation);
        cancelBtn.FocusMode = FocusModeEnum.All;
        _quitCancelBtn = cancelBtn;

        var confirmBtn = UiKit.CreateButton(box, "确认退出", new Rect2(34f + btnWidth, 158f, btnWidth, 42f), ConfirmQuit);
        confirmBtn.FocusMode = FocusModeEnum.All;
        _quitConfirmBtn = confirmBtn;
        var dangerBg = new Color(0.28f, 0.10f, 0.11f, 0.96f);
        var dangerHover = new Color(0.36f, 0.13f, 0.14f, 1f);
        var dangerRail = new Color(0.90f, 0.36f, 0.34f);
        confirmBtn.AddThemeStyleboxOverride("normal", UiKit.CreateButtonStyle(dangerBg, dangerRail));
        confirmBtn.AddThemeStyleboxOverride("hover", UiKit.CreateButtonStyle(dangerHover, dangerRail));
        confirmBtn.AddThemeStyleboxOverride("pressed", UiKit.CreateButtonStyle(dangerBg.Darkened(0.2f), dangerRail));

        UiMotion.AttachButtons(blocker);
        UiMotion.Present(box);
        SyncMouseCaptureMode();
        cancelBtn.GrabFocus();
    }

    private void DismissQuitConfirmation()
    {
        if (_quitDialog is not null && IsInstanceValid(_quitDialog))
        {
            _quitDialog.Hide();
            _quitDialog.QueueFree();
        }
        _quitDialog = null;
        _quitCancelBtn = null;
        _quitConfirmBtn = null;
        if (IsInsideTree())
        {
            SyncMouseCaptureMode();
        }
    }

    private void ConfirmQuit()
    {
        DismissQuitConfirmation();
        if (IsInsideTree())
        {
            GetTree().Quit();
        }
    }
}
