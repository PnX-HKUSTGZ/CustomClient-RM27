using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Settings;
using RmClient.Core.State;

namespace RmClient.App.Ui.Panels;

public partial class SettingsPanel : TerminalPanel
{
    public event Action? ClearRequested;
    public event Action? LayoutEditRequested;

    private static readonly int[] FpsValues = { 30, 60, 120, 144, 240, 0 };
    private const double SaveDelaySeconds = 0.25;

    private Timer _saveTimer = null!;
    private bool _savePending;
    private bool _syncing;

    private OptionButton _teamChoice = null!;
    private OptionButton _robotChoice = null!;
    private readonly List<int> _robotIds = new();
    private string _lastTeam = string.Empty;
    private int _lastRobotId = -1;
    private CheckButton _mqttEnabled = null!;
    private LineEdit _mqttHost = null!;
    private LineEdit _mqttPort = null!;
    private OptionButton _mqttRadarFormat = null!;
    private Button _loginButton = null!;
    private Label _loginStatus = null!;
    private OptionButton _clientRoleChoice = null!;
    private LineEdit _relayPort = null!;
    private Label _relayStatus = null!;
    private string _localInstanceId = "-";
    private int _connectedReplicas;
    private string _customControlOwnerId = string.Empty;

    public OptionButton ClientRoleChoice => _clientRoleChoice;
    public LineEdit RelayPortEdit => _relayPort;
    public Label RelayStatusLabel => _relayStatus;
    public Label LoginStatusLabel => _loginStatus;

    private OptionButton _fps = null!;
    private CheckButton _reverse = null!;
    private CheckButton _fullscreen = null!;
    private CheckButton _videoEnabled = null!;
    private OptionButton _videoDecoder = null!;
    private OptionButton _videoTransfer = null!;
    private LineEdit _videoBindAddress = null!;
    private LineEdit _videoPort = null!;
    private LineEdit _videoSourceAddress = null!;
    private Label _videoStatus = null!;
    private OptionButton _source = null!;
    private OptionButton _teamSyncMode = null!;

    public OptionButton TeamSyncModeChoice => _teamSyncMode;

    private readonly Dictionary<string, HSlider> _sliders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Label> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CheckButton> _toggles = new(StringComparer.Ordinal);

    private OptionButton _layoutTarget = null!;
    private HSlider _layoutScale = null!;
    private Label _layoutScaleValue = null!;
    private HSlider _layoutOpacity = null!;
    private Label _layoutOpacityValue = null!;
    private CheckButton _layoutVisible = null!;
    private Label _layoutOffsetInfo = null!;

    protected override void RegisterEventSubscriptions()
    {
        SubscribeRefresh<ActiveRobotChangedEvent>();
        SubscribeRefresh<VideoStatusUpdatedEvent>();
        SubscribeRefresh<ConnectionStatusChangedEvent>();
        SubscribeRefresh<SettingsChangedEvent>();
        SubscribeRefresh<DemoStateResetEvent>();
        Subscribe<MultiClientTopologyChangedEvent>(OnTopologyChanged);
        Subscribe<MultiClientControlLeaseChangedEvent>(OnLeaseChanged);
    }

