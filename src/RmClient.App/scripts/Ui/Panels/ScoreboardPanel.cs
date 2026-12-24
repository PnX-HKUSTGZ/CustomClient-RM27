using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.App.Ui.Components;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.State;

namespace RmClient.App.Ui.Panels;

public partial class ScoreboardPanel : TerminalPanel
{
    private static int MaxRowsPerTeam => LiveScenario.SupportedRobotIds.Count;
    private static readonly float[] ColumnX = { 12f, 40f, 214f, 292f, 370f, 440f, 514f };
    private static readonly float[] ColumnWidth = { 26f, 170f, 76f, 76f, 68f, 72f, 82f };

    private Label _summary = null!;
    private Label _footerHint = null!;
    private readonly List<Label> _totals = new();
    private readonly List<ScoreboardRow> _rows = new();
    private readonly List<RobotState> _sortedRobots = new(MaxRowsPerTeam);

    protected override void RegisterEventSubscriptions()
    {
        SubscribeRefresh<ActiveRobotChangedEvent>();
        SubscribeRefresh<MatchClockUpdatedEvent>();
        SubscribeRefresh<MatchStageUpdatedEvent>();
        SubscribeRefresh<BaseHealthUpdatedEvent>();
        SubscribeRefresh<EnemyCreditsUpdatedEvent>();
        SubscribeRefresh<TeamCombatStatsUpdatedEvent>();
        SubscribeRefresh<RobotHealthUpdatedEvent>();
        SubscribeRefresh<RobotHeatPowerUpdatedEvent>();
        SubscribeRefresh<RobotLimitsUpdatedEvent>();
        SubscribeRefresh<RobotAmmoUpdatedEvent>();
        SubscribeRefresh<DemoStateResetEvent>();
    }

    protected override void BuildContent()
    {
        _summary = TextAt(Body, "总伤害  —  :  —", new Rect2(30f, 58f, 1240f, 38f), 24, UiKit.Cyan, HorizontalAlignment.Center);
        string[] headers = { "#", "机器人信息", "功率 W", "热量", "冷却", "初速", "弹量" };

        for (var sideIndex = 0; sideIndex < 2; sideIndex++)
        {
            var section = Body.GetNode<Control>(sideIndex == 0 ? "RedTeam" : "BlueTeam");
            var color = sideIndex == 0 ? UiKit.Red : UiKit.Blue;
            _totals.Add(TextAt(section, string.Empty, new Rect2(12f, 6f, 590f, 32f), 18, color));
            for (var col = 0; col < headers.Length; col++)
            {
                TextAt(section, headers[col], new Rect2(ColumnX[col], 43f, ColumnWidth[col], 28f), 15, UiKit.Muted, HorizontalAlignment.Center);
            }
            UiKit.CreateBar(section, new Rect2(12f, 75f, 590f, 3f), 100, color);

            for (var i = 0; i < MaxRowsPerTeam; i++)
            {
                var y = 88f + i * 74f;
                var row = UiKit.CreatePanel(section, new Rect2(10f, y, 595f, 64f), UiKit.PanelSoft);
                var portrait = new TextureRect
                {
                    ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                    StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                    MouseFilter = MouseFilterEnum.Ignore,
                };
                row.AddChild(portrait);
                UiKit.SetRect(portrait, 28f, 5f, 58f, 54f);

                _rows.Add(new ScoreboardRow(
                    Container: row,
                    Id: TextAt(row, string.Empty, new Rect2(2f, 10f, 26f, 42f), 19, color, HorizontalAlignment.Center),
                    Portrait: portrait,
                    Title: TextAt(row, string.Empty, new Rect2(90f, 4f, 110f, 25f), 14),
                    Health: TextAt(row, string.Empty, new Rect2(90f, 36f, 110f, 21f), 12, UiKit.Text, HorizontalAlignment.Center),
                    Bar: UiKit.CreateBar(row, new Rect2(90f, 30f, 110f, 4f), 100, color),
                    Power: TextAt(row, string.Empty, new Rect2(204f, 14f, 76f, 34f), 15, UiKit.Text, HorizontalAlignment.Center),
                    Heat: TextAt(row, string.Empty, new Rect2(282f, 14f, 76f, 34f), 15, UiKit.Text, HorizontalAlignment.Center),
                    Cooldown: TextAt(row, "—", new Rect2(360f, 14f, 68f, 34f), 15, UiKit.Muted, HorizontalAlignment.Center),
                    Speed: TextAt(row, string.Empty, new Rect2(430f, 14f, 72f, 34f), 15, UiKit.Text, HorizontalAlignment.Center),
                    Ammo: TextAt(row, "—", new Rect2(504f, 14f, 82f, 34f), 15, UiKit.Cyan, HorizontalAlignment.Center)));
            }
        }

        _footerHint = TextAt(Body, "总伤害 / 冷却 / 飞镖命中未提供遥测，显示 —；功率与热量为当前值 / 上限。", new Rect2(30f, 620f, 1240f, 28f), 16, UiKit.Muted);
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
            var redDmg = state.Red.TotalDamage;
            var blueDmg = state.Blue.TotalDamage;
            var enemyCreditSuffix = state.EnemyCredits.HasValue ? $"   |   敌方经济 {state.EnemyCredits.Value}" : string.Empty;
            UiKit.SetLabelText(_summary, $"总伤害  红 {redDmg}  :  {blueDmg} 蓝   |   控制度 {state.Red.TotalControlPoints} : {state.Blue.TotalControlPoints}   |   第 {state.RoundIndex} 局   {FormatClock(state.RemainingSeconds)}{enemyCreditSuffix}");
            UiKit.SetLabelText(_footerHint, "实时模式：显示全局伤害、控制度、己方剩余弹量与本机遥测；未同步字段显示 —。");
        }
        else
        {
            var enemyCreditSuffix = state.EnemyCredits.HasValue ? $"   |   敌方经济 {state.EnemyCredits.Value}" : string.Empty;
            UiKit.SetLabelText(_summary, $"总伤害  —  :  —     |     第 {state.RoundIndex} 局   {FormatClock(state.RemainingSeconds)}{enemyCreditSuffix}");
            UiKit.SetLabelText(_footerHint, "总伤害 / 冷却 / 飞镖命中未提供遥测，显示 —；功率与热量为当前值 / 上限。");
        }

