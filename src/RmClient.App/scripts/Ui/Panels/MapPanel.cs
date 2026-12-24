using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.App.Ui.Components;
using RmClient.App.Ui.Panels.Settings;
using RmClient.Core.Commands;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Events.Tactical;
using RmClient.Core.Settings;
using RmClient.Core.State;

namespace RmClient.App.Ui.Panels;

public partial class MapPanel : TerminalPanel
{
    private const int SentryRobotId = 7;
    private const int TeamBroadcastIncludeSentryOption = -2;

    private ArenaMap _map = null!;
    private OptionButton _kind = null!;
    private OptionButton _receiver = null!;
    private OptionButton _enemyTargetChoice = null!;
    private readonly List<int> _receiverIds = new();
    private static readonly int[] EnemyTargetIds = { 0, 1, 3, 4, 5, 6, 7 };
    private int _receiverId = TerminalCommands.TeamReceiver;
    private int _selectedEnemyId;
    private Label _note = null!;
    private Button _undoButton = null!;
    private Button _clearButton = null!;
    private Control _markerContainer = null!;
    private Control _sentryContainer = null!;
    private Button _tabMarker = null!;
    private Button _tabSentry = null!;
    private Button _forwardSentryBtn = null!;
    private Label _sentryStatusLabel = null!;
    private Label _commanderBadge = null!;
    private Button _switchVideoPortBtn = null!;
    private bool _sentryMode;
    private bool _forwardToSentry;
    private int _customAscii;
    private int _markerTotal;
    private NormalizedPoint _lastMarkerPos = new(0.5f, 0.5f);

    public ArenaMap ArenaMapView => _map;
    public int SelectedReceiverId => ResolveCommandReceiverId(_receiverId, _forwardToSentry);
    public int SelectedEnemyTargetId => _selectedEnemyId;
    public IReadOnlyList<int> ReceiverIds => _receiverIds;
    public bool IsSentryMode => _sentryMode;
    public bool ForwardToSentry => _forwardToSentry;
    public int CustomAscii => _customAscii;

    protected override void RegisterEventSubscriptions()
    {
        SubscribeRefresh<ActiveRobotChangedEvent>();
        SubscribeRefresh<SentryStatusUpdatedEvent>();
        SubscribeRefresh<SentryControlResultEvent>();
        SubscribeRefresh<DemoStateResetEvent>();
        SubscribeRefresh<SettingsChangedEvent>();
        Subscribe<TeamCoordinationUpdatedEvent>(_ => OnTeamCoordinationUpdated());
    }

