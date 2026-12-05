using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.App.Ui.Components;
using RmClient.App.Ui.Panels;
using RmClient.App.Ui.Widgets;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Events.Tactical;
using RmClient.Core.Profiles;
using RmClient.Core.Settings;
using RmClient.Core.State;

namespace RmClient.App.Ui.Hud;

/// <summary>
/// Main combat HUD controller driven by independent single-purpose domain events from IEventBus.
/// </summary>
public partial class BattleHud : Control
{
    public event Action<string>? PanelRequested;
    public event Action<IReadOnlyList<string>>? OverlayProfileChanged;

    public IReadOnlyList<string> CurrentOverlayWidgetIds { get; private set; } = Array.Empty<string>();

    private static readonly Dictionary<string, string> ModuleKeyMap = new(StringComparer.Ordinal)
    {
        ["机器人"] = "referee",
        ["遥控器"] = "remote_controller",
        ["自定义控制器"] = "custom_terminal",
        ["图传"] = "video",
        ["RFID识别"] = "rfid",
        ["模块"] = "referee",
        ["UWB"] = "uwb",
        ["Marker"] = "marker",
        ["底盘"] = "chassis",
        ["云台"] = "gimbal",
        ["17mm电源"] = "shooter",
    };

    private TerminalStore? _store;
    private UserSettingsService? _settings;
    private readonly List<IDisposable> _subscriptions = new();
    private readonly List<RobotCard> _cards = new();
    private readonly Dictionary<string, Label> _moduleIndicators = new(StringComparer.Ordinal);
    private bool _indicatorsBuilt;

    public ArenaMap Minimap { get; private set; } = null!;
    public OperatorCrosshair Crosshair { get; private set; } = null!;
    public RobotPortrait Portrait { get; private set; } = null!;

    private BeveledBar _redBaseBar = null!;
    private BeveledBar _blueBaseBar = null!;
    private Label _redBaseHealth = null!;
    private Label _blueBaseHealth = null!;
    private BeveledBar _redOutpostBar = null!;
    private BeveledBar _blueOutpostBar = null!;
    private Label _redOutpost = null!;
    private Label _blueOutpost = null!;
    private Label _aliveRed = null!;
    private Label _aliveBlue = null!;
    private Label _redScore = null!;
    private Label _blueScore = null!;
    private Label _round = null!;
    private Label _time = null!;
    private Label _credits = null!;
    private Label _demoBadge = null!;
    private Label _videoStatus = null!;
    private Label _localHealth = null!;
    private BeveledBar _localHealthBar = null!;
    private Label _activeId = null!;
    private Label _ammo = null!;
    private Label _muzzleSpeed = null!;
    private BeveledBar _energyBar = null!;
    private BeveledBar _bufferBar = null!;
    private Label _bufferText = null!;
    private Label _heatText = null!;
    private Label _combatState = null!;
    private Label _systemEvents = null!;
    private Label _robotMessages = null!;
    private HudSlotContainer _upperLeftSlot = null!;
    private HudSlotContainer _upperRightSlot = null!;
    private MinimapDock _minimapDock = null!;
    private Control _moduleStatusBar = null!;
    private readonly HudLayoutController _layoutController = new();
    private HudLayoutEditOverlay? _layoutEditOverlay;

    public bool IsLayoutEditMode => _layoutEditOverlay is not null && _layoutEditOverlay.Visible;
    public HudLayoutController LayoutController => _layoutController;
    public HudLayoutEditOverlay LayoutEditOverlay => _layoutEditOverlay!;

    public void AttachLayoutEditOverlay(HudLayoutEditOverlay overlay)
    {
        _layoutEditOverlay = overlay;
    }

