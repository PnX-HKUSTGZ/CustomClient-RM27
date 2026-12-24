using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.App.Ui.Panels.Settings;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Settings;
using RmClient.Core.State;

namespace RmClient.App.Ui.Panels;

/// <summary>
/// Modular settings shell with a persistent left navigation rail, 6 flat category pages,
/// unified bottom action/status bar, and interactive hotkey capture coordination.
/// </summary>
public partial class SettingsPanel : TerminalPanel
{
    public const string PageMatch = "match";
    public const string PageControls = "controls";
    public const string PageVideo = "video";
    public const string PageNetwork = "network";
    public const string PageLayout = "layout";
    public const string PageHotkeys = "hotkeys";

    public event Action? ClearRequested;
    public event Action? LayoutEditRequested;

    private const double SaveDelaySeconds = 0.25;

    private Timer _saveTimer = null!;
    private bool _savePending;
    private string _localInstanceId = "-";
    private int _connectedReplicas;
    private string _customControlOwnerId = string.Empty;
    private RelayRuntimeState _relayState = RelayRuntimeState.Stopped;
    private ClientRole? _effectiveRole;
    private string _relayListenEndpoint = string.Empty;
    private string _relayError = string.Empty;

    private PanelContainer _navRail = null!;
    private Control _pageHost = null!;
    private Control _actionBar = null!;
    private Label _saveStatusLabel = null!;

    private readonly List<SettingsPageBase> _pages = new();
    private readonly Dictionary<string, SettingsPageBase> _pageById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (Button Button, ColorRect Indicator)> _navButtons = new(StringComparer.Ordinal);
    private string _activePageId = PageMatch;

    private MatchSettingsPage _matchPage = null!;
    private ControlsInterfaceSettingsPage _controlsPage = null!;
    private VideoSettingsPage _videoPage = null!;
    private NetworkMultiClientSettingsPage _networkPage = null!;
    private HudLayoutSettingsPage _layoutPage = null!;
    private HotkeysMacrosSettingsPage _hotkeysPage = null!;

    private string _captureTargetId = string.Empty;
    private Action<string>? _captureOnCaptured;
    private Action? _captureOnCancelled;

    public string ActivePageId => _activePageId;
    public bool IsInSubPage => !string.Equals(_activePageId, PageMatch, StringComparison.Ordinal);
    public bool IsCapturingHotkey => !string.IsNullOrEmpty(_captureTargetId);
    private bool _suppressSelfSettingsRefresh;
    private StyleBoxFlat? _navNormalStyle;
    private StyleBoxFlat? _navActiveStyle;
    private StyleBoxFlat? _navHoverStyle;
    private StyleBoxFlat? _navFocusStyle;

    // Forwarded properties for tests and external callers
    public OptionButton ClientRoleChoice => _networkPage.ClientRoleChoice;
    public LineEdit RelayPortEdit => _networkPage.RelayPortEdit;
    public Label RelayStatusLabel => _networkPage.RelayStatusLabel;
    public OptionButton TeamSyncModeChoice => _networkPage.TeamSyncModeChoice;
    public LineEdit MqttHostEdit => _networkPage.MqttHostEdit;
    public Label LoginStatusLabel => _matchPage.LoginStatusLabel;
    public OptionButton PerfShooterChoice => _matchPage.PerfShooterChoice;
    public OptionButton PerfChassisChoice => _matchPage.PerfChassisChoice;
    public OptionButton PerfSentryChoice => _matchPage.PerfSentryChoice;
    public Control NavRailControl => _navRail;
    public Control PageHostControl => _pageHost;
    public Control ActionBarControl => _actionBar;

