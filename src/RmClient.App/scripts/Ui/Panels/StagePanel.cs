using System;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.State;

namespace RmClient.App.Ui.Panels;

public partial class StagePanel : TerminalPanel
{
    private static readonly string[] DartTargets =
    {
        "前哨",
        "固定目标",
        "随机固定目标",
        "随机移动目标",
        "基地末端移动目标",
    };

    private Label _stage = null!;
    private Label _example = null!;
    private Button _actionButton = null!;
    private Button _tabRune = null!;
    private Button _tabDart = null!;
    private Control _runeContainer = null!;
    private Control _dartContainer = null!;
    private OptionButton _dartTargetChoice = null!;
    private Label _dartStatusLabel = null!;
    private Button _dartGateButton = null!;
    private Button _dartLaunchButton = null!;
    private bool _dartMode;
    private int _selectedDartTarget = 1;
    private bool _enemyBaseSampled;
    private bool _syncingDartUi;
    private RuneStatusUpdatedEvent? _lastRuneStatus;

    public bool IsDartMode => _dartMode;
    public int SelectedDartTarget => _selectedDartTarget;

    protected override void RegisterEventSubscriptions()
    {
        SubscribeRefresh<MatchClockUpdatedEvent>();
        SubscribeRefresh<MatchStageUpdatedEvent>();
        SubscribeRefresh<ActiveRobotChangedEvent>();
        SubscribeRefresh<DartStatusUpdatedEvent>();
        Subscribe<BaseHealthUpdatedEvent>(e =>
        {
            if (Store is not null)
            {
                var enemySide = Store.State.ActiveTeam == TeamSide.Red ? TeamSide.Blue : TeamSide.Red;
                if (e.Side == enemySide)
                {
                    _enemyBaseSampled = true;
                }
            }
            RefreshIfReady();
        });
        Subscribe<RuneStatusUpdatedEvent>(e =>
        {
            _lastRuneStatus = e;
            RefreshIfReady();
        });
        Subscribe<DemoStateResetEvent>(_ =>
        {
            _lastRuneStatus = null;
            _selectedDartTarget = 1;
            _enemyBaseSampled = false;
            RefreshIfReady();
        });
    }

    protected override void BuildContent()
    {
        var section = Body.GetNode<Control>("Stage");
        _runeContainer = new Control { Name = "RuneContainer" };
        section.AddChild(_runeContainer);
        _runeContainer.SetAnchorsPreset(LayoutPreset.FullRect);

        _stage = TextAt(_runeContainer, "等待比赛数据", new Rect2(20f, 12f, 672f, 36f), 23, UiKit.Cyan);
        _example = TextAt(_runeContainer, string.Empty, new Rect2(20f, 58f, 672f, 100f), 19);
        _example.AutowrapMode = TextServer.AutowrapMode.WordSmart;

        _actionButton = ButtonAt(_runeContainer, "激活能量机关", new Rect2(20f, 174f, 672f, 44f), ExecuteAction);

        _tabRune = ButtonAt(Body, "能量机关", new Rect2(24f, 66f, 140f, 28f), () => SetDartMode(false));
        _tabDart = ButtonAt(Body, "飞镖操控", new Rect2(172f, 66f, 140f, 28f), () => SetDartMode(true));

        _dartContainer = new Control { Name = "DartContainer", Visible = false };
        section.AddChild(_dartContainer);
        _dartContainer.SetAnchorsPreset(LayoutPreset.FullRect);

        TextAt(_dartContainer, "飞镖目标选择 (J 切目标 / F 开关闸门 / L 确认发射)", new Rect2(20f, 10f, 460f, 28f), 18, UiKit.Cyan);
        _dartTargetChoice = ChoiceAt(_dartContainer, DartTargets, new Rect2(20f, 44f, 360f, 40f), OnDartTargetSelected);
        _dartStatusLabel = TextAt(_dartContainer, "飞镖闸门：关闭", new Rect2(20f, 96f, 672f, 64f), 16, UiKit.Text);
        _dartStatusLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _dartGateButton = ButtonAt(_dartContainer, "开启飞镖闸门（需二次确认）", new Rect2(20f, 174f, 326f, 44f), OnToggleDartGate);
        _dartLaunchButton = ButtonAt(_dartContainer, "确认发射飞镖", new Rect2(366f, 174f, 326f, 44f), OnLaunchDart);
        SetProcessUnhandledKeyInput(false);
    }

