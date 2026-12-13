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
    private static readonly RemoteExchangeKind[] Kinds =
    {
        RemoteExchangeKind.Ammo,
        RemoteExchangeKind.Health,
    };

    private static readonly string[] Titles = { "弹量 +50", "血量 +100" };

    private Label _balance = null!;
    private Label _note = null!;
    private readonly List<Button> _buttons = new();
    private Control _remoteContainer = null!;
    private Control _assemblyContainer = null!;
    private Button _tabRemote = null!;
    private Button _tabAssembly = null!;
    private readonly Button[] _diffButtons = new Button[4];
    private Label _assemblyStateLabel = null!;
    private int _selectedDifficulty = 1;
    private bool _assemblyMode;

    public bool IsAssemblyMode => _assemblyMode;

    protected override void RegisterEventSubscriptions()
    {
        SubscribeRefresh<ActiveRobotChangedEvent>();
        SubscribeRefresh<CreditsUpdatedEvent>();
        SubscribeRefresh<ModuleStatusUpdatedEvent>();
        SubscribeRefresh<RobotCombatStateUpdatedEvent>();
        SubscribeRefresh<TechCoreMotionUpdatedEvent>();
        SubscribeRefresh<DemoStateResetEvent>();
    }

    protected override void BuildContent()
    {
        _tabRemote = ButtonAt(Body, "远程兑换", new Rect2(24f, 66f, 160f, 28f), () => SetAssemblyMode(false));
        _tabAssembly = ButtonAt(Body, "重装装配能量单元", new Rect2(192f, 66f, 200f, 28f), () => SetAssemblyMode(true));

        var section = Body.GetNode<Control>("Exchange");
        _remoteContainer = new Control { Name = "RemoteContainer" };
        section.AddChild(_remoteContainer);
        _remoteContainer.SetAnchorsPreset(LayoutPreset.FullRect);

        _balance = TextAt(_remoteContainer, string.Empty, new Rect2(20f, 6f, 832f, 40f), 23, UiKit.Cyan);

        for (var i = 0; i < Kinds.Length; i++)
        {
            var kind = Kinds[i];
            var title = Titles[i];
            _buttons.Add(ButtonAt(_remoteContainer, title, new Rect2(20f + i * 428f, 76f, 404f, 110f), () => RequestExchange(kind, title)));
        }

        _note = TextAt(_remoteContainer, "远程兑换需二次确认（快捷键 Ctrl+1/2/3）；最终结果以反馈或裁判系统下行遥测为准。", new Rect2(20f, 218f, 832f, 56f), 16, UiKit.Muted);
        _note.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _note.TextOverrunBehavior = TextServer.OverrunBehavior.NoTrimming;
        _note.VerticalAlignment = VerticalAlignment.Top;

        _assemblyContainer = new Control { Name = "AssemblyContainer", Visible = false };
        section.AddChild(_assemblyContainer);
        _assemblyContainer.SetAnchorsPreset(LayoutPreset.FullRect);

        TextAt(_assemblyContainer, "重装机器人 · 科技核心装配能量单元 (1-4 难度 / K 开始 / Enter 确认 / L 退出)", new Rect2(20f, 8f, 832f, 32f), 20, UiKit.Cyan);
        for (var i = 0; i < 4; i++)
        {
            var diff = i + 1;
            _diffButtons[i] = ButtonAt(_assemblyContainer, $"[{diff}] {diff} 级难度", new Rect2(20f + i * 210f, 52f, 198f, 56f), () => SelectDifficulty(diff));
        }
        _assemblyStateLabel = TextAt(_assemblyContainer, "等待科技核心状态同步...", new Rect2(20f, 124f, 832f, 118f), 17, UiKit.Text);
        _assemblyStateLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _assemblyStateLabel.VerticalAlignment = VerticalAlignment.Top;
        ButtonAt(_assemblyContainer, "开始装配 [K]", new Rect2(20f, 256f, 264f, 48f), StartAssembly);
        ButtonAt(_assemblyContainer, "确认装配 [Enter]", new Rect2(304f, 256f, 264f, 48f), ConfirmAssembly);
        ButtonAt(_assemblyContainer, "退出装配 [L]", new Rect2(588f, 256f, 264f, 48f), CancelAssembly);
        SetProcessInput(false);
        SetProcessUnhandledKeyInput(false);
    }

    public override void SetActive(bool active)
    {
        if (active && Store is not null)
        {
            _assemblyMode = Store.State.ActiveRobotId == 1;
        }
        SetProcessInput(active);
        SetProcessUnhandledKeyInput(active);
        base.SetActive(active);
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
        _assemblyMode = assembly;
        RefreshIfReady();
    }

    private void SelectDifficulty(int difficulty)
    {
        _selectedDifficulty = Math.Clamp(difficulty, 1, 4);
        RefreshIfReady();
    }

    private void StartAssembly()
    {
        RunCommand(c => c.SendAssembly(0, _selectedDifficulty));
    }

    private void ConfirmAssembly()
    {
        RunCommand(c => c.SendAssembly(1, _selectedDifficulty));
    }

    private void CancelAssembly()
    {
        RunCommand(c => c.SendAssembly(2, _selectedDifficulty));
    }

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (!IsVisibleInTree() || IsConfirmationOpen || @event is not InputEventKey key || !key.Pressed || key.Echo)
        {
            return;
        }
        var code = key.PhysicalKeycode != Key.None ? key.PhysicalKeycode : key.Keycode;
        if (key.CtrlPressed && !_assemblyMode)
        {
            if (code == Key.Key1)
            {
                RequestExchange(RemoteExchangeKind.Health, Titles[1]);
                GetViewport().SetInputAsHandled();
            }
            else if (code == Key.Key2)
            {
                RequestExchange(RemoteExchangeKind.Ammo, Titles[0]);
                GetViewport().SetInputAsHandled();
            }
            else if (code == Key.Key3)
            {
                var ammoCost = TerminalCommands.GetPurchaseCost(10, 42);
                if (Store is not null && !Store.State.IsLiveMode && ammoCost > Store.State.Credits)
                {
                    SetFeedback("金币不足，无法购买 42mm 弹药。", isError: true);
                }
                else
                {
                    AskConfirmation($"确认购买 10 发 42mm 弹药（花费 {ammoCost} 金币）？", () => RunCommand(c => c.PurchaseAmmo(10, 42)));
                }
                GetViewport().SetInputAsHandled();
            }
            return;
        }

        if (_assemblyMode && !key.CtrlPressed && !key.AltPressed && !key.MetaPressed)
        {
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
            else if (code == Key.Enter || code == Key.KpEnter)
            {
                ConfirmAssembly();
                GetViewport().SetInputAsHandled();
            }
            else if (code == Key.L)
            {
                CancelAssembly();
                GetViewport().SetInputAsHandled();
            }
        }
    }

    protected override Control? GetInitialFocusControl()
    {
        if (_assemblyMode)
        {
            return _diffButtons[Math.Clamp(_selectedDifficulty - 1, 0, 3)];
        }
        foreach (var btn in _buttons)
        {
            if (!btn.Disabled)
            {
                return btn;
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
        _remoteContainer.Visible = !_assemblyMode;
        _assemblyContainer.Visible = _assemblyMode;
        _tabRemote.Modulate = !_assemblyMode ? UiKit.Cyan : Colors.White;
        _tabAssembly.Modulate = _assemblyMode ? UiKit.Cyan : Colors.White;

        var state = Store.State;
        if (_assemblyMode)
        {
            var motion = state.TechCoreMotion;
            var maxDiff = motion.MaxDifficultyLevel > 0 ? Math.Clamp(motion.MaxDifficultyLevel, 1, 4) : 4;
            if (_selectedDifficulty > maxDiff)
            {
                _selectedDifficulty = maxDiff;
            }
            for (var i = 0; i < 4; i++)
            {
                var diff = i + 1;
                _diffButtons[i].Disabled = diff > maxDiff;
                _diffButtons[i].Text = diff == _selectedDifficulty ? $"▶ [{diff}] {diff} 级" : $"[{diff}] {diff} 级";
            }
            _assemblyStateLabel.Text =
                $"已选难度：{_selectedDifficulty} 级 (当前最高允许 {maxDiff} 级)\n" +
                $"机械臂状态：基础 {motion.BasicState} · 放入 {motion.PutInState} · 平移 {motion.MoveState} · 旋转 {motion.RotateState}\n" +
                $"敌方核心状态：{motion.EnemyCoreStatus} · 总剩余 {motion.RemainTimeAllSeconds}s · 单步剩余 {motion.RemainTimeStepSeconds}s";
            return;
        }

        var isLive = state.IsLiveMode;
        _balance.Text = isLive
            ? $"当前余额 {state.Credits} 金币 · MQTT 远程兑换需二次确认"
            : $"当前余额 {state.Credits} 金币 · 远程兑换需二次确认";
        _note.Text = isLive
            ? "RM2027 实时模式：Ctrl+1 血量 / Ctrl+2 17mm 弹量 / Ctrl+3 42mm 补弹，是否允许兑换由裁判系统下发为准。"
            : "快捷键 Ctrl+1 血量 / Ctrl+2 弹量 / Ctrl+3 42mm 补弹；血量与携弹受上限约束。";

        for (var i = 0; i < Kinds.Length; i++)
        {
            var kind = Kinds[i];
            var btn = _buttons[i];
            if (isLive)
            {
                btn.Disabled = false;
                var readyTag = kind == RemoteExchangeKind.Ammo
                    ? (state.CanRemoteAmmo ? "可用" : "条件未就绪")
                    : (state.CanRemoteHeal ? "可用" : "条件未就绪");
                btn.Text = $"{Titles[i]} ({readyTag})";
            }
            else
            {
                btn.Disabled = false;
                var cost = TerminalCommands.GetRemoteCost(kind);
                btn.Text = $"{Titles[i]}    {cost} 金币";
            }
        }
    }

    private void RequestExchange(RemoteExchangeKind kind, string title)
    {
        if (Store is null || Commands is null)
        {
            SetFeedback("接口未绑定。", isError: true);
            return;
        }
        var cost = TerminalCommands.GetRemoteCost(kind);
        var robot = Store.State.GetActiveRobot();
        if (cost < 0 || robot is null)
        {
            SetFeedback("无效兑换目标。", isError: true);
            return;
        }
        var isLive = Store.State.IsLiveMode;
        if (!isLive && cost > Store.State.Credits)
        {
            SetFeedback("余额不足，兑换已拒绝。", isError: true);
            return;
        }
        var robotId = robot.Id;
        var activeTeam = Store.State.ActiveTeam;
        var detail = isLive
            ? $"确认发送 MQTT 远程兑换指令：{title}？\n最终扣费与生效由裁判系统裁决。"
            : $"为 {robot.Id}号 {robot.Title} 兑换 {title}？\n消耗 {cost} 金币。";
        AskConfirmation(detail, () => ExecuteExchange(kind, robotId, activeTeam), confirmText: "确认兑换");
    }

    private void ExecuteExchange(RemoteExchangeKind kind, int robotId, TeamSide team)
    {
        if (Store is null || Commands is null)
        {
            return;
        }
        var robot = Store.State.GetActiveRobot();
        if (robot is null || robot.Id != robotId || Store.State.ActiveTeam != team)
        {
            SetFeedback("登录已改变，请重新确认。", isError: true);
            return;
        }
        var cost = TerminalCommands.GetRemoteCost(kind);
        if (cost < 0 || (!Store.State.IsLiveMode && cost > Store.State.Credits))
        {
            SetFeedback("余额不足或兑换无效，未执行。", isError: true);
            return;
        }
        RunCommand(c => c.RemoteExchange(kind));
    }
}