    public override void _Ready()
    {
        Minimap = GetNode<ArenaMap>("%MiniMap");
        Crosshair = GetNode<OperatorCrosshair>("%Crosshair");
        Portrait = GetNode<RobotPortrait>("LocalPortrait");

        _redBaseBar = GetNode<BeveledBar>("%RedBaseBar");
        _blueBaseBar = GetNode<BeveledBar>("%BlueBaseBar");
        _redBaseHealth = GetNode<Label>("%RedBaseHealth");
        _blueBaseHealth = GetNode<Label>("%BlueBaseHealth");
        _redOutpostBar = GetNode<BeveledBar>("%RedOutpostBar");
        _blueOutpostBar = GetNode<BeveledBar>("%BlueOutpostBar");
        _redOutpost = GetNode<Label>("%RedOutpost");
        _blueOutpost = GetNode<Label>("%BlueOutpost");
        _aliveRed = GetNode<Label>("%AliveRed");
        _aliveBlue = GetNode<Label>("%AliveBlue");
        _redScore = GetNode<Label>("%RedScore");
        _blueScore = GetNode<Label>("%BlueScore");
        _round = GetNode<Label>("%Round");
        _time = GetNode<Label>("%Time");
        _credits = GetNode<Label>("%Credits");
        _demoBadge = GetNode<Label>("%DemoBadge");
        _videoStatus = GetNode<Label>("%VideoStatus");
        _localHealth = GetNode<Label>("%LocalHealth");
        _localHealthBar = GetNode<BeveledBar>("%LocalHealthBar");
        _activeId = GetNode<Label>("%ActiveId");
        _ammo = GetNode<Label>("%Ammo");
        _muzzleSpeed = GetNode<Label>("%MuzzleSpeed");
        _energyBar = GetNode<BeveledBar>("%EnergyBar");
        _bufferBar = GetNode<BeveledBar>("%BufferBar");
        _bufferText = GetNode<Label>("%BufferText");
        _heatText = GetNode<Label>("%HeatText");
        _combatState = GetNode<Label>("%CombatState");
        _systemEvents = GetNode<Label>("%SystemEvents");
        _robotMessages = GetNode<Label>("%RobotMessages");
        _upperLeftSlot = GetNode<HudSlotContainer>("%UpperLeftSlot");
        _upperRightSlot = GetNode<HudSlotContainer>("%UpperRightSlot");
        _minimapDock = GetNode<MinimapDock>("%MinimapDock");

        GetNode<Button>("%RunePrompt").Pressed += () => PanelRequested?.Invoke(PanelHost.Rune);
        GetNode<Button>("%ExchangePrompt").Pressed += () => PanelRequested?.Invoke(PanelHost.Exchange);

        foreach (var child in GetChildren())
        {
            if (child is RobotCard card)
            {
                _cards.Add(card);
                var capturedCard = card;
                card.Pressed += () =>
                {
                    if (_store is null || _store.State.IsLiveMode)
                    {
                        return;
                    }
                    _store.SelectRobot(capturedCard.RobotId, capturedCard.Side);
                };
            }
        }

        BuildModuleIndicators();
        _layoutController.BindHost(this);
        RegisterLayoutZones();

        Resized += OnHudResized;
        _minimapDock.LayoutMetricsChanged += OnHudResized;
    }

    public override void _ExitTree()
    {
        ClearSubscriptions();
    }