    protected override void BuildContent()
    {
        _saveTimer = new Timer
        {
            Name = "SettingsSaveTimer",
            WaitTime = SaveDelaySeconds,
            OneShot = true,
            IgnoreTimeScale = true,
            ProcessMode = ProcessModeEnum.Always,
        };
        _saveTimer.Timeout += () => FlushSave();
        AddChild(_saveTimer);
        VisibilityChanged += OnSaveVisibilityChanged;

        var login = Body.GetNode<Control>("Login");
        TextAt(login, "连接 / 登录", new Rect2(16f, 6f, 318f, 30f), 21, UiKit.Accent);
        _mqttEnabled = CreateToggle(login, "启用 MQTT 实时通信", new Rect2(16f, 38f, 318f, 32f), "mqtt_enabled");

        _mqttHost = new LineEdit
        {
            PlaceholderText = "192.168.12.1",
            FocusMode = FocusModeEnum.All,
        };
        _mqttHost.AddThemeFontOverride("font", UiKit.Font());
        _mqttHost.AddThemeFontSizeOverride("font_size", 16);
        _mqttHost.TextSubmitted += _ => ApplyMqttNetworkFields();
        _mqttHost.FocusExited += ApplyMqttNetworkFields;
        login.AddChild(_mqttHost);
        UiKit.SetRect(_mqttHost, 16f, 76f, 224f, 34f);

        _mqttPort = new LineEdit
        {
            PlaceholderText = "3333",
            FocusMode = FocusModeEnum.All,
        };
        _mqttPort.AddThemeFontOverride("font", UiKit.Font());
        _mqttPort.AddThemeFontSizeOverride("font_size", 16);
        _mqttPort.TextSubmitted += _ => ApplyMqttNetworkFields();
        _mqttPort.FocusExited += ApplyMqttNetworkFields;
        login.AddChild(_mqttPort);
        UiKit.SetRect(_mqttPort, 248f, 76f, 86f, 34f);

        _teamChoice = ChoiceAt(login, new[] { "红方", "蓝方" }, new Rect2(16f, 118f, 120f, 36f), OnSelectTeam);
        _robotChoice = ChoiceAt(login, new[] { "等待机器人数据" }, new Rect2(142f, 118f, 192f, 36f));
        _mqttRadarFormat = ChoiceAt(login, new[] { "雷达 · 嵌套 (默认)", "雷达 · 扁平 (Packed)" }, new Rect2(16f, 162f, 318f, 36f), OnSelectRadarFormat);
        _loginButton = ButtonAt(login, "应用连接 / 切换机器人", new Rect2(16f, 206f, 318f, 38f), OnLogin);
        _loginStatus = TextAt(login, "未绑定", new Rect2(16f, 248f, 318f, 62f), 13, UiKit.Muted);
        _loginStatus.AddThemeConstantOverride("line_spacing", 1);
        _loginStatus.VerticalAlignment = VerticalAlignment.Top;
        _loginStatus.AutowrapMode = TextServer.AutowrapMode.Off;
        UiKit.SetRect(_loginStatus, 16f, 248f, 318f, 62f);

        _clientRoleChoice = ChoiceAt(
            login,
            new[] { "单机独立 (Standalone)", "主控主机 (Primary)", "副屏从机 (Secondary)" },
            new Rect2(16f, 316f, 224f, 34f),
            OnSelectClientRole);
        _clientRoleChoice.FitToLongestItem = false;
        _clientRoleChoice.ClipText = true;
        _clientRoleChoice.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        _clientRoleChoice.AddThemeFontSizeOverride("font_size", 14);
        var compactNormal = UiKit.CreateButtonStyle(new Color(0.07f, 0.09f, 0.12f, 0.9f), new Color(UiKit.Cyan, 0.5f));
        compactNormal.ContentMarginTop = 4;
        compactNormal.ContentMarginBottom = 4;
        compactNormal.ContentMarginLeft = 8;
        compactNormal.ContentMarginRight = 8;
        var compactHover = UiKit.CreateButtonStyle(new Color(0.11f, 0.13f, 0.17f, 0.95f), UiKit.Cyan);
        compactHover.ContentMarginTop = 4;
        compactHover.ContentMarginBottom = 4;
        compactHover.ContentMarginLeft = 8;
        compactHover.ContentMarginRight = 8;
        var compactPressed = UiKit.CreateButtonStyle(new Color(0.16f, 0.2f, 0.26f, 0.95f), UiKit.Cyan);
        compactPressed.ContentMarginTop = 4;
        compactPressed.ContentMarginBottom = 4;
        compactPressed.ContentMarginLeft = 8;
        compactPressed.ContentMarginRight = 8;
        var compactDisabled = UiKit.CreateButtonStyle(new Color(0.06f, 0.07f, 0.09f, 0.85f), new Color(UiKit.Dim, 0.4f));
        compactDisabled.ContentMarginTop = 4;
        compactDisabled.ContentMarginBottom = 4;
        compactDisabled.ContentMarginLeft = 8;
        compactDisabled.ContentMarginRight = 8;
        _clientRoleChoice.AddThemeStyleboxOverride("normal", compactNormal);
        _clientRoleChoice.AddThemeStyleboxOverride("hover", compactHover);
        _clientRoleChoice.AddThemeStyleboxOverride("pressed", compactPressed);
        _clientRoleChoice.AddThemeStyleboxOverride("disabled", compactDisabled);
        UiKit.SetRect(_clientRoleChoice, 16f, 316f, 224f, 34f);

        _relayPort = CreateLineEdit(login, "13333", new Rect2(248f, 316f, 86f, 34f), ApplyRelayPortField);
        _relayPort.AddThemeFontSizeOverride("font_size", 14);
        var compactEdit = UiKit.CreateStyle(new Color(0.06f, 0.08f, 0.11f, 0.9f), UiKit.Line);
        compactEdit.ContentMarginTop = 4;
        compactEdit.ContentMarginBottom = 4;
        compactEdit.ContentMarginLeft = 8;
        compactEdit.ContentMarginRight = 8;
        _relayPort.AddThemeStyleboxOverride("normal", compactEdit);
        UiKit.SetRect(_relayPort, 248f, 316f, 86f, 34f);

        _relayStatus = TextAt(login, string.Empty, new Rect2(16f, 354f, 318f, 54f), 13, UiKit.Muted);
        _relayStatus.AddThemeConstantOverride("line_spacing", 1);
        _relayStatus.VerticalAlignment = VerticalAlignment.Top;
        _relayStatus.AutowrapMode = TextServer.AutowrapMode.Off;
        UiKit.SetRect(_relayStatus, 16f, 354f, 318f, 54f);

        var performance = Body.GetNode<Control>("Performance");
        TextAt(performance, "性能 / 图传", new Rect2(16f, 8f, 328f, 28f), 21, UiKit.Accent);
        TextAt(performance, "帧率上限", new Rect2(16f, 40f, 96f, 34f), 17);
        _fps = ChoiceAt(performance, new[] { "30 FPS", "60 FPS", "120 FPS", "144 FPS", "240 FPS", "不限制" }, new Rect2(116f, 40f, 228f, 34f), OnSelectFps);
        _reverse = CreateToggle(performance, "反向图传", new Rect2(16f, 80f, 158f, 32f), "reverse_video");
        _fullscreen = CreateToggle(performance, "全屏显示", new Rect2(184f, 80f, 160f, 32f), "fullscreen");
        _videoEnabled = CreateToggle(performance, "图传接收 · UDP", new Rect2(16f, 118f, 328f, 32f), "video_enabled");
        _videoDecoder = ChoiceAt(performance, new[] { "解码 · 自动（硬解优先）", "解码 · CUDA", "解码 · VAAPI (Linux)", "解码 · D3D11VA (Win)", "解码 · 软件" }, new Rect2(16f, 156f, 328f, 34f), OnSelectDecoder);
        _videoTransfer = ChoiceAt(performance, new[] { "传输 · 自动", "传输 · YUV", "传输 · RGBA", "传输 · GPU 直通 (CUDA)" }, new Rect2(16f, 196f, 328f, 34f), OnSelectTransfer);
        TextAt(performance, "监听地址 (IPv4)", new Rect2(16f, 236f, 224f, 22f), 14, UiKit.Muted);
        TextAt(performance, "UDP 端口", new Rect2(248f, 236f, 96f, 22f), 14, UiKit.Muted);
        _videoBindAddress = CreateLineEdit(performance, "0.0.0.0", new Rect2(16f, 260f, 224f, 34f), ApplyVideoNetworkFields);
        _videoPort = CreateLineEdit(performance, "3334", new Rect2(248f, 260f, 96f, 34f), ApplyVideoNetworkFields);
        TextAt(performance, "来源过滤 IPv4（留空不限）", new Rect2(16f, 300f, 328f, 22f), 14, UiKit.Muted);
        _videoSourceAddress = CreateLineEdit(performance, "留空接收任意来源", new Rect2(16f, 324f, 328f, 34f), ApplyVideoNetworkFields);
        _videoStatus = TextAt(performance, string.Empty, new Rect2(16f, 364f, 328f, 46f), 13, UiKit.Muted);
        _videoStatus.AutowrapMode = TextServer.AutowrapMode.WordSmart;

        var hardware = Body.GetNode<Control>("Hardware");
        TextAt(hardware, "硬件设置", new Rect2(16f, 8f, 328f, 34f), 22, UiKit.Accent);
        CreateSlider(hardware, "sensitivity", "控制灵敏度", 56f);
        CreateSlider(hardware, "volume", "音量", 148f);
        CreateSlider(hardware, "effect_volume", "音效音量", 240f);

        var uiSection = Body.GetNode<Control>("Interface");
        TextAt(uiSection, "UI / 操作设置", new Rect2(16f, 8f, 358f, 34f), 22, UiKit.Accent);
        _toggles["show_crosshair"] = CreateToggle(uiSection, "显示准心", new Rect2(16f, 50f, 358f, 34f), "show_crosshair");
        _toggles["show_minimap"] = CreateToggle(uiSection, "显示小地图", new Rect2(16f, 94f, 358f, 34f), "show_minimap");
        _toggles["show_custom_ui"] = CreateToggle(uiSection, "显示自定义 UI", new Rect2(16f, 138f, 358f, 34f), "show_custom_ui");
        ButtonAt(uiSection, "清除自定义 UI", new Rect2(16f, 184f, 358f, 36f), OnRequestClear);
        TextAt(uiSection, "键鼠控制来源（仅保存本地偏好）", new Rect2(16f, 234f, 358f, 30f), 17, UiKit.Muted);
        _source = ChoiceAt(uiSection, new[] { "官方客户端", "自定义客户端" }, new Rect2(16f, 274f, 358f, 40f), OnSelectSource);
        TextAt(uiSection, "跨车战术协同（赛场仅用 MapClick）", new Rect2(16f, 322f, 358f, 24f), 15, UiKit.Muted);
        _teamSyncMode = ChoiceAt(
            uiSection,
            new[] { "关闭 (Off)", "官方地图宏 (MapClick · 合规)", "训练场局域网 (LanHub)" },
            new Rect2(16f, 348f, 358f, 36f),
            OnSelectTeamSyncMode);

        var layoutSection = Body.GetNode<Control>("Layout");
        TextAt(layoutSection, "布局设置", new Rect2(16f, 8f, 328f, 32f), 22, UiKit.Accent);
        ButtonAt(layoutSection, "进入 HUD 实时拖拽编辑", new Rect2(16f, 46f, 328f, 38f), () => LayoutEditRequested?.Invoke());

        var layoutNames = new string[HudElementIds.All.Length];
        for (var i = 0; i < HudElementIds.All.Length; i++)
        {
            layoutNames[i] = HudElementIds.All[i].Label;
        }
        _layoutTarget = ChoiceAt(layoutSection, layoutNames, new Rect2(16f, 94f, 328f, 34f), _ => SyncLayoutControls());

        TextAt(layoutSection, "缩放比例", new Rect2(16f, 138f, 200f, 24f), 16);
        _layoutScaleValue = TextAt(layoutSection, "100%", new Rect2(224f, 138f, 120f, 24f), 16, UiKit.Cyan, HorizontalAlignment.Right);
        _layoutScale = new HSlider
        {
            MinValue = Math.Round(HudElementLayout.MinScale * 100f),
            MaxValue = Math.Round(HudElementLayout.MaxScale * 100f),
            Step = 1,
            Value = 100,
            FocusMode = FocusModeEnum.All,
        };
        _layoutScale.ValueChanged += OnLayoutScaleChanged;
        _layoutScale.DragEnded += _ => FlushSave();
        layoutSection.AddChild(_layoutScale);
        UiKit.SetRect(_layoutScale, 16f, 166f, 328f, 24f);

        TextAt(layoutSection, "不透明度", new Rect2(16f, 198f, 200f, 24f), 16);
        _layoutOpacityValue = TextAt(layoutSection, "100%", new Rect2(224f, 198f, 120f, 24f), 16, UiKit.Cyan, HorizontalAlignment.Right);
        _layoutOpacity = new HSlider
        {
            MinValue = Math.Round(HudElementLayout.MinOpacity * 100f),
            MaxValue = Math.Round(HudElementLayout.MaxOpacity * 100f),
            Step = 1,
            Value = 100,
            FocusMode = FocusModeEnum.All,
        };
        _layoutOpacity.ValueChanged += OnLayoutOpacityChanged;
        _layoutOpacity.DragEnded += _ => FlushSave();
        layoutSection.AddChild(_layoutOpacity);
        UiKit.SetRect(_layoutOpacity, 16f, 226f, 328f, 24f);

        _layoutVisible = new CheckButton { Text = "显示该模块", ButtonPressed = true, FocusMode = FocusModeEnum.All };
        _layoutVisible.AddThemeFontOverride("font", UiKit.Font());
        _layoutVisible.AddThemeFontSizeOverride("font_size", 16);
        _layoutVisible.Toggled += OnLayoutVisibleToggled;
        layoutSection.AddChild(_layoutVisible);
        UiKit.SetRect(_layoutVisible, 16f, 258f, 328f, 34f);

        _layoutOffsetInfo = TextAt(layoutSection, "偏移: (0, 0)", new Rect2(16f, 298f, 328f, 24f), 14, UiKit.Muted);
        ButtonAt(layoutSection, "重置当前模块", new Rect2(16f, 330f, 158f, 36f), OnResetCurrentLayout);
        ButtonAt(layoutSection, "全部重置", new Rect2(186f, 330f, 158f, 36f), OnResetAllLayouts);

        ButtonAt(Body, "保存设置", new Rect2(1530f, 498f, 188f, 36f), () => FlushSave(force: true));
        ButtonAt(Body, "重新读取", new Rect2(1732f, 498f, 188f, 36f), OnLoad);
    }