    protected override void BuildContent()
    {
        var area = Body.GetNode<Control>("MapArea");
        _map = new ArenaMap
        {
            Name = "ArenaMap",
            Interactive = true,
            FocusMode = FocusModeEnum.All,
        };
        area.AddChild(_map);
        UiKit.SetRect(_map, 1f, 1f, 1068f, 586f);
        _map.MarkerRequested += OnMarkerRequested;
        _map.EnemyTargetClicked += OnEnemyTargetClicked;
        _map.GuiInput += OnMapGuiInput;

        var section = Body.GetNode<Control>("MarkerControls");
        _tabMarker = ButtonAt(Body, "地图标记", new Rect2(1120f, 70f, 104f, 34f), () => SetSentryMode(false));
        _tabSentry = ButtonAt(Body, "哨兵支援", new Rect2(1232f, 70f, 104f, 34f), () => SetSentryMode(true));

        _markerContainer = new Control { Name = "MarkerContainer" };
        section.AddChild(_markerContainer);
        _markerContainer.SetAnchorsPreset(LayoutPreset.FullRect);

        TextAt(_markerContainer, "地图标记", new Rect2(12f, 4f, 192f, 28f), 20, UiKit.Accent);
        _kind = ChoiceAt(_markerContainer, new[] { "A  进攻", "B  防守", "I  警戒" }, new Rect2(12f, 36f, 192f, 36f), idx => SelectKind((int)idx));
        _commanderBadge = TextAt(_markerContainer, string.Empty, new Rect2(12f, 74f, 192f, 18f), 11, UiKit.Gold);
        _commanderBadge.Visible = false;
        TextAt(_markerContainer, "接收目标", new Rect2(12f, 94f, 192f, 22f), 15);
        _receiver = ChoiceAt(_markerContainer, new[] { "全队广播（不含哨兵）" }, new Rect2(12f, 118f, 192f, 34f), OnSelectReceiver);

        TextAt(_markerContainer, "锁定敌方目标", new Rect2(12f, 156f, 192f, 22f), 15);
        string[] enemyItems =
        {
            "无目标(坐标标点)",
            "敌方 1号 重装",
            "敌方 3号 步兵",
            "敌方 4号 步兵",
            "敌方 5号 步兵",
            "敌方 6号 空中系统",
            "敌方 7号 哨兵",
        };
        _enemyTargetChoice = ChoiceAt(_markerContainer, enemyItems, new Rect2(12f, 180f, 192f, 34f), OnSelectEnemyTarget);

        string[] titles = { "A  进攻", "B  防守", "I  警戒" };
        for (var i = 0; i < MapMarkerIcon.Kinds.Length; i++)
        {
            var kind = MapMarkerIcon.Kinds[i];
            var icon = new MapMarkerIcon { Kind = kind };
            _markerContainer.AddChild(icon);
            UiKit.SetRect(icon, 12f, 222f + i * 28f, 24f, 24f);
            TextAt(_markerContainer, titles[i], new Rect2(44f, 222f + i * 28f, 160f, 24f), 15, MapMarkerIcon.KindColors[kind]);
        }

        _undoButton = ButtonAt(_markerContainer, "清除本地最近标记", new Rect2(12f, 314f, 192f, 34f), OnUndoMarker);
        _clearButton = ButtonAt(_markerContainer, "清空标记", new Rect2(12f, 354f, 192f, 34f), OnClearMarkers);

        ButtonAt(_markerContainer, "集火 [1]", new Rect2(12f, 396f, 92f, 32f), () => SendMacro(TacticalMacroKind.FocusTarget));
        ButtonAt(_markerContainer, "求经济 [2]", new Rect2(112f, 396f, 92f, 32f), () => SendMacro(TacticalMacroKind.NeedEconomy));
        ButtonAt(_markerContainer, "残血 [3]", new Rect2(12f, 434f, 92f, 32f), () => SendMacro(TacticalMacroKind.EnemyLowOrEmpty));
        ButtonAt(_markerContainer, "求支援 [4]", new Rect2(112f, 434f, 92f, 32f), () => SendMacro(TacticalMacroKind.NeedSupport));

        _switchVideoPortBtn = ButtonAt(_markerContainer, "切空中系统图传", new Rect2(12f, 474f, 192f, 28f), OnToggleCommanderVideoPort);
        _switchVideoPortBtn.AddThemeFontSizeOverride("font_size", 13);
        _switchVideoPortBtn.Visible = false;

        _note = TextAt(_markerContainer, "左键标记，右键清除本地最近标记（不撤销已发指令）。", new Rect2(12f, 506f, 192f, 78f), 12, UiKit.Muted);
        _note.Name = "MarkerInstructions";
        _note.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _note.TextOverrunBehavior = TextServer.OverrunBehavior.NoTrimming;
        _note.ClipText = false;
        _note.VerticalAlignment = VerticalAlignment.Top;
        _note.Size = new Vector2(192f, 78f);

        _sentryContainer = new Control { Name = "SentryContainer", Visible = false };
        section.AddChild(_sentryContainer);
        _sentryContainer.SetAnchorsPreset(LayoutPreset.FullRect);

        TextAt(_sentryContainer, "战术支援哨兵", new Rect2(12f, 4f, 192f, 32f), 20, UiKit.Cyan);
        _sentryStatusLabel = TextAt(_sentryContainer, "姿态：未知", new Rect2(12f, 38f, 192f, 58f), 13, UiKit.Text);
        _sentryStatusLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _sentryStatusLabel.VerticalAlignment = VerticalAlignment.Top;

        _forwardSentryBtn = ButtonAt(_sentryContainer, "转发标记给哨兵：关", new Rect2(12f, 100f, 192f, 36f), ToggleForwardToSentry);
        ButtonAt(_sentryContainer, "补给点补弹", new Rect2(12f, 144f, 192f, 34f), () => RequestSentryCmd(1, "哨兵补给点补弹"));
        ButtonAt(_sentryContainer, "免费复活", new Rect2(12f, 184f, 92f, 34f), () => RequestSentryCmd(5, "哨兵免费复活"));
        ButtonAt(_sentryContainer, "付费复活", new Rect2(112f, 184f, 92f, 34f), () => RequestSentryCmd(6, "哨兵付费复活"));
        ButtonAt(_sentryContainer, "远程补弹", new Rect2(12f, 224f, 92f, 34f), () => RequestSentryCmd(3, "哨兵远程补弹"));
        ButtonAt(_sentryContainer, "远程回血", new Rect2(112f, 224f, 92f, 34f), () => RequestSentryCmd(4, "哨兵远程回血"));
        ButtonAt(_sentryContainer, "进攻姿态", new Rect2(12f, 266f, 92f, 34f), () => RequestSentryCmd(7, "哨兵切换进攻姿态"));
        ButtonAt(_sentryContainer, "强化进攻", new Rect2(112f, 266f, 92f, 34f), () => RequestSentryCmd(10, "哨兵强化进攻姿态"));
        ButtonAt(_sentryContainer, "防御姿态", new Rect2(12f, 306f, 92f, 34f), () => RequestSentryCmd(8, "哨兵切换防御姿态"));
        ButtonAt(_sentryContainer, "强化防御", new Rect2(112f, 306f, 92f, 34f), () => RequestSentryCmd(11, "哨兵强化防御姿态"));
        ButtonAt(_sentryContainer, "移动姿态", new Rect2(12f, 346f, 92f, 34f), () => RequestSentryCmd(9, "哨兵切换移动姿态"));
        ButtonAt(_sentryContainer, "强化移动", new Rect2(112f, 346f, 92f, 34f), () => RequestSentryCmd(12, "哨兵强化移动姿态"));
        var sentryNote = TextAt(_sentryContainer, "自动模式下 50 金币消耗已包含在各指令总金额中；半自动模式免费。", new Rect2(12f, 392f, 192f, 68f), 13, UiKit.Muted);
        sentryNote.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        sentryNote.VerticalAlignment = VerticalAlignment.Top;

        _markerTotal = _map.MarkerCount;
        _map.MarkersChanged += OnMarkersChanged;
        UpdateMarkerButtons();
        SetProcessUnhandledKeyInput(false);
    }

