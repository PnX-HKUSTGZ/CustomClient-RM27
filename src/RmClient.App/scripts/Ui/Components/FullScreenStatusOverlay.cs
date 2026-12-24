using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Commands;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Events.Tactical;
using RmClient.Core.Settings;
using RmClient.Core.State;

namespace RmClient.App.Ui.Components;

/// <summary>
/// Full-screen status overlay for pre-match stages (1/2/3), performance setup reminder,
/// video signal loss, respawn progress/actions (Y / F1), penalty warnings, and match settlement banner.
/// </summary>
public partial class FullScreenStatusOverlay : Control
{
    public event Action? ViewSettlementRequested;

    private TerminalStore? _store;
    private TerminalCommands? _commands;
    private UserSettingsService? _settings;
    private readonly List<IDisposable> _subscriptions = new();

    private Panel _preMatchPanel = null!;
    private StyleBoxFlat _preMatchStyle = null!;
    private Label _preMatchTitle = null!;
    private Label _preMatchCountdown = null!;
    private BeveledBar _preMatchBar = null!;
    private Label _preMatchSubtitle = null!;

    private Panel _perfTipBanner = null!;
    private Label _perfTipLabel = null!;

    private Panel _respawnCard = null!;
    private Label _respawnTitle = null!;
    private BeveledBar _respawnBar = null!;
    private Button _freeRespawnButton = null!;
    private Button _paidRespawnButton = null!;
    private Label _respawnTipLabel = null!;

    private Panel _deadNoticeBanner = null!;
    private Label _deadNoticeLabel = null!;

    private Panel _disconnectBanner = null!;
    private Label _disconnectLabel = null!;

    private Panel _videoLossBanner = null!;
    private Label _videoLossLabel = null!;

    private Panel _penaltyBanner = null!;
    private StyleBoxFlat _penaltyStyle = null!;
    private Label _penaltyLabel = null!;
    private double _penaltyRemaining;
    private bool _penaltyPersistent;
    private int _activePenaltyType;
    private int _activePenaltyCount;
    private int _activePenaltyEffectSeconds;
    private int _penaltyLastDisplayedSecond = -1;
    private int _lastRoundIndex = -1;
    private int _lastStage = -1;

    private Panel _settlementBanner = null!;
    private StyleBoxFlat _settlementStyle = null!;
    private Label _settlementTitle = null!;
    private Label _settlementReason = null!;
    private Button _viewSettlementButton = null!;

    private bool _built;