    protected override Control? GetInitialFocusControl() => _mqttEnabled;

    private static LineEdit CreateLineEdit(Control parent, string placeholder, Rect2 bounds, Action onCommit)
    {
        var edit = new LineEdit
        {
            PlaceholderText = placeholder,
            FocusMode = FocusModeEnum.All,
        };
        edit.AddThemeFontOverride("font", UiKit.Font());
        edit.AddThemeFontSizeOverride("font_size", 16);
        edit.AddThemeStyleboxOverride("focus", UiKit.CreateFocusStyle());
        edit.TextSubmitted += _ => onCommit();
        edit.FocusExited += onCommit;
        parent.AddChild(edit);
        UiKit.SetRect(edit, bounds.Position.X, bounds.Position.Y, bounds.Size.X, bounds.Size.Y);
        return edit;
    }

    private CheckButton CreateToggle(Control parent, string title, Rect2 bounds, string key)
    {
        var control = new CheckButton
        {
            Text = title,
            FocusMode = FocusModeEnum.All,
        };
        control.AddThemeFontOverride("font", UiKit.Font());
        control.AddThemeFontSizeOverride("font_size", 18);
        control.Toggled += enabled => OnToggleSetting(enabled, key);
        parent.AddChild(control);
        UiKit.SetRect(control, bounds.Position.X, bounds.Position.Y, bounds.Size.X, bounds.Size.Y);
        return control;
    }