    public override void _ExitTree()
    {
        if (IsInstanceValid(_map))
        {
            _map.MarkerRequested -= OnMarkerRequested;
            _map.EnemyTargetClicked -= OnEnemyTargetClicked;
            _map.GuiInput -= OnMapGuiInput;
            _map.MarkersChanged -= OnMarkersChanged;
        }
        base._ExitTree();
    }

    public override void Bind(TerminalStore store, TerminalCommands commands, UserSettingsService settings)
    {
        base.Bind(store, commands, settings);
        if (_map is not null && Store is not null)
        {
            _map.Bind(Store);
        }
    }

    public override void Refresh()
    {
        if (_map is null || Store is null)
        {
            return;
        }
        var state = Store.State;
        var team = state.GetTeam(state.ActiveTeam);
        var previousSelection = _receiverId;

        var isCommander = IsCommanderClient();
        var restricted = IsTeamBroadcastRestricted();

        _receiverIds.Clear();
        _receiver.Clear();

        _receiverIds.Add(TerminalCommands.TeamReceiver);
        var excludeItemText = isCommander
            ? "指挥手 · 全队广播（不含哨兵）"
            : (restricted ? "全队广播（仅指挥手）" : "全队广播（不含哨兵）");
        _receiver.AddItem(excludeItemText);
        _receiver.SetItemDisabled(0, restricted);

        _receiverIds.Add(TeamBroadcastIncludeSentryOption);
        var includeItemText = isCommander
            ? "指挥手 · 全队广播（含哨兵）"
            : (restricted ? "全队广播含哨兵（仅指挥手）" : "全队广播（含哨兵）");
        _receiver.AddItem(includeItemText);
        _receiver.SetItemDisabled(1, restricted);

        foreach (var member in team.Robots)
        {
            if (member.Id == 2)
            {
                continue;
            }
            _receiverIds.Add(member.Id);
            var suffix = member.Id == state.ActiveRobotId ? "（本机）" : string.Empty;
            _receiver.AddItem($"{member.Id}号 {member.Title}{suffix}");
        }

        var selectedIndex = _receiverIds.IndexOf(previousSelection);
        if (selectedIndex < 0 || (restricted && IsBroadcastOption(_receiverIds[selectedIndex])))
        {
            selectedIndex = FindDefaultNonBroadcastIndex();
        }
        _receiverId = _receiverIds[selectedIndex];
        UpdateReceiverPicker();

        UpdateCommanderUi(isCommander, restricted);
        UpdateInstructionText();
        RefreshSentryPanel();
    }