    public bool IsPreMatchVisible => _built && _preMatchPanel.Visible;
    public bool IsPerfTipVisible => _built && _perfTipBanner.Visible;
    public bool IsVideoLossVisible => _built && _videoLossBanner.Visible;
    public bool IsRespawnVisible => _built && _respawnCard.Visible;
    public bool IsDeadNoticeVisible => _built && _deadNoticeBanner.Visible;
    public bool IsDisconnectBannerVisible => _built && _disconnectBanner.Visible;
    public bool IsPenaltyVisible => _built && _penaltyBanner.Visible;
    public bool IsSettlementVisible => _built && _settlementBanner.Visible;

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SetProcess(false);
        BuildUi();
        Resized += LayoutElements;
    }

    public override void _ExitTree()
    {
        Resized -= LayoutElements;
        ClearSubscriptions();
    }

    public void Bind(TerminalStore store, TerminalCommands? commands, UserSettingsService? settings = null)
    {
        ClearSubscriptions();
        _store = store;
        _commands = commands;
        _settings = settings;
        BuildUi();

        var bus = store.Bus;
        _subscriptions.Add(bus.Subscribe<RobotRespawnStatusUpdatedEvent>(_ => RefreshRespawn()));
        _subscriptions.Add(bus.Subscribe<RobotHealthUpdatedEvent>(_ => RefreshRespawn()));
        _subscriptions.Add(bus.Subscribe<ActiveRobotChangedEvent>(_ => RefreshAll()));
        _subscriptions.Add(bus.Subscribe<PenaltyReceivedEvent>(OnPenaltyReceived));
        _subscriptions.Add(bus.Subscribe<ConnectionStatusChangedEvent>(_ => RefreshDisconnectAndVideoBanners()));
        _subscriptions.Add(bus.Subscribe<VideoStatusUpdatedEvent>(_ => RefreshDisconnectAndVideoBanners()));
        _subscriptions.Add(bus.Subscribe<ModuleStatusUpdatedEvent>(e =>
        {
            if (e.ModuleKey == "video")
            {
                RefreshDisconnectAndVideoBanners();
            }
        }));
        _subscriptions.Add(bus.Subscribe<MatchClockUpdatedEvent>(_ => RefreshPreMatchOverlay()));
        _subscriptions.Add(bus.Subscribe<MatchStageUpdatedEvent>(OnMatchStageUpdated));
        _subscriptions.Add(bus.Subscribe<PerformanceSelectionUpdatedEvent>(_ => RefreshPreMatchOverlay()));
        _subscriptions.Add(bus.Subscribe<TeamScoreUpdatedEvent>(_ => RefreshSettlement()));
        _subscriptions.Add(bus.Subscribe<DemoStateResetEvent>(_ => RefreshAll()));
        _subscriptions.Add(bus.Subscribe<SettingsChangedEvent>(_ =>
        {
            RefreshSettlementButtonText();
            RefreshPreMatchOverlay();
            RefreshDisconnectAndVideoBanners();
        }));
        RefreshAll();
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

        _preMatchPanel = new Panel();
        AddChild(_preMatchPanel);
        UiKit.SetRect(_preMatchPanel, 0f, 0f, 460f, 132f);
        _preMatchStyle = UiKit.CreateStyle(new Color(0.031f, 0.051f, 0.082f, 0.86f), UiKit.Cyan, radius: 4);
        _preMatchPanel.AddThemeStyleboxOverride("panel", _preMatchStyle);
        _preMatchPanel.Visible = false;
        _preMatchPanel.MouseFilter = MouseFilterEnum.Ignore;
        _preMatchTitle = UiKit.CreateLabel(_preMatchPanel, "准备阶段", new Rect2(16f, 10f, 428f, 28f), 20, UiKit.Cyan, HorizontalAlignment.Center);
        _preMatchCountdown = UiKit.CreateLabel(_preMatchPanel, "3:00", new Rect2(16f, 36f, 428f, 54f), 44, UiKit.Text, HorizontalAlignment.Center);
        _preMatchBar = new BeveledBar { Tint = UiKit.Gold, Ratio = 0f, Segment = 0f, MouseFilter = MouseFilterEnum.Ignore, Visible = false };
        _preMatchPanel.AddChild(_preMatchBar);
        UiKit.SetRect(_preMatchBar, 32f, 92f, 396f, 8f);
        _preMatchSubtitle = UiKit.CreateLabel(_preMatchPanel, string.Empty, new Rect2(16f, 102f, 428f, 22f), 14, UiKit.Muted, HorizontalAlignment.Center);

        _perfTipBanner = new Panel();
        AddChild(_perfTipBanner);
        UiKit.SetRect(_perfTipBanner, 0f, 0f, 460f, 38f);
        _perfTipBanner.AddThemeStyleboxOverride("panel", UiKit.CreateStyle(new Color(0.24f, 0.16f, 0.03f, 0.90f), UiKit.Gold, radius: 3));
        _perfTipBanner.Visible = false;
        _perfTipBanner.MouseFilter = MouseFilterEnum.Ignore;
        _perfTipLabel = UiKit.CreateLabel(_perfTipBanner, "▲ 尚未选择性能体系，请按 P 前往设置", new Rect2(12f, 4f, 436f, 30f), 16, UiKit.Gold.Lightened(0.2f), HorizontalAlignment.Center);

        _respawnCard = new Panel();
        AddChild(_respawnCard);
        UiKit.SetRect(_respawnCard, 0f, 0f, 480f, 184f);
        _respawnCard.AddThemeStyleboxOverride("panel", UiKit.CreateStyle(new Color(0.031f, 0.047f, 0.071f, 0.88f), UiKit.Red));
        _respawnCard.Visible = false;
        _respawnCard.MouseFilter = MouseFilterEnum.Stop;
        _respawnTitle = UiKit.CreateLabel(_respawnCard, "等待复活", new Rect2(16f, 10f, 448f, 34f), 22, UiKit.Red.Lightened(0.2f), HorizontalAlignment.Center);
        _respawnBar = new BeveledBar { Tint = UiKit.Gold, Ratio = 0f, Segment = 0f, MouseFilter = MouseFilterEnum.Ignore };
        _respawnCard.AddChild(_respawnBar);
        UiKit.SetRect(_respawnBar, 24f, 52f, 432f, 14f);

        _freeRespawnButton = UiKit.CreateButton(_respawnCard, "[Y] 免费复活", new Rect2(24f, 82f, 204f, 48f), () => _commands?.RequestRespawn(false));
        _paidRespawnButton = UiKit.CreateButton(_respawnCard, "[F1] 金币立即复活", new Rect2(252f, 82f, 204f, 48f), () => _commands?.RequestRespawn(true));
        _respawnTipLabel = UiKit.CreateLabel(
            _respawnCard,
            "提示：买活消耗金币较多请谨慎按键；免费复活读条满后按 Y 复活",
            new Rect2(16f, 142f, 448f, 30f),
            13,
            UiKit.Muted,
            HorizontalAlignment.Center);

        _deadNoticeBanner = new Panel();
        AddChild(_deadNoticeBanner);
        UiKit.SetRect(_deadNoticeBanner, 0f, 0f, 460f, 48f);
        _deadNoticeBanner.AddThemeStyleboxOverride("panel", UiKit.CreateStyle(new Color(0.18f, 0.04f, 0.05f, 0.88f), UiKit.Red));
        _deadNoticeBanner.Visible = false;
        _deadNoticeBanner.MouseFilter = MouseFilterEnum.Ignore;
        _deadNoticeLabel = UiKit.CreateLabel(_deadNoticeBanner, "已阵亡 / 罚下（等待裁判系统同步）", new Rect2(14f, 4f, 432f, 40f), 18, UiKit.Red.Lightened(0.22f), HorizontalAlignment.Center);

        _disconnectBanner = new Panel();
        AddChild(_disconnectBanner);
        UiKit.SetRect(_disconnectBanner, 0f, 0f, 520f, 44f);
        _disconnectBanner.AddThemeStyleboxOverride("panel", UiKit.CreateStyle(new Color(0.24f, 0.05f, 0.05f, 0.92f), UiKit.Red));
        _disconnectBanner.Visible = false;
        _disconnectBanner.MouseFilter = MouseFilterEnum.Ignore;
        _disconnectLabel = UiKit.CreateLabel(_disconnectBanner, "▲ 服务器连接已断开 · 正在自动重连", new Rect2(14f, 4f, 492f, 36f), 17, UiKit.Red.Lightened(0.28f), HorizontalAlignment.Center);

        _videoLossBanner = new Panel();
        AddChild(_videoLossBanner);
        UiKit.SetRect(_videoLossBanner, 0f, 0f, 460f, 40f);
        _videoLossBanner.AddThemeStyleboxOverride("panel", UiKit.CreateStyle(new Color(0.18f, 0.09f, 0.04f, 0.88f), UiKit.Gold));
        _videoLossBanner.Visible = false;
        _videoLossBanner.MouseFilter = MouseFilterEnum.Ignore;
        _videoLossLabel = UiKit.CreateLabel(_videoLossBanner, "▲ 图传信号丢失 · 等待视频流", new Rect2(14f, 4f, 432f, 32f), 16, UiKit.Gold.Lightened(0.24f), HorizontalAlignment.Center);

        _penaltyBanner = new Panel();
        AddChild(_penaltyBanner);
        UiKit.SetRect(_penaltyBanner, 0f, 0f, 580f, 54f);
        _penaltyStyle = UiKit.CreateStyle(new Color(0.26f, 0.14f, 0.03f, 0.92f), UiKit.Gold);
        _penaltyBanner.AddThemeStyleboxOverride("panel", _penaltyStyle);
        _penaltyBanner.Visible = false;
        _penaltyBanner.MouseFilter = MouseFilterEnum.Ignore;
        _penaltyLabel = UiKit.CreateLabel(_penaltyBanner, string.Empty, new Rect2(14f, 6f, 552f, 42f), 19, UiKit.Gold, HorizontalAlignment.Center);

        _settlementBanner = new Panel();
        AddChild(_settlementBanner);
        UiKit.SetRect(_settlementBanner, 0f, 0f, 620f, 172f);
        _settlementStyle = UiKit.CreateStyle(new Color(0.04f, 0.06f, 0.09f, 0.92f), UiKit.Cyan);
        _settlementBanner.AddThemeStyleboxOverride("panel", _settlementStyle);
        _settlementBanner.Visible = false;
        _settlementBanner.MouseFilter = MouseFilterEnum.Stop;
        _settlementTitle = UiKit.CreateLabel(_settlementBanner, "比赛结束", new Rect2(20f, 16f, 580f, 46f), 32, UiKit.Text, HorizontalAlignment.Center);
        _settlementReason = UiKit.CreateLabel(_settlementBanner, string.Empty, new Rect2(20f, 66f, 580f, 34f), 19, UiKit.Muted, HorizontalAlignment.Center);
        _viewSettlementButton = UiKit.CreateButton(_settlementBanner, "查看详细结算 [F8]", new Rect2(190f, 110f, 240f, 44f), () => ViewSettlementRequested?.Invoke());
        RefreshSettlementButtonText();

        LayoutElements();
    }

    private void LayoutElements()
    {
        if (!_built)
        {
            return;
        }
        var size = Size.X > 0f && Size.Y > 0f ? Size : new Vector2(2560f, 1440f);
        var topCursorY = 212f;

        _disconnectBanner.Position = new Vector2((size.X - _disconnectBanner.Size.X) * 0.5f, topCursorY);
        if (_disconnectBanner.Visible)
        {
            topCursorY += _disconnectBanner.Size.Y + 8f;
        }

        _videoLossBanner.Position = new Vector2((size.X - _videoLossBanner.Size.X) * 0.5f, topCursorY);
        if (_videoLossBanner.Visible)
        {
            topCursorY += _videoLossBanner.Size.Y + 8f;
        }

        _penaltyBanner.Position = new Vector2((size.X - _penaltyBanner.Size.X) * 0.5f, MathF.Max(topCursorY, 262f));

        var preMatchY = MathF.Max(size.Y * 0.24f, topCursorY + (_penaltyBanner.Visible ? 64f : 12f));
        _preMatchPanel.Position = new Vector2((size.X - _preMatchPanel.Size.X) * 0.5f, preMatchY);
        _perfTipBanner.Position = new Vector2((size.X - _perfTipBanner.Size.X) * 0.5f, preMatchY + _preMatchPanel.Size.Y + 10f);

        _respawnCard.Position = new Vector2((size.X - _respawnCard.Size.X) * 0.5f, size.Y * 0.60f);
        _deadNoticeBanner.Position = new Vector2((size.X - _deadNoticeBanner.Size.X) * 0.5f, size.Y * 0.65f);
        _settlementBanner.Position = new Vector2((size.X - _settlementBanner.Size.X) * 0.5f, (size.Y - _settlementBanner.Size.Y) * 0.38f);
    }

    public override void _Process(double delta)
    {
        if (_penaltyPersistent)
        {
            SetProcess(false);
            return;
        }
        if (_penaltyRemaining > 0.0)
        {
            _penaltyRemaining -= delta;
            if (_penaltyRemaining <= 0.0)
            {
                _penaltyRemaining = 0.0;
                if (_penaltyBanner.Visible)
                {
                    _penaltyBanner.Visible = false;
                    LayoutElements();
                }
                SetProcess(false);
                return;
            }
            var ceilSec = Math.Max(1, (int)Math.Ceiling(_penaltyRemaining));
            if (ceilSec != _penaltyLastDisplayedSecond)
            {
                _penaltyLastDisplayedSecond = ceilSec;
                UpdatePenaltyCountdownLabel();
            }
        }
        else
        {
            SetProcess(false);
        }
    }

    public void RefreshAll()
    {
        ClearPenaltyBanner();
        if (_store is not null)
        {
            _lastRoundIndex = _store.State.RoundIndex;
            _lastStage = _store.State.CurrentStage;
        }
        RefreshPreMatchOverlay();
        RefreshRespawn();
        RefreshDisconnectAndVideoBanners();
        RefreshSettlement();
        LayoutElements();
    }

    private void ClearPenaltyBanner()
    {
        _penaltyRemaining = 0.0;
        _penaltyPersistent = false;
        _activePenaltyType = 0;
        _activePenaltyCount = 0;
        _activePenaltyEffectSeconds = 0;
        _penaltyLastDisplayedSecond = -1;
        SetProcess(false);
        if (_built)
        {
            _penaltyBanner.Visible = false;
        }
    }

    private void OnMatchStageUpdated(MatchStageUpdatedEvent e)
    {
        if (_penaltyPersistent
            && ((_lastRoundIndex >= 0 && e.CurrentRound != _lastRoundIndex)
                || (_lastStage >= 4 && e.CurrentStage <= 1)))
        {
            ClearPenaltyBanner();
        }
        _lastRoundIndex = e.CurrentRound;
        _lastStage = e.CurrentStage;
        RefreshPreMatchOverlay();
        RefreshSettlement();
        LayoutElements();
    }

    private void RefreshPreMatchOverlay()
    {
        if (_store is null || !_built)
        {
            return;
        }
        var state = _store.State;
        var showStage = state.IsLiveMode && state.CurrentStage is 1 or 2 or 3;
        _preMatchPanel.Visible = showStage;

        if (showStage)
        {
            var remaining = Math.Max(state.RemainingSeconds, 0);
            if (state.CurrentStage == 1)
            {
                _preMatchPanel.Size = new Vector2(460f, 132f);
                _preMatchStyle.BorderColor = UiKit.Cyan;
                _preMatchStyle.BgColor = new Color(0.031f, 0.051f, 0.082f, 0.86f);
                _preMatchTitle.Text = "准备阶段";
                _preMatchTitle.AddThemeColorOverride("font_color", UiKit.Cyan);
                UiKit.SetRect(_preMatchTitle, 16f, 10f, 428f, 28f);
                _preMatchCountdown.Text = MatchTextFormatter.FormatClock(remaining);
                _preMatchCountdown.AddThemeFontSizeOverride("font_size", 46);
                _preMatchCountdown.AddThemeColorOverride("font_color", UiKit.Text);
                UiKit.SetRect(_preMatchCountdown, 16f, 38f, 428f, 56f);
                _preMatchBar.Visible = false;
                _preMatchSubtitle.Visible = true;
                _preMatchSubtitle.Text = "请确认机器人上线、检查模块并设置性能体系";
                UiKit.SetRect(_preMatchSubtitle, 16f, 100f, 428f, 22f);
            }
            else if (state.CurrentStage == 2)
            {
                _preMatchPanel.Size = new Vector2(460f, 138f);
                _preMatchStyle.BorderColor = UiKit.Gold;
                _preMatchStyle.BgColor = new Color(0.07f, 0.055f, 0.028f, 0.88f);
                _preMatchTitle.Text = "裁判系统 15s 自检中";
                _preMatchTitle.AddThemeColorOverride("font_color", UiKit.Gold);
                UiKit.SetRect(_preMatchTitle, 16f, 10f, 428f, 28f);
                _preMatchCountdown.Text = $"{remaining}s";
                _preMatchCountdown.AddThemeFontSizeOverride("font_size", 42);
                _preMatchCountdown.AddThemeColorOverride("font_color", UiKit.Gold.Lightened(0.22f));
                UiKit.SetRect(_preMatchCountdown, 16f, 36f, 428f, 50f);
                _preMatchBar.Visible = true;
                _preMatchBar.Tint = UiKit.Gold;
                _preMatchBar.Ratio = Math.Clamp(remaining / 15f, 0f, 1f);
                UiKit.SetRect(_preMatchBar, 32f, 92f, 396f, 8f);
                _preMatchSubtitle.Visible = true;
                _preMatchSubtitle.Text = "正在同步模块与上场状态";
                UiKit.SetRect(_preMatchSubtitle, 16f, 106f, 428f, 22f);
            }
            else
            {
                _preMatchPanel.Size = new Vector2(400f, 162f);
                var accent = remaining <= 3 ? UiKit.Red : UiKit.Gold;
                _preMatchStyle.BorderColor = accent;
                _preMatchStyle.BgColor = new Color(0.14f, 0.035f, 0.035f, 0.88f);
                _preMatchTitle.Text = "比赛倒计时";
                _preMatchTitle.AddThemeColorOverride("font_color", accent.Lightened(0.2f));
                UiKit.SetRect(_preMatchTitle, 16f, 12f, 368f, 28f);
                _preMatchCountdown.Text = remaining > 0 ? remaining.ToString() : "START";
                _preMatchCountdown.AddThemeFontSizeOverride("font_size", 82);
                _preMatchCountdown.AddThemeColorOverride("font_color", accent.Lightened(0.28f));
                UiKit.SetRect(_preMatchCountdown, 16f, 40f, 368f, 108f);
                _preMatchBar.Visible = false;
                _preMatchSubtitle.Visible = false;
            }
        }

        var needsPerfSetup = state.IsLiveMode
            && state.CurrentStage is 1 or 2
            && state.ActiveRobotId is 1 or 3 or 4 or 5
            && state.PerformanceSelection.Shooter == 0;
        _perfTipBanner.Visible = needsPerfSetup;
        if (needsPerfSetup)
        {
            var settingsKey = _settings?.Current.GetHotkey("settings") ?? "P";
            _perfTipLabel.Text = $"▲ 尚未选择性能体系，请按 {settingsKey} 前往设置";
        }

        LayoutElements();
    }

    private void RefreshDisconnectAndVideoBanners()
    {
        if (_store is null || !_built)
        {
            return;
        }
        var state = _store.State;
        var showDisconnect = state.IsLiveMode && !state.IsConnected;
        _disconnectBanner.Visible = showDisconnect;
        if (showDisconnect)
        {
            _disconnectLabel.Text = "▲ 服务器连接已断开 · 正在自动重连";
        }

        var videoEnabled = _settings?.Current.VideoEnabled ?? false;
        var videoOnline = state.Modules.TryGetValue("video", out var vLive) && vLive;
        var showVideoLoss = state.IsLiveMode && videoEnabled && !videoOnline;
        _videoLossBanner.Visible = showVideoLoss;
        if (showVideoLoss)
        {
            _videoLossLabel.Text = "▲ 图传信号丢失 · 等待视频流";
        }

        LayoutElements();
    }

    private void RefreshRespawn()
    {
        if (_store is null || !_built)
        {
            return;
        }
        var state = _store.State;
        var robot = state.GetActiveRobot();
        var showRespawnCard = state.IsPendingRespawn;
        var showDeadNotice = !showRespawnCard && robot is { IsDead: true };
        _respawnCard.Visible = showRespawnCard;
        _deadNoticeBanner.Visible = showDeadNotice;

        if (showDeadNotice)
        {
            var isRedCard = state.HasPenalty && state.LastPenalty.PenaltyType == 3;
            _deadNoticeLabel.Text = isRedCard
                ? "已罚下（红牌） · 等待裁判系统同步"
                : "已阵亡 / 罚下（等待裁判系统同步）";
            return;
        }

        if (!showRespawnCard)
        {
            return;
        }

        var offlineSuffix = robot is not null && !robot.Online ? " · 离线暂停中" : string.Empty;
        if (state.RespawnTotal > 0)
        {
            _respawnTitle.Text = $"复活读条 {state.RespawnProgress}/{state.RespawnTotal}{offlineSuffix}";
            _respawnBar.Ratio = Math.Clamp((float)state.RespawnProgress / state.RespawnTotal, 0f, 1f);
        }
        else
        {
            _respawnTitle.Text = $"机器人已战亡 · 等待复活{offlineSuffix}";
            _respawnBar.Ratio = 0f;
        }

        _freeRespawnButton.Disabled = _commands is null || (state.IsLiveMode && !state.CanFreeRespawn);
        _paidRespawnButton.Text = state.RespawnGoldCost > 0
            ? $"[F1] 立即复活 ({state.RespawnGoldCost} 金币)"
            : "[F1] 金币立即复活";
        _paidRespawnButton.Disabled = _commands is null || (state.IsLiveMode && !state.CanPayRespawn);
    }

    private void OnPenaltyReceived(PenaltyReceivedEvent e)
    {
        if (!_built)
        {
            return;
        }
        _activePenaltyType = e.PenaltyType;
        _activePenaltyCount = e.TotalPenaltyCount;
        _activePenaltyEffectSeconds = e.EffectSeconds;

        var isSevereRed = e.PenaltyType is 3 or 4;
        _penaltyStyle.BgColor = isSevereRed
            ? new Color(0.30f, 0.04f, 0.04f, 0.94f)
            : new Color(0.26f, 0.14f, 0.03f, 0.92f);
        _penaltyStyle.BorderColor = isSevereRed ? UiKit.Red : UiKit.Gold;
        _penaltyLabel.AddThemeColorOverride("font_color", isSevereRed ? UiKit.Red.Lightened(0.26f) : UiKit.Gold);

        if (e.PenaltyType == 3)
        {
            _penaltyPersistent = true;
            _penaltyRemaining = 0.0;
            _penaltyLastDisplayedSecond = -1;
            _penaltyLabel.Text = e.TotalPenaltyCount > 0
                ? $"▲ 红牌罚下 · 已被罚出本局比赛（累计 {e.TotalPenaltyCount} 次）"
                : "▲ 红牌罚下 · 已被罚出本局比赛（不可复活）";
            _penaltyBanner.Visible = true;
            SetProcess(false);
        }
        else
        {
            _penaltyPersistent = false;
            _penaltyRemaining = Math.Max(4.0, e.EffectSeconds);
            _penaltyLastDisplayedSecond = Math.Max(1, (int)Math.Ceiling(_penaltyRemaining));
            UpdatePenaltyCountdownLabel();
            _penaltyBanner.Visible = true;
            SetProcess(true);
        }

        LayoutElements();
        RefreshRespawn();
    }

    private void UpdatePenaltyCountdownLabel()
    {
        var typeName = MatchTextFormatter.FormatPenaltyType(_activePenaltyType);
        var remainingSec = Math.Max(1, (int)Math.Ceiling(_penaltyRemaining));
        var warnSuffix = _activePenaltyType == 1 && _activePenaltyCount >= 2 ? " · 再犯将罚下" : string.Empty;
        _penaltyLabel.Text = _activePenaltyEffectSeconds > 0
            ? $"{typeName} · 剩余 {remainingSec}s · 累计 {_activePenaltyCount} 次{warnSuffix}"
            : $"{typeName} · 累计 {_activePenaltyCount} 次{warnSuffix}";
    }

    private void RefreshSettlement()
    {
        if (_store is null || !_built)
        {
            return;
        }
        var state = _store.State;
        var show = state.CurrentStage == 5 && state.GameResult != 255;
        _settlementBanner.Visible = show;
        if (!show)
        {
            return;
        }
        var allyWon = (state.GameResult == 1 && state.ActiveTeam == TeamSide.Red)
                      || (state.GameResult == 2 && state.ActiveTeam == TeamSide.Blue);
        var title = state.GameResult switch
        {
            1 => allyWon ? "胜利 · 红方胜" : "失败 · 红方胜",
            2 => allyWon ? "胜利 · 蓝方胜" : "失败 · 蓝方胜",
            _ => "比赛平局",
        };
        var reason = MatchTextFormatter.FormatEndReason(state.EndReason, "比赛结束");
        var borderColor = state.GameResult == 0
            ? UiKit.Muted
            : (allyWon ? (state.ActiveTeam == TeamSide.Red ? UiKit.Red : UiKit.Blue) : UiKit.Dim);
        _settlementTitle.Text = title;
        _settlementTitle.AddThemeColorOverride("font_color", borderColor);
        _settlementStyle.BorderColor = borderColor;
        _settlementReason.Text = $"判定原因：{reason}   |   比分 {state.Red.Score} : {state.Blue.Score}";
        RefreshSettlementButtonText();
    }

    private void RefreshSettlementButtonText()
    {
        if (!_built)
        {
            return;
        }
        var key = _settings?.Current.GetHotkey("settlement") ?? "F8";
        _viewSettlementButton.Text = $"查看详细结算 [{key}]";
    }
}