    protected override void RegisterEventSubscriptions()
    {
        SubscribeRefresh<ActiveRobotChangedEvent>();
        SubscribeRefresh<MatchStageUpdatedEvent>();
        Subscribe<VideoStatusUpdatedEvent>(_ => RefreshVideoStatusIfVisible());
        SubscribeRefresh<ConnectionStatusChangedEvent>();
        Subscribe<SettingsChangedEvent>(_ =>
        {
            if (!_suppressSelfSettingsRefresh)
            {
                RefreshIfReady();
            }
        });
        SubscribeRefresh<PerformanceSelectionUpdatedEvent>();
        SubscribeRefresh<DemoStateResetEvent>();
        Subscribe<MultiClientTopologyChangedEvent>(OnTopologyChanged);
        Subscribe<MultiClientControlLeaseChangedEvent>(OnLeaseChanged);
    }

    protected override void BuildContent()
    {
        AddThemeStyleboxOverride(
            "panel",
            UiKit.CreateStyle(new Color(0.043f, 0.063f, 0.090f, 0.97f), new Color(0.45f, 0.62f, 0.74f, 0.34f), radius: 4));

        _saveTimer = new Timer
        {
            Name = "SettingsSaveTimer",
            WaitTime = SaveDelaySeconds,
            OneShot = true,
            IgnoreTimeScale = true,
            ProcessMode = ProcessModeEnum.Always,
        };
        _saveTimer.Timeout += OnSaveTimerTimeout;
        AddChild(_saveTimer);
        VisibilityChanged += OnSaveVisibilityChanged;

        BuildNavRail();
        BuildPageHost();
        BuildActionBar();

        var ctx = new SettingsPageContext
        {
            GetStore = () => Store,
            GetSettings = () => Settings,
            RunCommand = RunCommand,
            ScheduleSave = ApplyAndScheduleSave,
            FlushSave = FlushSave,
            SetFeedback = (msg, isError) => SetFeedback(msg, isError),
            NavigateToPage = SelectPage,
            RequestClearCustomUi = () => ClearRequested?.Invoke(),
            RequestLayoutEdit = () => LayoutEditRequested?.Invoke(),
            BeginKeyCapture = BeginKeyCapture,
            CancelKeyCapture = CancelKeyCapture,
            IsCapturingTarget = targetId => string.Equals(_captureTargetId, targetId, StringComparison.Ordinal),
            GetLocalInstanceId = () => _localInstanceId,
            GetConnectedReplicas = () => _connectedReplicas,
            GetCustomControlOwnerId = () => _customControlOwnerId,
            GetRelayState = () => _relayState,
            GetRelayListenEndpoint = () => _relayListenEndpoint,
            GetRelayError = () => _relayError,
            GetEffectiveRole = () => _effectiveRole,
            ClampHudOffset = (id, ox, oy, scale) => _layoutController?.ClampOffsetToViewport(id, ox, oy, scale) ?? new Vector2(ox, oy),
        };

        _matchPage = new MatchSettingsPage();
        _controlsPage = new ControlsInterfaceSettingsPage();
        _videoPage = new VideoSettingsPage();
        _networkPage = new NetworkMultiClientSettingsPage();
        _layoutPage = new HudLayoutSettingsPage();
        _hotkeysPage = new HotkeysMacrosSettingsPage();

        var orderedPages = new SettingsPageBase[]
        {
            _matchPage,
            _controlsPage,
            _videoPage,
            _networkPage,
            _layoutPage,
            _hotkeysPage,
        };

        _pages.Clear();
        _pageById.Clear();
        foreach (var page in orderedPages)
        {
            _pageHost.AddChild(page);
            page.Initialize(ctx);
            page.Visible = false;
            _pages.Add(page);
            _pageById[page.PageId] = page;
        }

        BuildNavButtons();
        SelectPage(PageMatch);
        UpdateSaveStatusBadge("已就绪 · 自动保存已启用", UiKit.Muted);
    }

    private void BuildNavRail()
    {
        _navRail = new PanelContainer
        {
            Name = "NavRail",
        };
        var style = UiKit.CreateStyle(new Color(0.055f, 0.082f, 0.118f, 0.96f), new Color(0.42f, 0.56f, 0.70f, 0.28f), radius: 4);
        style.ContentMarginLeft = 10;
        style.ContentMarginRight = 10;
        style.ContentMarginTop = 12;
        style.ContentMarginBottom = 12;
        _navRail.AddThemeStyleboxOverride("panel", style);
        Body.AddChild(_navRail);
        UiKit.SetRect(_navRail, 20f, 68f, 260f, 534f);
    }