    public void SetSentryMode(bool sentryMode)
    {
        _sentryMode = sentryMode;
        if (_markerContainer is not null && _sentryContainer is not null)
        {
            _markerContainer.Visible = !sentryMode;
            _sentryContainer.Visible = sentryMode;
            _tabMarker.Modulate = !sentryMode ? UiKit.Cyan : Colors.White;
            _tabSentry.Modulate = sentryMode ? UiKit.Cyan : Colors.White;
        }
        RefreshSentryPanel();
    }

    private void ToggleForwardToSentry()
    {
        if (!_forwardToSentry)
        {
            if (!_receiverIds.Contains(SentryRobotId))
            {
                SetFeedback("没有可用的哨兵接收目标。", isError: true);
                return;
            }
            AskConfirmation("确认开启【转发地图标记给哨兵】？\n开启后标点和战术宏将发送给哨兵 (#7)。", () =>
            {
                _forwardToSentry = _receiverIds.Contains(SentryRobotId);
                UpdateReceiverPicker();
                UpdateInstructionText();
                RefreshSentryPanel();
            }, confirmText: "确认开启");
        }
        else
        {
            _forwardToSentry = false;
            UpdateReceiverPicker();
            UpdateInstructionText();
            RefreshSentryPanel();
        }
    }

    private static bool IsBroadcastOption(int optionId) =>
        optionId == TerminalCommands.TeamReceiver || optionId == TeamBroadcastIncludeSentryOption;

    /// <summary>
    /// Resolves the UI receiver option to the TerminalCommands receiver code.
    /// When TeamReceiverExcludeSentry is merged into TerminalCommands, update the TeamReceiver branch below.
    /// </summary>
    private static int ResolveCommandReceiverId(int uiOptionId, bool forwardToSentry)
    {
        if (forwardToSentry)
        {
            return SentryRobotId;
        }
        if (uiOptionId == TeamBroadcastIncludeSentryOption)
        {
            return TerminalCommands.TeamReceiver;
        }
        if (uiOptionId == TerminalCommands.TeamReceiver)
        {
            // TODO(213-wire): return TerminalCommands.TeamReceiverExcludeSentry once merged.
            return TerminalCommands.TeamReceiver;
        }
        return uiOptionId;
    }

    private void UpdateReceiverPicker()
    {
        _forwardToSentry &= _receiverIds.Contains(SentryRobotId);
        _receiver.Disabled = _forwardToSentry;
        var displayId = _forwardToSentry ? SentryRobotId : _receiverId;
        var idx = _receiverIds.IndexOf(displayId);
        if (idx >= 0)
        {
            _receiver.Select(idx);
        }
    }

    private void RequestSentryCmd(int commandId, string label)
    {
        AskConfirmation($"确认发送战术支援哨兵指令：{label}？", () => RunCommand(c => c.SendSentryControl(commandId)), confirmText: "确认发送");
    }

    private void RefreshSentryPanel()
    {
        if (Store is null || _sentryStatusLabel is null)
        {
            return;
        }
        var s = Store.State.Sentry;
        var posture = s.PostureId switch
        {
            1 => "进攻姿态",
            2 => "防御姿态",
            3 => "移动姿态",
            _ => "默认/未知",
        };
        var stateTag = s.IsWeakened ? "虚弱" : (s.IsPowered ? "已强化" : "正常");
        var resultText = MatchTextFormatter.FormatSentryResultCode(s.LastResultCode);
        _sentryStatusLabel.Text = $"姿态：{posture} ({stateTag})\n末次指令：#{s.LastCommandId} · {resultText}";
        _forwardSentryBtn.Text = _forwardToSentry ? "转发标记给哨兵：开" : "转发标记给哨兵：关";
        _forwardSentryBtn.Modulate = _forwardToSentry ? UiKit.Cyan : Colors.White;
    }