    private void CreateSlider(Control parent, string key, string title, float y)
    {
        TextAt(parent, title, new Rect2(16f, y, 250f, 28f), 18);
        _values[key] = TextAt(parent, string.Empty, new Rect2(266f, y, 62f, 28f), 18, UiKit.Cyan, HorizontalAlignment.Right);
        var control = new HSlider
        {
            MinValue = 0,
            MaxValue = 100,
            Step = 1,
            FocusMode = FocusModeEnum.All,
        };
        control.ValueChanged += val => OnSlideSetting((float)val, key);
        control.DragEnded += _ => FlushSave();
        parent.AddChild(control);
        UiKit.SetRect(control, 16f, y + 38f, 312f, 28f);
        _sliders[key] = control;
    }

    public override void Refresh()
    {
        if (Settings is null || Store is null)
        {
            return;
        }
        var cfg = Settings.Current;
        var state = Store.State;

        _syncing = true;
        _fps.Select(Math.Max(Array.IndexOf(FpsValues, cfg.FpsLimit), 0));
        _reverse.SetPressedNoSignal(cfg.ReverseVideo);
        _fullscreen.SetPressedNoSignal(cfg.Fullscreen);
        _videoEnabled.SetPressedNoSignal(cfg.VideoEnabled);
        _videoDecoder.Select(Math.Max(Array.IndexOf(UserSettingsData.ValidVideoDecoders, cfg.VideoDecoder), 0));
        _videoTransfer.Select(Math.Max(Array.IndexOf(UserSettingsData.ValidVideoTransfers, cfg.VideoTransfer), 0));
        if (!_videoBindAddress.HasFocus())
        {
            _videoBindAddress.Text = cfg.VideoBindAddress;
        }
        if (!_videoPort.HasFocus())
        {
            _videoPort.Text = cfg.VideoPort.ToString();
        }
        if (!_videoSourceAddress.HasFocus())
        {
            _videoSourceAddress.Text = cfg.VideoSourceAddress;
        }
        var videoLabel = state.VideoLabel ?? string.Empty;
        _videoStatus.Text = videoLabel.Contains("UDP", StringComparison.OrdinalIgnoreCase)
            ? videoLabel
            : $"{videoLabel} · UDP {cfg.VideoPort}";
        _source.Select(cfg.ControlSource == "自定义客户端" ? 1 : 0);

        _toggles["show_crosshair"].SetPressedNoSignal(cfg.ShowCrosshair);
        _toggles["show_minimap"].SetPressedNoSignal(cfg.ShowMinimap);
        _toggles["show_custom_ui"].SetPressedNoSignal(cfg.ShowCustomUi);

        _sliders["sensitivity"].SetValueNoSignal(cfg.Sensitivity);
        _sliders["volume"].SetValueNoSignal(cfg.Volume);
        _sliders["effect_volume"].SetValueNoSignal(cfg.EffectVolume);
        foreach (var pair in _sliders)
        {
            _values[pair.Key].Text = $"{pair.Value.Value:F0}{(pair.Key != "sensitivity" ? "%" : string.Empty)}";
        }

        _mqttEnabled.SetPressedNoSignal(cfg.MqttEnabled);
        if (!_mqttHost.HasFocus())
        {
            _mqttHost.Text = cfg.MqttHost;
        }
        if (!_mqttPort.HasFocus())
        {
            _mqttPort.Text = cfg.MqttPort.ToString();
        }
        _mqttRadarFormat.Select(Math.Max(Array.IndexOf(UserSettingsData.ValidRadarWireFormats, cfg.MqttRadarWireFormat), 0));
        _loginButton.Text = cfg.MqttEnabled ? "应用 MQTT 连接" : "应用配置";

        var teamCode = state.ActiveTeam.ToCode();
        if (_lastTeam != teamCode || _lastRobotId != state.ActiveRobotId || _robotIds.Count == 0)
        {
            _teamChoice.Select(state.ActiveTeam == TeamSide.Red ? 0 : 1);
            PopulateRobots();
            _lastTeam = teamCode;
            _lastRobotId = state.ActiveRobotId;
        }
        SyncLayoutControls();

        var teamLabel = state.ActiveTeam.ToDisplayTitle();
        _loginStatus.Text = $"{state.ConnectionLabel}\nBroker: {cfg.MqttHost}:{cfg.MqttPort} · ClientID: {cfg.MqttClientId}\n当前 {teamLabel} {state.ActiveRobotId}号（控制来源只保存本地）";

        _clientRoleChoice.Select((int)cfg.ClientRole);
        if (!_relayPort.HasFocus())
        {
            _relayPort.Text = cfg.RelayPort.ToString();
        }
        var roleSummary = cfg.ClientRole switch
        {
            ClientRole.Primary => $"主控监听 {cfg.RelayHost}:{cfg.RelayPort} · 副端 {_connectedReplicas}",
            ClientRole.Secondary => $"副屏连接 {cfg.RelayHost}:{cfg.RelayPort}",
            _ => $"单机模式 · 中继端口 {cfg.RelayPort}",
        };
        var ownerDisplay = string.IsNullOrWhiteSpace(_customControlOwnerId) ? "-" : _customControlOwnerId;
        _relayStatus.Text = $"会话 ID: {_localInstanceId} · 控制权: {ownerDisplay}\n{roleSummary}";
        _teamSyncMode.Select((int)cfg.TeamSyncMode);
        _syncing = false;
    }

