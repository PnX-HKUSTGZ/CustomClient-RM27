using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Commands;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Runtime;
using RmClient.Core.State;

namespace RmClient.App.Ui.Panels;

public partial class ExchangePanel : TerminalPanel
{
    private const double ConfirmWindowSeconds = 2.5;
    private const ulong ConfirmWindowMsec = 2500;

    private enum ExchangeSlotKind
    {
        RemoteHealth = 0,
        RemoteAmmo17 = 1,
        PurchaseAmmo42 = 2,
    }

    private sealed record ExchangeOption(
        ExchangeSlotKind SlotKind,
        int HotkeyNumber,
        string Title,
        string EffectText);

    private sealed class ExchangeCardUi
    {
        public required Button Button { get; init; }
        public required Label KeyLabel { get; init; }
        public required Label StatusLabel { get; init; }
        public required Label TitleLabel { get; init; }
        public required Label EffectLabel { get; init; }
        public required Label CostLabel { get; init; }
        public required Label PromptLabel { get; init; }
    }

    private static readonly ExchangeOption[] Options =
    {
        new(ExchangeSlotKind.RemoteHealth, 1, "远程补血", "血量 +100"),
        new(ExchangeSlotKind.RemoteAmmo17, 2, "远程补弹 (17mm)", "17mm 弹量 +50"),
        new(ExchangeSlotKind.PurchaseAmmo42, 3, "42mm 补弹（补给区）", "补给区购买 · +10 发"),
    };

    private Label _balance = null!;
    private Label _note = null!;
    private Label _modeHint = null!;
    private readonly List<ExchangeCardUi> _cards = new();
    private Control _remoteContainer = null!;
    private Control _assemblyContainer = null!;
    private Button _tabRemote = null!;
    private Button _tabAssembly = null!;
    private readonly Button[] _diffButtons = new Button[4];
    private Button _startAssemblyBtn = null!;
    private Button _confirmAssemblyBtn = null!;
    private Button _cancelAssemblyBtn = null!;
    private Label _assemblyStateLabel = null!;
    private int _selectedDifficulty = 1;
    private bool _assemblyMode;

    private int _armedIndex = -1;
    private ulong _armedDeadlineMsec;
    private int _armedRobotId;
    private TeamSide _armedTeam;

    private StyleBoxFlat _cardNormalStyle = null!;
    private StyleBoxFlat _cardHoverStyle = null!;
    private StyleBoxFlat _cardPressedStyle = null!;
    private StyleBoxFlat _cardArmedStyle = null!;
    private StyleBoxFlat _cardArmedHoverStyle = null!;
    private StyleBoxFlat _cardDisabledStyle = null!;
    private StyleBoxFlat _tabRemoteActiveStyle = null!;
    private StyleBoxFlat _tabAssemblyActiveStyle = null!;
    private StyleBoxFlat _tabInactiveStyle = null!;

    public bool IsAssemblyMode => _assemblyMode;

    protected override void RegisterEventSubscriptions()
    {
        SubscribeRefresh<ActiveRobotChangedEvent>();
        SubscribeRefresh<MatchStageUpdatedEvent>();
        SubscribeRefresh<CreditsUpdatedEvent>();
        SubscribeRefresh<ModuleStatusUpdatedEvent>();
        SubscribeRefresh<RobotCombatStateUpdatedEvent>();
        SubscribeRefresh<TechCoreMotionUpdatedEvent>();
        SubscribeRefresh<DemoStateResetEvent>();
    }

