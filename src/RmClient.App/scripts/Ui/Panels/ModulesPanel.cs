using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Runtime;
using RmClient.Core.State;

namespace RmClient.App.Ui.Panels;

public partial class ModulesPanel : TerminalPanel
{
    private Label _damageStats = null!;
    private Label _damageHint = null!;
    private Label _moduleListLeft = null!;
    private Label _moduleListRight = null!;
    private Label _robot = null!;

    protected override void RegisterEventSubscriptions()
    {
        SubscribeRefresh<ModuleStatusUpdatedEvent>();
        SubscribeRefresh<RobotInjuryStatUpdatedEvent>();
        SubscribeRefresh<ActiveRobotChangedEvent>();
        SubscribeRefresh<DemoStateResetEvent>();
    }

    protected override void BuildContent()
    {
        var damage = Body.GetNode<Control>("Damage");
        TextAt(damage, "伤害统计", new Rect2(14f, 8f, 370f, 32f), 21);
        _damageStats = TextAt(damage, "17 mm 弹丸          —   |   —\n42 mm 弹丸          —   |   —\n撞击 / 模块离线     —   |   —\n警告                     —   |   —", new Rect2(14f, 48f, 370f, 130f), 19);
        _damageHint = TextAt(damage, "快照未提供伤害类型 / 数值 / 占比", new Rect2(14f, 184f, 370f, 24f), 15, UiKit.Muted);

        var section = Body.GetNode<Control>("ModuleGrid");
        TextAt(section, "模块状态", new Rect2(14f, 8f, 370f, 32f), 21);
        _moduleListLeft = TextAt(section, string.Empty, new Rect2(14f, 44f, 182f, 188f), 15);
        _moduleListRight = TextAt(section, string.Empty, new Rect2(202f, 44f, 182f, 188f), 15);
        _robot = TextAt(Body, string.Empty, new Rect2(18f, 564f, 392f, 36f), 17, UiKit.Cyan);
    }

    public override void Refresh()
    {
        if (Store is null)
        {
            return;
        }
        var state = Store.State;
        if (state.HasInjuryStat)
        {
            var s = state.InjuryStat;
            var total = System.Math.Max(s.TotalDamage, 1);
            var modAndCol = s.CollisionDamage + s.ModuleOfflineDamage + s.OfflineDamage;
            _damageStats.Text =
                $"17 mm 弹丸      {s.SmallProjectileDamage,4}  |  {s.SmallProjectileDamage * 100f / total:F0}%\n"
                + $"42 mm 弹丸      {s.LargeProjectileDamage,4}  |  {s.LargeProjectileDamage * 100f / total:F0}%\n"
                + $"撞击 / 离线     {modAndCol,4}  |  {modAndCol * 100f / total:F0}%\n"
                + $"判罚 / 飞镖     {s.PenaltyDamage + s.DartSplashDamage,4}  |  {(s.PenaltyDamage + s.DartSplashDamage) * 100f / total:F0}%";
            _damageHint.Text = $"总受伤 {s.TotalDamage} · 末次击杀者 ID {s.KillerId}";
        }
        else
        {
            _damageStats.Text = "17 mm 弹丸          —   |   —\n42 mm 弹丸          —   |   —\n撞击 / 模块离线     —   |   —\n警告                     —   |   —";
            _damageHint.Text = "快照未提供伤害类型 / 数值 / 占比";
        }

        var lines = new List<string>();
        foreach (var pair in state.Modules)
        {
            var label = pair.Key switch
            {
                "chassis" => "底盘",
                "gimbal" => "云台",
                "shooter" => "发射机构",
                "referee" => "裁判系统",
                "video" => "图传",
                "custom_terminal" => "自定义终端",
                "power_manager" => "电源管理",
                "rfid" => "RFID 识别",
                "light_strip" => "灯条模块",
                "small_shooter" => "17 mm 测速模块",
                "big_shooter" => "42 mm 测速模块",
                "uwb" => "UWB 定位",
                "armor" => "装甲模块",
                "video_transmission" => "图传模块",
                "capacitor" => "电容模块",
                "main_controller" => "主控模块",
                "modular_42mm" => "模块化 42 mm 权限",
                "rune" => "能量机关",
                "air_support" => "空中支援",
                _ => pair.Key,
            };
            lines.Add($"{label}   {(pair.Value ? "正常" : "离线 / 未连接")}");
        }

        var mid = (lines.Count + 1) / 2;
        var leftLines = lines.GetRange(0, mid);
        var rightLines = lines.GetRange(mid, lines.Count - mid);
        var fontSize = mid > 8 ? 14 : 15;

        _moduleListLeft.Text = string.Join("\n", leftLines);
        _moduleListLeft.AddThemeFontSizeOverride("font_size", fontSize);
        _moduleListLeft.VerticalAlignment = VerticalAlignment.Top;

        _moduleListRight.Text = string.Join("\n", rightLines);
        _moduleListRight.AddThemeFontSizeOverride("font_size", fontSize);
        _moduleListRight.VerticalAlignment = VerticalAlignment.Top;

        var robot = Store.State.GetActiveRobot();
        _robot.Text = robot is not null
            ? $"{Store.State.ActiveTeam.ToDisplayTitle()} · {robot.Id}号 {robot.Title}"
            : "尚未选择机器人";
    }
}
