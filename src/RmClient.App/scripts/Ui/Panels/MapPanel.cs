using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.App.Ui.Components;
using RmClient.Core.Commands;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Tactical;
using RmClient.Core.Settings;
using RmClient.Core.State;

namespace RmClient.App.Ui.Panels;

public partial class MapPanel : TerminalPanel
{
    private ArenaMap _map = null!;
    private OptionButton _kind = null!;
    private OptionButton _receiver = null!;
    private readonly List<int> _receiverIds = new();
    private int _receiverId = TerminalCommands.TeamReceiver;
    private Label _note = null!;
    private Button _undoButton = null!;
    private Button _clearButton = null!;
    private int _markerTotal;
    private NormalizedPoint _lastMarkerPos = new(0.5f, 0.5f);

    public ArenaMap ArenaMapView => _map;
    public int SelectedReceiverId => _receiverId;
    public IReadOnlyList<int> ReceiverIds => _receiverIds;

    protected override void RegisterEventSubscriptions()
    {
        SubscribeRefresh<ActiveRobotChangedEvent>();
        SubscribeRefresh<DemoStateResetEvent>();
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
        _map.GuiInput += OnMapGuiInput;

        var section = Body.GetNode<Control>("MarkerControls");
        TextAt(section, "地图标记", new Rect2(12f, 4f, 192f, 40f), 22, UiKit.Accent);
        _kind = ChoiceAt(section, new[] { "A  进攻", "B  防守", "I  警戒" }, new Rect2(12f, 54f, 192f, 42f), idx => SelectKind((int)idx));
        TextAt(section, "接收目标", new Rect2(12f, 118f, 192f, 32f), 19);
        _receiver = ChoiceAt(section, new[] { "全队广播" }, new Rect2(12f, 158f, 192f, 42f), OnSelectReceiver);

        string[] titles = { "A  进攻", "B  防守", "I  警戒" };
        for (var i = 0; i < MapMarkerIcon.Kinds.Length; i++)
        {
            var kind = MapMarkerIcon.Kinds[i];
            var icon = new MapMarkerIcon { Kind = kind };
            section.AddChild(icon);
            UiKit.SetRect(icon, 12f, 210f + i * 34f, 32f, 32f);
            TextAt(section, titles[i], new Rect2(52f, 210f + i * 34f, 152f, 32f), 17, MapMarkerIcon.KindColors[kind]);
        }

        _undoButton = ButtonAt(section, "撤回最近标记", new Rect2(12f, 324f, 192f, 40f), OnUndoMarker);
        _clearButton = ButtonAt(section, "清空标记", new Rect2(12f, 374f, 192f, 40f), OnClearMarkers);

        ButtonAt(section, "集火 [F]", new Rect2(12f, 424f, 92f, 34f), () => SendMacro(TacticalMacroKind.FocusTarget));
        ButtonAt(section, "求经济 [E]", new Rect2(112f, 424f, 92f, 34f), () => SendMacro(TacticalMacroKind.NeedEconomy));
        ButtonAt(section, "残血 [B]", new Rect2(12f, 464f, 92f, 34f), () => SendMacro(TacticalMacroKind.EnemyLowOrEmpty));
        ButtonAt(section, "求支援 [H]", new Rect2(112f, 464f, 92f, 34f), () => SendMacro(TacticalMacroKind.NeedSupport));

        _note = TextAt(section, "左键标记，右键撤回最近一个。\n仅清除本地显示，不撤销已发指令。", new Rect2(12f, 516f, 192f, 64f), 13, UiKit.Muted);
        _note.Name = "MarkerInstructions";
        _note.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _note.VerticalAlignment = VerticalAlignment.Top;
        _note.Size = new Vector2(192f, 64f);

        _markerTotal = _map.MarkerCount;
        _map.MarkersChanged += OnMarkersChanged;
        UpdateMarkerButtons();
        SetProcessUnhandledKeyInput(false);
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

        _receiverIds.Clear();
        _receiver.Clear();

        _receiverIds.Add(TerminalCommands.TeamReceiver);
        _receiver.AddItem("全队广播");

        foreach (var member in team.Robots)
        {
            if (state.IsLiveMode && member.Id == 2)
            {
                continue;
            }
            _receiverIds.Add(member.Id);
            var suffix = member.Id == state.ActiveRobotId ? "（本机）" : string.Empty;
            _receiver.AddItem($"{member.Id}号 {member.Title}{suffix}");
        }

        var selectedIndex = _receiverIds.IndexOf(previousSelection);
        if (selectedIndex < 0)
        {
            selectedIndex = 0;
        }
        _receiverId = _receiverIds[selectedIndex];
        _receiver.Select(selectedIndex);
        UpdateInstructionText();
    }

    public void SelectReceiverById(int receiverId)
    {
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
            _receiverId = _receiverIds[(int)index];
            UpdateInstructionText();
        }
    }

    private void UpdateInstructionText()
    {
        if (_note is null)
        {
            return;
        }
        var targetDesc = _receiverId == TerminalCommands.TeamReceiver
            ? "当前接收目标为全队。"
            : $"当前接收目标为 {_receiverId} 号。";
        _note.Text = $"左键标记，右键撤回最近一个。\n仅清除本地显示，不撤销已发指令。\n{targetDesc}";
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
    }

    private void OnMarkerRequested(Vector2 position, string kind)
    {
        if (!IsVisibleInTree() || (_receiverId != TerminalCommands.TeamReceiver && _receiverId < 0))
        {
            SetFeedback("没有有效接收目标，未发送。", isError: true);
            return;
        }
        var point = new NormalizedPoint(position.X, position.Y);
        _lastMarkerPos = point;
        RunCommand(c => c.SubmitMapMarker(point, kind, _receiverId));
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

        RunCommand(c => c.SendTacticalMacro(macro, pos, enemyId, _receiverId));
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
        if (!IsVisibleInTree() || @event is not InputEventKey key)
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
            default:
                return false;
        }
    }
}
