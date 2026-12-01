using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.State;

namespace RmClient.App.Ui.Panels;

public partial class SettlementPanel : TerminalPanel
{
    private Label _result = null!;
    private readonly List<Label> _teams = new();
    private Label _comparison = null!;
    private Label _footerHint = null!;

    protected override void RegisterEventSubscriptions()
    {
        SubscribeRefresh<MatchClockUpdatedEvent>();
        SubscribeRefresh<MatchStageUpdatedEvent>();
        SubscribeRefresh<TeamScoreUpdatedEvent>();
        SubscribeRefresh<BaseHealthUpdatedEvent>();
        SubscribeRefresh<TeamCombatStatsUpdatedEvent>();
        SubscribeRefresh<RobotHealthUpdatedEvent>();
        SubscribeRefresh<RobotAmmoUpdatedEvent>();
        SubscribeRefresh<DemoStateResetEvent>();
    }

    protected override void BuildContent()
    {
        _result = TextAt(Body, string.Empty, new Rect2(24f, 58f, 1372f, 48f), 28, UiKit.Cyan, HorizontalAlignment.Center);
        foreach (var side in new[] { "RedTeam", "BlueTeam" })
        {
            var section = Body.GetNode<Control>(side);
            _teams.Add(TextAt(section, string.Empty, new Rect2(18f, 12f, 414f, 488f), 20, side == "RedTeam" ? UiKit.Red : UiKit.Blue));
        }

        var comparison = Body.GetNode<Control>("Comparison");
        _comparison = TextAt(comparison, string.Empty, new Rect2(16f, 16f, 400f, 480f), 21, UiKit.Text, HorizontalAlignment.Center);
        _footerHint = TextAt(Body, "等待比赛结算数据。", new Rect2(24f, 656f, 1372f, 36f), 18, UiKit.Muted);
    }

    public override void Refresh()
    {
        if (Store is null)
        {
            return;
        }
        var state = Store.State;
        var isLive = state.IsLiveMode;

        if (isLive)
        {
            var resultLabel = state.GameResult switch
            {
                0 => "平局",
                1 => "红方胜",
                2 => "蓝方胜",
                _ => "进行中",
            };
            var reasonLabel = state.EndReason switch
            {
                1 => "基地被摧毁",
                2 => "控制度领先",
                3 => "全队总伤害",
                4 => "全队总剩余血量",
                5 => "平局",
                6 => "异常终止",
                7 => "主裁判手动判定",
                _ => "比赛未结束",
            };
            _result.Text = $"第 {state.RoundIndex}/{state.TotalRounds} 局 · {resultLabel} ({reasonLabel}) · {state.Red.Title} {state.Red.Score} : {state.Blue.Score} {state.Blue.Title}";
            _footerHint.Text = "实时模式：显示裁判系统下发比分、基地/前哨状态、总伤害与控制度。";
        }
        else
        {
            _result.Text = $"第 {state.RoundIndex} 局   {state.Red.Title} {state.Red.Score} : {state.Blue.Score} {state.Blue.Title}   ·   快照剩余 {FormatClock(state.RemainingSeconds)}";
            _footerHint.Text = "比赛数据快照；伤害 / 击杀 / 能量机关统计未提供时显示 —。";
        }

        for (var i = 0; i < 2; i++)
        {
            var team = i == 0 ? state.Red : state.Blue;
            var lines = new List<string> { team.Title, "机器人     血量     弹量     发弹数", string.Empty };
            foreach (var robot in team.Robots)
            {
                var firedText = isLive && robot.TotalProjectilesFired > 0 ? robot.TotalProjectilesFired.ToString() : "—";
                lines.Add($"{robot.Id} {robot.Title}   {robot.Health}/{robot.MaxHealth}   {robot.Ammo}   {firedText}");
                lines.Add(string.Empty);
            }
            _teams[i].Text = string.Join("\n", lines);
        }

        var damageLine = isLive
            ? $"{state.Red.TotalDamage}  :  {state.Blue.TotalDamage}"
            : "—  :  —";
        var cpLine = isLive
            ? $"{state.Red.TotalControlPoints}  :  {state.Blue.TotalControlPoints}"
            : "—  :  —";
        var modeFooter = isLive ? "MQTT 实时数据" : "比赛数据快照";
        _comparison.Text =
            $"基地血量\n{state.Red.BaseHealth}  :  {state.Blue.BaseHealth}\n\n" +
            $"前哨站血量\n{state.Red.OutpostHealth}  :  {state.Blue.OutpostHealth}\n\n" +
            $"总伤害\n{damageLine}\n\n" +
            $"累计控制度\n{cpLine}\n\n{modeFooter}";
    }
}