        for (var sideIndex = 0; sideIndex < 2; sideIndex++)
        {
            var side = sideIndex == 0 ? TeamSide.Red : TeamSide.Blue;
            var team = state.GetTeam(side);
            var isAlly = side == state.ActiveTeam;
            var outpostLabel = side == TeamSide.Red ? "R 前哨" : "B 前哨";
            UiKit.SetLabelText(_totals[sideIndex], isLive
                ? $"{team.Title}   存活血量 {team.TotalHealth()}   基地 {team.BaseHealth}   {outpostLabel} {team.OutpostHealth}"
                : $"{team.Title}     机器人剩余血量 {team.TotalHealth()}     基地 {team.BaseHealth}");

            _sortedRobots.Clear();
            foreach (var r in team.Robots)
            {
                _sortedRobots.Add(r);
            }
            _sortedRobots.Sort(static (a, b) => a.Id.CompareTo(b.Id));

            for (var i = 0; i < MaxRowsPerTeam; i++)
            {
                var row = _rows[sideIndex * MaxRowsPerTeam + i];
                if (i >= _sortedRobots.Count)
                {
                    row.Container.Visible = false;
                    continue;
                }
                row.Container.Visible = true;
                var robot = _sortedRobots[i];
                var isLocal = isAlly && robot.Id == state.ActiveRobotId;
                var spacing = Math.Min(74f, 408f / _sortedRobots.Count);
                var rowHeight = Math.Min(64f, Math.Max(46f, spacing - 6f));
                row.Container.Position = new Vector2(10f, 88f + spacing * i);
                row.Container.Size = new Vector2(595f, rowHeight);
                row.Container.Scale = Vector2.One;
                var yCenter = (rowHeight - 34f) * 0.5f;
                row.Portrait.Size = new Vector2(58f, Math.Max(34f, rowHeight - 10f));
                row.Id.Position = new Vector2(2f, (rowHeight - 42f) * 0.5f);
                row.Power.Position = new Vector2(204f, yCenter);
                row.Heat.Position = new Vector2(282f, yCenter);
                row.Cooldown.Position = new Vector2(360f, yCenter);
                row.Speed.Position = new Vector2(430f, yCenter);
                row.Ammo.Position = new Vector2(504f, yCenter);
                var portrait = RobotCard.GetScoreboardPortrait(robot.Id, side);
                if (row.Portrait.Texture != portrait)
                {
                    row.Portrait.Texture = portrait;
                }
                UiKit.SetLabelText(row.Id, robot.Id.ToString());
                var showLevel = (robot.HasExperience || robot.Id == 1) && robot.Level > 0;
                UiKit.SetLabelText(row.Title, showLevel ? $"{robot.Title}  Lv.{robot.Level}" : robot.Title);
                UiKit.SetLabelText(row.Health, robot.HasHealthSample ? $"{robot.Health} / {robot.MaxHealth}" : "—");
                var nextMax = Math.Max(robot.MaxHealth, 1);
                if (Math.Abs(row.Bar.MaxValue - nextMax) > 0.001)
                {
                    row.Bar.MaxValue = nextMax;
                }
                if (Math.Abs(row.Bar.Value - robot.Health) > 0.001)
                {
                    row.Bar.Value = robot.Health;
                }
                var powerText = robot.PowerLimit <= 0f
                    ? "—"
                    : (isLive && robot.Power <= 0f ? $"— / {robot.PowerLimit:F0}" : $"{robot.Power:F0}/{robot.PowerLimit:F0}");
                UiKit.SetLabelText(row.Power, powerText);
                UiKit.SetLabelText(row.Heat, robot.HeatLimit > 0f ? $"{robot.Heat:F0}/{robot.HeatLimit:F0}" : "—");
                UiKit.SetLabelText(row.Cooldown, robot.HeatCooldownRate > 0f ? $"{robot.HeatCooldownRate:F0}/s" : "—");
                var showSpeed = robot.MuzzleSpeed > 0f && (!isLive || isLocal);
                UiKit.SetLabelText(row.Speed, showSpeed ? $"{robot.MuzzleSpeed:F1}" : "—");
                var ammoText = !isLive || isAlly
                    ? (isLive && !robot.Online && !robot.HasHealthSample && robot.Ammo == 0 ? "—" : robot.Ammo.ToString())
                    : "—";
                UiKit.SetLabelText(row.Ammo, ammoText);
            }
        }
    }

    private sealed record ScoreboardRow(
        Panel Container,
        Label Id,
        TextureRect Portrait,
        Label Title,
        Label Health,
        ProgressBar Bar,
        Label Power,
        Label Heat,
        Label Cooldown,
        Label Speed,
        Label Ammo);
}