    public void Bind(TerminalStore store, UserSettingsService settings)
    {
        ClearSubscriptions();
        _store = store;
        _settings = settings;
        Minimap.Bind(store);
        _minimapDock.BindSettings(settings, _layoutController);
        _layoutEditOverlay?.Initialize(_layoutController, settings);

        var bus = store.Bus;
        _subscriptions.Add(bus.Subscribe<MatchClockUpdatedEvent>(OnClockUpdated));
        _subscriptions.Add(bus.Subscribe<MatchStageUpdatedEvent>(_ => RefreshRoundText()));
        _subscriptions.Add(bus.Subscribe<TeamScoreUpdatedEvent>(OnTeamScoreUpdated));
        _subscriptions.Add(bus.Subscribe<BaseHealthUpdatedEvent>(OnBaseHealthUpdated));
        _subscriptions.Add(bus.Subscribe<CreditsUpdatedEvent>(OnCreditsUpdated));
        _subscriptions.Add(bus.Subscribe<ActiveRobotChangedEvent>(OnActiveRobotChanged));
        _subscriptions.Add(bus.Subscribe<RobotHealthUpdatedEvent>(OnRobotHealthUpdated));
        _subscriptions.Add(bus.Subscribe<RobotCombatStateUpdatedEvent>(_ => RefreshCombatLabel()));
        _subscriptions.Add(bus.Subscribe<RobotRespawnStatusUpdatedEvent>(_ => RefreshCombatLabel()));
        _subscriptions.Add(bus.Subscribe<RobotAmmoUpdatedEvent>(OnRobotAmmoUpdated));
        _subscriptions.Add(bus.Subscribe<RobotHeatPowerUpdatedEvent>(OnRobotHeatPowerUpdated));
        _subscriptions.Add(bus.Subscribe<RobotEnergyUpdatedEvent>(OnRobotEnergyUpdated));
        _subscriptions.Add(bus.Subscribe<RobotLimitsUpdatedEvent>(OnRobotLimitsUpdated));
        _subscriptions.Add(bus.Subscribe<SystemEventAppendedEvent>(_ => RefreshSystemEvents()));
        _subscriptions.Add(bus.Subscribe<RobotMessageUpdatedEvent>(e => _robotMessages.Text = e.Message));
        _subscriptions.Add(bus.Subscribe<ModuleStatusUpdatedEvent>(OnModuleStatusUpdated));
        _subscriptions.Add(bus.Subscribe<VideoStatusUpdatedEvent>(OnVideoStatusUpdated));
        _subscriptions.Add(bus.Subscribe<ConnectionStatusChangedEvent>(_ => RefreshConnectionBadge()));
        _subscriptions.Add(bus.Subscribe<TelemetryTopicStalenessChangedEvent>(_ => RefreshConnectionBadge()));
        _subscriptions.Add(bus.Subscribe<DemoStateResetEvent>(_ => RefreshAll(snapBars: true, pulsePortrait: false)));
        _subscriptions.Add(bus.Subscribe<SettingsChangedEvent>(_ => RefreshSettings()));

        RefreshAll(snapBars: true, pulsePortrait: false);
        MountVehicleSlots(store.State.ActiveRobotId);
        RefreshSettings();
    }

    private void ClearSubscriptions()
    {
        foreach (var sub in _subscriptions)
        {
            sub.Dispose();
        }
        _subscriptions.Clear();
    }

    private void BuildModuleIndicators()
    {
        if (_indicatorsBuilt)
        {
            return;
        }
        _indicatorsBuilt = true;

        _moduleStatusBar = new Control
        {
            Name = "ModuleStatusBar",
            MouseFilter = MouseFilterEnum.Ignore,
            AnchorLeft = 0f,
            AnchorRight = 0f,
            AnchorTop = 1f,
            AnchorBottom = 1f,
            GrowVertical = GrowDirection.Begin,
        };
        AddChild(_moduleStatusBar);

        string[][] rows =
        {
            new[] { "机器人", "遥控器", "自定义控制器", "图传", "RFID识别" },
            new[] { "模块", "UWB", "Marker", "底盘", "云台", "17mm电源" },
        };

        var maxWidth = 0f;
        for (var rowIndex = 0; rowIndex < rows.Length; rowIndex++)
        {
            var x = 0f;
            foreach (var title in rows[rowIndex])
            {
                var width = EstimateModuleItemWidth(title);
                var y = rowIndex * 30f;
                var indicator = UiKit.CreateLabel(_moduleStatusBar, "▰", new Rect2(x, y, 19f, 26f), 19, UiKit.Green);
                var caption = UiKit.CreateLabel(_moduleStatusBar, title, new Rect2(x + 20f, y, width - 20f, 26f), 15);
                _moduleIndicators[title] = indicator;
                x += width + 10f;
            }
            if (x > maxWidth)
            {
                maxWidth = x;
            }
        }

        _moduleStatusBar.OffsetLeft = 20f;
        _moduleStatusBar.OffsetTop = -70f;
        _moduleStatusBar.OffsetRight = 20f + MathF.Max(120f, maxWidth - 10f);
        _moduleStatusBar.OffsetBottom = -12f;
    }

