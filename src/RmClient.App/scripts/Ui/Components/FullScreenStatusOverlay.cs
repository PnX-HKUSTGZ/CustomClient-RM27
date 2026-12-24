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
/// Full-screen status overlay for respawn progress/actions (Y / F1), penalty warnings, and match settlement banner.
/// </summary>
public partial class FullScreenStatusOverlay : Control
{
    public event Action? ViewSettlementRequested;

    private TerminalStore? _store;
    private TerminalCommands? _commands;
    private UserSettingsService? _settings;
    private readonly List<IDisposable> _subscriptions = new();

    private Panel _respawnCard = null!;
    private Label _respawnTitle = null!;
    private BeveledBar _respawnBar = null!;
    private Button _freeRespawnButton = null!;
    private Button _paidRespawnButton = null!;

    private Panel _deadNoticeBanner = null!;
    private Label _deadNoticeLabel = null!;

    private Panel _disconnectBanner = null!;
    private Label _disconnectLabel = null!;

    private Panel _penaltyBanner = null!;
    private Label _penaltyLabel = null!;
    private double _penaltyRemaining;

    private Panel _settlementBanner = null!;
    private StyleBoxFlat _settlementStyle = null!;
    private Label _settlementTitle = null!;
    private Label _settlementReason = null!;
    private Button _viewSettlementButton = null!;

    private bool _built;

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
        _subscriptions.Add(bus.Subscribe<ConnectionStatusChangedEvent>(_ => RefreshDisconnectBanner()));
        _subscriptions.Add(bus.Subscribe<MatchStageUpdatedEvent>(_ => RefreshSettlement()));
        _subscriptions.Add(bus.Subscribe<TeamScoreUpdatedEvent>(_ => RefreshSettlement()));
        _subscriptions.Add(bus.Subscribe<DemoStateResetEvent>(_ => RefreshAll()));
        _subscriptions.Add(bus.Subscribe<SettingsChangedEvent>(_ => RefreshSettlementButtonText()));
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

        _respawnCard = new Panel();
        AddChild(_respawnCard);
        UiKit.SetRect(_respawnCard, 0f, 0f, 480f, 154f);
        _respawnCard.AddThemeStyleboxOverride("panel", UiKit.CreateStyle(new Color(0.031f, 0.047f, 0.071f, 0.88f), UiKit.Red));
        _respawnCard.Visible = false;
        _respawnCard.MouseFilter = MouseFilterEnum.Stop;
        _respawnTitle = UiKit.CreateLabel(_respawnCard, "等待复活", new Rect2(16f, 10f, 448f, 34f), 22, UiKit.Red.Lightened(0.2f), HorizontalAlignment.Center);
        _respawnBar = new BeveledBar { Tint = UiKit.Gold, Ratio = 0f, Segment = 0f, MouseFilter = MouseFilterEnum.Ignore };
        _respawnCard.AddChild(_respawnBar);
        UiKit.SetRect(_respawnBar, 24f, 52f, 432f, 14f);

        _freeRespawnButton = UiKit.CreateButton(_respawnCard, "[Y] 免费复活", new Rect2(24f, 84f, 204f, 48f), () => _commands?.RequestRespawn(false));
        _paidRespawnButton = UiKit.CreateButton(_respawnCard, "[F1] 金币立即复活", new Rect2(252f, 84f, 204f, 48f), () => _commands?.RequestRespawn(true));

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

        _penaltyBanner = new Panel();
        AddChild(_penaltyBanner);
        UiKit.SetRect(_penaltyBanner, 0f, 0f, 560f, 52f);
        _penaltyBanner.AddThemeStyleboxOverride("panel", UiKit.CreateStyle(new Color(0.26f, 0.14f, 0.03f, 0.92f), UiKit.Gold));
        _penaltyBanner.Visible = false;
        _penaltyBanner.MouseFilter = MouseFilterEnum.Ignore;
        _penaltyLabel = UiKit.CreateLabel(_penaltyBanner, string.Empty, new Rect2(14f, 6f, 532f, 40f), 19, UiKit.Gold, HorizontalAlignment.Center);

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
        _respawnCard.Position = new Vector2((size.X - 480f) * 0.5f, size.Y * 0.62f);
        _deadNoticeBanner.Position = new Vector2((size.X - 460f) * 0.5f, size.Y * 0.65f);
        _disconnectBanner.Position = new Vector2((size.X - 520f) * 0.5f, 212f);
        _penaltyBanner.Position = new Vector2((size.X - 560f) * 0.5f, 262f);
        _settlementBanner.Position = new Vector2((size.X - 620f) * 0.5f, (size.Y - 172f) * 0.38f);
    }

    public override void _Process(double delta)
    {
        if (_penaltyRemaining > 0.0)
        {
            _penaltyRemaining -= delta;
            if (_penaltyRemaining <= 0.0)
            {
                if (_penaltyBanner.Visible)
                {
                    _penaltyBanner.Visible = false;
                }
                SetProcess(false);
            }
        }
        else
        {
            SetProcess(false);
        }
    }

    public void RefreshAll()
    {
        _penaltyRemaining = 0.0;
        SetProcess(false);
        if (_built)
        {
            _penaltyBanner.Visible = false;
        }
        RefreshRespawn();
        RefreshDisconnectBanner();
        RefreshSettlement();
    }

    private void RefreshDisconnectBanner()
    {
        if (_store is null || !_built)
        {
            return;
        }
        var state = _store.State;
        var show = state.IsLiveMode && !state.IsConnected;
        _disconnectBanner.Visible = show;
        if (show)
        {
            _disconnectLabel.Text = "▲ 服务器连接已断开 · 正在自动重连";
        }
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
        var typeName = e.PenaltyType switch
        {
            1 => "黄牌警告",
            2 => "双黄牌警告",
            3 => "红牌罚下",
            4 => "判负",
            _ => $"判罚 #{e.PenaltyType}",
        };
        _penaltyLabel.Text = $"{typeName} · 时长 {e.EffectSeconds}s · 累计 {e.TotalPenaltyCount} 次";
        _penaltyBanner.Visible = true;
        _penaltyRemaining = Math.Max(4.0, Math.Min(e.EffectSeconds, 10));
        SetProcess(true);
        RefreshRespawn();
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
