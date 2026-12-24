using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Tactical;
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
        SubscribeRefresh<ActiveRobotChangedEvent>();
        SubscribeRefresh<MatchClockUpdatedEvent>();
        SubscribeRefresh<MatchStageUpdatedEvent>();
        SubscribeRefresh<TeamScoreUpdatedEvent>();
        SubscribeRefresh<CreditsUpdatedEvent>();
        SubscribeRefresh<BaseHealthUpdatedEvent>();
        SubscribeRefresh<TeamCombatStatsUpdatedEvent>();
        SubscribeRefresh<RobotHealthUpdatedEvent>();
        SubscribeRefresh<RobotAmmoUpdatedEvent>();
        SubscribeRefresh<RobotExperienceUpdatedEvent>();
        SubscribeRefresh<PenaltyReceivedEvent>();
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
        _comparison = TextAt(comparison, string.Empty, new Rect2(16f, 12f, 400f, 496f), 17, UiKit.Text, HorizontalAlignment.Center);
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
            var reasonLabel = MatchTextFormatter.FormatEndReason(state.EndReason, "比赛未结束");
            _result.Text = $"第 {state.RoundIndex}/{state.TotalRounds} 局 · {resultLabel} ({reasonLabel}) · {state.Red.Title} {state.Red.Score} : {state.Blue.Score} {state.Blue.Title}";
            _footerHint.Text = "实时模式：显示比分、基地/前哨、总剩余血量、总伤害、控制度、累计经济、判罚次数与本局耗时。";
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
                var health = robot.HasHealthSample ? $"{robot.Health}/{robot.MaxHealth}" : "—";
                lines.Add($"{robot.Id} {robot.Title}   {health}   {robot.Ammo}   {firedText}");
                if (team.Robots.Count <= 6) lines.Add(string.Empty);
            }
            _teams[i].Text = string.Join("\n", lines);
        }

        var damageLine = isLive
            ? $"{state.Red.TotalDamage}  :  {state.Blue.TotalDamage}"
            : "—  :  —";
        var cpLine = isLive
            ? $"{state.Red.TotalControlPoints}  :  {state.Blue.TotalControlPoints}"
            : "—  :  —";
        var economyText = isLive || state.TotalEconomyObtained > 0
            ? state.TotalEconomyObtained.ToString()
            : "—";
        var penaltyText = state.HasPenalty
            ? $"{state.LastPenalty.TotalPenaltyCount} 次（{MatchTextFormatter.FormatPenaltyType(state.LastPenalty.PenaltyType)}）"
            : (isLive ? "0 次" : "—");
        var elapsedText = MatchTextFormatter.FormatClock(state.StageElapsedSeconds);
        var modeFooter = isLive ? "MQTT 实时数据" : "比赛数据快照";
        _comparison.Text =
            $"基地血量：{state.Red.BaseHealth}  :  {state.Blue.BaseHealth}\n\n" +
            $"R / B 前哨血量：{state.Red.OutpostHealth}  :  {state.Blue.OutpostHealth}\n\n" +
            $"总剩余血量：{state.Red.TotalHealth()}  :  {state.Blue.TotalHealth()}\n\n" +
            $"总伤害：{damageLine}\n\n" +
            $"累计控制度：{cpLine}\n\n" +
            $"累计获得经济：{economyText}\n\n" +
            $"累计判罚次数：{penaltyText}\n\n" +
            $"本局耗时：{elapsedText}\n\n{modeFooter}";
    }
}
