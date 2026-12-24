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

    public enum ModuleVisualState
    {
        Unknown = 0,
        Online = 1,
        Warning = 2,
        Offline = 3,
    }

    private static readonly Color ModuleFaultColor = new("e85d38");

    private sealed class ModuleIndicatorItem
    {
        public string Key { get; }
        public int Row { get; }
        public float Width { get; }
        public Label Indicator { get; }
        public Label Caption { get; }
        public ModuleConnectionState DetailedState { get; set; } = ModuleConnectionState.Unknown;

        public ModuleIndicatorItem(string key, int row, float width, Label indicator, Label caption)
        {
            Key = key;
            Row = row;
            Width = width;
            Indicator = indicator;
            Caption = caption;
        }
    }

    private static readonly Dictionary<string, (string Primary, string? Fallback)> ModuleKeyMap = new(StringComparer.Ordinal)
    {
        ["main_controller"] = ("main_controller", "referee"),
        ["power_manager"] = ("power_manager", "chassis"),
        ["video_transmission"] = ("video_transmission", null),
        ["rfid"] = ("rfid", null),
        ["uwb"] = ("uwb", null),
        ["armor"] = ("armor", null),
        ["light_strip"] = ("light_strip", null),
        ["small_shooter"] = ("small_shooter", "shooter"),
        ["big_shooter"] = ("big_shooter", null),
        ["capacitor"] = ("capacitor", null),
        ["modular_42mm"] = ("modular_42mm", null),
        ["custom_controller"] = ("custom_controller", null),
    };

    private TerminalStore? _store;
    private UserSettingsService? _settings;
    private readonly List<IDisposable> _subscriptions = new();
    private readonly List<RobotCard> _cards = new();
    private readonly List<(RobotCard Card, Action Handler)> _cardHandlers = new();
    private readonly List<ModuleIndicatorItem> _moduleItems = new();
    private readonly HashSet<string> _connectedPeripherals = new(StringComparer.Ordinal);
    private Action? _onExchangePressed;
    private Action? _onRunePressed;
    private Action? _onViewSettlementRequested;
    private bool _indicatorsBuilt;
    private bool _redOutpostSpinStopped;
    private bool _blueOutpostSpinStopped;
    private int _lastStage = -1;
    private int _lastRoundIndex = -1;
    private float _modulePulsePhase;
    private TeamSide _trackedHealthTeam;
    private int _trackedHealthRobotId = -1;
    private int _lastActiveHealth = -1;

    public ArenaMap Minimap { get; private set; } = null!;
    public OperatorCrosshair Crosshair { get; private set; } = null!;
    public RobotPortrait Portrait { get; private set; } = null!;
    public ConnectionStatusWidget ConnectionStatus { get; private set; } = null!;
    public InputStatusWidget InputStatus { get; private set; } = null!;
    public FloatingEventBanner FloatingEvents { get; private set; } = null!;
    public CombatEdgeOverlay EdgeOverlay { get; private set; } = null!;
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
    private Label _energyTelemetryHint = null!;
    private BeveledBar _bufferBar = null!;
    private BeveledBar _heatBar = null!;
    private Label _bufferText = null!;
    private Label _heatText = null!;
    private Label _combatState = null!;
    private Label _fortress = null!;
    private Label _fortressSecondary = null!;
    private Label _redZoneControl = null!;
    private Label _blueZoneControl = null!;
    private Label _redBaseStatusBadge = null!;
    private Label _blueBaseStatusBadge = null!;
    private Label _teamDamageSummary = null!;
    private Label _controlPointsSummary = null!;
    private Label _techLevelSummary = null!;
    private StyleBoxFlat _baseStatusInvincibleStyle = null!;
    private StyleBoxFlat _baseStatusClosedStyle = null!;
    private StyleBoxFlat _baseStatusOpenStyle = null!;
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
        _localHealthBar.EnableTrailingDamage = true;
        _localHealthBar.LowHealthAlert = true;

        // Tighten base health horizontal bounds so BaseStatusBadge and ZoneControl never overlap wide text.
        _redBaseHealth.OffsetRight = -396f;
        _redBaseHealth.AddThemeFontSizeOverride("font_size", 26);
        _blueBaseHealth.OffsetLeft = 396f;
        _blueBaseHealth.AddThemeFontSizeOverride("font_size", 26);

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
        MoveChild(EdgeOverlay, GetChildCount() - 1);
        MoveChild(StatusOverlay, GetChildCount() - 1);
        SetProcess(false);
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
        EdgeOverlay.Bind(store);
        StatusOverlay.Bind(store, commands, settings);
        _minimapDock.BindSettings(settings, _layoutController);
        _layoutEditOverlay?.Initialize(_layoutController, settings);

        var bus = store.Bus;
        _subscriptions.Add(bus.Subscribe<MatchClockUpdatedEvent>(OnClockUpdated));
        _subscriptions.Add(bus.Subscribe<MatchStageUpdatedEvent>(OnMatchStageUpdated));
        _subscriptions.Add(bus.Subscribe<TeamScoreUpdatedEvent>(OnTeamScoreUpdated));
        _subscriptions.Add(bus.Subscribe<BaseHealthUpdatedEvent>(OnBaseHealthUpdated));
        _subscriptions.Add(bus.Subscribe<TeamCombatStatsUpdatedEvent>(_ => RefreshBaseCombatStats()));
        _subscriptions.Add(bus.Subscribe<LogisticsUpdatedEvent>(_ => RefreshTechLevelSummary()));
        _subscriptions.Add(bus.Subscribe<SpecialMechanismUpdatedEvent>(_ => RefreshFortressStatus()));
        _subscriptions.Add(bus.Subscribe<CreditsUpdatedEvent>(OnCreditsUpdated));
        _subscriptions.Add(bus.Subscribe<EnemyCreditsUpdatedEvent>(OnEnemyCreditsUpdated));
        _subscriptions.Add(bus.Subscribe<ActiveRobotChangedEvent>(OnActiveRobotChanged));
        _subscriptions.Add(bus.Subscribe<RobotHealthUpdatedEvent>(OnRobotHealthUpdated));
        _subscriptions.Add(bus.Subscribe<RobotInvincibilityUpdatedEvent>(e =>
        {
            RefreshCard(e.Team, e.RobotId);
            if (_store is not null && e.Team == _store.State.ActiveTeam && e.RobotId == _store.State.ActiveRobotId)
            {
                _localHealthBar.Invulnerable = e.IsInvincible;
            }
        }));
        _subscriptions.Add(bus.Subscribe<RobotStaticMetadataUpdatedEvent>(e => RefreshCard(e.Team, e.RobotId)));
        _subscriptions.Add(bus.Subscribe<RobotPenaltyClearedEvent>(e => RefreshCard(e.Team, e.RobotId)));
        _subscriptions.Add(bus.Subscribe<OutpostSpinStoppedEvent>(e => SetOutpostSpinStopped(e.Side, e.Stopped)));
        _subscriptions.Add(bus.Subscribe<RobotCombatStateUpdatedEvent>(_ =>
        {
            RefreshCombatLabel();
            RefreshPromptButtons();
        }));
        _subscriptions.Add(bus.Subscribe<RobotRespawnStatusUpdatedEvent>(_ => RefreshCombatLabel()));
        _subscriptions.Add(bus.Subscribe<RobotAmmoUpdatedEvent>(OnRobotAmmoUpdated));
        _subscriptions.Add(bus.Subscribe<RobotHeatPowerUpdatedEvent>(OnRobotHeatPowerUpdated));
        _subscriptions.Add(bus.Subscribe<RobotEnergyUpdatedEvent>(OnRobotEnergyUpdated));
        _subscriptions.Add(bus.Subscribe<VehicleCustomStateUpdatedEvent>(_ => RefreshActiveEnergy()));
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
        _subscriptions.Add(bus.Subscribe<SystemEventAppendedEvent>(OnSystemEventAppended));
        _subscriptions.Add(bus.Subscribe<FloatingEventReceivedEvent>(OnFloatingEventReceived));
        _subscriptions.Add(bus.Subscribe<DiagnosticLogAppendedEvent>(e => DebugLogs.AppendLog(e.Message)));
        _subscriptions.Add(bus.Subscribe<RobotMessageUpdatedEvent>(e => _robotMessages.Text = e.Message));
        _subscriptions.Add(bus.Subscribe<ModuleStatusUpdatedEvent>(OnModuleStatusUpdated));
        _subscriptions.Add(bus.Subscribe<PeripheralConnectionChangedEvent>(OnPeripheralConnectionChanged));
        _subscriptions.Add(bus.Subscribe<VideoStatusUpdatedEvent>(OnVideoStatusUpdated));
        _subscriptions.Add(bus.Subscribe<ConnectionStatusChangedEvent>(_ => RefreshConnectionBadge()));
        _subscriptions.Add(bus.Subscribe<TelemetryTopicStalenessChangedEvent>(_ => RefreshConnectionBadge()));
        _subscriptions.Add(bus.Subscribe<DemoStateResetEvent>(_ =>
        {
            _redOutpostSpinStopped = false;
            _blueOutpostSpinStopped = false;
            RefreshAll(snapBars: true, pulsePortrait: false);
        }));
        _subscriptions.Add(bus.Subscribe<SettingsChangedEvent>(_ => RefreshSettings()));

        _redOutpostSpinStopped = _store?.State.Red.OutpostSpinStopped ?? false;
        _blueOutpostSpinStopped = _store?.State.Blue.OutpostSpinStopped ?? false;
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

        EdgeOverlay = new CombatEdgeOverlay
        {
            Name = "CombatEdgeOverlay",
        };
        EdgeOverlay.SetAnchorsPreset(LayoutPreset.FullRect);
        AddChild(EdgeOverlay);

        StatusOverlay = new FullScreenStatusOverlay
        {
            Name = "FullScreenStatusOverlay",
        };
        StatusOverlay.SetAnchorsPreset(LayoutPreset.FullRect);
        _onViewSettlementRequested = () => PanelRequested?.Invoke(PanelHost.Settlement);
        StatusOverlay.ViewSettlementRequested += _onViewSettlementRequested;
        AddChild(StatusOverlay);

        _energyTelemetryHint = new Label
        {
            Name = "EnergyTelemetryHint",
            Text = string.Empty,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
            Visible = false,
        };
        _energyTelemetryHint.SetAnchorsPreset(LayoutPreset.FullRect);
        _energyTelemetryHint.AddThemeFontOverride("font", UiKit.Font());
        _energyTelemetryHint.AddThemeFontSizeOverride("font_size", 10);
        _energyTelemetryHint.AddThemeColorOverride("font_color", UiKit.Muted);
        _energyTelemetryHint.AddThemeColorOverride("font_outline_color", new Color(0.02f, 0.03f, 0.05f, 0.92f));
        _energyTelemetryHint.AddThemeConstantOverride("outline_size", 3);
        _energyBar.AddChild(_energyTelemetryHint);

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

        _redZoneControl = CreateTopZoneControlLabel("RedZoneControl", -300f, -176f, HorizontalAlignment.Right);
        _blueZoneControl = CreateTopZoneControlLabel("BlueZoneControl", 176f, 300f, HorizontalAlignment.Left);

        _baseStatusInvincibleStyle = CreateCompactPillStyle(UiKit.Gold, new Color(0.18f, 0.13f, 0.04f, 0.88f));
        _baseStatusClosedStyle = CreateCompactPillStyle(UiKit.LineStrong, new Color(0.05f, 0.08f, 0.12f, 0.80f));
        _baseStatusOpenStyle = CreateCompactPillStyle(UiKit.Red, new Color(0.28f, 0.06f, 0.05f, 0.94f));
        _redBaseStatusBadge = CreateBaseStatusBadge("RedBaseStatusBadge", -390f, -304f);
        _blueBaseStatusBadge = CreateBaseStatusBadge("BlueBaseStatusBadge", 304f, 390f);

        _teamDamageSummary = UiKit.CreateLabel(this, string.Empty, new Rect2(0f, 0f, 274f, 24f), 13, UiKit.Muted, HorizontalAlignment.Left);
        _teamDamageSummary.Name = "TeamDamageSummary";
        _teamDamageSummary.VerticalAlignment = VerticalAlignment.Center;
        _teamDamageSummary.AnchorLeft = 0.5f;
        _teamDamageSummary.AnchorRight = 0.5f;
        _teamDamageSummary.OffsetLeft = -544f;
        _teamDamageSummary.OffsetTop = 164f;
        _teamDamageSummary.OffsetRight = -270f;
        _teamDamageSummary.OffsetBottom = 188f;
        _teamDamageSummary.GrowHorizontal = GrowDirection.Both;
        _teamDamageSummary.AddThemeColorOverride("font_outline_color", new Color(0.02f, 0.03f, 0.05f, 0.92f));
        _teamDamageSummary.AddThemeConstantOverride("outline_size", 4);
        _teamDamageSummary.Visible = false;

        _controlPointsSummary = UiKit.CreateLabel(this, string.Empty, new Rect2(0f, 0f, 274f, 22f), 13, UiKit.Cyan, HorizontalAlignment.Left);
        _controlPointsSummary.Name = "ControlPointsSummary";
        _controlPointsSummary.VerticalAlignment = VerticalAlignment.Center;
        _controlPointsSummary.AnchorLeft = 0.5f;
        _controlPointsSummary.AnchorRight = 0.5f;
        _controlPointsSummary.OffsetLeft = -544f;
        _controlPointsSummary.OffsetTop = 188f;
        _controlPointsSummary.OffsetRight = -270f;
        _controlPointsSummary.OffsetBottom = 210f;
        _controlPointsSummary.GrowHorizontal = GrowDirection.Both;
        _controlPointsSummary.AddThemeColorOverride("font_outline_color", new Color(0.02f, 0.03f, 0.05f, 0.92f));
        _controlPointsSummary.AddThemeConstantOverride("outline_size", 4);
        _controlPointsSummary.Visible = false;

        _techLevelSummary = UiKit.CreateLabel(this, string.Empty, new Rect2(0f, 0f, 274f, 22f), 13, UiKit.Gold, HorizontalAlignment.Right);
        _techLevelSummary.Name = "TechLevelSummary";
        _techLevelSummary.VerticalAlignment = VerticalAlignment.Center;
        _techLevelSummary.AnchorLeft = 0.5f;
        _techLevelSummary.AnchorRight = 0.5f;
        _techLevelSummary.OffsetLeft = 270f;
        _techLevelSummary.OffsetTop = 188f;
        _techLevelSummary.OffsetRight = 544f;
        _techLevelSummary.OffsetBottom = 210f;
        _techLevelSummary.GrowHorizontal = GrowDirection.Both;
        _techLevelSummary.AddThemeColorOverride("font_outline_color", new Color(0.02f, 0.03f, 0.05f, 0.92f));
        _techLevelSummary.AddThemeConstantOverride("outline_size", 4);
        _techLevelSummary.Visible = false;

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

    private Label CreateBaseStatusBadge(string name, float left, float right)
    {
        var label = UiKit.CreateLabel(this, string.Empty, new Rect2(0f, 0f, right - left, 22f), 12, UiKit.Muted, HorizontalAlignment.Center);
        label.Name = name;
        label.VerticalAlignment = VerticalAlignment.Center;
        label.AnchorLeft = 0.5f;
        label.AnchorRight = 0.5f;
        label.OffsetLeft = left;
        label.OffsetTop = 28f;
        label.OffsetRight = right;
        label.OffsetBottom = 50f;
        label.GrowHorizontal = GrowDirection.Both;
        label.AddThemeStyleboxOverride("normal", _baseStatusClosedStyle);
        label.Visible = false;
        return label;
    }

    private static StyleBoxFlat CreateCompactPillStyle(Color border, Color bg) => new()
    {
        BgColor = bg,
        BorderColor = new Color(border, 0.88f),
        BorderWidthLeft = 2,
        BorderWidthTop = 1,
        BorderWidthRight = 1,
        BorderWidthBottom = 1,
        CornerRadiusTopLeft = 3,
        CornerRadiusTopRight = 3,
        CornerRadiusBottomRight = 3,
        CornerRadiusBottomLeft = 3,
        ContentMarginLeft = 6,
        ContentMarginRight = 6,
        ContentMarginTop = 1,
        ContentMarginBottom = 1,
        AntiAliasing = false,
    };

    private Label CreateTopZoneControlLabel(string name, float left, float right, HorizontalAlignment align)
    {
        var label = UiKit.CreateLabel(this, string.Empty, new Rect2(0f, 0f, right - left, 24f), 12, UiKit.Muted, align);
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
                ("main_controller", "主控模块"),
                ("power_manager", "电源管理"),
                ("video_transmission", "图传模块"),
                ("rfid", "RFID识别"),
                ("uwb", "UWB定位"),
                ("armor", "装甲模块"),
            },
            new[]
            {
                ("light_strip", "灯条模块"),
                ("small_shooter", "17mm测速"),
                ("big_shooter", "42mm测速"),
                ("capacitor", "电容模块"),
                ("modular_42mm", "42mm权限"),
                ("custom_controller", "自定义控制器"),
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
                var indicator = UiKit.CreateLabel(_moduleStatusBar, "▰", new Rect2(x, y, 19f, 26f), 19, UiKit.Dim);
                var caption = UiKit.CreateLabel(_moduleStatusBar, title, new Rect2(x + 20f, y, width - 20f, 26f), 15);
                _moduleItems.Add(new ModuleIndicatorItem(key, rowIndex, width, indicator, caption));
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
        _lastRoundIndex = state.RoundIndex;
        _lastStage = state.CurrentStage;
        _redOutpostSpinStopped = state.Red.OutpostSpinStopped;
        _blueOutpostSpinStopped = state.Blue.OutpostSpinStopped;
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
        RefreshTechLevelSummary();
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
        RefreshClockColor(e.RemainingSeconds);
    }

    private void OnMatchStageUpdated(MatchStageUpdatedEvent e)
    {
        if ((_lastRoundIndex >= 0 && e.CurrentRound != _lastRoundIndex)
            || (_lastStage >= 4 && e.CurrentStage <= 1))
        {
            _redOutpostSpinStopped = false;
            _blueOutpostSpinStopped = false;
            if (_store is not null)
            {
                RefreshOutpostLabel(TeamSide.Red, _store.State.Red.OutpostHealth);
                RefreshOutpostLabel(TeamSide.Blue, _store.State.Blue.OutpostHealth);
            }
        }
        _lastRoundIndex = e.CurrentRound;
        _lastStage = e.CurrentStage;

        RefreshRoundText();
        if (_store is not null)
        {
            RefreshClockColor(_store.State.RemainingSeconds);
        }
        RefreshTeamDamageSummary();
        RefreshTechLevelSummary();
    }

    private void RefreshClockColor(int remainingSeconds)
    {
        var isCriticalCountdown = _store is not null
            && _store.State.CurrentStage == 4
            && remainingSeconds > 0
            && remainingSeconds <= 10;
        SetFontColor(_time, isCriticalCountdown ? UiKit.Red : UiKit.Text);
    }

    private void RefreshRoundText()
    {
        if (_store is null)
        {
            return;
        }
        var state = _store.State;
        var roundPart = state.TotalRounds > 0
            ? $"第 {state.RoundIndex}/{state.TotalRounds} 局"
            : $"第 {state.RoundIndex} 局";
        var stageLabel = MatchTextFormatter.FormatStage(state.CurrentStage);
        var pausedSuffix = state.MatchPaused ? " · 暂停" : string.Empty;
        _round.Text = $"{roundPart} · {stageLabel}{pausedSuffix}";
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

    public void SetOutpostSpinStopped(TeamSide side, bool stopped)
    {
        if (side == TeamSide.Red)
        {
            if (_redOutpostSpinStopped == stopped) return;
            _redOutpostSpinStopped = stopped;
        }
        else
        {
            if (_blueOutpostSpinStopped == stopped) return;
            _blueOutpostSpinStopped = stopped;
        }

        if (_store is not null)
        {
            RefreshOutpostLabel(side, _store.State.GetTeam(side).OutpostHealth);
        }
    }

    private void OnBaseHealthUpdated(BaseHealthUpdatedEvent e)
    {
        var ratio = (float)e.BaseHealth / Math.Max(e.BaseMaxHealth, 1);
        var outpostRatio = (float)e.OutpostHealth / TeamState.OutpostFullHealth;
        var baseText = $"{e.BaseHealth} / {e.BaseMaxHealth}";
        if (e.Side == TeamSide.Red)
        {
            _redBaseBar.Ratio = ratio;
            _redBaseHealth.Text = baseText;
            _redOutpostBar.Ratio = outpostRatio;
        }
        else
        {
            _blueBaseBar.Ratio = ratio;
            _blueBaseHealth.Text = baseText;
            _blueOutpostBar.Ratio = outpostRatio;
        }
        RefreshOutpostLabel(e.Side, e.OutpostHealth);
    }

    private void RefreshOutpostLabel(TeamSide side, int outpostHealth)
    {
        var label = side == TeamSide.Red ? _redOutpost : _blueOutpost;
        var prefix = side == TeamSide.Red ? "R 前哨" : "B 前哨";
        var spinStopped = side == TeamSide.Red ? _redOutpostSpinStopped : _blueOutpostSpinStopped;

        if (outpostHealth <= 0)
        {
            label.Text = $"{prefix} 已摧毁";
            SetFontColor(label, UiKit.Red);
        }
        else if (spinStopped)
        {
            label.Text = $"{prefix} {outpostHealth}/{TeamState.OutpostFullHealth} · 停转";
            SetFontColor(label, UiKit.Gold);
        }
        else
        {
            label.Text = $"{prefix} {outpostHealth}/{TeamState.OutpostFullHealth}";
            SetFontColor(label, UiKit.Muted);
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
        RefreshTechLevelSummary();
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
            var robot = _store.State.GetActiveRobot();
            if (robot is not null)
            {
                RefreshCrosshairLowAmmo(robot);
            }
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

    private void RefreshActiveEnergy()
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
        UpdateActiveEnergy(robot.ChassisEnergy, robot.BufferEnergy, robot.ChassisEnergyLimit, robot.BufferEnergyLimit);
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
        RefreshCrosshairLowAmmo(robot);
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
        var localVisible = _settings?.Current.GetHudLayout(HudElementIds.LocalStatus).Visible ?? true;
        var showLevel = localVisible && robot.Level > 0 && (robot.HasExperience || robot.Id == 1);
        var showExp = localVisible && robot.HasExperience;
        _localLevelLabel.Visible = showLevel;
        _expLabel.Visible = showExp;
        _expBar.Visible = showExp;
        if (showLevel)
        {
            _localLevelLabel.Text = $"Lv.{robot.Level}";
        }
        if (showExp)
        {
            var ratio = Math.Clamp(robot.ExpRatio, 0f, 1f);
            _expLabel.Text = $"经验 {ratio * 100f:F0}%";
            _expBar.Ratio = ratio;
        }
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
        UpdateBaseStatusBadge(_redBaseStatusBadge, state.Red.BaseStatus, topBarVisible);
        UpdateBaseStatusBadge(_blueBaseStatusBadge, state.Blue.BaseStatus, topBarVisible);
        UpdateZoneControlLabel(_redZoneControl, state.Red, TeamSide.Red, state.ActiveTeam, topBarVisible);
        UpdateZoneControlLabel(_blueZoneControl, state.Blue, TeamSide.Blue, state.ActiveTeam, topBarVisible);
        RefreshTeamDamageSummary();
    }

    private void UpdateBaseStatusBadge(Label badge, int baseStatus, bool topBarVisible)
    {
        if (!topBarVisible)
        {
            badge.Visible = false;
            return;
        }

        switch (baseStatus)
        {
            case 0:
                badge.Text = "无敌锁";
                SetFontColor(badge, UiKit.Gold);
                badge.AddThemeStyleboxOverride("normal", _baseStatusInvincibleStyle);
                badge.Visible = true;
                break;
            case 1:
                badge.Text = "护甲闭合";
                SetFontColor(badge, UiKit.Muted);
                badge.AddThemeStyleboxOverride("normal", _baseStatusClosedStyle);
                badge.Visible = true;
                break;
            case 2:
                badge.Text = "▲ 护甲展开";
                SetFontColor(badge, UiKit.Red.Lightened(0.22f));
                badge.AddThemeStyleboxOverride("normal", _baseStatusOpenStyle);
                badge.Visible = true;
                break;
            default:
                badge.Visible = false;
                break;
        }
    }

    private void RefreshTeamDamageSummary()
    {
        if (_store is null)
        {
            return;
        }
        var state = _store.State;
        var topBarVisible = _settings?.Current.GetHudLayout(HudElementIds.TopBar).Visible ?? true;
        var hasDamage = state.Red.TotalDamage > 0 || state.Blue.TotalDamage > 0;
        var showDamage = topBarVisible && (hasDamage || state.CurrentStage is 4 or 5);
        _teamDamageSummary.Visible = showDamage;
        if (showDamage)
        {
            _teamDamageSummary.Text = $"总伤害  R {state.Red.TotalDamage} : B {state.Blue.TotalDamage}";
        }

        var hasCp = state.Red.TotalControlPoints > 0 || state.Blue.TotalControlPoints > 0;
        var showCp = topBarVisible && (hasCp || state.CurrentStage is 4 or 5);
        _controlPointsSummary.Visible = showCp;
        if (showCp)
        {
            _controlPointsSummary.Text = $"控制度 CP  R {state.Red.TotalControlPoints} : B {state.Blue.TotalControlPoints}";
        }
    }

    private void RefreshTechLevelSummary()
    {
        if (_store is null)
        {
            return;
        }
        var state = _store.State;
        var topBarVisible = _settings?.Current.GetHudLayout(HudElementIds.TopBar).Visible ?? true;
        var showTech = topBarVisible && (state.TechLevel > 0 || state.EncryptionLevel > 0 || state.IsLiveMode || state.CurrentStage is 4 or 5);
        _techLevelSummary.Visible = showTech;
        if (showTech)
        {
            _techLevelSummary.Text = $"科技 Lv.{state.TechLevel} · 加密 Lv.{state.EncryptionLevel}";
        }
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
        else if (robotId is 6 or 8)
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

    public static Color ResolveModuleIndicatorColor(ModuleVisualState state) => state switch
    {
        ModuleVisualState.Online => UiKit.Green,
        ModuleVisualState.Warning => UiKit.Gold,
        ModuleVisualState.Offline => UiKit.Red,
        _ => UiKit.Dim,
    };

    public static bool IsModuleApplicableToRobot(string moduleKey, int robotId) =>
        moduleKey == "custom_controller" || LiveScenario.IsModuleApplicableToRobot(moduleKey, robotId);

    public static ModuleVisualState ResolveModuleVisualState(MatchState state, string key)
    {
        if (key == "custom_controller")
        {
            var online = (state.ModuleStates.TryGetValue(key, out var ccState) && ccState == ModuleConnectionState.Online)
                         || (state.Modules.TryGetValue(key, out var ccOnline) && ccOnline);
            return online ? ModuleVisualState.Online : ModuleVisualState.Unknown;
        }
        if (key == "small_shooter" && state.SmallShooterFault)
        {
            return ModuleVisualState.Warning;
        }
        if (key == "big_shooter" && state.BigShooterFault)
        {
            return ModuleVisualState.Warning;
        }
        if (!ModuleKeyMap.TryGetValue(key, out var keys))
        {
            return ModuleVisualState.Unknown;
        }
        if (state.ModuleStates.TryGetValue(keys.Primary, out var primaryState))
        {
            return MapModuleConnectionState(primaryState);
        }
        if (keys.Fallback is not null && state.ModuleStates.TryGetValue(keys.Fallback, out var fallbackState))
        {
            return MapModuleConnectionState(fallbackState);
        }
        var hasState = state.Modules.TryGetValue(keys.Primary, out var onlineFlag);
        if (!hasState && keys.Fallback is not null)
        {
            hasState = state.Modules.TryGetValue(keys.Fallback, out onlineFlag);
        }
        if (!hasState)
        {
            return ModuleVisualState.Unknown;
        }
        return onlineFlag ? ModuleVisualState.Online : ModuleVisualState.Offline;
    }

    private ModuleConnectionState ResolveDetailedModuleState(MatchState state, string key)
    {
        if (key == "custom_controller")
        {
            var connected = _connectedPeripherals.Count > 0
                || (state.ModuleStates.TryGetValue(key, out var ccState) && ccState == ModuleConnectionState.Online)
                || (state.Modules.TryGetValue(key, out var ccOnline) && ccOnline);
            return connected ? ModuleConnectionState.Online : ModuleConnectionState.Unknown;
        }
        if (key == "small_shooter" && state.SmallShooterFault)
        {
            return ModuleConnectionState.Fault;
        }
        if (key == "big_shooter" && state.BigShooterFault)
        {
            return ModuleConnectionState.Fault;
        }
        if (!ModuleKeyMap.TryGetValue(key, out var keys))
        {
            return ModuleConnectionState.Unknown;
        }
        if (state.ModuleStates.TryGetValue(keys.Primary, out var primaryState))
        {
            return primaryState;
        }
        if (keys.Fallback is not null && state.ModuleStates.TryGetValue(keys.Fallback, out var fallbackState))
        {
            return fallbackState;
        }
        var hasState = state.Modules.TryGetValue(keys.Primary, out var online);
        if (!hasState && keys.Fallback is not null)
        {
            hasState = state.Modules.TryGetValue(keys.Fallback, out online);
        }
        if (!hasState)
        {
            return ModuleConnectionState.Unknown;
        }
        return online ? ModuleConnectionState.Online : ModuleConnectionState.Offline;
    }

    private static ModuleVisualState MapModuleConnectionState(ModuleConnectionState state) => state switch
    {
        ModuleConnectionState.Online => ModuleVisualState.Online,
        ModuleConnectionState.NonstandardOnline or ModuleConnectionState.Fault => ModuleVisualState.Warning,
        ModuleConnectionState.Offline => ModuleVisualState.Offline,
        _ => ModuleVisualState.Unknown,
    };

    private static Color ResolveDetailedModuleColor(ModuleConnectionState state) => state switch
    {
        ModuleConnectionState.Online => UiKit.Green,
        ModuleConnectionState.NonstandardOnline => UiKit.Gold,
        ModuleConnectionState.Fault => ModuleFaultColor,
        ModuleConnectionState.Offline => UiKit.Red,
        _ => UiKit.Dim,
    };

    private void RefreshAllModuleIndicators()
    {
        if (_store is null)
        {
            return;
        }
        var state = _store.State;
        var rowX = new float[2];
        var anyAnimated = false;
        foreach (var item in _moduleItems)
        {
            var applicable = IsModuleApplicableToRobot(item.Key, state.ActiveRobotId);
            item.Indicator.Visible = applicable;
            item.Caption.Visible = applicable;
            if (!applicable)
            {
                item.DetailedState = ModuleConnectionState.Unknown;
                continue;
            }

            var x = rowX[item.Row];
            var y = item.Row * 30f;
            item.Indicator.Position = new Vector2(x, y);
            item.Caption.Position = new Vector2(x + 20f, y);
            rowX[item.Row] = x + item.Width + 10f;

            var detailed = ResolveDetailedModuleState(state, item.Key);
            item.DetailedState = detailed;
            if (detailed is ModuleConnectionState.Fault or ModuleConnectionState.Offline)
            {
                anyAnimated = true;
            }
            SetFontColor(item.Indicator, ResolveDetailedModuleColor(detailed));
            SetFontColor(item.Caption, detailed == ModuleConnectionState.Unknown ? UiKit.Muted : UiKit.Text);
        }
        if (!anyAnimated)
        {
            _modulePulsePhase = 0f;
        }
        SetProcess(anyAnimated);
    }

    public override void _Process(double delta)
    {
        _modulePulsePhase += (float)delta;
        var faultAlpha = 0.30f + 0.70f * (0.5f + 0.5f * MathF.Sin(_modulePulsePhase * 8.0f));
        var offlineAlpha = 0.45f + 0.55f * (0.5f + 0.5f * MathF.Sin(_modulePulsePhase * 3.8f));
        var anyAnimated = false;
        foreach (var item in _moduleItems)
        {
            if (!item.Indicator.Visible)
            {
                continue;
            }
            if (item.DetailedState == ModuleConnectionState.Fault)
            {
                anyAnimated = true;
                SetFontColor(item.Indicator, new Color(ModuleFaultColor, faultAlpha));
            }
            else if (item.DetailedState == ModuleConnectionState.Offline)
            {
                anyAnimated = true;
                SetFontColor(item.Indicator, new Color(UiKit.Red, offlineAlpha));
            }
        }
        if (!anyAnimated)
        {
            SetProcess(false);
        }
    }

    private void OnPeripheralConnectionChanged(PeripheralConnectionChangedEvent e)
    {
        if (e.Connected)
        {
            _connectedPeripherals.Add(e.PeripheralId);
        }
        else
        {
            _connectedPeripherals.Remove(e.PeripheralId);
        }
        RefreshAllModuleIndicators();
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

    private static int ResolveRobotPenaltyType(MatchState state, RobotState robot, bool isActive)
    {
        if (robot.PenaltyType > 0)
        {
            return robot.PenaltyType;
        }
        if (!robot.IsPenalized)
        {
            return 0;
        }
        if (isActive && state.HasPenalty && state.LastPenalty.PenaltyType > 0)
        {
            return state.LastPenalty.PenaltyType;
        }
        return 1;
    }

    private void RefreshAllCards()
    {
        if (_store is null)
        {
            return;
        }
        var state = _store.State;
        var redSquadVisible = _settings?.Current.GetHudLayout(HudElementIds.RedSquad).Visible ?? true;
        var blueSquadVisible = _settings?.Current.GetHudLayout(HudElementIds.BlueSquad).Visible ?? true;
        foreach (var card in _cards)
        {
            var team = state.GetTeam(card.Side);
            var member = team?.FindRobot(card.RobotId);
            var squadVisible = card.Side == "blue" ? blueSquadVisible : redSquadVisible;
            var isEnemy = card.Side != state.ActiveTeam.ToCode();
            if (member is not null)
            {
                card.Visible = squadVisible;
                var isActive = state.ActiveRobotId == member.Id && !isEnemy;
                card.UpdateRobot(member, isActive, state.IsLiveMode, ResolveRobotPenaltyType(state, member, isActive), isEnemy);
            }
            else if (card.RobotId == 5)
            {
                card.Visible = false;
            }
            else
            {
                card.Visible = squadVisible;
                card.UpdateRobot(LiveScenario.CreateOfflineRobot(card.RobotId), false, state.IsLiveMode, 0, isEnemy);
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
        var squadVisible = _settings?.Current.GetHudLayout(side == TeamSide.Blue ? HudElementIds.BlueSquad : HudElementIds.RedSquad).Visible ?? true;
        var isEnemy = side != state.ActiveTeam;
        foreach (var card in _cards)
        {
            if (card.Side == sideCode && card.RobotId == robotId)
            {
                if (member is null)
                {
                    if (card.RobotId == 5)
                    {
                        card.Visible = false;
                    }
                    continue;
                }
                card.Visible = squadVisible;
                var isActive = state.ActiveRobotId == robotId && !isEnemy;
                card.UpdateRobot(member, isActive, state.IsLiveMode, ResolveRobotPenaltyType(state, member, isActive), isEnemy);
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
        _trackedHealthTeam = state.ActiveTeam;
        _trackedHealthRobotId = robot.Id;
        _lastActiveHealth = robot.HasHealthSample ? robot.Health : -1;
        Portrait.UpdateRobot(robot, state.ActiveTeam);
        UpdateActiveHealth(robot, state.ActiveTeam, allowHitFeedback: false);
        _activeId.Text = robot.Id.ToString();
        _ammo.Text = robot.Ammo.ToString();
        _muzzleSpeed.Text = $"{robot.MuzzleSpeed:F1}";
        UpdateActiveEnergy(robot.ChassisEnergy, robot.BufferEnergy, robot.ChassisEnergyLimit, robot.BufferEnergyLimit);
        UpdateActiveHeat(robot.Heat, robot.HeatLimit);
        RefreshActiveExperience();
        RefreshActiveBuffs();
        RefreshPromptButtons();
        RefreshCrosshairLowAmmo(robot);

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

    private void UpdateActiveHealth(RobotState robot, TeamSide side, bool allowHitFeedback = true)
    {
        if (allowHitFeedback
            && robot.HasHealthSample
            && _trackedHealthTeam == side
            && _trackedHealthRobotId == robot.Id
            && _lastActiveHealth > 0
            && robot.Health < _lastActiveHealth)
        {
            Crosshair.TriggerHitFlash();
        }
        _trackedHealthTeam = side;
        _trackedHealthRobotId = robot.Id;
        if (robot.HasHealthSample)
        {
            _lastActiveHealth = robot.Health;
        }

        var color = side == TeamSide.Red ? UiKit.Red : UiKit.Blue;
        _localHealth.Text = robot.HasHealthSample ? $"{robot.Health} / {robot.MaxHealth}" : "— / —";
        _localHealthBar.Ratio = (float)robot.Health / Math.Max(robot.MaxHealth, 1);
        _localHealthBar.Tint = color;
        _localHealthBar.Invulnerable = robot.IsInvincible;
        RefreshCombatLabel();
        RefreshCrosshairLowAmmo(robot);
    }

    private void RefreshCrosshairLowAmmo(RobotState robot)
    {
        if (_store is null)
        {
            return;
        }
        var state = _store.State;
        var isArmed = robot.Id is 1 or 3 or 4 or 5 or 7;
        var hasWeaponSample = !state.IsLiveMode || robot.HeatLimit > 0f || robot.Ammo > 0;
        var alive = robot.HasHealthSample && !robot.IsDead && (!state.IsLiveMode || robot.Online);
        Crosshair.LowAmmoWarning = alive && isArmed && hasWeaponSample && robot.Ammo <= 10;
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
        var localOpacity = _settings?.Current.GetHudLayout(HudElementIds.LocalStatus).Opacity ?? 1f;
        var isLive = _store?.State.IsLiveMode ?? false;

        if (!isLive || chassisEnergy > 0.01f)
        {
            _energyBar.Ratio = Math.Clamp(chassisEnergy / maxChassis, 0f, 1f);
            _energyBar.Tint = UiKit.Cyan;
            _energyBar.Modulate = new Color(1f, 1f, 1f, localOpacity);
            _energyTelemetryHint.Visible = false;
        }
        else if (_store?.State.VehicleCustom is { HasData: true, Common: { } common })
        {
            _energyBar.Ratio = Math.Clamp(common.CapEnergyPct / 100f, 0f, 1f);
            _energyBar.Tint = common.CapEnergyPct <= 20 ? UiKit.Gold : UiKit.Cyan;
            _energyBar.Modulate = new Color(1f, 1f, 1f, localOpacity);
            _energyTelemetryHint.Text = $"超电 {common.CapEnergyPct}%";
            _energyTelemetryHint.Visible = true;
        }
        else
        {
            _energyBar.Ratio = 0f;
            _energyBar.Tint = UiKit.Dim;
            _energyBar.Modulate = new Color(1f, 1f, 1f, 0.45f * localOpacity);
            _energyTelemetryHint.Text = "底盘能量无遥测";
            _energyTelemetryHint.Visible = true;
        }

        _bufferBar.Ratio = Math.Clamp(bufferEnergy / maxBuffer, 0f, 1f);
        _bufferText.Text = $"缓冲能量 {(int)MathF.Round(bufferEnergy)} / {(int)MathF.Round(maxBuffer)} J";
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

    private void OnSystemEventAppended(SystemEventAppendedEvent e)
    {
        if (_store is not null && e.Message.Contains("停止旋转", StringComparison.Ordinal))
        {
            var side = ResolveOutpostEventSide(e.Message, _store.State.ActiveTeam);
            SetOutpostSpinStopped(side, true);
        }
        RefreshSystemEvents();
    }

    private void OnFloatingEventReceived(FloatingEventReceivedEvent e)
    {
        if (_store is not null && e.Entry.EventId == 12)
        {
            var side = ResolveOutpostEventSide(e.Entry.Text, _store.State.ActiveTeam);
            SetOutpostSpinStopped(side, true);
        }
    }

    private static TeamSide ResolveOutpostEventSide(string message, TeamSide activeTeam)
    {
        if (message.Contains("R 前哨", StringComparison.Ordinal) || message.Contains("红方前哨", StringComparison.Ordinal))
        {
            return TeamSide.Red;
        }
        if (message.Contains("B 前哨", StringComparison.Ordinal) || message.Contains("蓝方前哨", StringComparison.Ordinal))
        {
            return TeamSide.Blue;
        }
        return activeTeam == TeamSide.Red ? TeamSide.Blue : TeamSide.Red;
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
            GetNodeOrNull<Control>("EconomyPlate"), _credits, _enemyCredits, _fortress, _fortressSecondary, _teamDamageSummary,
            _controlPointsSummary, _techLevelSummary,
            GetNodeOrNull<Control>("RedLogo"), GetNodeOrNull<Control>("BlueLogo"),
            _redBaseHealth, _blueBaseHealth, _redBaseStatusBadge, _blueBaseStatusBadge, _redZoneControl, _blueZoneControl,
            _redBaseBar, _blueBaseBar,
            _redOutpost, _blueOutpost, _redOutpostBar, _blueOutpostBar,
            GetNodeOrNull<Control>("AliveRedPlate"), _aliveRed,
            GetNodeOrNull<Control>("AliveBluePlate"), _aliveBlue,
            _demoBadge, _videoStatus,
        });
        _layoutController.MarkDynamicVisibility(_enemyCredits);
        _layoutController.MarkDynamicVisibility(_redZoneControl);
        _layoutController.MarkDynamicVisibility(_blueZoneControl);
        _layoutController.MarkDynamicVisibility(_redBaseStatusBadge);
        _layoutController.MarkDynamicVisibility(_blueBaseStatusBadge);
        _layoutController.MarkDynamicVisibility(_teamDamageSummary);
        _layoutController.MarkDynamicVisibility(_controlPointsSummary);
        _layoutController.MarkDynamicVisibility(_techLevelSummary);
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
            if (card.RobotId == 5)
            {
                _layoutController.MarkDynamicVisibility(card);
            }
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
            RefreshTechLevelSummary();
            RefreshFortressStatus();
            RefreshAllCards();
            RefreshActiveEnergy();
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