    public override void SetActive(bool active)
    {
        if (active && Store is not null)
        {
            _dartMode = Store.State.ActiveRobotId is 6 or 8;
        }
        SetProcessUnhandledKeyInput(active);
        base.SetActive(active);
    }

    public void SetDartMode(bool dartMode)
    {
        _dartMode = dartMode;
        RefreshIfReady();
    }

    private bool IsEnemyOutpostAlive(MatchState state)
    {
        var enemySide = state.ActiveTeam == TeamSide.Red ? TeamSide.Blue : TeamSide.Red;
        var enemy = state.GetTeam(enemySide);
        if (state.IsLiveMode && !_enemyBaseSampled && enemy.OutpostHealth == 0 && enemy.BaseHealth == 0)
        {
            return true;
        }
        return enemy.OutpostHealth > 0;
    }

    private void OnDartTargetSelected(long idx)
    {
        if (_syncingDartUi || Store is null)
        {
            return;
        }
        var nextTarget = Math.Clamp((int)idx + 1, 1, DartTargets.Length);
        var changed = nextTarget != _selectedDartTarget || nextTarget != Store.State.Dart.TargetId;
        _selectedDartTarget = nextTarget;
        if (changed)
        {
            SyncDartTargetCommand(nextTarget);
        }
        RefreshIfReady();
    }

    private void SyncDartTargetCommand(int targetId)
    {
        if (Store is null || Store.State.ActiveRobotId is not (6 or 8))
        {
            return;
        }
        if (targetId == Store.State.Dart.TargetId)
        {
            return;
        }
        var isOpen = Store.State.Dart.IsOpen;
        RunCommand(c => c.SendDartCommand(targetId, isOpen, launchConfirm: false));
    }

    public void CycleDartTarget()
    {
        if (Store is null)
        {
            return;
        }
        int nextTarget;
        if (IsEnemyOutpostAlive(Store.State))
        {
            nextTarget = 1;
        }
        else
        {
            nextTarget = _selectedDartTarget < 2 || _selectedDartTarget >= DartTargets.Length
                ? 2
                : _selectedDartTarget + 1;
        }
        var changed = nextTarget != _selectedDartTarget || nextTarget != Store.State.Dart.TargetId;
        _selectedDartTarget = nextTarget;
        if (changed)
        {
            SyncDartTargetCommand(nextTarget);
        }
        RefreshIfReady();
    }

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (!IsVisibleInTree()
            || IsConfirmationOpen
            || @event is not InputEventKey key
            || !key.Pressed
            || key.Echo
            || key.CtrlPressed
            || key.AltPressed
            || key.MetaPressed)
        {
            return;
        }
        var code = key.PhysicalKeycode != Key.None ? key.PhysicalKeycode : key.Keycode;
        if (_dartMode)
        {
            switch (code)
            {
                case Key.J:
                    CycleDartTarget();
                    GetViewport().SetInputAsHandled();
                    break;
                case Key.F:
                    OnToggleDartGate();
                    GetViewport().SetInputAsHandled();
                    break;
                case Key.L:
                    OnLaunchDart();
                    GetViewport().SetInputAsHandled();
                    break;
            }
            return;
        }