    protected override void BuildContent()
    {
        InitStyles();

        _tabRemote = ButtonAt(Body, "远程兑换", new Rect2(24f, 66f, 180f, 34f), () => SetAssemblyMode(false));
        _tabRemote.AddThemeFontSizeOverride("font_size", 16);

        var tabDivider = new ColorRect
        {
            Color = UiKit.LineStrong,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Body.AddChild(tabDivider);
        UiKit.SetRect(tabDivider, 214f, 72f, 2f, 22f);

        _tabAssembly = ButtonAt(Body, "重装装配能量单元", new Rect2(226f, 66f, 220f, 34f), () => SetAssemblyMode(true));
        _tabAssembly.AddThemeFontSizeOverride("font_size", 16);

        _modeHint = TextAt(
            Body,
            string.Empty,
            new Rect2(460f, 68f, 476f, 30f),
            14,
            UiKit.Muted,
            HorizontalAlignment.Right);

        var section = Body.GetNode<Control>("Exchange");

        _remoteContainer = new Control { Name = "RemoteContainer" };
        section.AddChild(_remoteContainer);
        _remoteContainer.SetAnchorsPreset(LayoutPreset.FullRect);

        var remoteStripe = new ColorRect
        {
            Color = UiKit.Cyan,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _remoteContainer.AddChild(remoteStripe);
        UiKit.SetRect(remoteStripe, 0f, 0f, 912f, 3f);

        _balance = TextAt(_remoteContainer, string.Empty, new Rect2(20f, 14f, 872f, 38f), 24, UiKit.Cyan);

        _cards.Clear();
        for (var i = 0; i < Options.Length; i++)
        {
            var idx = i;
            var option = Options[i];
            var btn = ButtonAt(_remoteContainer, string.Empty, new Rect2(20f + i * 296f, 64f, 280f, 212f), () => TriggerExchangeSlot(idx));
            btn.TooltipText = $"[{option.HotkeyNumber}] {option.Title}（连按两次确认）";

            var keyLabel = TextAt(btn, $"[{option.HotkeyNumber}]", new Rect2(16f, 14f, 72f, 32f), 22, UiKit.Cyan);
            var statusLabel = TextAt(btn, string.Empty, new Rect2(92f, 16f, 172f, 28f), 16, UiKit.Green, HorizontalAlignment.Right);
            var titleLabel = TextAt(btn, option.Title, new Rect2(16f, 58f, 248f, 38f), 26, UiKit.Text);
            var effectLabel = TextAt(btn, option.EffectText, new Rect2(16f, 100f, 248f, 28f), 18, UiKit.Cyan);
            var costLabel = TextAt(btn, string.Empty, new Rect2(16f, 134f, 248f, 30f), 20, UiKit.Gold);
            var promptLabel = TextAt(btn, string.Empty, new Rect2(16f, 172f, 248f, 28f), 15, UiKit.Muted);

            _cards.Add(new ExchangeCardUi
            {
                Button = btn,
                KeyLabel = keyLabel,
                StatusLabel = statusLabel,
                TitleLabel = titleLabel,
                EffectLabel = effectLabel,
                CostLabel = costLabel,
                PromptLabel = promptLabel,
            });
        }

        _note = TextAt(
            _remoteContainer,
            "按单键 1 / 2 / 3 或点击卡片：第一次进入待确认，2.5 秒内再按一次立即发送，防误触且不与车控 Ctrl 冲突。",
            new Rect2(20f, 294f, 872f, 60f),
            16,
            UiKit.Muted);
        _note.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _note.TextOverrunBehavior = TextServer.OverrunBehavior.NoTrimming;
        _note.VerticalAlignment = VerticalAlignment.Top;

        _assemblyContainer = new Control { Name = "AssemblyContainer", Visible = false };
        section.AddChild(_assemblyContainer);
        _assemblyContainer.SetAnchorsPreset(LayoutPreset.FullRect);

        var assemblyStripe = new ColorRect
        {
            Color = UiKit.Gold,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _assemblyContainer.AddChild(assemblyStripe);
        UiKit.SetRect(assemblyStripe, 0f, 0f, 912f, 3f);

        TextAt(
            _assemblyContainer,
            "重装机器人 · 科技核心装配能量单元 (1-4 难度 / K 开始 / Enter 确认 / L 退出)",
            new Rect2(20f, 14f, 872f, 32f),
            20,
            UiKit.Gold);
        for (var i = 0; i < 4; i++)
        {
            var diff = i + 1;
            _diffButtons[i] = ButtonAt(
                _assemblyContainer,
                $"[{diff}] {diff} 级难度",
                new Rect2(20f + i * 220f, 58f, 206f, 58f),
                () => SelectDifficulty(diff));
        }
        _assemblyStateLabel = TextAt(_assemblyContainer, "等待科技核心状态同步...", new Rect2(20f, 134f, 872f, 142f), 17, UiKit.Text);
        _assemblyStateLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _assemblyStateLabel.VerticalAlignment = VerticalAlignment.Top;
        _startAssemblyBtn = ButtonAt(_assemblyContainer, "开始装配 [K]", new Rect2(20f, 296f, 276f, 50f), StartAssembly);
        _confirmAssemblyBtn = ButtonAt(_assemblyContainer, "确认装配 [Enter]", new Rect2(318f, 296f, 276f, 50f), ConfirmAssembly);
        _cancelAssemblyBtn = ButtonAt(_assemblyContainer, "退出装配 [L]", new Rect2(616f, 296f, 276f, 50f), CancelAssembly);

        SetProcess(false);
        SetProcessInput(false);
        SetProcessUnhandledKeyInput(false);
    }

    private void InitStyles()
    {
        _cardNormalStyle = UiKit.CreateStyle(new Color(0.075f, 0.105f, 0.145f, 0.94f), new Color(UiKit.Cyan, 0.35f), radius: 4);
        _cardNormalStyle.BorderWidthLeft = 4;

        _cardHoverStyle = UiKit.CreateStyle(new Color(0.105f, 0.145f, 0.195f, 0.97f), new Color(UiKit.Cyan, 0.85f), radius: 4);
        _cardHoverStyle.BorderWidthLeft = 4;

        _cardPressedStyle = UiKit.CreateStyle(new Color(0.12f, 0.17f, 0.22f, 0.98f), UiKit.Cyan, radius: 4);
        _cardPressedStyle.BorderWidthLeft = 4;

        _cardArmedStyle = UiKit.CreateStyle(new Color(0.22f, 0.16f, 0.06f, 0.97f), UiKit.Gold, radius: 4);
        _cardArmedStyle.SetBorderWidthAll(2);
        _cardArmedStyle.BorderWidthLeft = 5;

        _cardArmedHoverStyle = UiKit.CreateStyle(new Color(0.27f, 0.20f, 0.08f, 0.99f), UiKit.Gold, radius: 4);
        _cardArmedHoverStyle.SetBorderWidthAll(2);
        _cardArmedHoverStyle.BorderWidthLeft = 5;

        _cardDisabledStyle = UiKit.CreateStyle(new Color(0.055f, 0.065f, 0.08f, 0.72f), new Color(UiKit.Muted, 0.25f), radius: 4);
        _cardDisabledStyle.BorderWidthLeft = 4;

        _tabRemoteActiveStyle = UiKit.CreateButtonStyle(new Color(0.08f, 0.16f, 0.20f, 0.96f), UiKit.Cyan);
        _tabAssemblyActiveStyle = UiKit.CreateButtonStyle(new Color(0.20f, 0.15f, 0.06f, 0.96f), UiKit.Gold);
        _tabInactiveStyle = UiKit.CreateButtonStyle(new Color(0.06f, 0.08f, 0.11f, 0.85f), new Color(UiKit.Muted, 0.35f));
    }

    public override void SetActive(bool active)
    {
        if (!active)
        {
            ClearArmed();
        }
        else if (Store is not null)
        {
            _assemblyMode = Store.State.ActiveRobotId == 1;
            ClearArmed();
        }
        SetProcessInput(active);
        SetProcessUnhandledKeyInput(active);
        base.SetActive(active);
    }

    public override void _Process(double delta)
    {
        if (_armedIndex < 0)
        {
            SetProcess(false);
            return;
        }
        var now = Time.GetTicksMsec();
        if (now > _armedDeadlineMsec)
        {
            ClearArmed();
            RefreshIfReady();
            SetFeedback("待确认已超时取消。");
            return;
        }
        UpdateArmedCountdown(now);
    }

    public override void _Input(InputEvent @event)
    {
        if (!_assemblyMode
            || !IsVisibleInTree()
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
        if (code is Key.Enter or Key.KpEnter)
        {
            ConfirmAssembly();
            GetViewport().SetInputAsHandled();
        }
    }

    public void SetAssemblyMode(bool assembly)
    {
        if (_assemblyMode != assembly)
        {
            ClearArmed();
        }
        _assemblyMode = assembly;
        RefreshIfReady();
    }

    private void SelectDifficulty(int difficulty)
    {
        _selectedDifficulty = Math.Clamp(difficulty, 1, 4);
        RefreshIfReady();
    }

    private string GetAssemblyNonCombatSuffix()
    {
        if (Store is { State.IsLiveMode: true } store && store.State.CurrentStage != 4)
        {
            return $"\n⚠ 当前非比赛阶段（{MatchTextFormatter.FormatStage(store.State.CurrentStage)}），请确认裁判系统是否允许装配。";
        }
        return string.Empty;
    }

    private void StartAssembly()
    {
        if (Store is { State.ActiveRobotId: not 1 })
        {
            SetFeedback("仅 1 号重装可执行装配。", isError: true);
            return;
        }
        var diff = _selectedDifficulty;
        AskConfirmation(
            $"确认开始重装装配能量单元（难度 {diff} 级）？{GetAssemblyNonCombatSuffix()}",
            () => RunCommand(c => c.SendAssembly(0, diff)),
            confirmText: "确认开始");
    }

    private void ConfirmAssembly()
    {
        if (Store is { State.ActiveRobotId: not 1 })
        {
            SetFeedback("仅 1 号重装可执行装配。", isError: true);
            return;
        }
        var diff = _selectedDifficulty;
        AskConfirmation(
            $"确认提交并完成装配（难度 {diff} 级）？{GetAssemblyNonCombatSuffix()}",
            () => RunCommand(c => c.SendAssembly(1, diff)),
            confirmText: "确认装配");
    }

    private void CancelAssembly()
    {
        if (Store is { State.ActiveRobotId: not 1 })
        {
            SetFeedback("仅 1 号重装可执行装配。", isError: true);
            return;
        }
        var diff = _selectedDifficulty;
        AskConfirmation(
            $"确认退出重装装配（难度 {diff} 级）？退出前请移出装配机构。{GetAssemblyNonCombatSuffix()}",
            () => RunCommand(c => c.SendAssembly(2, diff)),
            confirmText: "确认退出");
    }

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (!IsVisibleInTree() || IsConfirmationOpen || @event is not InputEventKey key || !key.Pressed || key.Echo)
        {
            return;
        }
        var noModifiers = !key.CtrlPressed && !key.AltPressed && !key.ShiftPressed && !key.MetaPressed;
        if (!noModifiers)
        {
            return;
        }

        var code = key.PhysicalKeycode != Key.None ? key.PhysicalKeycode : key.Keycode;
        if (!_assemblyMode)
        {
            var slot = code switch
            {
                Key.Key1 or Key.Kp1 => 0,
                Key.Key2 or Key.Kp2 => 1,
                Key.Key3 or Key.Kp3 => 2,
                _ => -1,
            };
            if (slot >= 0)
            {
                TriggerExchangeSlot(slot);
                GetViewport().SetInputAsHandled();
            }
            return;
        }

        if (code is Key.Key1 or Key.Key2 or Key.Key3 or Key.Key4)
        {
            var diff = (int)(code - Key.Key1 + 1);
            if (!_diffButtons[diff - 1].Disabled)
            {
                SelectDifficulty(diff);
            }
            GetViewport().SetInputAsHandled();
        }
        else if (code == Key.K)
        {
            StartAssembly();
            GetViewport().SetInputAsHandled();
        }
        else if (code == Key.L)
        {
            CancelAssembly();
            GetViewport().SetInputAsHandled();
        }
    }

    protected override Control? GetInitialFocusControl()
    {
        if (_assemblyMode)
        {
            return _diffButtons[Math.Clamp(_selectedDifficulty - 1, 0, 3)];
        }
        foreach (var card in _cards)
        {
            if (!card.Button.Disabled)
            {
                return card.Button;
            }
        }
        return null;
    }

    public override void Refresh()
    {
        if (Store is null)
        {
            return;
        }
        var state = Store.State;

        if (_armedIndex >= 0)
        {
            var activeRobot = state.GetActiveRobot();
            if (activeRobot is null
                || activeRobot.Id != _armedRobotId
                || state.ActiveTeam != _armedTeam
                || Time.GetTicksMsec() > _armedDeadlineMsec)
            {
                ClearArmed();
            }
        }

        _remoteContainer.Visible = !_assemblyMode;
        _assemblyContainer.Visible = _assemblyMode;

        _tabRemote.AddThemeStyleboxOverride("normal", !_assemblyMode ? _tabRemoteActiveStyle : _tabInactiveStyle);
        _tabRemote.AddThemeColorOverride("font_color", !_assemblyMode ? Colors.White : UiKit.Muted);
        _tabAssembly.AddThemeStyleboxOverride("normal", _assemblyMode ? _tabAssemblyActiveStyle : _tabInactiveStyle);
        _tabAssembly.AddThemeColorOverride("font_color", _assemblyMode ? Colors.White : UiKit.Muted);

        if (_assemblyMode)
        {
            var isHeavy = state.ActiveRobotId == 1;
            UiKit.SetLabelText(_modeHint, isHeavy
                ? "当前：重装装配模式 · 1-4 难度 / K 开始 / Enter 确认 / L 退出"
                : "仅 1 号重装可执行装配 · 当前车型操作已禁用");
            _modeHint.AddThemeColorOverride("font_color", isHeavy ? UiKit.Gold : UiKit.Red);

            var motion = state.TechCoreMotion;
            var maxDiff = motion.MaxDifficultyLevel > 0 ? Math.Clamp(motion.MaxDifficultyLevel, 1, 4) : 4;
            if (_selectedDifficulty > maxDiff)
            {
                _selectedDifficulty = maxDiff;
            }
            for (var i = 0; i < 4; i++)
            {
                var diff = i + 1;
                _diffButtons[i].Disabled = !isHeavy || diff > maxDiff;
                _diffButtons[i].Text = diff == _selectedDifficulty ? $"▶ [{diff}] {diff} 级" : $"[{diff}] {diff} 级";
            }
            _startAssemblyBtn.Disabled = !isHeavy;
            _confirmAssemblyBtn.Disabled = !isHeavy;
            _cancelAssemblyBtn.Disabled = !isHeavy;

            var roleWarning = isHeavy ? string.Empty : "⚠ 仅 1 号重装可执行装配，当前开始/确认/退出按钮已禁用。\n";
            var stageWarning = state.IsLiveMode && state.CurrentStage != 4
                ? $"⚠ 当前非战斗阶段（{MatchTextFormatter.FormatStage(state.CurrentStage)}），装配指令可能被裁判系统拒绝。\n"
                : string.Empty;
            _assemblyStateLabel.Text =
                roleWarning +
                stageWarning +
                $"已选难度：{_selectedDifficulty} 级 (当前最高允许 {maxDiff} 级)\n" +
                $"机械臂状态：基础 {MatchTextFormatter.FormatTechCoreBasicState(motion.BasicState)} · 放入 {MatchTextFormatter.FormatTechCorePutInState(motion.PutInState)}\n" +
                $"          平移 {MatchTextFormatter.FormatTechCoreMoveState(motion.MoveState)} · 旋转 {MatchTextFormatter.FormatTechCoreRotateState(motion.RotateState)}\n" +
                $"敌方核心状态：{MatchTextFormatter.FormatEnemyCoreStatus(motion.EnemyCoreStatus)} · 总剩余 {motion.RemainTimeAllSeconds}s · 单步剩余 {motion.RemainTimeStepSeconds}s";
            return;
        }

        UiKit.SetLabelText(_modeHint, "当前：远程兑换默认模式 · 单键 1/2/3 连按两次确认");
        _modeHint.AddThemeColorOverride("font_color", UiKit.Cyan);

        var isLive = state.IsLiveMode;
        _balance.Text = isLive
            ? $"当前余额 {state.Credits} 金币 · MQTT 实时模式（连按两次发送）"
            : $"当前余额 {state.Credits} 金币 · 单键 1 / 2 / 3 连按两次确认";
        _note.Text = isLive
            ? "RM2027 实时模式：单键 1 远程补血 / 2 17mm 远程补弹 / 3 42mm 补弹（2.5 秒内连按两次确认），最终生效以裁判系统下发为准。"
            : "单键 1 远程补血 / 2 17mm 远程补弹 / 3 42mm 补弹，2.5 秒内连按两次立即发送；无需按住车控 Ctrl，防误触且更快捷。";

        var now = Time.GetTicksMsec();
        for (var i = 0; i < Options.Length && i < _cards.Count; i++)
        {
            UpdateCardVisual(i, state, now);
        }
    }

    private void UpdateCardVisual(int index, MatchState state, ulong nowMsec)
    {
        var option = Options[index];
        var card = _cards[index];
        var cost = GetSlotCost(option.SlotKind);
        var isLive = state.IsLiveMode;
        var available = IsSlotAvailable(option.SlotKind, state, cost, isLive);
        if (!available && _armedIndex == index)
        {
            ClearArmed();
        }
        var isArmed = available && _armedIndex == index && nowMsec <= _armedDeadlineMsec;

        card.Button.Disabled = !available;
        card.Button.AddThemeStyleboxOverride("normal", isArmed ? _cardArmedStyle : (available ? _cardNormalStyle : _cardDisabledStyle));
        card.Button.AddThemeStyleboxOverride("hover", isArmed ? _cardArmedHoverStyle : (available ? _cardHoverStyle : _cardDisabledStyle));
        card.Button.AddThemeStyleboxOverride("pressed", isArmed ? _cardArmedHoverStyle : (available ? _cardPressedStyle : _cardDisabledStyle));
        card.Button.AddThemeStyleboxOverride("disabled", _cardDisabledStyle);

        card.KeyLabel.AddThemeColorOverride("font_color", !available ? UiKit.Muted : (isArmed ? UiKit.Gold : UiKit.Cyan));
        var displayTitle = option.SlotKind == ExchangeSlotKind.RemoteAmmo17 && isLive
            ? (state.ActiveRobotId == 1 ? "远程补弹 (42mm)" : "远程补弹 (17mm)")
            : option.Title;
        var displayEffect = isLive
            ? option.SlotKind switch
            {
                ExchangeSlotKind.RemoteHealth => "远程回血 · 按赛制规则生效",
                ExchangeSlotKind.RemoteAmmo17 => "远程补弹 · 按赛制规则生效",
                _ => option.EffectText,
            }
            : option.EffectText;
        var displayCost = isLive && option.SlotKind is ExchangeSlotKind.RemoteHealth or ExchangeSlotKind.RemoteAmmo17
            ? "按赛制规则计费"
            : $"花费 {cost} 金币";
        UiKit.SetLabelText(card.TitleLabel, displayTitle);
        card.TitleLabel.AddThemeColorOverride("font_color", available ? UiKit.Text : UiKit.Muted);
        UiKit.SetLabelText(card.EffectLabel, displayEffect);
        card.EffectLabel.AddThemeColorOverride("font_color", available ? UiKit.Cyan : UiKit.Muted);
        UiKit.SetLabelText(card.CostLabel, displayCost);
        card.CostLabel.AddThemeColorOverride("font_color", available ? UiKit.Gold : UiKit.Muted);

        if (isArmed)
        {
            var remainSec = Math.Max(0.1, (_armedDeadlineMsec - nowMsec) / 1000.0);
            UiKit.SetLabelText(card.StatusLabel, "⚠ 待确认");
            card.StatusLabel.AddThemeColorOverride("font_color", UiKit.Gold);
            UiKit.SetLabelText(card.PromptLabel, $"再按一次确认兑换 ({remainSec:F1}s)");
            card.PromptLabel.AddThemeColorOverride("font_color", UiKit.Gold);
            return;
        }

        var (statusText, statusColor) = ResolveAvailability(option.SlotKind, state, cost, isLive);
        UiKit.SetLabelText(card.StatusLabel, statusText);
        card.StatusLabel.AddThemeColorOverride("font_color", statusColor);
        var promptText = !available
            ? (option.SlotKind == ExchangeSlotKind.PurchaseAmmo42 ? "补给区购买 · 余额不足" : "当前未满足远程兑换条件")
            : $"按 [{option.HotkeyNumber}] 或点击发起兑换";
        UiKit.SetLabelText(card.PromptLabel, promptText);
        card.PromptLabel.AddThemeColorOverride("font_color", UiKit.Muted);
    }

    private void UpdateArmedCountdown(ulong nowMsec)
    {
        if (_armedIndex < 0 || _armedIndex >= _cards.Count)
        {
            return;
        }
        var remainSec = Math.Max(0.1, (_armedDeadlineMsec - nowMsec) / 1000.0);
        UiKit.SetLabelText(_cards[_armedIndex].PromptLabel, $"再按一次确认兑换 ({remainSec:F1}s)");
    }

    private static bool IsSlotAvailable(
        ExchangeSlotKind slotKind,
        MatchState state,
        int cost,
        bool isLive)
    {
        if (isLive)
        {
            return slotKind switch
            {
                ExchangeSlotKind.RemoteHealth => state.CanRemoteHeal,
                ExchangeSlotKind.RemoteAmmo17 => state.CanRemoteAmmo,
                ExchangeSlotKind.PurchaseAmmo42 => cost <= state.Credits,
                _ => false,
            };
        }
        return cost <= state.Credits;
    }

    private static (string Text, Color Color) ResolveAvailability(
        ExchangeSlotKind slotKind,
        MatchState state,
        int cost,
        bool isLive)
    {
        if (isLive)
        {
            return slotKind switch
            {
                ExchangeSlotKind.RemoteHealth => state.CanRemoteHeal
                    ? ("● 可用", UiKit.Green)
                    : ("○ 条件未就绪", UiKit.Muted),
                ExchangeSlotKind.RemoteAmmo17 => state.CanRemoteAmmo
                    ? ("● 可用", UiKit.Green)
                    : ("○ 条件未就绪", UiKit.Muted),
                ExchangeSlotKind.PurchaseAmmo42 => cost <= state.Credits
                    ? ("● 补给区购买", UiKit.Green)
                    : ("○ 金币不足", UiKit.Red),
                _ => ("○ 不可用", UiKit.Muted),
            };
        }

        if (cost > state.Credits)
        {
            return ("○ 金币不足", UiKit.Red);
        }
        return slotKind == ExchangeSlotKind.PurchaseAmmo42
            ? ("● 补给区购买", UiKit.Green)
            : ("● 可用", UiKit.Green);
    }

    private static int GetSlotCost(ExchangeSlotKind slotKind) => slotKind switch
    {
        ExchangeSlotKind.RemoteHealth => TerminalCommands.GetRemoteCost(RemoteExchangeKind.Health),
        ExchangeSlotKind.RemoteAmmo17 => TerminalCommands.GetRemoteCost(RemoteExchangeKind.Ammo),
        ExchangeSlotKind.PurchaseAmmo42 => TerminalCommands.GetPurchaseCost(10, 42),
        _ => -1,
    };

    private void TriggerExchangeSlot(int index)
    {
        if (index < 0 || index >= Options.Length)
        {
            return;
        }
        if (Store is null || Commands is null)
        {
            SetFeedback("接口未绑定。", isError: true);
            return;
        }

        var option = Options[index];
        var cost = GetSlotCost(option.SlotKind);
        var state = Store.State;
        var robot = state.GetActiveRobot();
        if (cost < 0 || robot is null)
        {
            ClearArmed();
            SetFeedback("无效兑换目标。", isError: true);
            RefreshIfReady();
            return;
        }

        if (state.IsLiveMode && option.SlotKind is ExchangeSlotKind.RemoteHealth or ExchangeSlotKind.RemoteAmmo17)
        {
            var canRemote = option.SlotKind == ExchangeSlotKind.RemoteHealth
                ? state.CanRemoteHeal
                : state.CanRemoteAmmo;
            if (!canRemote)
            {
                ClearArmed();
                SetFeedback("当前未满足远程兑换条件", isError: true);
                RefreshIfReady();
                return;
            }
        }
        else if (cost > state.Credits)
        {
            ClearArmed();
            SetFeedback($"余额不足（需要 {cost} 金币），无法兑换「{option.Title}」。", isError: true);
            RefreshIfReady();
            return;
        }

        var now = Time.GetTicksMsec();
        if (_armedIndex == index && now <= _armedDeadlineMsec)
        {
            if (robot.Id != _armedRobotId || Store.State.ActiveTeam != _armedTeam)
            {
                ArmSlot(index, robot.Id, Store.State.ActiveTeam, now);
                SetFeedback($"登录状态已变更，请再按一次 [{option.HotkeyNumber}] 确认「{option.Title}」。");
                RefreshIfReady();
                return;
            }

            ClearArmed();
            ExecuteSlot(option.SlotKind);
            RefreshIfReady();
            return;
        }

        ArmSlot(index, robot.Id, Store.State.ActiveTeam, now);
        var costHint = state.IsLiveMode && option.SlotKind is ExchangeSlotKind.RemoteHealth or ExchangeSlotKind.RemoteAmmo17
            ? "按赛制规则计费"
            : $"花费 {cost} 金币";
        SetFeedback($"再按一次 [{option.HotkeyNumber}] 或再次点击确认兑换「{option.Title}」（{costHint}，{ConfirmWindowSeconds:F1} 秒内有效）");
        RefreshIfReady();
    }

    private void ArmSlot(int index, int robotId, TeamSide team, ulong nowMsec)
    {
        _armedIndex = index;
        _armedRobotId = robotId;
        _armedTeam = team;
        _armedDeadlineMsec = nowMsec + ConfirmWindowMsec;
        SetProcess(true);
    }

    private void ClearArmed()
    {
        _armedIndex = -1;
        _armedDeadlineMsec = 0;
        SetProcess(false);
    }

    private void ExecuteSlot(ExchangeSlotKind slotKind)
    {
        switch (slotKind)
        {
            case ExchangeSlotKind.RemoteHealth:
                RunCommand(c => c.RemoteExchange(RemoteExchangeKind.Health));
                break;
            case ExchangeSlotKind.RemoteAmmo17:
                RunCommand(c => c.RemoteExchange(RemoteExchangeKind.Ammo));
                break;
            case ExchangeSlotKind.PurchaseAmmo42:
                RunCommand(c => c.PurchaseAmmo(10, 42));
                break;
        }
    }
}