    private static float EstimateModuleItemWidth(string title)
    {
        var units = 0f;
        foreach (var ch in title)
        {
            units += ch <= 0x7F ? 9.5f : 16f;
        }
        return 26f + MathF.Ceiling(units);
    }

    private void RefreshAll(bool snapBars, bool pulsePortrait)
    {
        if (_store is null)
        {
            return;
        }
        var state = _store.State;
        OnClockUpdated(new MatchClockUpdatedEvent(state.RoundIndex, state.RemainingSeconds));
        OnTeamScoreUpdated(new TeamScoreUpdatedEvent(TeamSide.Red, state.Red.Score));
        OnTeamScoreUpdated(new TeamScoreUpdatedEvent(TeamSide.Blue, state.Blue.Score));
        OnBaseHealthUpdated(new BaseHealthUpdatedEvent(TeamSide.Red, state.Red.BaseHealth, state.Red.BaseMaxHealth, state.Red.OutpostHealth));
        OnBaseHealthUpdated(new BaseHealthUpdatedEvent(TeamSide.Blue, state.Blue.BaseHealth, state.Blue.BaseMaxHealth, state.Blue.OutpostHealth));
        OnCreditsUpdated(new CreditsUpdatedEvent(state.Credits));
        RefreshConnectionBadge();
        var videoOnline = state.Modules.TryGetValue("video", out var vLive) && vLive;
        OnVideoStatusUpdated(new VideoStatusUpdatedEvent(state.VideoLabel, videoOnline, string.Empty));
        _robotMessages.Text = state.RobotMessage;
        RefreshAliveCounts();
        RefreshAllCards();
        RefreshActiveRobot(snapBars, pulsePortrait);
        RefreshSystemEvents();
        RefreshAllModules();

        if (snapBars)
        {
            _redBaseBar.SnapToValue();
            _blueBaseBar.SnapToValue();
        }
    }

    private void OnClockUpdated(MatchClockUpdatedEvent e)
    {
        RefreshRoundText();
        _time.Text = $"{e.RemainingSeconds / 60}:{e.RemainingSeconds % 60:D2}";
        SetFontColor(_time, e.RemainingSeconds <= 10 ? UiKit.Red : UiKit.Text);
    }

    private void RefreshRoundText()
    {
        if (_store is null)
        {
            return;
        }
        var state = _store.State;
        var stageLabel = state.CurrentStage switch
        {
            0 => "未开始",
            1 => "准备阶段",
            2 => "15s 自检",
            3 => "5s 倒计时",
            4 => "比赛进行中",
            5 => "结算中",
            _ => "状态未知",
        };
        var pausedSuffix = state.MatchPaused ? " · 暂停" : string.Empty;
        _round.Text = $"第 {state.RoundIndex} 局 · {stageLabel}{pausedSuffix}";
    }

    private void RefreshConnectionBadge()
    {
        if (_store is null)
        {
            return;
        }
        var staleCount = 0;
        foreach (var pair in _store.State.StaleTopics)
        {
            if (pair.Value)
            {
                staleCount++;
            }
        }
        var staleTag = staleCount > 0 ? $" · 遥测超时({staleCount})" : string.Empty;
        _demoBadge.Text = _store.State.IsLiveMode
            ? $"{_store.State.ConnectionLabel}{staleTag}    F12 帮助"
            : "F12 帮助";
        var badgeColor = _store.State.IsLiveMode
            ? (staleCount > 0 ? UiKit.Gold : (_store.State.IsConnected ? UiKit.Cyan : UiKit.Red))
            : UiKit.Muted;
        SetFontColor(_demoBadge, badgeColor);
    }

    private void OnTeamScoreUpdated(TeamScoreUpdatedEvent e)
    {
        if (e.Side == TeamSide.Red)
        {
            _redScore.Text = e.Score.ToString();
        }
        else
        {
            _blueScore.Text = e.Score.ToString();
        }
    }