    public void SelectReceiverById(int receiverId)
    {
        if (IsBroadcastOption(receiverId) && IsTeamBroadcastRestricted())
        {
            SetFeedback("全队广播仅限指挥手发起。", isError: true);
            var fallbackIdx = FindDefaultNonBroadcastIndex();
            _receiver.Select(fallbackIdx);
            OnSelectReceiver(fallbackIdx);
            return;
        }
        var idx = _receiverIds.IndexOf(receiverId);
        if (idx >= 0)
        {
            _receiver.Select(idx);
            OnSelectReceiver(idx);
        }
    }

    private void OnSelectReceiver(long index)
    {
        if (index >= 0 && index < _receiverIds.Count)
        {
            var chosen = _receiverIds[(int)index];
            if (IsBroadcastOption(chosen) && IsTeamBroadcastRestricted())
            {
                SetFeedback("全队广播仅限指挥手发起。", isError: true);
                var fallbackIdx = FindDefaultNonBroadcastIndex();
                _receiver.Select(fallbackIdx);
                _receiverId = _receiverIds[fallbackIdx];
            }
            else
            {
                _receiverId = chosen;
            }
            UpdateReceiverPicker();
            UpdateInstructionText();
        }
    }

    private int FindDefaultNonBroadcastIndex()
    {
        if (!IsTeamBroadcastRestricted())
        {
            return 0;
        }
        var sentryIdx = _receiverIds.IndexOf(7);
        if (sentryIdx > 0)
        {
            return sentryIdx;
        }
        return _receiverIds.Count > 2 ? 2 : 0;
    }

    private bool IsCommanderClient() => Settings?.Current.IsCommanderClient == true;

    private bool IsTeamBroadcastRestricted() => Settings?.Current is { CommanderOnlyBroadcast: true, IsCommanderClient: false };

    private void UpdateCommanderUi(bool isCommander, bool restricted)
    {
        if (_commanderBadge is not null)
        {
            if (isCommander)
            {
                _commanderBadge.Text = "★ 指挥手 · 全队广播";
                _commanderBadge.AddThemeColorOverride("font_color", UiKit.Gold);
                _commanderBadge.Visible = true;
            }
            else if (restricted)
            {
                _commanderBadge.Text = "全队广播仅限指挥手发起";
                _commanderBadge.AddThemeColorOverride("font_color", UiKit.Red);
                _commanderBadge.Visible = true;
            }
            else
            {
                _commanderBadge.Visible = false;
            }
        }
        if (_switchVideoPortBtn is not null)
        {
            _switchVideoPortBtn.Visible = isCommander;
            if (isCommander && Settings is not null)
            {
                var cfg = Settings.Current;
                _switchVideoPortBtn.Text = cfg.UseCommanderVideo
                    ? $"切回机库图传 ({cfg.StandardVideoPort})"
                    : $"切空中系统图传 ({cfg.CommanderVideoPort})";
            }
        }
    }

    private void OnToggleCommanderVideoPort()
    {
        if (Settings is null)
        {
            return;
        }
        var nextPort = Settings.Current.ToggleCommanderVideo();
        Settings.NotifyChanged();
        Settings.Save();
        SetFeedback($"指挥手已切换图传端口至 UDP {nextPort}。");
    }

    private void OnSelectEnemyTarget(long index)
    {
        if (index >= 0 && index < EnemyTargetIds.Length)
        {
            _selectedEnemyId = EnemyTargetIds[(int)index];
            UpdateInstructionText();
        }
    }