    private void BuildNavButtons()
    {
        var list = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        list.AddThemeConstantOverride("separation", 12);
        _navRail.AddChild(list);

        _navButtons.Clear();
        foreach (var page in _pages)
        {
            var itemBox = new PanelContainer
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                CustomMinimumSize = new Vector2(0f, 74f),
            };
            var emptyStyle = new StyleBoxEmpty();
            itemBox.AddThemeStyleboxOverride("panel", emptyStyle);
            list.AddChild(itemBox);

            var capturedId = page.PageId;
            var btn = new Button
            {
                Name = $"Nav_{page.PageId}",
                Text = $"  {page.NavTitle}\n  {page.NavSubtitle}",
                Alignment = HorizontalAlignment.Left,
                FocusMode = FocusModeEnum.All,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                SizeFlagsVertical = SizeFlags.ExpandFill,
                ClipText = true,
            };
            btn.AddThemeFontOverride("font", UiKit.Font());
            btn.AddThemeFontSizeOverride("font_size", 15);
            btn.SetMeta("_ui_motion_button", true);
            btn.Pressed += () => SelectPage(capturedId);
            itemBox.AddChild(btn);

            var indicator = new ColorRect
            {
                Color = new Color(0.30f, 0.80f, 0.95f),
                CustomMinimumSize = new Vector2(4f, 0f),
                SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
                SizeFlagsVertical = SizeFlags.ExpandFill,
                MouseFilter = MouseFilterEnum.Ignore,
                Visible = false,
            };
            itemBox.AddChild(indicator);

            _navButtons[page.PageId] = (btn, indicator);
        }
    }

    private void BuildPageHost()
    {
        _pageHost = new Control
        {
            Name = "PageHost",
            ClipContents = true,
            MouseFilter = MouseFilterEnum.Pass,
        };
        Body.AddChild(_pageHost);
        UiKit.SetRect(_pageHost, 296f, 68f, 1544f, 534f);
    }

    private void BuildActionBar()
    {
        _actionBar = new Control
        {
            Name = "ActionBar",
            MouseFilter = MouseFilterEnum.Pass,
        };
        Body.AddChild(_actionBar);
        UiKit.SetRect(_actionBar, 20f, 612f, 1820f, 40f);

        _saveStatusLabel = TextAt(_actionBar, string.Empty, new Rect2(0f, 5f, 920f, 30f), 14, UiKit.Muted);

        var resetBtn = ButtonAt(_actionBar, "一键重置", new Rect2(1228f, 1f, 188f, 38f), OnRequestResetAll);
        ApplyActionButtonStyle(resetBtn, new Color(0.22f, 0.09f, 0.10f, 0.94f), new Color(0.28f, 0.12f, 0.13f, 0.98f), new Color(0.86f, 0.38f, 0.36f));

        var saveBtn = ButtonAt(_actionBar, "保存设置", new Rect2(1430f, 1f, 188f, 38f), () => FlushSave(force: true));
        ApplyActionButtonStyle(saveBtn, new Color(0.10f, 0.31f, 0.42f, 0.98f), new Color(0.14f, 0.39f, 0.52f, 1f), new Color(0.30f, 0.80f, 0.95f));

        var loadBtn = ButtonAt(_actionBar, "重新读取", new Rect2(1632f, 1f, 188f, 38f), OnLoad);
        ApplyActionButtonStyle(loadBtn, new Color(0.12f, 0.16f, 0.22f, 0.94f), new Color(0.16f, 0.22f, 0.29f, 0.98f), new Color(0.55f, 0.68f, 0.80f, 0.7f));
    }

    private static void ApplyActionButtonStyle(Button btn, Color bg, Color hoverBg, Color rail)
    {
        btn.AddThemeColorOverride("font_color", new Color(0.95f, 0.97f, 0.99f));
        btn.AddThemeColorOverride("font_hover_color", Colors.White);
        btn.AddThemeStyleboxOverride("normal", UiKit.CreateButtonStyle(bg, rail));
        btn.AddThemeStyleboxOverride("hover", UiKit.CreateButtonStyle(hoverBg, rail));
        btn.AddThemeStyleboxOverride("pressed", UiKit.CreateButtonStyle(bg.Darkened(0.25f), rail));
        btn.AddThemeStyleboxOverride("focus", UiKit.CreateFocusStyle(new Color(0.30f, 0.80f, 0.95f)));
    }

    public void SelectPage(string pageId)
    {
        var resolvedId = _pageById.ContainsKey(pageId) ? pageId : PageMatch;
        if (_pageById.TryGetValue(_activePageId, out var prevPage) && _activePageId != resolvedId)
        {
            prevPage.OnDeactivated();
        }
        _activePageId = resolvedId;

        foreach (var page in _pages)
        {
            var active = string.Equals(page.PageId, resolvedId, StringComparison.Ordinal);
            page.Visible = active;
            if (active)
            {
                if (Settings is not null && Store is not null)
                {
                    page.Sync(Settings.Current, Store.State);
                }
                page.OnActivated();
            }
        }

        var brightCyan = new Color(0.30f, 0.80f, 0.95f);
        if (_navNormalStyle is null)
        {
            _navNormalStyle = UiKit.CreateStyle(new Color(0.07f, 0.098f, 0.138f, 0.82f), new Color(0.45f, 0.58f, 0.72f, 0.24f), radius: 4);
            _navActiveStyle = UiKit.CreateStyle(new Color(0.11f, 0.21f, 0.30f, 0.98f), brightCyan, radius: 4);
            _navHoverStyle = UiKit.CreateStyle(new Color(0.13f, 0.24f, 0.34f, 0.98f), brightCyan, radius: 4);
            _navFocusStyle = UiKit.CreateFocusStyle(brightCyan);
            foreach (var s in new[] { _navNormalStyle, _navActiveStyle, _navHoverStyle })
            {
                s.ContentMarginLeft = 14;
                s.ContentMarginRight = 10;
                s.ContentMarginTop = 8;
                s.ContentMarginBottom = 8;
            }
        }
        foreach (var (id, (btn, indicator)) in _navButtons)
        {
            var active = string.Equals(id, resolvedId, StringComparison.Ordinal);
            indicator.Visible = active;
            btn.AddThemeColorOverride("font_color", active ? Colors.White : new Color(0.76f, 0.82f, 0.88f));
            btn.AddThemeColorOverride("font_hover_color", Colors.White);
            var style = active ? _navActiveStyle : _navNormalStyle!;
            btn.AddThemeStyleboxOverride("normal", style);
            btn.AddThemeStyleboxOverride("hover", _navHoverStyle!);
            btn.AddThemeStyleboxOverride("pressed", style);
            btn.AddThemeStyleboxOverride("focus", _navFocusStyle!);
        }
    }

    public void ShowHome() => SelectPage(PageMatch);

    public void OpenSubPage(string pageId) => SelectPage(pageId);

    public SettingsPageBase? GetPage(string pageId) => _pageById.TryGetValue(pageId, out var page) ? page : null;

    protected override Control? GetInitialFocusControl() =>
        _pageById.TryGetValue(_activePageId, out var page) ? page.GetInitialFocusControl() : null;

    public override void Refresh()
    {
        if (Settings is null || Store is null)
        {
            return;
        }
        var cfg = Settings.Current;
        var state = Store.State;
        foreach (var page in _pages)
        {
            page.Sync(cfg, state);
        }
        if (_pageById.TryGetValue(_activePageId, out var activePage))
        {
            activePage.ForceLayoutNow();
        }
    }

    private void RefreshVideoStatusIfVisible()
    {
        if (!IsVisibleInTree() || Store is null || Settings is null || _videoPage is null)
        {
            return;
        }
        _videoPage.RefreshVideoStatus(Store.State.VideoLabel, Settings.Current.VideoPort);
    }

    private void OnSaveTimerTimeout() => FlushSave();

    public void SetLayoutController(Hud.HudLayoutController? controller) => _layoutController = controller;

    private Hud.HudLayoutController? _layoutController;

    public void SetMultiClientIdentity(string instanceId)
    {
        _localInstanceId = string.IsNullOrWhiteSpace(instanceId) ? "-" : instanceId;
        RefreshIfReady();
    }

    private void OnTopologyChanged(MultiClientTopologyChangedEvent e)
    {
        _effectiveRole = e.Role;
        _connectedReplicas = e.ConnectedReplicas;
        _relayState = e.RelayState;
        _relayListenEndpoint = e.ListenEndpoint;
        _relayError = e.RelayError;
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

    public void BeginKeyCapture(string targetId, Action<string> onCaptured, Action? onCancelled)
    {
        if (!string.IsNullOrEmpty(_captureTargetId) && _captureTargetId != targetId)
        {
            CancelKeyCapture();
        }
        _captureTargetId = targetId;
        _captureOnCaptured = onCaptured;
        _captureOnCancelled = onCancelled;
    }

    public void CancelKeyCapture()
    {
        CancelKeyCaptureCore(invokeCallback: true);
    }

    private void CancelKeyCaptureCore(bool invokeCallback)
    {
        if (string.IsNullOrEmpty(_captureTargetId))
        {
            return;
        }
        var cancelCallback = _captureOnCancelled;
        _captureTargetId = string.Empty;
        _captureOnCaptured = null;
        _captureOnCancelled = null;
        if (invokeCallback)
        {
            cancelCallback?.Invoke();
        }
    }

    public bool TryHandleKeyCapture(InputEventKey keyEvent)
    {
        if (!IsCapturingHotkey)
        {
            return false;
        }
        if (!keyEvent.Pressed)
        {
            return true;
        }

        var key = keyEvent.PhysicalKeycode != Key.None ? keyEvent.PhysicalKeycode : keyEvent.Keycode;
        if (HotkeyFormatter.IsModifierOnly(key))
        {
            return true;
        }
        if (key == Key.Escape)
        {
            CancelKeyCapture();
            return true;
        }
        if (!HotkeyFormatter.TryFormatKeyEvent(keyEvent, out var canonical))
        {
            CancelKeyCapture();
            SetFeedback("不支持将该按键绑定为快捷键。", isError: true);
            return true;
        }

        var capturedCallback = _captureOnCaptured;
        _captureTargetId = string.Empty;
        _captureOnCaptured = null;
        _captureOnCancelled = null;
        capturedCallback?.Invoke(canonical);
        return true;
    }

    private void OnRequestResetAll()
    {
        if (Store is not null && Store.State.IsLiveMode && Store.State.CurrentStage > 2)
        {
            SetFeedback("仅可在自由、准备或 15s 自检阶段使用一键重置。", isError: true);
            return;
        }
        AskConfirmation("确认一键重置界面、热键、HUD 布局与性能体系？（保留网络与图传配置）", ExecuteResetAll, confirmText: "确认重置");
    }

    private void ExecuteResetAll()
    {
        if (Settings is null)
        {
            return;
        }
        var cfg = Settings.Current;
        cfg.ResetUiAndControlDefaults();
        Settings.NotifyChanged();
        FlushSave(force: true);
        ClearRequested?.Invoke();
        var activeId = Store?.State.ActiveRobotId ?? 0;
        var localId = activeId >= 100 ? activeId - 100 : activeId;
        var isInfantry = localId is 3 or 4 or 5;
        var isHeavy = localId == 1;
        var hasPerfProfile = isInfantry || isHeavy;
        var canDispatchPerf = hasPerfProfile && (Store is null || !Store.State.IsLiveMode || Store.State.IsConnected);
        var sentryControl = (Store is { State.IsLiveMode: true } && Store.State.CurrentStage > 1)
            ? Store.State.PerformanceSelection.SentryControl
            : 0;
        var defaultPerf = isHeavy
            ? new PerformanceSelectionState(1, 0, sentryControl)
            : new PerformanceSelectionState(1, 1, sentryControl);
        var perfApplied = canDispatchPerf && _matchPage.ApplyPerformance(defaultPerf);
        RefreshIfReady();
        if (perfApplied)
        {
            SetFeedback("已一键重置界面、热键、HUD 布局与性能体系为默认值（保留网络与图传配置）。");
        }
        else if (!hasPerfProfile)
        {
            SetFeedback("已一键重置界面、热键与 HUD 布局为默认值（当前非步兵/重装，跳过性能体系下发；保留网络与图传配置）。");
        }
        else if (!canDispatchPerf)
        {
            SetFeedback("已一键重置界面、热键与 HUD 布局为默认值（当前未连接裁判系统，跳过性能体系下发；保留网络与图传配置）。");
        }
        else
        {
            SetFeedback("已一键重置界面、热键与 HUD 布局为默认值（性能体系下发未生效；保留网络与图传配置）。");
        }
    }

    private void ApplyAndScheduleSave()
    {
        if (Settings is null)
        {
            return;
        }
        if (!_savePending)
        {
            SetFeedback("设置已生效，等待自动保存。");
        }
        _savePending = true;
        UpdateSaveStatusBadge("● 有未保存更改 · 即将自动保存…", UiKit.Gold);
        _saveTimer.Start();
        _suppressSelfSettingsRefresh = true;
        try
        {
            Settings.NotifyChanged();
        }
        finally
        {
            _suppressSelfSettingsRefresh = false;
        }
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
            CancelKeyCapture();
            FlushSave();
        }
        base.SetActive(active);
    }

    protected override void RequestClose()
    {
        CancelKeyCapture();
        FlushSave();
        base.RequestClose();
    }

    public override void _ExitTree()
    {
        VisibilityChanged -= OnSaveVisibilityChanged;
        if (_saveTimer is not null && IsInstanceValid(_saveTimer))
        {
            _saveTimer.Timeout -= OnSaveTimerTimeout;
        }
        CancelKeyCaptureCore(invokeCallback: false);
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
        if (err == 0)
        {
            if (IsInsideTree())
            {
                UpdateSaveStatusBadge("● 已保存至本地配置", UiKit.Green);
                SetFeedback("本地设置已保存。");
            }
        }
        else
        {
            if (IsInsideTree())
            {
                UpdateSaveStatusBadge($"● 保存失败 (错误 {err})", UiKit.Red);
                SetFeedback($"设置保存失败，错误 {err}。", isError: true);
            }
        }
        return err;
    }

    private void OnLoad()
    {
        if (Settings is null)
        {
            return;
        }
        CancelKeyCapture();
        if (_saveTimer is not null && IsInstanceValid(_saveTimer))
        {
            _saveTimer.Stop();
        }
        var err = Settings.Load();
        if (err == 0)
        {
            _savePending = false;
            RefreshIfReady();
            UpdateSaveStatusBadge("● 已重新读取本地配置", UiKit.Cyan);
            SetFeedback("已重新读取本地设置。");
        }
        else if (err == (int)Error.FileNotFound)
        {
            UpdateSaveStatusBadge("● 尚无本地配置文件", UiKit.Gold);
            SetFeedback("未找到本地配置文件，保留当前设置。", isError: true);
        }
        else
        {
            UpdateSaveStatusBadge($"● 读取失败 (错误 {err})", UiKit.Red);
            SetFeedback($"设置读取失败，错误 {err}。", isError: true);
        }
    }

    private void UpdateSaveStatusBadge(string text, Color color)
    {
        if (_saveStatusLabel is null || !IsInstanceValid(_saveStatusLabel))
        {
            return;
        }
        UiKit.SetLabelText(_saveStatusLabel, text);
        _saveStatusLabel.AddThemeColorOverride("font_color", color);
    }
}