    private void OnBaseHealthUpdated(BaseHealthUpdatedEvent e)
    {
        var ratio = (float)e.BaseHealth / Math.Max(e.BaseMaxHealth, 1);
        var outpostRatio = (float)e.OutpostHealth / TeamState.OutpostFullHealth;
        var outpostText = $"前哨站 {e.OutpostHealth}/{TeamState.OutpostFullHealth}";
        if (e.Side == TeamSide.Red)
        {
            _redBaseBar.Ratio = ratio;
            _redBaseHealth.Text = e.BaseHealth.ToString();
            _redOutpostBar.Ratio = outpostRatio;
            _redOutpost.Text = outpostText;
        }
        else
        {
            _blueBaseBar.Ratio = ratio;
            _blueBaseHealth.Text = e.BaseHealth.ToString();
            _blueOutpostBar.Ratio = outpostRatio;
            _blueOutpost.Text = outpostText;
        }
    }

    private void OnCreditsUpdated(CreditsUpdatedEvent e)
    {
        _credits.Text = $"{e.Credits}  ◉";
    }

    private void OnActiveRobotChanged(ActiveRobotChangedEvent _)
    {
        RefreshAllCards();
        RefreshActiveRobot(snapBars: true, pulsePortrait: true);
        if (_store is not null)
        {
            MountVehicleSlots(_store.State.ActiveRobotId);
        }
    }

    private void MountVehicleSlots(int robotId)
    {
        if (_store is null)
        {
            return;
        }
        var profile = VehicleProfileRegistry.ResolveProfile(robotId, _settings?.Current.VehicleSlotOverrides);
        _upperLeftSlot.Mount(profile.UpperLeftWidgetId, _store);
        _upperRightSlot.Mount(profile.UpperRightWidgetId, _store);
        if (_settings is not null)
        {
            var showDropStats = _settings.Current.CustomStreamShowDropStats;
            (_upperLeftSlot.MountedWidget as SuperCapCompassWidget)?.SetShowDropStats(showDropStats);
            (_upperRightSlot.MountedWidget as SuperCapCompassWidget)?.SetShowDropStats(showDropStats);
        }
        CurrentOverlayWidgetIds = profile.OverlayWidgetIds;
        OverlayProfileChanged?.Invoke(profile.OverlayWidgetIds);
        if (_settings is not null)
        {
            _layoutController.ApplyAll(_settings.Current);
            if (_layoutEditOverlay is not null && _layoutEditOverlay.Visible)
            {
                _layoutEditOverlay.QueueRedraw();
            }
        }
    }

    private void OnRobotHealthUpdated(RobotHealthUpdatedEvent e)
    {
        RefreshCard(e.Team, e.RobotId);
        RefreshAliveCounts();
        if (_store is not null && e.Team == _store.State.ActiveTeam && e.RobotId == _store.State.ActiveRobotId)
        {
            var robot = _store.State.GetActiveRobot();
            if (robot is not null)
            {
                UpdateActiveHealth(robot, _store.State.ActiveTeam);
            }
        }
    }

    private void OnRobotAmmoUpdated(RobotAmmoUpdatedEvent e)
    {
        RefreshCard(e.Team, e.RobotId);
        if (_store is not null && e.Team == _store.State.ActiveTeam && e.RobotId == _store.State.ActiveRobotId)
        {
            _ammo.Text = e.Ammo.ToString();
            _muzzleSpeed.Text = $"{e.MuzzleSpeed:F1}";
        }
    }

    private void OnRobotHeatPowerUpdated(RobotHeatPowerUpdatedEvent e)
    {
        if (_store is null || e.Team != _store.State.ActiveTeam || e.RobotId != _store.State.ActiveRobotId)
        {
            return;
        }
        UpdateActiveHeat(e.Heat, e.HeatLimit);
    }