    public void SetMultiClientIdentity(string instanceId)
    {
        _localInstanceId = string.IsNullOrWhiteSpace(instanceId) ? "-" : instanceId;
        RefreshIfReady();
    }

    private void OnTopologyChanged(MultiClientTopologyChangedEvent e)
    {
        _connectedReplicas = e.ConnectedReplicas;
        if (!string.IsNullOrEmpty(e.CustomControlOwnerId))
        {
            _customControlOwnerId = e.CustomControlOwnerId;
        }
        RefreshIfReady();
    }

    private void OnLeaseChanged(MultiClientControlLeaseChangedEvent e)
    {
        _customControlOwnerId = e.OwnerInstanceId;
        RefreshIfReady();
    }

    private void OnSelectClientRole(long index)
    {
        if (_syncing || Settings is null || index < 0 || index > (long)ClientRole.Secondary)
        {
            return;
        }
        Settings.Current.ClientRole = (ClientRole)index;
        ApplyAndScheduleSave();
    }

    private void ApplyRelayPortField()
    {
        if (_syncing || Settings is null)
        {
            return;
        }
        if (!int.TryParse(_relayPort.Text.Trim(), out var port) || port < 1 || port > 65535)
        {
            SetFeedback("中继端口须在 1..65535。", isError: true);
            return;
        }
        Settings.Current.RelayPort = port;
        ApplyAndScheduleSave();
    }

