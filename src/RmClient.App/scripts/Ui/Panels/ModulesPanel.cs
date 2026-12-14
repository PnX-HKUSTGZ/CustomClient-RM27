using System;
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
    private sealed class ModuleRow
    {
        public ColorRect Indicator { get; init; } = null!;
        public Label NameLabel { get; init; } = null!;
    }

    private sealed class DamageRow
    {
        public Label Value { get; init; } = null!;
        public Label Percent { get; init; } = null!;
    }

    private readonly List<DamageRow> _damageRows = new();
    private Label _damageHint = null!;
    private Control _moduleGrid = null!;
    private readonly List<string> _cachedModuleKeys = new();
    private readonly Dictionary<string, ModuleRow> _moduleRows = new();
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
        _damageRows.Clear();
        string[] damageLabels = { "17 mm 弹丸", "42 mm 弹丸", "撞击 / 模块离线", "判罚 / 飞镖 / 击杀" };
        for (var i = 0; i < damageLabels.Length; i++)
        {
            var y = 48f + i * 32f;
            TextAt(damage, damageLabels[i], new Rect2(14f, y, 168f, 28f), 16, UiKit.Muted);
            var valLbl = TextAt(damage, "—", new Rect2(186f, y, 92f, 28f), 17, UiKit.Text, HorizontalAlignment.Right);
            TextAt(damage, "|", new Rect2(284f, y, 14f, 28f), 15, UiKit.Dim, HorizontalAlignment.Center);
            var pctLbl = TextAt(damage, "—", new Rect2(302f, y, 82f, 28f), 17, UiKit.Cyan, HorizontalAlignment.Right);
            _damageRows.Add(new DamageRow { Value = valLbl, Percent = pctLbl });
        }
        _damageHint = TextAt(damage, "暂无伤害统计数据", new Rect2(14f, 184f, 370f, 24f), 15, UiKit.Muted);

        var section = Body.GetNode<Control>("ModuleGrid");
        TextAt(section, "模块状态", new Rect2(14f, 8f, 370f, 32f), 21);
        _moduleGrid = new Control
        {
            MouseFilter = MouseFilterEnum.Ignore,
            ClipContents = true,
        };
        section.AddChild(_moduleGrid);
        UiKit.SetRect(_moduleGrid, 14f, 44f, 370f, 188f);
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
            var penaltyAndDart = s.PenaltyDamage + s.DartSplashDamage + s.ServerKillDamage;
            var values = new[] { s.SmallProjectileDamage, s.LargeProjectileDamage, modAndCol, penaltyAndDart };
            for (var i = 0; i < _damageRows.Count && i < values.Length; i++)
            {
                var v = values[i];
                UiKit.SetLabelText(_damageRows[i].Value, v.ToString());
                UiKit.SetLabelText(_damageRows[i].Percent, $"{v * 100f / total:F0}%");
            }
            UiKit.SetLabelText(_damageHint, $"总受伤 {s.TotalDamage} · 末次击杀者 ID {s.KillerId}");
        }
        else
        {
            foreach (var row in _damageRows)
            {
                UiKit.SetLabelText(row.Value, "—");
                UiKit.SetLabelText(row.Percent, "—");
            }
            UiKit.SetLabelText(_damageHint, "暂无伤害统计数据");
        }

        SyncModuleRows(FilterDisplayModules(state.Modules));

        var robot = Store.State.GetActiveRobot();
        UiKit.SetLabelText(_robot, robot is not null
            ? $"{Store.State.ActiveTeam.ToDisplayTitle()} · {robot.Id}号 {robot.Title}"
            : "尚未选择机器人");
    }

    private void SyncModuleRows(IReadOnlyDictionary<string, bool> modules)
    {
        if (!AreModuleKeysUnchanged(modules))
        {
            RebuildModuleRows(modules);
        }

        foreach (var pair in modules)
        {
            if (!_moduleRows.TryGetValue(pair.Key, out var row))
            {
                continue;
            }
            var online = pair.Value;
            row.Indicator.Color = online ? UiKit.Green : UiKit.Red;
            row.NameLabel.AddThemeColorOverride("font_color", online ? UiKit.Text : UiKit.Muted);
        }
    }

    private bool AreModuleKeysUnchanged(IReadOnlyDictionary<string, bool> modules)
    {
        if (modules.Count != _cachedModuleKeys.Count)
        {
            return false;
        }
        var index = 0;
        foreach (var key in modules.Keys)
        {
            if (!string.Equals(_cachedModuleKeys[index], key, StringComparison.Ordinal))
            {
                return false;
            }
            index++;
        }
        return true;
    }

    private void RebuildModuleRows(IReadOnlyDictionary<string, bool> modules)
    {
        foreach (var child in _moduleGrid.GetChildren())
        {
            _moduleGrid.RemoveChild(child);
            child.QueueFree();
        }
        _cachedModuleKeys.Clear();
        _moduleRows.Clear();

        if (modules.Count == 0)
        {
            return;
        }

        foreach (var key in modules.Keys)
        {
            _cachedModuleKeys.Add(key);
        }

        var mid = (_cachedModuleKeys.Count + 1) / 2;
        var rowHeight = Math.Clamp(188f / Math.Max(mid, 1), 16f, 24f);
        var fontSize = mid > 8 ? 14 : 15;
        const float colWidth = 178f;

        for (var i = 0; i < _cachedModuleKeys.Count; i++)
        {
            var key = _cachedModuleKeys[i];
            var col = i < mid ? 0 : 1;
            var rowIndex = i < mid ? i : i - mid;
            var x = col == 0 ? 0f : 192f;
            var y = rowIndex * rowHeight;

            var rowControl = new Control
            {
                MouseFilter = MouseFilterEnum.Ignore,
            };
            _moduleGrid.AddChild(rowControl);
            UiKit.SetRect(rowControl, x, y, colWidth, rowHeight);

            var indicator = new ColorRect
            {
                Color = UiKit.Green,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            rowControl.AddChild(indicator);
            UiKit.SetRect(indicator, 0f, (rowHeight - 10f) * 0.5f, 10f, 10f);

            var nameLabel = TextAt(rowControl, GetModuleDisplayName(key), new Rect2(16f, 0f, colWidth - 16f, rowHeight), fontSize, UiKit.Text);
            nameLabel.VerticalAlignment = VerticalAlignment.Center;

            _moduleRows[key] = new ModuleRow
            {
                Indicator = indicator,
                NameLabel = nameLabel,
            };
        }
    }

    private static IReadOnlyDictionary<string, bool> FilterDisplayModules(IReadOnlyDictionary<string, bool> modules)
    {
        var hasDetailedVideo = modules.ContainsKey("video_transmission");
        var hasDetailedShooter = modules.ContainsKey("small_shooter") || modules.ContainsKey("big_shooter");
        var hasDetailedPower = modules.ContainsKey("power_manager");
        var hasDetailedMain = modules.ContainsKey("main_controller");
        if (!hasDetailedVideo && !hasDetailedShooter && !hasDetailedPower && !hasDetailedMain)
        {
            return modules;
        }
        var filtered = new Dictionary<string, bool>(modules.Count, StringComparer.Ordinal);
        foreach (var pair in modules)
        {
            if ((hasDetailedVideo && pair.Key == "video")
                || (hasDetailedShooter && pair.Key == "shooter")
                || (hasDetailedPower && pair.Key == "chassis")
                || (hasDetailedMain && pair.Key == "referee"))
            {
                continue;
            }
            filtered[pair.Key] = pair.Value;
        }
        return filtered;
    }

    private static string GetModuleDisplayName(string key) => MatchTextFormatter.FormatModuleName(key);
}
