using System;
using System.Collections.Generic;

namespace RmClient.Core.Settings;

/// <summary>
/// Identifiers and display names for user-customizable HUD zones and secondary modal panels.
/// </summary>
public static class HudElementIds
{
    public const string TopBar = "top_bar";
    public const string UpperLeftSlot = "upper_left_slot";
    public const string UpperRightSlot = "upper_right_slot";
    public const string RedSquad = "red_squad";
    public const string BlueSquad = "blue_squad";
    public const string Messages = "messages";
    public const string LocalStatus = "local_status";
    public const string Minimap = "minimap";
    public const string ModuleStatus = "module_status";
    public const string MuzzleInfo = "muzzle_info";
    public const string ConnectionStatus = "connection_status";
    public const string InputStatus = "input_status";

    public const string PanelScoreboard = "panel.scoreboard";
    public const string PanelModules = "panel.modules";
    public const string PanelSettings = "panel.settings";
    public const string PanelSupply17 = "panel.supply17";
    public const string PanelSupply42 = "panel.supply42";
    public const string PanelMap = "panel.map";
    public const string PanelHelp = "panel.help";
    public const string PanelExchange = "panel.exchange";
    public const string PanelRune = "panel.rune";
    public const string PanelSettlement = "panel.settlement";

    public static readonly (string Id, string Label)[] HudZones =
    {
        (TopBar, "顶部比赛条"),
        (UpperLeftSlot, "左上定制插槽"),
        (UpperRightSlot, "右上定制插槽"),
        (RedSquad, "红方小队"),
        (BlueSquad, "蓝方小队"),
        (Messages, "系统事件与消息"),
        (LocalStatus, "本地状态与技能"),
        (Minimap, "战术小地图"),
        (ModuleStatus, "模块状态指示"),
        (MuzzleInfo, "弹速指示"),
        (ConnectionStatus, "右上连接状态"),
        (InputStatus, "键鼠输入状态"),
    };

    public static readonly (string LayoutId, string PanelId, string Hotkey, string ShortLabel, string Label)[] PanelZones =
    {
        (PanelScoreboard, "scoreboard", "Tab", "总览", "面板 · 状态总览 (Tab)"),
        (PanelModules, "modules", "Quoteleft", "模块", "面板 · 模块伤害 (~)"),
        (PanelSettings, "settings", "P", "设置", "面板 · 系统设置 (P)"),
        (PanelSupply17, "supply17", "O", "17mm", "面板 · 17mm 补给 (O)"),
        (PanelSupply42, "supply42", "I", "42mm", "面板 · 42mm 补给 (I)"),
        (PanelMap, "map", "M", "地图", "面板 · 战术地图 (M)"),
        (PanelHelp, "help", "F12", "帮助", "面板 · 快捷键帮助 (F12)"),
        (PanelExchange, "exchange", "H", "兑换", "面板 · 远程兑换 (H)"),
        (PanelRune, "rune", "U", "机关", "面板 · 能量机关 (U)"),
        (PanelSettlement, "settlement", "F8", "结算", "面板 · 比赛结算 (F8)"),
    };

    public static readonly (string Id, string Label)[] All = BuildAll();

    public static string PanelIdToLayoutId(string panelId) => $"panel.{panelId}";

    public static bool IsPanelZone(string layoutId) =>
        !string.IsNullOrEmpty(layoutId) && layoutId.StartsWith("panel.", StringComparison.Ordinal);

    public static bool TryLayoutIdToPanelId(string layoutId, out string panelId)
    {
        if (IsPanelZone(layoutId) && layoutId.Length > "panel.".Length)
        {
            panelId = layoutId["panel.".Length..];
            return true;
        }
        panelId = string.Empty;
        return false;
    }

    private static (string Id, string Label)[] BuildAll()
    {
        var all = new (string Id, string Label)[HudZones.Length + PanelZones.Length];
        for (var i = 0; i < HudZones.Length; i++)
        {
            all[i] = HudZones[i];
        }
        for (var i = 0; i < PanelZones.Length; i++)
        {
            all[HudZones.Length + i] = (PanelZones[i].LayoutId, PanelZones[i].Label);
        }
        return all;
    }
}

/// <summary>
/// Per-zone layout customization state (delta offset, uniform scale, opacity, visibility).
/// </summary>
public sealed class HudElementLayout
{
    public const float MinOffset = -3200f;
    public const float MaxOffset = 3200f;
    public const float MinScale = 0.30f;
    public const float MaxScale = 2.50f;
    public const float MinOpacity = 0.05f;
    public const float MaxOpacity = 1.00f;

    public float OffsetX { get; set; }
    public float OffsetY { get; set; }
    public float Scale { get; set; } = 1.0f;
    public float Opacity { get; set; } = 1.0f;
    public bool Visible { get; set; } = true;

    public void Reset()
    {
        OffsetX = 0f;
        OffsetY = 0f;
        Scale = 1.0f;
        Opacity = 1.0f;
        Visible = true;
    }

    public void Clamp()
    {
        OffsetX = float.IsFinite(OffsetX) ? Math.Clamp(OffsetX, MinOffset, MaxOffset) : 0f;
        OffsetY = float.IsFinite(OffsetY) ? Math.Clamp(OffsetY, MinOffset, MaxOffset) : 0f;
        Scale = float.IsFinite(Scale) ? Math.Clamp(Scale, MinScale, MaxScale) : 1.0f;
        Opacity = float.IsFinite(Opacity) ? Math.Clamp(Opacity, MinOpacity, MaxOpacity) : 1.0f;
    }
}
