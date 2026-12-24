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
        public Label StatusLabel { get; init; } = null!;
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
        TextAt(damage, "伤害统计", new Rect2(14f, 4f, 370f, 24f), 19);
        _damageRows.Clear();
        string[] damageLabels =
        {
            "17 mm 弹丸",
            "42 mm 弹丸",
            "撞击伤害",
            "飞镖溅射",
            "模块离线",
            "机器人离线",
            "判罚扣血",
            "裁判击杀",
        };
        for (var i = 0; i < damageLabels.Length; i++)
        {
            var y = 32f + i * 20f;
            TextAt(damage, damageLabels[i], new Rect2(14f, y, 168f, 18f), 14, UiKit.Muted);
            var valLbl = TextAt(damage, "—", new Rect2(186f, y, 92f, 18f), 14, UiKit.Text, HorizontalAlignment.Right);
            TextAt(damage, "|", new Rect2(284f, y, 14f, 18f), 13, UiKit.Dim, HorizontalAlignment.Center);
            var pctLbl = TextAt(damage, "—", new Rect2(302f, y, 82f, 18f), 14, UiKit.Cyan, HorizontalAlignment.Right);
            _damageRows.Add(new DamageRow { Value = valLbl, Percent = pctLbl });
        }
        _damageHint = TextAt(damage, "暂无伤害统计数据", new Rect2(14f, 194f, 370f, 22f), 13, UiKit.Muted);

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
            var values = new[]
            {
                s.SmallProjectileDamage,
                s.LargeProjectileDamage,
                s.CollisionDamage,
                s.DartSplashDamage,
                s.ModuleOfflineDamage,
                s.OfflineDamage,
                s.PenaltyDamage,
                s.ServerKillDamage,
            };
            for (var i = 0; i < _damageRows.Count && i < values.Length; i++)
            {
                var v = values[i];
                UiKit.SetLabelText(_damageRows[i].Value, v.ToString());
                UiKit.SetLabelText(_damageRows[i].Percent, $"{v * 100f / total:F0}%");
            }
            var killerLabel = MatchTextFormatter.FormatRobotProtocolId(s.KillerId);
            UiKit.SetLabelText(_damageHint, $"总受伤 {s.TotalDamage} · 末次击杀者 {killerLabel}");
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

        SyncModuleRows(FilterDisplayModules(state.Modules, state.IsLiveMode, state.ActiveRobotId), state);

        var robot = Store.State.GetActiveRobot();
        UiKit.SetLabelText(_robot, robot is not null
            ? $"{Store.State.ActiveTeam.ToDisplayTitle()} · {robot.Id}号 {robot.Title}"
            : "尚未选择机器人");
    }

    private void SyncModuleRows(IReadOnlyDictionary<string, bool> modules, MatchState state)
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
            var (color, statusText, highlightName) = ResolveModuleRowState(pair.Key, pair.Value, state);
            row.Indicator.Color = color;
            row.NameLabel.AddThemeColorOverride("font_color", highlightName ? UiKit.Text : UiKit.Muted);
            UiKit.SetLabelText(row.StatusLabel, statusText);
            row.StatusLabel.AddThemeColorOverride("font_color", color);
        }
    }

    private static (Color Color, string StatusText, bool HighlightName) ResolveModuleRowState(
        string key,
        bool legacyOnline,
        MatchState state)
    {
        if (key == "custom_controller")
        {
            var isOnline = (state.ModuleStates.TryGetValue(key, out var ccState) && ccState == ModuleConnectionState.Online)
                           || legacyOnline;
            return isOnline
                ? (UiKit.Green, "已连接", true)
                : (UiKit.Dim, "未连接", false);
        }
        var isFault = (key == "small_shooter" && state.SmallShooterFault)
                      || (key == "big_shooter" && state.BigShooterFault);
        if (isFault)
        {
            return (UiKit.Gold, "故障", false);
        }
        if (state.ModuleStates.TryGetValue(key, out var connState))
        {
            return connState switch
            {
                ModuleConnectionState.Online => (UiKit.Green, "已连接", true),
                ModuleConnectionState.NonstandardOnline => (UiKit.Gold, "在线·不规范", true),
                ModuleConnectionState.Fault => (UiKit.Gold, "故障", false),
                ModuleConnectionState.Offline => (UiKit.Red, "未连接", false),
                _ => (UiKit.Dim, "未同步", false),
            };
        }
        return legacyOnline
            ? (UiKit.Green, "已连接", true)
            : (UiKit.Red, "未连接", false);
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

            const float statusWidth = 72f;
            var nameLabel = TextAt(rowControl, GetModuleDisplayName(key), new Rect2(14f, 0f, colWidth - 16f - statusWidth, rowHeight), fontSize, UiKit.Text);
            nameLabel.VerticalAlignment = VerticalAlignment.Center;

            var statusLabel = TextAt(rowControl, "—", new Rect2(colWidth - statusWidth, 0f, statusWidth, rowHeight), Math.Max(12, fontSize - 2), UiKit.Muted, HorizontalAlignment.Right);
            statusLabel.VerticalAlignment = VerticalAlignment.Center;

            _moduleRows[key] = new ModuleRow
            {
                Indicator = indicator,
                NameLabel = nameLabel,
                StatusLabel = statusLabel,
            };
        }
    }

    private static IReadOnlyDictionary<string, bool> FilterDisplayModules(
        IReadOnlyDictionary<string, bool> modules,
        bool isLiveMode,
        int activeRobotId)
    {
        var hasDetailedVideo = modules.ContainsKey("video_transmission");
        var hasDetailedShooter = modules.ContainsKey("small_shooter") || modules.ContainsKey("big_shooter");
        var hasDetailedPower = modules.ContainsKey("power_manager");
        var hasDetailedMain = modules.ContainsKey("main_controller");
        var filtered = new Dictionary<string, bool>(modules.Count, StringComparer.Ordinal);
        foreach (var pair in modules)
        {
            var key = pair.Key;
            if ((hasDetailedVideo && key == "video")
                || (hasDetailedShooter && key == "shooter")
                || (hasDetailedPower && key == "chassis")
                || (hasDetailedMain && key == "referee"))
            {
                continue;
            }
            if (isLiveMode && (key == "gimbal" || key == "rune"))
            {
                continue;
            }
            if (!IsModuleApplicableToRobot(key, activeRobotId))
            {
                continue;
            }
            filtered[key] = pair.Value;
        }
        return filtered;
    }

    private static bool IsModuleApplicableToRobot(string key, int robotId) =>
        key == "custom_controller" || LiveScenario.IsModuleApplicableToRobot(key, robotId);

    private static string GetModuleDisplayName(string key) => MatchTextFormatter.FormatModuleName(key);
}