    private void PopulateRobots()
    {
        if (Store is null)
        {
            return;
        }
        _robotIds.Clear();
        _robotChoice.Clear();
        var side = _teamChoice.Selected == 0 ? TeamSide.Red : TeamSide.Blue;
        var team = Store.State.GetTeam(side);
        foreach (var robot in team.Robots)
        {
            _robotIds.Add(robot.Id);
            _robotChoice.AddItem($"{robot.Id}号 · {robot.Title}");
        }
        var selected = _robotIds.IndexOf(Store.State.ActiveRobotId);
        if (selected >= 0)
        {
            _robotChoice.Select(selected);
        }
    }

    private void OnSelectTeam(long _)
    {
        if (!_syncing && Store is not null)
        {
            PopulateRobots();
        }
    }

    private void OnLogin()
    {
        if (Settings is null)
        {
            return;
        }
        var index = _robotChoice.Selected;
        if (index < 0 || index >= _robotIds.Count)
        {
            SetFeedback("请选择有效机器人。", isError: true);
            return;
        }
        var robotId = _robotIds[index];
        var side = _teamChoice.Selected == 0 ? TeamSide.Red : TeamSide.Blue;
        if (Settings.Current.MqttEnabled)
        {
            if (robotId == 2)
            {
                SetFeedback("RM2027 协议已将 2 号设为保留位，请选择 1/3/4/6/7 号机器人。", isError: true);
                return;
            }
            if (!TryApplyMqttNetworkInputs(out var error))
            {
                SetFeedback(error, isError: true);
                return;
            }
            var clientId = side == TeamSide.Blue ? (robotId + 100).ToString() : robotId.ToString();
            Settings.Current.MqttClientId = clientId;
            ApplyAndScheduleSave();
            FlushSave(force: true);
            SetFeedback($"已应用 MQTT 连接：{Settings.Current.MqttHost}:{Settings.Current.MqttPort} (ID {clientId})");
            return;
        }
        RunCommand(c => c.SelectLogin(robotId, side));
    }

    private void ApplyMqttNetworkFields()
    {
        if (_syncing || Settings is null)
        {
            return;
        }
        if (TryApplyMqttNetworkInputs(out var error))
        {
            ApplyAndScheduleSave();
        }
        else
        {
            SetFeedback(error, isError: true);
        }
    }

    private bool TryApplyMqttNetworkInputs(out string error)
    {
        error = string.Empty;
        if (Settings is null)
        {
            return false;
        }
        var host = _mqttHost.Text.Trim();
        if (!UserSettingsData.IsValidHost(host))
        {
            error = "MQTT 服务器地址无效。";
            return false;
        }
        if (!int.TryParse(_mqttPort.Text.Trim(), out var port) || port < 1 || port > 65535)
        {
            error = "MQTT 端口须在 1..65535。";
            return false;
        }
        Settings.Current.MqttHost = host;
        Settings.Current.MqttPort = port;
        return true;
    }

    private void OnSelectRadarFormat(long index)
    {
        if (_syncing || Settings is null || index < 0 || index >= UserSettingsData.ValidRadarWireFormats.Length)
        {
            return;
        }
        Settings.Current.MqttRadarWireFormat = UserSettingsData.ValidRadarWireFormats[index];
        ApplyAndScheduleSave();
    }

