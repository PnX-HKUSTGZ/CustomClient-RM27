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
        RemoteExchangeKind.AirSupport,
        RemoteExchangeKind.Energy,
    };

    private static readonly string[] Titles = { "弹量 +50", "血量 +100", "空中支援", "底盘能量 +25" };

    private Label _balance = null!;
    private Label _note = null!;
    private readonly List<Button> _buttons = new();

    protected override void RegisterEventSubscriptions()
    {
        SubscribeRefresh<ActiveRobotChangedEvent>();
        SubscribeRefresh<CreditsUpdatedEvent>();
        SubscribeRefresh<ModuleStatusUpdatedEvent>();
        SubscribeRefresh<RobotCombatStateUpdatedEvent>();
        SubscribeRefresh<DemoStateResetEvent>();
    }

    protected override void BuildContent()
    {
        var section = Body.GetNode<Control>("Exchange");
        _balance = TextAt(section, string.Empty, new Rect2(20f, 6f, 832f, 40f), 23, UiKit.Cyan);

        for (var i = 0; i < Kinds.Length; i++)
        {
            var col = i % 2;
            var row = i / 2;
            var kind = Kinds[i];
            var title = Titles[i];
            _buttons.Add(ButtonAt(section, title, new Rect2(20f + col * 428f, 64f + row * 96f, 404f, 74f), () => RequestExchange(kind, title)));
        }

        _note = TextAt(section, "远程兑换需二次确认；最终结果以反馈或裁判系统下行遥测为准。", new Rect2(20f, 272f, 832f, 44f), 17, UiKit.Muted);
    }

    protected override Control? GetInitialFocusControl()
    {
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
        var state = Store.State;
        var isLive = state.IsLiveMode;
        _balance.Text = isLive
            ? $"当前余额 {state.Credits} 金币 · MQTT 远程兑换需二次确认"
            : $"当前余额 {state.Credits} 金币 · 远程兑换需二次确认";
        _note.Text = isLive
            ? "RM2027 实时模式：仅支持远程补弹与远程回血，是否允许兑换由裁判系统下发为准。"
            : "血量 / 能量受上限约束，最终结果以命令反馈为准。";

        for (var i = 0; i < Kinds.Length; i++)
        {
            var kind = Kinds[i];
            var btn = _buttons[i];
            if (isLive)
            {
                if (kind == RemoteExchangeKind.AirSupport || kind == RemoteExchangeKind.Energy)
                {
                    btn.Disabled = true;
                    btn.Text = $"{Titles[i]} · RM2027 已移除";
                }
                else
                {
                    btn.Disabled = false;
                    var readyTag = kind == RemoteExchangeKind.Ammo
                        ? (state.CanRemoteAmmo ? "可用" : "条件未就绪")
                        : (state.CanRemoteHeal ? "可用" : "条件未就绪");
                    btn.Text = $"{Titles[i]} ({readyTag})";
                }
            }
            else
            {
                btn.Disabled = false;
                var cost = Commands is not null ? TerminalCommands.GetRemoteCost(kind) : -1;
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