    private void OnRobotEnergyUpdated(RobotEnergyUpdatedEvent e)
    {
        if (_store is null || e.Team != _store.State.ActiveTeam || e.RobotId != _store.State.ActiveRobotId)
        {
            return;
        }
        var robot = _store.State.GetActiveRobot();
        UpdateActiveEnergy(
            e.ChassisEnergy,
            e.BufferEnergy,
            robot?.ChassisEnergyLimit ?? 100f,
            robot?.BufferEnergyLimit ?? 60f);
    }

    private void OnRobotLimitsUpdated(RobotLimitsUpdatedEvent e)
    {
        if (_store is null || e.Team != _store.State.ActiveTeam || e.RobotId != _store.State.ActiveRobotId)
        {
            return;
        }
        var robot = _store.State.GetActiveRobot();
        if (robot is null)
        {
            return;
        }
        UpdateActiveHeat(robot.Heat, robot.HeatLimit);
        UpdateActiveEnergy(robot.ChassisEnergy, robot.BufferEnergy, robot.ChassisEnergyLimit, robot.BufferEnergyLimit);
    }

    private void OnModuleStatusUpdated(ModuleStatusUpdatedEvent e)
    {
        foreach (var pair in _moduleIndicators)
        {
            var moduleKey = ModuleKeyMap.TryGetValue(pair.Key, out var mapped) ? mapped : pair.Key;
            if (moduleKey == e.ModuleKey)
            {
                SetFontColor(pair.Value, e.Online ? UiKit.Green : UiKit.Red);
            }
        }
    }

    private void OnVideoStatusUpdated(VideoStatusUpdatedEvent e)
    {
        _videoStatus.Text = e.Label;
        SetFontColor(_videoStatus, e.Live ? UiKit.Cyan : UiKit.Dim);
    }

    private void RefreshAliveCounts()
    {
        if (_store is null)
        {
            return;
        }
        _aliveRed.Text = $"红方存活 {_store.State.Red.AliveCount()}";
        _aliveBlue.Text = $"蓝方存活 {_store.State.Blue.AliveCount()}";
    }

    private void RefreshAllCards()
    {
        if (_store is null)
        {
            return;
        }
        var state = _store.State;
        foreach (var card in _cards)
        {
            var team = state.GetTeam(card.Side);
            var member = team?.FindRobot(card.RobotId);
            if (member is not null)
            {
                var isActive = state.ActiveRobotId == member.Id && state.ActiveTeam.ToCode() == card.Side;
                card.UpdateRobot(member, isActive, state.IsLiveMode);
            }
        }
    }

    private void RefreshCard(TeamSide side, int robotId)
    {
        if (_store is null)
        {
            return;
        }
        var state = _store.State;
        var sideCode = side.ToCode();
        var member = state.GetTeam(side).FindRobot(robotId);
        if (member is null)
        {
            return;
        }
        foreach (var card in _cards)
        {
            if (card.Side == sideCode && card.RobotId == robotId)
            {
                var isActive = state.ActiveRobotId == robotId && state.ActiveTeam == side;
                card.UpdateRobot(member, isActive, state.IsLiveMode);
            }
        }
    }

    private void RefreshActiveRobot(bool snapBars, bool pulsePortrait)
    {
        if (_store is null)
        {
            return;
        }
        var state = _store.State;
        var robot = state.GetActiveRobot();
        if (robot is null)
        {
            return;
        }
        Portrait.UpdateRobot(robot, state.ActiveTeam);
        UpdateActiveHealth(robot, state.ActiveTeam);
        _activeId.Text = robot.Id.ToString();
        _ammo.Text = robot.Ammo.ToString();
        _muzzleSpeed.Text = $"{robot.MuzzleSpeed:F1}";
        UpdateActiveEnergy(robot.ChassisEnergy, robot.BufferEnergy, robot.ChassisEnergyLimit, robot.BufferEnergyLimit);
        UpdateActiveHeat(robot.Heat, robot.HeatLimit);

        if (snapBars)
        {
            _localHealthBar.SnapToValue();
            _energyBar.SnapToValue();
            _bufferBar.SnapToValue();
            Crosshair.SnapToValue();
            if (pulsePortrait)
            {
                UiMotion.Pulse(Portrait);
            }
        }
    }

