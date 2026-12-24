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

    private static readonly Dictionary<string, (string Primary, string? Fallback)> ModuleKeyMap = new(StringComparer.Ordinal)
    {
        ["main_controller"] = ("main_controller", "referee"),
        ["power_manager"] = ("power_manager", "chassis"),
        ["video_transmission"] = ("video_transmission", "video"),
        ["rfid"] = ("rfid", null),
        ["uwb"] = ("uwb", null),
        ["armor"] = ("armor", null),
        ["light_strip"] = ("light_strip", null),
        ["small_shooter"] = ("small_shooter", "shooter"),
        ["big_shooter"] = ("big_shooter", null),
        ["capacitor"] = ("capacitor", null),
    };

    private TerminalStore? _store;
    private UserSettingsService? _settings;
    private readonly List<IDisposable> _subscriptions = new();
    private readonly List<RobotCard> _cards = new();
    private readonly List<(RobotCard Card, Action Handler)> _cardHandlers = new();
    private readonly Dictionary<string, Label> _moduleIndicators = new(StringComparer.Ordinal);
    private Action? _onExchangePressed;
    private Action? _onRunePressed;
    private Action? _onViewSettlementRequested;
    private bool _indicatorsBuilt;

    public ArenaMap Minimap { get; private set; } = null!;
    public OperatorCrosshair Crosshair { get; private set; } = null!;
    public RobotPortrait Portrait { get; private set; } = null!;
    public ConnectionStatusWidget ConnectionStatus { get; private set; } = null!;
    public InputStatusWidget InputStatus { get; private set; } = null!;
    public FloatingEventBanner FloatingEvents { get; private set; } = null!;
    public FullScreenStatusOverlay StatusOverlay { get; private set; } = null!;
    public BuffBarWidget BuffBar { get; private set; } = null!;
    public DebugLogDrawer DebugLogs { get; private set; } = null!;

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
    private Label _enemyCredits = null!;
    private Label _demoBadge = null!;
    private Label _videoStatus = null!;
    private Label _localHealth = null!;
    private BeveledBar _localHealthBar = null!;
    private Label _activeId = null!;
    private Label _ammo = null!;
    private Label _muzzleSpeed = null!;
    private BeveledBar _energyBar = null!;
    private BeveledBar _bufferBar = null!;
    private BeveledBar _heatBar = null!;
    private Label _bufferText = null!;
    private Label _heatText = null!;
    private Label _combatState = null!;
    private Label _fortress = null!;
    private Label _fortressSecondary = null!;
    private Label _redZoneControl = null!;
    private Label _blueZoneControl = null!;
    private Label _localLevelLabel = null!;
    private BeveledBar _expBar = null!;
    private Label _expLabel = null!;
    private Label _buffStrip = null!;
    private StyleBoxFlat _combatBadgeIdle = null!;
    private StyleBoxFlat _combatBadgeOutOfCombat = null!;
    private StyleBoxFlat _combatBadgeInCombat = null!;
    private StyleBoxFlat _combatBadgeDead = null!;
    private Button _exchangePrompt = null!;
    private Button _runePrompt = null!;
    private Label _exchangeCaption = null!;
    private Label _runeCaption = null!;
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
        _enemyCredits = GetNode<Label>("%EnemyCredits");
        _demoBadge = GetNode<Label>("%DemoBadge");
        _videoStatus = GetNode<Label>("%VideoStatus");
        _localHealth = GetNode<Label>("%LocalHealth");
        _localHealthBar = GetNode<BeveledBar>("%LocalHealthBar");
        _activeId = GetNode<Label>("%ActiveId");
        _ammo = GetNode<Label>("%Ammo");
        _muzzleSpeed = GetNode<Label>("%MuzzleSpeed");
        _energyBar = GetNode<BeveledBar>("%EnergyBar");
        _bufferBar = GetNode<BeveledBar>("%BufferBar");
        _heatBar = GetNode<BeveledBar>("%HeatBar");
        _bufferText = GetNode<Label>("%BufferText");
        _heatText = GetNode<Label>("%HeatText");
        _combatState = GetNode<Label>("%CombatState");
        _fortress = GetNode<Label>("%Fortress");
        _systemEvents = GetNode<Label>("%SystemEvents");
        _robotMessages = GetNode<Label>("%RobotMessages");
        _upperLeftSlot = GetNode<HudSlotContainer>("%UpperLeftSlot");
        _upperRightSlot = GetNode<HudSlotContainer>("%UpperRightSlot");
        _minimapDock = GetNode<MinimapDock>("%MinimapDock");

        _exchangePrompt = GetNode<Button>("%ExchangePrompt");
        _runePrompt = GetNode<Button>("%RunePrompt");
        _exchangeCaption = _exchangePrompt.GetNode<Label>("ExchangeCaption");
        _runeCaption = _runePrompt.GetNode<Label>("RuneCaption");
        _onExchangePressed = () => PanelRequested?.Invoke(PanelHost.Exchange);
        _onRunePressed = () => PanelRequested?.Invoke(PanelHost.Rune);
        _exchangePrompt.Pressed += _onExchangePressed;
        _runePrompt.Pressed += _onRunePressed;

        _redBaseBar.EnableTrailingDamage = true;
        _redBaseBar.LowHealthAlert = true;
        _blueBaseBar.EnableTrailingDamage = true;
        _blueBaseBar.LowHealthAlert = true;

        BuildOfficialHudExtensions();

        foreach (var child in GetChildren())
        {
            if (child is RobotCard card)
            {
                _cards.Add(card);
                var capturedCard = card;
                Action handler = () =>
                {
                    if (_store is null || _store.State.IsLiveMode)
                    {
                        return;
                    }
                    _store.SelectRobot(capturedCard.RobotId, capturedCard.Side);
                };
                _cardHandlers.Add((card, handler));
                card.Pressed += handler;
            }
        }

        BuildModuleIndicators();
        MoveChild(StatusOverlay, GetChildCount() - 1);
        _layoutController.BindHost(this);
        RegisterLayoutZones();

        Resized += OnHudResized;
        _minimapDock.LayoutMetricsChanged += OnHudResized;
    }

    public override void _ExitTree()
    {
        Resized -= OnHudResized;
        if (IsInstanceValid(_minimapDock))
        {
            _minimapDock.LayoutMetricsChanged -= OnHudResized;
        }
        if (IsInstanceValid(_exchangePrompt) && _onExchangePressed is not null)
        {
            _exchangePrompt.Pressed -= _onExchangePressed;
        }
        if (IsInstanceValid(_runePrompt) && _onRunePressed is not null)
        {
            _runePrompt.Pressed -= _onRunePressed;
        }
        if (IsInstanceValid(StatusOverlay) && _onViewSettlementRequested is not null)
        {
            StatusOverlay.ViewSettlementRequested -= _onViewSettlementRequested;
        }
        foreach (var (card, handler) in _cardHandlers)
        {
            if (IsInstanceValid(card))
            {
                card.Pressed -= handler;
            }
        }
        _cardHandlers.Clear();
        ClearSubscriptions();
    }

    public void Bind(TerminalStore store, UserSettingsService settings, Core.Commands.TerminalCommands? commands = null)
    {
        ClearSubscriptions();
        _store = store;
        _settings = settings;
        Minimap.Bind(store);
        ConnectionStatus.Bind(store);
        FloatingEvents.Bind(store);
        StatusOverlay.Bind(store, commands, settings);
        _minimapDock.BindSettings(settings, _layoutController);
        _layoutEditOverlay?.Initialize(_layoutController, settings);

        var bus = store.Bus;
        _subscriptions.Add(bus.Subscribe<MatchClockUpdatedEvent>(OnClockUpdated));
        _subscriptions.Add(bus.Subscribe<MatchStageUpdatedEvent>(_ => RefreshRoundText()));
        _subscriptions.Add(bus.Subscribe<TeamScoreUpdatedEvent>(OnTeamScoreUpdated));
        _subscriptions.Add(bus.Subscribe<BaseHealthUpdatedEvent>(OnBaseHealthUpdated));
        _subscriptions.Add(bus.Subscribe<TeamCombatStatsUpdatedEvent>(_ => RefreshBaseCombatStats()));
        _subscriptions.Add(bus.Subscribe<SpecialMechanismUpdatedEvent>(_ => RefreshFortressStatus()));
        _subscriptions.Add(bus.Subscribe<CreditsUpdatedEvent>(OnCreditsUpdated));
        _subscriptions.Add(bus.Subscribe<EnemyCreditsUpdatedEvent>(OnEnemyCreditsUpdated));
        _subscriptions.Add(bus.Subscribe<ActiveRobotChangedEvent>(OnActiveRobotChanged));
        _subscriptions.Add(bus.Subscribe<RobotHealthUpdatedEvent>(OnRobotHealthUpdated));
        _subscriptions.Add(bus.Subscribe<RobotInvincibilityUpdatedEvent>(e => RefreshCard(e.Team, e.RobotId)));
        _subscriptions.Add(bus.Subscribe<RobotCombatStateUpdatedEvent>(_ =>
        {
            RefreshCombatLabel();
            RefreshPromptButtons();
        }));
        _subscriptions.Add(bus.Subscribe<RobotRespawnStatusUpdatedEvent>(_ => RefreshCombatLabel()));
        _subscriptions.Add(bus.Subscribe<RobotAmmoUpdatedEvent>(OnRobotAmmoUpdated));
        _subscriptions.Add(bus.Subscribe<RobotHeatPowerUpdatedEvent>(OnRobotHeatPowerUpdated));
        _subscriptions.Add(bus.Subscribe<RobotEnergyUpdatedEvent>(OnRobotEnergyUpdated));
        _subscriptions.Add(bus.Subscribe<RobotLimitsUpdatedEvent>(e =>
        {
            RefreshCard(e.Team, e.RobotId);
            if (e.Team == store.State.ActiveTeam && e.RobotId == store.State.ActiveRobotId)
            {
                RefreshActiveLimitsAndBuffs();
            }
        }));
        _subscriptions.Add(bus.Subscribe<RobotExperienceUpdatedEvent>(_ => RefreshActiveExperience()));
        _subscriptions.Add(bus.Subscribe<RobotBuffUpdatedEvent>(_ => RefreshActiveBuffs()));
        _subscriptions.Add(bus.Subscribe<PenaltyReceivedEvent>(_ => RefreshAllCards()));
        _subscriptions.Add(bus.Subscribe<RuneStatusUpdatedEvent>(OnRuneStatusUpdated));
        _subscriptions.Add(bus.Subscribe<SystemEventAppendedEvent>(_ => RefreshSystemEvents()));
        _subscriptions.Add(bus.Subscribe<DiagnosticLogAppendedEvent>(e => DebugLogs.AppendLog(e.Message)));
        _subscriptions.Add(bus.Subscribe<RobotMessageUpdatedEvent>(e => _robotMessages.Text = e.Message));
        _subscriptions.Add(bus.Subscribe<ModuleStatusUpdatedEvent>(OnModuleStatusUpdated));
        _subscriptions.Add(bus.Subscribe<VideoStatusUpdatedEvent>(OnVideoStatusUpdated));
        _subscriptions.Add(bus.Subscribe<ConnectionStatusChangedEvent>(_ => RefreshConnectionBadge()));
        _subscriptions.Add(bus.Subscribe<TelemetryTopicStalenessChangedEvent>(_ => RefreshConnectionBadge()));
        _subscriptions.Add(bus.Subscribe<DemoStateResetEvent>(_ => RefreshAll(snapBars: true, pulsePortrait: false)));
        _subscriptions.Add(bus.Subscribe<SettingsChangedEvent>(_ => RefreshSettings()));

        RefreshAll(snapBars: true, pulsePortrait: false);
        RefreshSettings();
    }

    public void UpdateInputSnapshot(float triggerRatio, float controlRatio, string keySummary)
    {
        InputStatus?.UpdateInputSnapshot(triggerRatio, controlRatio, keySummary);
    }

    private void BuildOfficialHudExtensions()
    {
        ConnectionStatus = new ConnectionStatusWidget
        {
            Name = "ConnectionStatusWidget",
            AnchorLeft = 1f,
            AnchorRight = 1f,
            AnchorTop = 0f,
            AnchorBottom = 0f,
            OffsetLeft = -360f,
            OffsetTop = 10f,
            OffsetRight = -20f,
            OffsetBottom = 48f,
            GrowHorizontal = GrowDirection.Begin,
        };
        AddChild(ConnectionStatus);

        InputStatus = new InputStatusWidget
        {
            Name = "InputStatusWidget",
            AnchorLeft = 1f,
            AnchorRight = 1f,
            AnchorTop = 1f,
            AnchorBottom = 1f,
            OffsetLeft = -360f,
            OffsetTop = -78f,
            OffsetRight = -20f,
            OffsetBottom = -16f,
            GrowHorizontal = GrowDirection.Begin,
            GrowVertical = GrowDirection.Begin,
        };
        AddChild(InputStatus);

        FloatingEvents = new FloatingEventBanner
        {
            Name = "FloatingEventBanner",
            AnchorLeft = 0.5f,
            AnchorRight = 0.5f,
            AnchorTop = 0f,
            AnchorBottom = 0f,
            OffsetLeft = -280f,
            OffsetTop = 214f,
            OffsetRight = 280f,
            OffsetBottom = 324f,
            GrowHorizontal = GrowDirection.Both,
        };
        AddChild(FloatingEvents);

        StatusOverlay = new FullScreenStatusOverlay
        {
            Name = "FullScreenStatusOverlay",
        };
        StatusOverlay.SetAnchorsPreset(LayoutPreset.FullRect);
        _onViewSettlementRequested = () => PanelRequested?.Invoke(PanelHost.Settlement);
        StatusOverlay.ViewSettlementRequested += _onViewSettlementRequested;
        AddChild(StatusOverlay);

        _localLevelLabel = UiKit.CreateLabel(this, "Lv.1", new Rect2(0f, 0f, 88f, 22f), 14, UiKit.Cyan, HorizontalAlignment.Center);
        _localLevelLabel.Name = "LocalLevelLabel";
        _localLevelLabel.VerticalAlignment = VerticalAlignment.Center;
        _localLevelLabel.AnchorLeft = 0.5f;
        _localLevelLabel.AnchorRight = 0.5f;
        _localLevelLabel.AnchorTop = 1f;
        _localLevelLabel.AnchorBottom = 1f;
        _localLevelLabel.OffsetLeft = -435f;
        _localLevelLabel.OffsetTop = -48f;
        _localLevelLabel.OffsetRight = -347f;
        _localLevelLabel.OffsetBottom = -26f;

        _expLabel = UiKit.CreateLabel(this, "经验 0%", new Rect2(0f, 0f, 88f, 20f), 13, UiKit.Muted, HorizontalAlignment.Left);
        _expLabel.Name = "ExpLabel";
        _expLabel.VerticalAlignment = VerticalAlignment.Center;
        _expLabel.AnchorLeft = 0.5f;
        _expLabel.AnchorRight = 0.5f;
        _expLabel.AnchorTop = 1f;
        _expLabel.AnchorBottom = 1f;
        _expLabel.OffsetLeft = -300f;
        _expLabel.OffsetTop = -44f;
        _expLabel.OffsetRight = -212f;
        _expLabel.OffsetBottom = -24f;

        _expBar = new BeveledBar
        {
            Name = "ExpBar",
            Tint = UiKit.Cyan,
            Ratio = 0f,
            Segment = 0f,
            MouseFilter = MouseFilterEnum.Ignore,
            AnchorLeft = 0.5f,
            AnchorRight = 0.5f,
            AnchorTop = 1f,
            AnchorBottom = 1f,
            OffsetLeft = -206f,
            OffsetTop = -36f,
            OffsetRight = 300f,
            OffsetBottom = -31f,
        };
        AddChild(_expBar);

        BuffBar = new BuffBarWidget
        {
            Name = "BuffBarWidget",
            Visible = false,
            AnchorLeft = 0.5f,
            AnchorRight = 0.5f,
            AnchorTop = 1f,
            AnchorBottom = 1f,
            OffsetLeft = -300f,
            OffsetTop = -242f,
            OffsetRight = 300f,
            OffsetBottom = -210f,
            GrowHorizontal = GrowDirection.Both,
            GrowVertical = GrowDirection.Begin,
        };
        AddChild(BuffBar);

        // Hidden text mirror kept for compatibility with diagnostics/self-tests inspecting LocalBuffStrip.
        _buffStrip = UiKit.CreateLabel(this, string.Empty, new Rect2(0f, 0f, 360f, 24f), 13, UiKit.Gold, HorizontalAlignment.Left);
        _buffStrip.Name = "LocalBuffStrip";
        _buffStrip.Visible = false;
        _buffStrip.AnchorLeft = 0.5f;
        _buffStrip.AnchorRight = 0.5f;
        _buffStrip.AnchorTop = 1f;
        _buffStrip.AnchorBottom = 1f;
        _buffStrip.OffsetLeft = -300f;
        _buffStrip.OffsetTop = -232f;
        _buffStrip.OffsetRight = 60f;
        _buffStrip.OffsetBottom = -208f;

        DebugLogs = new DebugLogDrawer
        {
            Name = "DebugLogDrawer",
            AnchorLeft = 0f,
            AnchorRight = 0f,
            AnchorTop = 1f,
            AnchorBottom = 1f,
            OffsetLeft = 376f,
            OffsetTop = -258f,
            OffsetRight = 512f,
            OffsetBottom = -232f,
            GrowVertical = GrowDirection.Begin,
        };
        AddChild(DebugLogs);

        _combatBadgeIdle = CreateCombatBadgeStyle(UiKit.Muted, new Color(0.05f, 0.07f, 0.10f, 0.80f));
        _combatBadgeOutOfCombat = CreateCombatBadgeStyle(UiKit.Green, new Color(0.06f, 0.16f, 0.12f, 0.90f));
        _combatBadgeInCombat = CreateCombatBadgeStyle(UiKit.Gold, new Color(0.19f, 0.12f, 0.04f, 0.92f));
        _combatBadgeDead = CreateCombatBadgeStyle(UiKit.Red, new Color(0.20f, 0.06f, 0.06f, 0.92f));
        _combatState.AddThemeStyleboxOverride("normal", _combatBadgeOutOfCombat);

        _redZoneControl = CreateTopZoneControlLabel("RedZoneControl", -440f, -176f, HorizontalAlignment.Right);
        _blueZoneControl = CreateTopZoneControlLabel("BlueZoneControl", 176f, 440f, HorizontalAlignment.Left);

        _fortressSecondary = UiKit.CreateLabel(this, string.Empty, new Rect2(0f, 0f, 520f, 20f), 13, UiKit.Muted, HorizontalAlignment.Center);
        _fortressSecondary.Name = "FortressSecondary";
        _fortressSecondary.AnchorLeft = 0.5f;
        _fortressSecondary.AnchorRight = 0.5f;
        _fortressSecondary.OffsetLeft = -260f;
        _fortressSecondary.OffsetTop = 188f;
        _fortressSecondary.OffsetRight = 260f;
        _fortressSecondary.OffsetBottom = 208f;
        _fortressSecondary.GrowHorizontal = GrowDirection.Both;
        _fortressSecondary.Visible = false;
    }

    private Label CreateTopZoneControlLabel(string name, float left, float right, HorizontalAlignment align)
    {
        var label = UiKit.CreateLabel(this, string.Empty, new Rect2(0f, 0f, right - left, 24f), 13, UiKit.Muted, align);
        label.Name = name;
        label.VerticalAlignment = VerticalAlignment.Center;
        label.AnchorLeft = 0.5f;
        label.AnchorRight = 0.5f;
        label.OffsetLeft = left;
        label.OffsetTop = 28f;
        label.OffsetRight = right;
        label.OffsetBottom = 52f;
        label.GrowHorizontal = GrowDirection.Both;
        label.AddThemeColorOverride("font_outline_color", new Color(0.02f, 0.03f, 0.05f, 0.92f));
        label.AddThemeConstantOverride("outline_size", 4);
        label.Visible = false;
        return label;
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

        (string Key, string Title)[][] rows =
        {
            new[]
            {
                ("main_controller", "主控"),
                ("power_manager", "电源管理"),
                ("video_transmission", "图传模块"),
                ("rfid", "RFID识别"),
                ("uwb", "UWB"),
            },
            new[]
            {
                ("armor", "装甲板"),
                ("light_strip", "灯条"),
                ("small_shooter", "17mm测速"),
                ("big_shooter", "42mm测速"),
                ("capacitor", "电容"),
            },
        };

        var maxWidth = 0f;
        for (var rowIndex = 0; rowIndex < rows.Length; rowIndex++)
        {
            var x = 0f;
            foreach (var (key, title) in rows[rowIndex])
            {
                var width = EstimateModuleItemWidth(title);
                var y = rowIndex * 30f;
                var indicator = UiKit.CreateLabel(_moduleStatusBar, "▰", new Rect2(x, y, 19f, 26f), 19, UiKit.Green);
                var caption = UiKit.CreateLabel(_moduleStatusBar, title, new Rect2(x + 20f, y, width - 20f, 26f), 15);
                _moduleIndicators[key] = indicator;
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
        OnEnemyCreditsUpdated(new EnemyCreditsUpdatedEvent(state.EnemyCredits, state.EnemyCreditsSource));
        RefreshConnectionBadge();
        ConnectionStatus.Refresh();
        StatusOverlay.RefreshAll();
        RefreshBaseCombatStats();
        RefreshFortressStatus();
        var videoOnline = state.Modules.TryGetValue("video", out var vLive) && vLive;
        OnVideoStatusUpdated(new VideoStatusUpdatedEvent(state.VideoLabel, videoOnline, string.Empty));
        _robotMessages.Text = state.RobotMessage;
        RefreshAliveCounts();
        RefreshAllModuleIndicators();
        RefreshAllCards();
        RefreshActiveRobot(snapBars, pulsePortrait);
        RefreshSystemEvents();
        DebugLogs.SetLogs(state.DiagnosticLogs);
        OnRuneStatusUpdated(new RuneStatusUpdatedEvent(state.Rune.RuneStatus, state.Rune.ActivatedArms, state.Rune.AverageRings));
        MountVehicleSlots(state.ActiveRobotId);

        if (snapBars)
        {
            _redBaseBar.SnapToValue();
            _blueBaseBar.SnapToValue();
        }
    }

    private void OnClockUpdated(MatchClockUpdatedEvent e)
    {
        RefreshRoundText();
        _time.Text = MatchTextFormatter.FormatClock(e.RemainingSeconds);
        SetFontColor(_time, e.RemainingSeconds <= 10 ? UiKit.Red : UiKit.Text);
    }

    private void RefreshRoundText()
    {
        if (_store is null)
        {
            return;
        }
        var state = _store.State;
        var stageLabel = MatchTextFormatter.FormatStage(state.CurrentStage);
        var pausedSuffix = state.MatchPaused ? " · 暂停" : string.Empty;
        _round.Text = $"第 {state.RoundIndex} 局 · {stageLabel}{pausedSuffix}";
    }

    private void RefreshConnectionBadge()
    {
        if (_store is null)
        {
            return;
        }
        var staleCount = _store.State.CountStaleTopics();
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
        var outpostText = $"{(e.Side == TeamSide.Red ? "R 前哨" : "B 前哨")} {e.OutpostHealth}/{TeamState.OutpostFullHealth}";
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

    private void OnEnemyCreditsUpdated(EnemyCreditsUpdatedEvent e)
    {
        if (!e.EnemyCredits.HasValue)
        {
            _enemyCredits.Visible = false;
            return;
        }
        var topBarVisible = _settings?.Current.GetHudLayout(HudElementIds.TopBar).Visible ?? true;
        _enemyCredits.Visible = topBarVisible;
        _enemyCredits.Text = string.IsNullOrWhiteSpace(e.Source)
            ? $"敌方 {e.EnemyCredits.Value} ◉"
            : $"敌方({e.Source}) {e.EnemyCredits.Value} ◉";
    }

    private void OnActiveRobotChanged(ActiveRobotChangedEvent _)
    {
        RefreshAllModuleIndicators();
        RefreshBaseCombatStats();
        RefreshFortressStatus();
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

    private void RefreshActiveLimitsAndBuffs()
    {
        if (_store is null)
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
        RefreshActiveExperience();
        RefreshActiveBuffs();
    }

    private void RefreshActiveExperience()
    {
        if (_store is null)
        {
            return;
        }
        var robot = _store.State.GetActiveRobot();
        if (robot is null)
        {
            return;
        }
        var visible = robot.HasExperience && (_settings?.Current.GetHudLayout(HudElementIds.LocalStatus).Visible ?? true);
        _localLevelLabel.Visible = _expLabel.Visible = _expBar.Visible = visible;
        if (!visible) return;
        var ratio = Math.Clamp(robot.ExpRatio, 0f, 1f);
        _localLevelLabel.Text = $"Lv.{robot.Level}";
        _expLabel.Text = $"经验 {ratio * 100f:F0}%";
        _expBar.Ratio = ratio;
    }

    private void RefreshActiveBuffs()
    {
        if (_store is null)
        {
            return;
        }
        var robot = _store.State.GetActiveRobot();
        BuffBar.SetBuffs(robot?.Buffs);
        _buffStrip.Text = BuffBar.SummaryText;
        var localVisible = _settings?.Current.GetHudLayout(HudElementIds.LocalStatus).Visible ?? true;
        if (!localVisible)
        {
            BuffBar.Visible = false;
        }
    }

    private void RefreshBaseCombatStats()
    {
        if (_store is null)
        {
            return;
        }
        var state = _store.State;
        _redBaseBar.Invulnerable = state.Red.BaseStatus == 0;
        _blueBaseBar.Invulnerable = state.Blue.BaseStatus == 0;
        var topBarVisible = _settings?.Current.GetHudLayout(HudElementIds.TopBar).Visible ?? true;
        UpdateZoneControlLabel(_redZoneControl, state.Red, TeamSide.Red, state.ActiveTeam, topBarVisible);
        UpdateZoneControlLabel(_blueZoneControl, state.Blue, TeamSide.Blue, state.ActiveTeam, topBarVisible);
    }

    private static void UpdateZoneControlLabel(Label label, TeamState team, TeamSide side, TeamSide activeTeam, bool topBarVisible)
    {
        var isAllySide = side == activeTeam;
        var baseTag = team.BaseControlState switch
        {
            1 => isAllySide ? "基地 己完" : "基地 敌完",
            2 => isAllySide ? "基地 敌临" : "基地 己临",
            _ => string.Empty,
        };
        var outpostTag = team.OutpostControlState switch
        {
            1 => "前哨 己完",
            2 => "前哨 己临",
            3 => "前哨 敌临",
            4 => "前哨 敌完",
            _ => string.Empty,
        };

        var text = (baseTag.Length > 0, outpostTag.Length > 0) switch
        {
            (true, true) => $"{baseTag} · {outpostTag}",
            (true, false) => baseTag,
            (false, true) => outpostTag,
            _ => string.Empty,
        };
        label.Visible = topBarVisible && text.Length > 0;
        if (text.Length == 0)
        {
            label.Text = string.Empty;
            return;
        }
        label.Text = text;
        var contested = team.BaseControlState == 2 || team.OutpostControlState is 2 or 3;
        SetFontColor(label, contested ? UiKit.Gold : (side == TeamSide.Red ? UiKit.Red : UiKit.Blue));
    }

    private void RefreshFortressStatus()
    {
        if (_store is null || _fortress is null)
        {
            return;
        }
        var state = _store.State;
        var activeItems = new List<SpecialMechanismEntry>(state.SpecialMechanisms.Count);
        foreach (var item in state.SpecialMechanisms)
        {
            if (item.MechanismId is 1 or 2 && item.TimeSeconds != 0)
            {
                activeItems.Add(item);
            }
        }
        foreach (var item in state.SpecialMechanisms)
        {
            if (item.MechanismId is >= 3 and <= 6 && item.TimeSeconds != 0)
            {
                activeItems.Add(item);
            }
        }

        if (activeItems.Count == 0)
        {
            _fortress.Text = "◇  堡垒 —";
            SetFontColor(_fortress, UiKit.Muted);
            _fortressSecondary.Visible = false;
            _fortressSecondary.Text = string.Empty;
            return;
        }

        var primary = activeItems[0];
        var primaryAlly = primary.TimeSeconds > 0;
        var primaryRed = primaryAlly == (state.ActiveTeam == TeamSide.Red);
        var primaryText = FormatMechanismEntry(primary);
        _fortress.Text = activeItems.Count == 1
            ? $"◆  {primaryText}"
            : $"◆  {primaryText} (+{activeItems.Count - 1})";
        SetFontColor(_fortress, primaryRed ? UiKit.Red : UiKit.Blue);

        if (activeItems.Count > 1)
        {
            var extra = new List<string>(activeItems.Count - 1);
            for (var i = 1; i < activeItems.Count; i++)
            {
                extra.Add(FormatMechanismEntry(activeItems[i]));
            }
            var topBarVisible = _settings?.Current.GetHudLayout(HudElementIds.TopBar).Visible ?? true;
            _fortressSecondary.Text = string.Join("  ·  ", extra);
            _fortressSecondary.Visible = topBarVisible;
        }
        else
        {
            _fortressSecondary.Visible = false;
            _fortressSecondary.Text = string.Empty;
        }
    }

    private static string FormatMechanismEntry(SpecialMechanismEntry entry)
    {
        // RM2027 §2.2.6: sign encodes direction (>0 ally progressing, <0 opponent progressing).
        var allyProgressing = entry.TimeSeconds > 0;
        var seconds = Math.Abs(entry.TimeSeconds);
        var zone = entry.MechanismId switch
        {
            1 => "己方堡垒",
            2 => "敌方堡垒",
            3 => "R前哨",
            4 => "B前哨",
            5 => "R基地",
            6 => "B基地",
            _ => "阵地",
        };
        return $"{zone} {(allyProgressing ? "己方" : "敌方")} {seconds}s";
    }

    private void OnRuneStatusUpdated(RuneStatusUpdatedEvent e)
    {
        if (e.RuneStatus == 2 || e.RuneStatus == 3)
        {
            Crosshair.RuneHintText = $"大能量机关 · 臂 {e.ActivatedArms} · 均环 {e.AverageRings:F1}";
        }
        else
        {
            Crosshair.RuneHintText = string.Empty;
        }
        RefreshPromptButtons();
    }

    private void RefreshPromptButtons()
    {
        if (_store is null)
        {
            return;
        }
        var state = _store.State;
        var robotId = state.ActiveRobotId;
        var exKey = _settings?.Current.GetHotkey("exchange") ?? "H";
        var runeKey = _settings?.Current.GetHotkey("rune") ?? "U";
        _exchangePrompt.Text = exKey;
        _runePrompt.Text = runeKey;
        var localOpacity = _settings?.Current.GetHudLayout(HudElementIds.LocalStatus).Opacity ?? 1f;
        if (robotId == 1)
        {
            _exchangeCaption.Text = $"装配单元 [{exKey}]";
            _runeCaption.Text = $"能量机关 [{runeKey}]";
        }
        else if (robotId == 6)
        {
            _exchangeCaption.Text = $"远程兑换 [{exKey}]";
            _runeCaption.Text = $"飞镖操控 [{runeKey}]";
        }
        else
        {
            _exchangeCaption.Text = $"远程兑换 [{exKey}]";
            _runeCaption.Text = state.Rune.RuneStatus == 2 ? $"机关激活中 [{runeKey}]" : $"能量机关 [{runeKey}]";
        }

        if (state.IsLiveMode && robotId != 1)
        {
            var canRemote = state.CanRemoteAmmo || state.CanRemoteHeal;
            _exchangePrompt.Modulate = new Color(1f, 1f, 1f, (canRemote ? 1f : 0.45f) * localOpacity);
        }
        else
        {
            _exchangePrompt.Modulate = new Color(1f, 1f, 1f, localOpacity);
        }
    }

    private void RefreshAllModuleIndicators()
    {
        if (_store is null)
        {
            return;
        }
        var modules = _store.State.Modules;
        foreach (var pair in _moduleIndicators)
        {
            if (!ModuleKeyMap.TryGetValue(pair.Key, out var keys))
            {
                continue;
            }
            var hasState = modules.TryGetValue(keys.Primary, out var online);
            if (!hasState && keys.Fallback is not null)
            {
                hasState = modules.TryGetValue(keys.Fallback, out online);
            }
            SetFontColor(pair.Value, hasState ? (online ? UiKit.Green : UiKit.Red) : UiKit.Dim);
        }
    }

    private void OnModuleStatusUpdated(ModuleStatusUpdatedEvent e)
    {
        RefreshAllModuleIndicators();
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
            else
            {
                card.UpdateRobot(LiveScenario.CreateOfflineRobot(card.RobotId), false, state.IsLiveMode);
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
        RefreshActiveExperience();
        RefreshActiveBuffs();
        RefreshPromptButtons();

        if (snapBars)
        {
            _localHealthBar.SnapToValue();
            _energyBar.SnapToValue();
            _bufferBar.SnapToValue();
            _heatBar.SnapToValue();
            _expBar.SnapToValue();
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
        _localHealth.Text = robot.HasHealthSample ? $"{robot.Health} / {robot.MaxHealth}" : "— / —";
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
        if (!robot.HasHealthSample && !state.IsPendingRespawn)
        {
            _combatState.Text = "◇  等待数据";
            SetFontColor(_combatState, UiKit.Muted);
            _combatState.AddThemeStyleboxOverride("normal", _combatBadgeIdle);
            return;
        }
        if (robot.IsDead || state.IsPendingRespawn)
        {
            var progress = state.IsPendingRespawn && state.RespawnTotal > 0
                ? $" ({state.RespawnProgress}/{state.RespawnTotal})"
                : string.Empty;
            _combatState.Text = $"✕  等待复活{progress}";
            SetFontColor(_combatState, UiKit.Red);
            _combatState.AddThemeStyleboxOverride("normal", _combatBadgeDead);
            return;
        }
        if (state.IsOutOfCombat)
        {
            _combatState.Text = "●  已脱战";
            SetFontColor(_combatState, UiKit.Green);
            _combatState.AddThemeStyleboxOverride("normal", _combatBadgeOutOfCombat);
        }
        else
        {
            var countdown = state.OutOfCombatCountdown > 0 ? $" {state.OutOfCombatCountdown}s" : string.Empty;
            _combatState.Text = $"▲  交战中{countdown}";
            SetFontColor(_combatState, UiKit.Gold);
            _combatState.AddThemeStyleboxOverride("normal", _combatBadgeInCombat);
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
        if (heatLimit <= 0f)
        {
            _heatText.Text = "热量 —";
            SetFontColor(_heatText, UiKit.Muted);
            _heatBar.Ratio = 0f;
            _heatBar.Tint = UiKit.Gold;
            Crosshair.HeatRatio = 0f;
            return;
        }
        var heatRatio = Math.Clamp(heat / heatLimit, 0f, 1f);
        var heatColor = heat >= heatLimit * 0.75f ? UiKit.Red : UiKit.Gold;
        _heatText.Text = $"热量 {(int)MathF.Round(heat)} / {(int)MathF.Round(heatLimit)}";
        SetFontColor(_heatText, heatColor);
        _heatBar.Ratio = heatRatio;
        _heatBar.Tint = heatColor;
        Crosshair.HeatRatio = heatRatio;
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

    public void SetLayoutEditMode(bool active)
    {
        _layoutEditOverlay?.SetActive(active);
    }

    private void RegisterLayoutZones()
    {
        _layoutController.RegisterZone(HudElementIds.TopBar, new Control?[]
        {
            GetNodeOrNull<Control>("MatchPlate"),
            _round, _time, _redScore, _blueScore,
            GetNodeOrNull<Control>("EconomyPlate"), _credits, _enemyCredits, _fortress, _fortressSecondary,
            GetNodeOrNull<Control>("RedLogo"), GetNodeOrNull<Control>("BlueLogo"),
            _redBaseHealth, _blueBaseHealth, _redZoneControl, _blueZoneControl,
            _redBaseBar, _blueBaseBar,
            _redOutpost, _blueOutpost, _redOutpostBar, _blueOutpostBar,
            GetNodeOrNull<Control>("AliveRedPlate"), _aliveRed,
            GetNodeOrNull<Control>("AliveBluePlate"), _aliveBlue,
            _demoBadge, _videoStatus,
        });
        _layoutController.MarkDynamicVisibility(_enemyCredits);
        _layoutController.MarkDynamicVisibility(_redZoneControl);
        _layoutController.MarkDynamicVisibility(_blueZoneControl);
        _layoutController.MarkDynamicVisibility(_fortressSecondary);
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

        _layoutController.MarkDynamicVisibility(_localLevelLabel);
        _layoutController.MarkDynamicVisibility(_expLabel);
        _layoutController.MarkDynamicVisibility(_expBar);
        _layoutController.MarkDynamicVisibility(_buffStrip);
        _layoutController.MarkDynamicVisibility(BuffBar);
        _layoutController.RegisterZone(HudElementIds.LocalStatus, new Control?[]
        {
            Portrait,
            GetNodeOrNull<Control>("ActiveIdPlate"), _activeId, _localHealth, _ammo, _combatState,
            GetNodeOrNull<Control>("AmmoLabel"),
            _energyBar, _localHealthBar, _bufferText, _heatText, _bufferBar, _heatBar,
            _localLevelLabel, _expLabel, _expBar, _buffStrip, BuffBar,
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
        _layoutController.RegisterZone(HudElementIds.ConnectionStatus, new Control?[] { ConnectionStatus }, forceIncludeInBounds: true);
        _layoutController.RegisterZone(HudElementIds.InputStatus, new Control?[] { InputStatus }, forceIncludeInBounds: true);
    }

    private void OnHudResized()
    {
        if (_settings is null)
        {
            return;
        }
        _layoutController.ApplyAll(_settings.Current);
        RefreshPromptButtons();
        if (_layoutEditOverlay is not null && _layoutEditOverlay.Visible)
        {
            _layoutEditOverlay.QueueRedraw();
        }
    }

    private string _lastSlotOverrideSignature = string.Empty;

    private void RefreshSettings()
    {
        if (_settings is null)
        {
            return;
        }
        var slotSignature = BuildSlotOverrideSignature(_settings.Current.VehicleSlotOverrides);
        if (_store is not null && !string.Equals(slotSignature, _lastSlotOverrideSignature, StringComparison.Ordinal))
        {
            _lastSlotOverrideSignature = slotSignature;
            MountVehicleSlots(_store.State.ActiveRobotId);
            RefreshPromptButtons();
        }
        else
        {
            _layoutController.ApplyAll(_settings.Current);
            var showDropStats = _settings.Current.CustomStreamShowDropStats;
            (_upperLeftSlot.MountedWidget as SuperCapCompassWidget)?.SetShowDropStats(showDropStats);
            (_upperRightSlot.MountedWidget as SuperCapCompassWidget)?.SetShowDropStats(showDropStats);
            if (_store is not null)
            {
                OnEnemyCreditsUpdated(new EnemyCreditsUpdatedEvent(_store.State.EnemyCredits, _store.State.EnemyCreditsSource));
                RefreshPromptButtons();
            }
        }
        if (_store is not null)
        {
            RefreshBaseCombatStats();
            RefreshFortressStatus();
        }
        RefreshActiveExperience();
        RefreshActiveBuffs();
        _minimapDock.ApplySettings(_settings.Current);
        Crosshair.Visible = _settings.Current.ShowCrosshair;
        Crosshair.ShowHeatRing = _settings.Current.ShowCrosshairHeatRing;
        if (_layoutEditOverlay is not null && _layoutEditOverlay.Visible)
        {
            _layoutEditOverlay.RefreshFromSettings();
        }
    }

    private static string BuildSlotOverrideSignature(IReadOnlyDictionary<string, string> overrides)
    {
        if (overrides.Count == 0)
        {
            return string.Empty;
        }
        var keys = new List<string>(overrides.Keys);
        keys.Sort(StringComparer.Ordinal);
        var parts = new string[keys.Count];
        for (var i = 0; i < keys.Count; i++)
        {
            var key = keys[i];
            parts[i] = $"{key}={overrides[key]}";
        }
        return string.Join("|", parts);
    }

    private static StyleBoxFlat CreateCombatBadgeStyle(Color border, Color bg) => new()
    {
        BgColor = bg,
        BorderColor = new Color(border, 0.85f),
        BorderWidthLeft = 3,
        BorderWidthTop = 1,
        BorderWidthRight = 1,
        BorderWidthBottom = 1,
        CornerRadiusTopLeft = 3,
        CornerRadiusTopRight = 3,
        CornerRadiusBottomRight = 3,
        CornerRadiusBottomLeft = 3,
        ContentMarginLeft = 10,
        ContentMarginRight = 10,
        ContentMarginTop = 2,
        ContentMarginBottom = 2,
        AntiAliasing = false,
    };

    private static void SetFontColor(Label label, Color color)
    {
        if (label.GetThemeColor("font_color") != color)
        {
            label.AddThemeColorOverride("font_color", color);
        }
    }
}