    private void OnToggleSetting(bool enabled, string key)
    {
        if (_syncing || Settings is null)
        {
            return;
        }
        var cfg = Settings.Current;
        switch (key)
        {
            case "show_crosshair": cfg.ShowCrosshair = enabled; break;
            case "show_minimap":
                cfg.ShowMinimap = enabled;
                cfg.GetHudLayout(HudElementIds.Minimap).Visible = enabled;
                break;
            case "show_custom_ui": cfg.ShowCustomUi = enabled; break;
            case "fullscreen": cfg.Fullscreen = enabled; break;
            case "reverse_video": cfg.ReverseVideo = enabled; break;
            case "video_enabled": cfg.VideoEnabled = enabled; break;
            case "mqtt_enabled":
                if (enabled && !TryApplyMqttNetworkInputs(out var err))
                {
                    _mqttEnabled.SetPressedNoSignal(false);
                    SetFeedback(err, isError: true);
                    return;
                }
                cfg.MqttEnabled = enabled;
                break;
        }
        ApplyAndScheduleSave();
    }

    private void OnSlideSetting(float value, string key)
    {
        if (_syncing || Settings is null)
        {
            return;
        }
        var cfg = Settings.Current;
        switch (key)
        {
            case "sensitivity": cfg.Sensitivity = value; break;
            case "volume": cfg.Volume = value; break;
            case "effect_volume": cfg.EffectVolume = value; break;
        }
        ApplyAndScheduleSave();
    }

    private void OnSelectFps(long index)
    {
        if (_syncing || Settings is null || index < 0 || index >= FpsValues.Length)
        {
            return;
        }
        Settings.Current.FpsLimit = FpsValues[index];
        ApplyAndScheduleSave();
    }

    private void OnSelectDecoder(long index)
    {
        if (_syncing || Settings is null || index < 0 || index >= UserSettingsData.ValidVideoDecoders.Length)
        {
            return;
        }
        var cfg = Settings.Current;
        cfg.VideoDecoder = UserSettingsData.ValidVideoDecoders[index];
        if (cfg.VideoTransfer == "gpu" && cfg.VideoDecoder != "cuda")
        {
            cfg.VideoTransfer = "auto";
        }
        ApplyAndScheduleSave();
    }

    private void OnSelectTransfer(long index)
    {
        if (_syncing || Settings is null || index < 0 || index >= UserSettingsData.ValidVideoTransfers.Length)
        {
            return;
        }
        var cfg = Settings.Current;
        var selected = UserSettingsData.ValidVideoTransfers[index];
        if (selected == "gpu" && cfg.VideoDecoder != "cuda")
        {
            _syncing = true;
            _videoTransfer.Select(Math.Max(Array.IndexOf(UserSettingsData.ValidVideoTransfers, cfg.VideoTransfer), 0));
            _syncing = false;
            SetFeedback("GPU 直通需要明确选择 CUDA 解码器。", isError: true);
            return;
        }
        cfg.VideoTransfer = selected;
        ApplyAndScheduleSave();
    }

    private void ApplyVideoNetworkFields()
    {
        if (_syncing || Settings is null)
        {
            return;
        }
        if (TryApplyVideoNetworkInputs(out var error))
        {
            ApplyAndScheduleSave();
        }
        else
        {
            SetFeedback(error, isError: true);
        }
    }

    private bool TryApplyVideoNetworkInputs(out string error)
    {
        error = string.Empty;
        if (Settings is null)
        {
            return false;
        }
        var bind = _videoBindAddress.Text.Trim();
        if (!UserSettingsData.IsValidIpv4(bind))
        {
            error = "图传监听地址须为有效 IPv4（如 0.0.0.0）。";
            return false;
        }
        if (!int.TryParse(_videoPort.Text.Trim(), out var port) || port < 1 || port > 65535)
        {
            error = "图传 UDP 端口须在 1..65535。";
            return false;
        }
        var source = _videoSourceAddress.Text.Trim();
        if (!string.IsNullOrEmpty(source) && !UserSettingsData.IsValidIpv4(source))
        {
            error = "图传来源过滤地址须为空或有效 IPv4。";
            return false;
        }
        Settings.Current.VideoBindAddress = bind;
        Settings.Current.VideoPort = port;
        Settings.Current.VideoSourceAddress = source;
        return true;
    }

    private void OnSelectSource(long index)
    {
        if (_syncing || Settings is null)
        {
            return;
        }
        Settings.Current.ControlSource = index == 0 ? "官方客户端" : "自定义客户端";
        ApplyAndScheduleSave();
    }

    private void OnSelectTeamSyncMode(long index)
    {
        if (_syncing || Settings is null || index < 0 || index > (long)TeamSyncMode.LanHub)
        {
            return;
        }
        Settings.Current.TeamSyncMode = (TeamSyncMode)index;
        ApplyAndScheduleSave();
    }

    private string SelectedLayoutId()
    {
        var idx = Math.Clamp(_layoutTarget.Selected, 0, HudElementIds.All.Length - 1);
        return HudElementIds.All[idx].Id;
    }

