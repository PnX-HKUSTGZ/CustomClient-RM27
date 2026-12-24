using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.App.Ui.Panels.Settings;

namespace RmClient.App.Ui.Panels;

public partial class HelpPanel : TerminalPanel
{
    private readonly Label[] _keyLabels = new Label[12];
    private Label? _macrosLabel;
    private Label? _footerLabel;

    protected override void BuildContent()
    {
        var section = Body.GetNode<Control>("Shortcuts");
        string[] keys =
        {
            "P", "Tab（按住）", "~（按住）", "O / I", "M", "A / B / I",
            "H → 1/2/3", "U → J", "Y / F1", "F12", "Esc", "右键",
        };
        string[] descriptions =
        {
            "设置面板：比赛绑定、操控界面、图传、网络多端、布局、热键",
            "双方机器人状态与总览",
            "模块状态与伤害统计",
            "17 mm / 42 mm 补弹，二次确认",
            "战术地图与哨兵战术支援",
            "地图标点：进攻 / 防守 / 警戒（支持自定义字母标点）",
            "远程兑换（1 补血 / 2 17mm / 3 42mm，2.5s 连按两次确认）与重装装配",
            "能量机关 / 飞镖操控（J 切目标，F 开关闸门，L 发射）",
            "待复活时：免费复活 (Y) / 金币立即复活 (F1)",
            "显示帮助，松开后关闭",
            "关闭当前面板、取消弹窗或释放鼠标（关闭窗口将二次确认）",
            "地图内撤回最近标记（仅本地显示）",
        };

        for (var i = 0; i < keys.Length; i++)
        {
            var col = i < 6 ? 0 : 1;
            var row = i < 6 ? i : i - 6;
            var x = 16f + col * 505f;
            var y = 6f + row * 51f;
            _keyLabels[i] = TextAt(section, keys[i], new Rect2(x, y, 152f, 46f), 16, UiKit.Cyan);
            var desc = TextAt(section, descriptions[i], new Rect2(x + 156f, y, 336f, 46f), 14);
            desc.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            desc.TextOverrunBehavior = TextServer.OverrunBehavior.NoTrimming;
            desc.ClipText = false;
        }

        _macrosLabel = TextAt(section, "快捷买弹/远程宏：未启用", new Rect2(16f, 316f, 980f, 22f), 13, UiKit.Cyan);
        _macrosLabel.ClipText = true;
        _macrosLabel.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;

        _footerLabel = TextAt(Body, "扩展快捷键：F7 战术集火   /   F8 比赛结算   /   F11 全屏   /   F5 重置状态、F6 暂停计时", new Rect2(24f, 426f, 1012f, 18f), 14, UiKit.Muted);
        TextAt(Body, $"按键提示：{HotkeyFormatter.CaptureRestrictionHint}。", new Rect2(24f, 445f, 1012f, 18f), 13, UiKit.Gold);
    }

    protected override void RegisterEventSubscriptions()
    {
        SubscribeRefresh<RmClient.Core.Events.Runtime.SettingsChangedEvent>();
    }

    public override void Refresh()
    {
        if (Settings is null)
        {
            return;
        }
        var cfg = Settings.Current;
        string K(string action, string fallback) =>
            HotkeyFormatter.ToDisplayLabel(cfg.GetHotkey(action)) is { Length: > 0 } label ? label : fallback;

        _keyLabels[0].Text = K("settings", "P");
        _keyLabels[1].Text = $"{K("scoreboard", "Tab")}（按住）";
        _keyLabels[2].Text = $"{K("modules", "~")}（按住）";
        _keyLabels[3].Text = $"{K("supply17", "O")} / {K("supply42", "I")}";
        _keyLabels[4].Text = K("map", "M");
        _keyLabels[6].Text = $"{K("exchange", "H")} → 1/2/3";
        _keyLabels[7].Text = $"{K("rune", "U")} → J";
        _keyLabels[9].Text = K("help", "F12");
        if (_macrosLabel is not null)
        {
            var macroItems = new List<string>();
            foreach (var macro in cfg.QuickMacros)
            {
                if (!macro.Enabled
                    || string.IsNullOrWhiteSpace(macro.Hotkey)
                    || macro.ActionType is not ("purchase_ammo" or "remote_exchange"))
                {
                    continue;
                }
                var keyLabel = HotkeyFormatter.ToDisplayLabel(macro.Hotkey);
                if (!string.IsNullOrWhiteSpace(keyLabel))
                {
                    macroItems.Add($"[{keyLabel}] {macro.Name}");
                }
            }
            _macrosLabel.Text = macroItems.Count > 0
                ? $"快捷买弹/远程宏：{string.Join("   /   ", macroItems)}"
                : "快捷买弹/远程宏：未启用（可在系统设置 → 快捷键中开启）";
        }
        if (_footerLabel is not null)
        {
            _footerLabel.Text = $"扩展快捷键：{K("focus_macro", "F7")} 战术集火   /   {K("settlement", "F8")} 比赛结算   /   {K("fullscreen", "F11")} 全屏   /   F5 重置状态、F6 暂停计时";
        }
    }
}