    private void UpdateInstructionText()
    {
        if (_note is null)
        {
            return;
        }
        var receiverId = SelectedReceiverId;
        var targetDesc = _forwardToSentry
            ? $"当前标点与战术宏均包含并转发给 {receiverId} 号哨兵。"
            : _receiverId == TerminalCommands.TeamReceiver
                ? "当前接收目标为全队（不含哨兵）。"
                : _receiverId == TeamBroadcastIncludeSentryOption
                    ? "当前接收目标为全队（含哨兵，自动哨兵可能消耗 50 金币）。"
                    : IsTeamBroadcastRestricted()
                        ? $"全队广播仅限指挥手发起；当前目标 {receiverId} 号。"
                        : $"当前接收目标为 {receiverId} 号。";
        var enemyDesc = _selectedEnemyId > 0
            ? $"\n锁敌标点：敌方 {_selectedEnemyId}号 {MatchTextFormatter.FormatVehicleKind(_selectedEnemyId)} (type=2)"
            : string.Empty;
        _note.Text = $"左键标点/点敌锁敌，右键清除本地最近标记。\n{targetDesc}{enemyDesc}";
    }

    public override void SetActive(bool active)
    {
        base.SetActive(active);
        SetProcessUnhandledKeyInput(active);
        if (_map is not null)
        {
            _map.Interactive = active;
        }
    }

    private void SelectKind(int index)
    {
        var clamped = Math.Clamp(index, 0, 2);
        _map.MarkerKind = MapMarkerIcon.Kinds[clamped];
        _kind.Select(clamped);
        _customAscii = 0;
    }

    private void OnMarkerRequested(Vector2 position, string kind)
    {
        SubmitMarkerAt(new NormalizedPoint(position.X, position.Y), kind, _selectedEnemyId);
    }

    private void OnEnemyTargetClicked(NormalizedPoint position, int enemyId)
    {
        var localEnemyId = enemyId >= 100 ? enemyId - 100 : enemyId;
        var idx = Array.IndexOf(EnemyTargetIds, localEnemyId);
        if (idx >= 0 && _enemyTargetChoice is not null)
        {
            _enemyTargetChoice.Select(idx);
        }
        _selectedEnemyId = localEnemyId;
        UpdateInstructionText();
        SubmitMarkerAt(position, _map.MarkerKind, localEnemyId);
    }

    private void SubmitMarkerAt(NormalizedPoint point, string kind, int enemyId)
    {
        var targetReceiver = SelectedReceiverId;
        if (!IsVisibleInTree() || (targetReceiver != TerminalCommands.TeamReceiver && targetReceiver < 0))
        {
            SetFeedback("没有有效接收目标，未发送。", isError: true);
            return;
        }
        _lastMarkerPos = point;
        var ascii = _customAscii;
        _customAscii = 0;
        var markerKind = DomainLabels.TryParseMarkerKind(kind, out var parsed) ? parsed : MapMarkerKind.Attack;
        RunCommand(c => c.SubmitMapMarker(point, markerKind, targetReceiver, enemyId, ascii));
        ResetEnemyTargetSelection();
    }

    private void ResetEnemyTargetSelection()
    {
        if (_selectedEnemyId == 0 && _enemyTargetChoice is { Selected: 0 })
        {
            return;
        }
        _selectedEnemyId = 0;
        _enemyTargetChoice?.Select(0);
        UpdateInstructionText();
    }

    private void SendMacro(TacticalMacroKind macro)
    {
        if (!IsVisibleInTree() || Store is null)
        {
            return;
        }
        var state = Store.State;
        var pos = _lastMarkerPos.IsInBounds
            ? _lastMarkerPos
            : (state.GetActiveRobot()?.MapPosition is { IsInBounds: true } selfPos ? selfPos : new NormalizedPoint(0.5f, 0.5f));

        var enemyId = 0;
        if (macro == TacticalMacroKind.FocusTarget)
        {
            if (state.TeamCoordination.ActiveFocus is { EnemyId: > 0 } currentFocus)
            {
                enemyId = currentFocus.EnemyId;
            }
            else
            {
                var enemySide = state.ActiveTeam == TeamSide.Red ? TeamSide.Blue : TeamSide.Red;
                foreach (var r in state.GetTeam(enemySide).Robots)
                {
                    if (r.Online && r.Health > 0)
                    {
                        enemyId = r.Id;
                        break;
                    }
                }
                if (enemyId == 0)
                {
                    enemyId = 3;
                }
            }
        }

        RunCommand(c => c.SendTacticalMacro(macro, pos, enemyId, SelectedReceiverId));
    }