    private void UpdateActiveHealth(RobotState robot, TeamSide side)
    {
        var color = side == TeamSide.Red ? UiKit.Red : UiKit.Blue;
        _localHealth.Text = $"{robot.Health} / {robot.MaxHealth}";
        _localHealthBar.Ratio = (float)robot.Health / Math.Max(robot.MaxHealth, 1);
        _localHealthBar.Tint = color;
        RefreshCombatLabel();
    }

    private void RefreshCombatLabel()
    {
        if (_store is null)
        {
            return;
        }
        var state = _store.State;
        var robot = state.GetActiveRobot();
        if (robot is null)
        {
            return;
        }
        if (robot.Health <= 0)
        {
            var progress = state.IsPendingRespawn && state.RespawnTotal > 0
                ? $" ({state.RespawnProgress}/{state.RespawnTotal})"
                : string.Empty;
            _combatState.Text = $"◇  等待复活{progress}";
            SetFontColor(_combatState, UiKit.Red);
            return;
        }
        if (state.IsOutOfCombat)
        {
            _combatState.Text = "◇  已脱战";
            SetFontColor(_combatState, UiKit.Green);
        }
        else
        {
            var countdown = state.OutOfCombatCountdown > 0 ? $" {state.OutOfCombatCountdown}s" : string.Empty;
            _combatState.Text = $"◆  交战中{countdown}";
            SetFontColor(_combatState, UiKit.Gold);
        }
    }

    private void UpdateActiveEnergy(float chassisEnergy, float bufferEnergy, float chassisLimit, float bufferLimit)
    {
        var maxChassis = chassisLimit > 0f ? chassisLimit : 100f;
        var maxBuffer = bufferLimit > 0f ? bufferLimit : 60f;
        _energyBar.Ratio = Math.Clamp(chassisEnergy / maxChassis, 0f, 1f);
        _bufferBar.Ratio = Math.Clamp(bufferEnergy / maxBuffer, 0f, 1f);
        _bufferText.Text = $"缓冲能量 {(int)MathF.Round(bufferEnergy)} J";
    }

    private void UpdateActiveHeat(float heat, float heatLimit)
    {
        _heatText.Text = $"热量 {(int)MathF.Round(heat)} / {(int)MathF.Round(heatLimit)}";
        SetFontColor(_heatText, heat >= heatLimit * 0.75f ? UiKit.Red : UiKit.Gold);
        Crosshair.HeatRatio = heat / MathF.Max(heatLimit, 1f);
    }

    private void RefreshSystemEvents()
    {
        if (_store is null)
        {
            return;
        }
        var events = _store.State.Events;
        var start = Math.Max(0, events.Count - 4);
        var visible = new List<string>(4);
        for (var i = start; i < events.Count; i++)
        {
            visible.Add(events[i]);
        }
        _systemEvents.Text = string.Join("\n", visible);
    }

    private void RefreshAllModules()
    {
        if (_store is null)
        {
            return;
        }
        var modules = _store.State.Modules;
        foreach (var pair in _moduleIndicators)
        {
            var key = ModuleKeyMap.TryGetValue(pair.Key, out var mapped) ? mapped : pair.Key;
            var online = modules.TryGetValue(key, out var val) && val;
            SetFontColor(pair.Value, online ? UiKit.Green : UiKit.Red);
        }
    }

    public void SetLayoutEditMode(bool active)
    {
        _layoutEditOverlay?.SetActive(active);
    }