    private void SyncLayoutControls()
    {
        if (Settings is null || _layoutTarget is null)
        {
            return;
        }
        var wasSyncing = _syncing;
        _syncing = true;
        var selectedId = SelectedLayoutId();
        var layout = Settings.Current.GetHudLayout(selectedId);
        var isPanel = HudElementIds.IsPanelZone(selectedId);
        var isVisible = isPanel
            ? true
            : (selectedId == HudElementIds.Minimap
                ? (Settings.Current.ShowMinimap && layout.Visible)
                : layout.Visible);
        _layoutScale.SetValueNoSignal(Math.Round(layout.Scale * 100f));
        _layoutScaleValue.Text = $"{layout.Scale * 100f:F0}%";
        _layoutOpacity.SetValueNoSignal(Math.Round(layout.Opacity * 100f));
        _layoutOpacityValue.Text = $"{layout.Opacity * 100f:F0}%";
        _layoutVisible.Disabled = isPanel;
        _layoutVisible.Text = isPanel ? "快捷键唤醒" : "显示该模块";
        _layoutVisible.SetPressedNoSignal(isVisible);
        _layoutOffsetInfo.Text = $"位置偏移: ({layout.OffsetX:F0}, {layout.OffsetY:F0})";
        _syncing = wasSyncing;
    }

    private void OnLayoutScaleChanged(double value)
    {
        if (_syncing || Settings is null)
        {
            return;
        }
        var layout = Settings.Current.GetHudLayout(SelectedLayoutId());
        layout.Scale = (float)(value / 100.0);
        layout.Clamp();
        _layoutScaleValue.Text = $"{layout.Scale * 100f:F0}%";
        ApplyAndScheduleSave();
    }

    private void OnLayoutOpacityChanged(double value)
    {
        if (_syncing || Settings is null)
        {
            return;
        }
        var layout = Settings.Current.GetHudLayout(SelectedLayoutId());
        layout.Opacity = (float)(value / 100.0);
        layout.Clamp();
        _layoutOpacityValue.Text = $"{layout.Opacity * 100f:F0}%";
        ApplyAndScheduleSave();
    }

    private void OnLayoutVisibleToggled(bool pressed)
    {
        if (_syncing || Settings is null)
        {
            return;
        }
        var selectedId = SelectedLayoutId();
        if (HudElementIds.IsPanelZone(selectedId))
        {
            return;
        }
        Settings.Current.GetHudLayout(selectedId).Visible = pressed;
        if (selectedId == HudElementIds.Minimap)
        {
            Settings.Current.ShowMinimap = pressed;
        }
        ApplyAndScheduleSave();
    }

    private void OnResetCurrentLayout()
    {
        if (Settings is null)
        {
            return;
        }
        var selectedId = SelectedLayoutId();
        Settings.Current.ResetHudLayout(selectedId);
        if (selectedId == HudElementIds.Minimap)
        {
            Settings.Current.ShowMinimap = true;
        }
        SyncLayoutControls();
        ApplyAndScheduleSave();
    }

    private void OnResetAllLayouts()
    {
        if (Settings is null)
        {
            return;
        }
        Settings.Current.ResetAllHudLayouts();
        Settings.Current.ShowMinimap = true;
        SyncLayoutControls();
        ApplyAndScheduleSave();
    }

    private void ApplyAndScheduleSave()
    {
        if (Settings is null)
        {
            return;
        }
        if (!_savePending)
        {
            SetFeedback("设置已应用，等待自动保存。");
        }
        _savePending = true;
        _saveTimer.Start();
        Settings.NotifyChanged();
    }

    private void OnSaveVisibilityChanged()
    {
        if (!IsVisibleInTree())
        {
            FlushSave();
        }
    }

    public override void SetActive(bool active)
    {
        if (!active)
        {
            FlushSave();
        }
        base.SetActive(active);
    }

    protected override void RequestClose()
    {
        FlushSave();
        base.RequestClose();
    }

    public override void _ExitTree()
    {
        FlushSave();
        base._ExitTree();
    }

    public int FlushSave(bool force = false)
    {
        if (_saveTimer is not null && IsInstanceValid(_saveTimer))
        {
            _saveTimer.Stop();
        }
        if (Settings is null || (!_savePending && !force))
        {
            return 0;
        }
        var err = Settings.Save();
        _savePending = err != 0;
        SetFeedback(err == 0 ? "本地设置已保存；控制来源不发送。" : $"设置保存失败，错误 {err}。", isError: err != 0);
        return err;
    }

    private void OnLoad()
    {
        if (Settings is null)
        {
            return;
        }
        if (_saveTimer is not null && IsInstanceValid(_saveTimer))
        {
            _saveTimer.Stop();
        }
        _savePending = false;
        var err = Settings.Load();
        if (err == 0)
        {
            RefreshIfReady();
        }
        SetFeedback(err == 0 ? "已重新读取本地设置。" : $"设置读取失败，错误 {err}。", isError: err != 0);
    }

    private void OnRequestClear()
    {
        ClearRequested?.Invoke();
        SetFeedback("已请求主场景清除自定义 UI。");
    }
}