    private void OnTeamCoordinationUpdated()
    {
        if (!IsVisibleInTree() || Store is null)
        {
            return;
        }
        var focus = Store.State.TeamCoordination.ActiveFocus;
        if (focus is null)
        {
            return;
        }
        var remain = Math.Max(0.0, focus.ExpiresAtUnixSeconds - Store.NowUnixSeconds());
        if (remain > 0.0)
        {
            SetFeedback($"当前全队集火目标 #{focus.EnemyId}（剩余 {remain:0.0} s）{(focus.IsHighSpeedSpin ? " [陀螺]" : string.Empty)}");
        }
    }

    private void OnUndoMarker()
    {
        if (!IsVisibleInTree())
        {
            return;
        }
        if (!_map.UndoLastMarker())
        {
            SetFeedback("没有可撤回的本地标记。");
        }
    }

    private void OnClearMarkers()
    {
        if (!IsVisibleInTree())
        {
            return;
        }
        var removed = _map.ClearMarkers();
        SetFeedback($"已清空 {removed} 个本地标记；不撤销已发送指令。");
    }

    private void OnMarkersChanged()
    {
        var count = _map.MarkerCount;
        if (count < _markerTotal && IsVisibleInTree())
        {
            SetFeedback($"已撤回本地标记，剩余 {count} 个；不撤销已发送指令。");
        }
        _markerTotal = count;
        UpdateMarkerButtons();
    }

    private void UpdateMarkerButtons()
    {
        var empty = _map.MarkerCount == 0;
        _undoButton.Disabled = empty;
        _clearButton.Disabled = empty;
    }

    private void OnMapGuiInput(InputEvent @event)
    {
        if (HandleKey(@event))
        {
            _map.AcceptEvent();
        }
    }

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (HandleKey(@event))
        {
            GetViewport().SetInputAsHandled();
        }
    }

    private bool HandleKey(InputEvent @event)
    {
        if (!IsVisibleInTree() || IsConfirmationOpen || _sentryMode || @event is not InputEventKey key)
        {
            return false;
        }
        if (!key.Pressed || key.Echo || key.CtrlPressed || key.AltPressed || key.MetaPressed)
        {
            return false;
        }
        var keyCode = key.PhysicalKeycode != Key.None ? key.PhysicalKeycode : key.Keycode;
        switch (keyCode)
        {
            case Key.A:
                SelectKind(0);
                return true;
            case Key.B:
                SelectKind(1);
                return true;
            case Key.I:
                SelectKind(2);
                return true;
            case Key.Key1:
                SendMacro(TacticalMacroKind.FocusTarget);
                return true;
            case Key.Key2:
                SendMacro(TacticalMacroKind.NeedEconomy);
                return true;
            case Key.Key3:
                SendMacro(TacticalMacroKind.EnemyLowOrEmpty);
                return true;
            case Key.Key4:
                SendMacro(TacticalMacroKind.NeedSupport);
                return true;
            default:
                if (keyCode >= Key.C && keyCode <= Key.Z && !IsBoundPanelOrMacroHotkey(Settings?.Current, key))
                {
                    if (TacticalMacroKinds.TryFromAscii((int)keyCode, out _))
                    {
                        _customAscii = 0;
                        SetFeedback($"字母 {(char)keyCode} 保留给战术宏，不能用作普通标记。", isError: true);
                        return true;
                    }
                    if (!DomainLabels.IsAllowedMapClickAscii((int)keyCode))
                    {
                        _customAscii = 0;
                        SetFeedback($"字母 {(char)keyCode} 不在协议允许的自定义标记范围内。", isError: true);
                        return true;
                    }
                    _customAscii = (int)keyCode;
                    SetFeedback($"已选中自定义标记字母 {(char)keyCode}，点击地图放置。");
                    return true;
                }
                return false;
        }
    }

    private static bool IsBoundPanelOrMacroHotkey(UserSettingsData? cfg, InputEventKey key)
    {
        if (cfg is null || !HotkeyFormatter.TryFormatKeyEvent(key, out var canonical))
        {
            return false;
        }
        foreach (var (actionId, _, _) in UserSettingsData.DefaultHotkeyDefinitions)
        {
            if (string.Equals(cfg.GetHotkey(actionId), canonical, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        foreach (var macro in cfg.QuickMacros)
        {
            if (macro.Enabled && string.Equals(macro.Hotkey, canonical, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