    private void RegisterLayoutZones()
    {
        _layoutController.RegisterZone(HudElementIds.TopBar, new Control?[]
        {
            GetNodeOrNull<Control>("MatchPlate"),
            _round, _time, _redScore, GetNodeOrNull<Control>("ScoreSep"), _blueScore,
            GetNodeOrNull<Control>("EconomyPlate"), _credits, GetNodeOrNull<Control>("Fortress"),
            GetNodeOrNull<Control>("RedLogo"), GetNodeOrNull<Control>("BlueLogo"),
            _redBaseHealth, GetNodeOrNull<Control>("BaseCaption"), _blueBaseHealth,
            _redBaseBar, _blueBaseBar, GetNodeOrNull<Control>("BaseRule"), GetNodeOrNull<Control>("BaseMarker"),
            _redOutpost, _blueOutpost, _redOutpostBar, _blueOutpostBar,
            GetNodeOrNull<Control>("RedRebuild"), GetNodeOrNull<Control>("BlueRebuild"),
            GetNodeOrNull<Control>("AliveRedPlate"), _aliveRed,
            GetNodeOrNull<Control>("AliveBluePlate"), _aliveBlue,
            _demoBadge, _videoStatus,
        });
        _layoutController.RegisterZone(HudElementIds.UpperLeftSlot, new Control?[] { _upperLeftSlot }, forceIncludeInBounds: true);
        _layoutController.RegisterZone(HudElementIds.UpperRightSlot, new Control?[] { _upperRightSlot }, forceIncludeInBounds: true);
        _layoutController.RegisterZone(HudElementIds.Minimap, new Control?[] { _minimapDock }, forceIncludeInBounds: true);

        var redNodes = new List<Control?>
        {
            GetNodeOrNull<Control>("RedSquadTitle"),
            GetNodeOrNull<Control>("RedSquadTick"),
        };
        var blueNodes = new List<Control?>
        {
            GetNodeOrNull<Control>("BlueSquadTitle"),
            GetNodeOrNull<Control>("BlueSquadTick"),
        };
        foreach (var card in _cards)
        {
            if (card.Side == "blue")
            {
                blueNodes.Add(card);
            }
            else
            {
                redNodes.Add(card);
            }
        }
        _layoutController.RegisterZone(HudElementIds.RedSquad, redNodes);
        _layoutController.RegisterZone(HudElementIds.BlueSquad, blueNodes);

        _layoutController.RegisterZone(HudElementIds.LocalStatus, new Control?[]
        {
            Portrait,
            GetNodeOrNull<Control>("ActiveIdPlate"), _activeId, _localHealth, _ammo, _combatState,
            GetNodeOrNull<Control>("AmmoLabel"),
            _energyBar, _localHealthBar, _bufferText, _heatText, _bufferBar,
            GetNodeOrNull<Control>("ExchangePrompt"), GetNodeOrNull<Control>("RunePrompt"),
        });

        _layoutController.RegisterZone(HudElementIds.Messages, new Control?[]
        {
            GetNodeOrNull<Control>("SystemFrame"), GetNodeOrNull<Control>("SystemTag"), _systemEvents,
            GetNodeOrNull<Control>("RobotFrame"), GetNodeOrNull<Control>("RobotTag"), _robotMessages,
        });

        _layoutController.RegisterZone(HudElementIds.ModuleStatus, new Control?[] { _moduleStatusBar }, forceIncludeInBounds: true);
        _layoutController.RegisterZone(HudElementIds.MuzzleInfo, new Control?[]
        {
            GetNodeOrNull<Control>("MuzzleLabel"),
            _muzzleSpeed,
        });
    }

    private void OnHudResized()
    {
        if (_settings is null)
        {
            return;
        }
        _layoutController.ApplyAll(_settings.Current);
        if (_layoutEditOverlay is not null && _layoutEditOverlay.Visible)
        {
            _layoutEditOverlay.QueueRedraw();
        }
    }

    private void RefreshSettings()
    {
        if (_settings is null)
        {
            return;
        }
        if (_store is not null)
        {
            MountVehicleSlots(_store.State.ActiveRobotId);
        }
        _minimapDock.ApplySettings(_settings.Current);
        _layoutController.ApplyAll(_settings.Current);
        Crosshair.Visible = _settings.Current.ShowCrosshair;
        if (_layoutEditOverlay is not null && _layoutEditOverlay.Visible)
        {
            _layoutEditOverlay.RefreshFromSettings();
        }
    }

    private static void SetFontColor(Label label, Color color)
    {
        if (label.GetThemeColor("font_color") != color)
        {
            label.AddThemeColorOverride("font_color", color);
        }
    }
}