        if (code is Key.Enter or Key.KpEnter or Key.Space)
        {
            var focused = GetViewport()?.GuiGetFocusOwner();
            if (focused is BaseButton)
            {
                if (focused == _actionButton && !_actionButton.Disabled)
                {
                    ExecuteAction();
                    GetViewport().SetInputAsHandled();
                }
                return;
            }
            if (!_actionButton.Disabled)
            {
                ExecuteAction();
                GetViewport().SetInputAsHandled();
            }
        }
    }

    protected override Control? GetInitialFocusControl()
    {
        if (_dartMode)
        {
            return _dartTargetChoice;
        }
        return _actionButton.Disabled ? null : _actionButton;
    }

    public override void Refresh()
    {
        if (Store is null)
        {
            return;
        }
        var state = Store.State;
        _runeContainer.Visible = !_dartMode;
        _dartContainer.Visible = _dartMode;
        _tabRune.Modulate = !_dartMode ? UiKit.Cyan : Colors.White;
        _tabDart.Modulate = _dartMode ? UiKit.Cyan : Colors.White;

        if (_dartMode)
        {
            var isDartOperator = state.ActiveRobotId is 6 or 8;
            var outpostAlive = IsEnemyOutpostAlive(state);
            _selectedDartTarget = outpostAlive ? 1 : Math.Clamp(_selectedDartTarget < 2 ? 2 : _selectedDartTarget, 2, DartTargets.Length);
            var targetIndex = _selectedDartTarget - 1;
            _syncingDartUi = true;
            try
            {
                _dartTargetChoice.Select(targetIndex);
            }
            finally
            {
                _syncingDartUi = false;
            }
            _dartTargetChoice.Disabled = outpostAlive || !isDartOperator;

            var gateOpen = state.Dart.IsOpen;
            var gateText = state.Dart.GateState switch
            {
                1 => "开启中",
                2 => "已开启",
                3 => "急停/异常",
                _ => "已关闭",
            };
            string limitHint;
            if (!isDartOperator)
            {
                limitHint = "仅 6 号空中系统或 8 号飞镖操作手可操控飞镖，发射/开关已禁用。";
            }
            else if (state.Dart.GateState == 3)
            {
                limitHint = "飞镖闸门处于急停/异常状态，请先排查。";
            }
            else if (state.Dart.GateState != 2)
            {
                limitHint = outpostAlive
                    ? "敌方前哨存活，目标锁定为前哨。闸门未完全开启，禁止发射。"
                    : "敌方前哨已摧毁，可按 J 切换基地目标。闸门未完全开启，禁止发射。";
            }
            else
            {
                limitHint = outpostAlive ? "敌方前哨存活，目标锁定为前哨。" : "敌方前哨已摧毁，可按 J 切换基地目标。";
            }
            _dartStatusLabel.Text = $"当前目标：{DartTargets[targetIndex]} · 闸门状态：{gateText} (同步目标 #{state.Dart.TargetId})\n{limitHint}";
            _dartGateButton.Text = gateOpen ? "关闭飞镖闸门（需二次确认）" : "开启飞镖闸门（需二次确认）";
            _dartGateButton.Disabled = !isDartOperator;
            _dartLaunchButton.Disabled = !isDartOperator || state.Dart.GateState != 2;
            return;
        }

        var isLive = state.IsLiveMode;

        if (isLive)
        {
            var stageLabel = MatchTextFormatter.FormatStage(state.CurrentStage);
            _stage.Text = $"第 {state.RoundIndex} 局 · {stageLabel} · {FormatClock(state.RemainingSeconds)}";

            var rune = _lastRuneStatus ?? new RuneStatusUpdatedEvent(state.Rune.RuneStatus, state.Rune.ActivatedArms, state.Rune.AverageRings);
            var runeText = rune.RuneStatus == 0 && _lastRuneStatus is null
                ? "尚未收到能量机关状态同步（RuneStatusSync）。"
                : $"能量机关状态：{FormatRuneStatus(rune.RuneStatus)} · 已激活灯臂 {rune.ActivatedArms} · 平均环数 {rune.AverageRings:F1}";

            var (blocked, buttonText, reason) = EvaluateRuneActionLock(state.CurrentStage, rune.RuneStatus);
            _example.Text = blocked
                ? $"MQTT 实时模式：{reason}\n{runeText}"
                : $"MQTT 实时模式：点击下方按钮将发送能量机关激活请求。\n{runeText}";
            _actionButton.Text = buttonText;
            _actionButton.Disabled = blocked;
            return;
        }

        var phase = state.RemainingSeconds > 0 ? "倒计时阶段" : "已结束";
        _stage.Text = $"第 {state.RoundIndex} 局 · {phase} · {FormatClock(state.RemainingSeconds)}";
        _example.Text = "发送能量机关激活请求。";
        _actionButton.Text = "激活能量机关";
        _actionButton.Disabled = false;
    }

    private static (bool Blocked, string ButtonText, string Reason) EvaluateRuneActionLock(int currentStage, int runeStatus)
    {
        if (currentStage != 4)
        {
            return (true, "仅比赛进行中可激活能量机关", "当前非比赛进行中阶段，激活操作已禁用。");
        }
        if (runeStatus == 2)
        {
            return (true, "能量机关正在激活中", "能量机关正在激活，无需重复发送指令。");
        }
        if (runeStatus == 3)
        {
            return (true, "能量机关已激活", "能量机关已处于激活状态，无需重复发送指令。");
        }
        return (false, "发送能量机关激活指令 (MQTT)", string.Empty);
    }

    private void OnToggleDartGate()
    {
        if (Store is null)
        {
            return;
        }
        if (Store.State.ActiveRobotId is not (6 or 8))
        {
            SetFeedback("仅 6 号空中系统或 8 号飞镖操作手可操控飞镖闸门。", isError: true);
            return;
        }
        var targetId = Math.Clamp(_selectedDartTarget, 1, DartTargets.Length);
        var targetIndex = targetId - 1;
        var nextOpen = !Store.State.Dart.IsOpen;
        if (nextOpen)
        {
            AskConfirmation(
                $"确认开启飞镖闸门并锁定目标【{DartTargets[targetIndex]}】？",
                () => RunCommand(c => c.SendDartCommand(targetId, open: true, launchConfirm: false)),
                confirmText: "确认开启");
        }
        else
        {
            AskConfirmation(
                $"确认关闭飞镖闸门（当前目标【{DartTargets[targetIndex]}】）？",
                () => RunCommand(c => c.SendDartCommand(targetId, open: false, launchConfirm: false)),
                confirmText: "确认关闭");
        }
    }

    private void OnLaunchDart()
    {
        if (Store is null)
        {
            return;
        }
        if (Store.State.ActiveRobotId is not (6 or 8))
        {
            SetFeedback("仅 6 号空中系统或 8 号飞镖操作手可发射飞镖。", isError: true);
            return;
        }
        if (Store.State.Dart.GateState != 2)
        {
            SetFeedback("飞镖闸门未完全开启，禁止发射。", isError: true);
            return;
        }
        var targetId = Math.Clamp(_selectedDartTarget, 1, DartTargets.Length);
        var targetIndex = targetId - 1;
        AskConfirmation(
            $"确认向【{DartTargets[targetIndex]}】发射飞镖？",
            () => RunCommand(c => c.SendDartCommand(targetId, open: true, launchConfirm: true)),
            confirmText: "确认发射");
    }

    private static string FormatRuneStatus(int status) => status switch
    {
        1 => "未激活",
        2 => "正在激活",
        3 => "已激活",
        _ => $"未知({status})",
    };

    private void ExecuteAction()
    {
        if (Store is { State.IsLiveMode: true } store)
        {
            var runeStatus = _lastRuneStatus?.RuneStatus ?? store.State.Rune.RuneStatus;
            var (blocked, _, reason) = EvaluateRuneActionLock(store.State.CurrentStage, runeStatus);
            if (blocked)
            {
                SetFeedback(reason, isError: true);
                RefreshIfReady();
                return;
            }
        }
        RunCommand(c => c.TriggerRune());
    }
}
