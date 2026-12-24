using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.State;

namespace RmClient.App.Ui.Components;

/// <summary>
/// Official-style horizontal badge strip for active robot buffs (attack, defense, cooldown, power, heal, etc.),
/// showing an accent-coded badge with icon glyph, buff name, magnitude, and remaining seconds or permanent tag.
/// </summary>
public partial class BuffBarWidget : Control
{
    private HBoxContainer _row = null!;
    private readonly List<RobotBuffEntry> _cached = new();
    private bool _built;

    public int ActiveCount => _cached.Count;
    public string SummaryText { get; private set; } = string.Empty;

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        BuildUi();
    }

    private void BuildUi()
    {
        if (_built)
        {
            return;
        }
        _built = true;

        _row = new HBoxContainer
        {
            Name = "BuffRow",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _row.SetAnchorsPreset(LayoutPreset.FullRect);
        _row.AddThemeConstantOverride("separation", 8);
        AddChild(_row);
    }

    public void SetBuffs(IReadOnlyList<RobotBuffEntry>? buffs)
    {
        BuildUi();

        if (buffs is null || buffs.Count == 0)
        {
            if (_cached.Count > 0 || Visible)
            {
                _cached.Clear();
                ClearBadges();
                SummaryText = string.Empty;
                Visible = false;
            }
            return;
        }

        if (BuffsEqual(_cached, buffs))
        {
            return;
        }

        _cached.Clear();
        var summaryParts = new List<string>(buffs.Count);
        ClearBadges();

        foreach (var entry in buffs)
        {
            _cached.Add(entry);
            _row.AddChild(CreateBadge(entry));
            summaryParts.Add(FormatSummaryItem(entry));
        }

        SummaryText = string.Join(" · ", summaryParts);
        Visible = true;
    }

    private void ClearBadges()
    {
        foreach (var child in _row.GetChildren())
        {
            child.QueueFree();
        }
    }

    private static bool BuffsEqual(List<RobotBuffEntry> a, IReadOnlyList<RobotBuffEntry> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i])
            {
                return false;
            }
        }
        return true;
    }

    private static readonly Color DebuffOrangeRed = new("e86a38");

    private static PanelContainer CreateBadge(RobotBuffEntry entry)
    {
        var isDebuff = IsDebuff(entry);
        var isPermanent = IsPermanent(entry);
        var accent = ResolveAccentColor(entry);
        var borderAccent = isDebuff ? DebuffOrangeRed : (isPermanent ? UiKit.Green : accent);

        var style = new StyleBoxFlat
        {
            BgColor = new Color(borderAccent.Darkened(0.76f), 0.90f),
            BorderColor = new Color(borderAccent, 0.88f),
            BorderWidthLeft = 3,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 3,
            CornerRadiusTopRight = 3,
            CornerRadiusBottomRight = 3,
            CornerRadiusBottomLeft = 3,
            ContentMarginLeft = 8,
            ContentMarginRight = 8,
            ContentMarginTop = 3,
            ContentMarginBottom = 3,
            AntiAliasing = false,
        };

        var badge = new PanelContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        badge.AddThemeStyleboxOverride("panel", style);

        var content = new HBoxContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
        };
        content.AddThemeConstantOverride("separation", 5);
        badge.AddChild(content);

        var icon = CreateInlineLabel(ResolveGlyph(entry), 13, accent);
        var isVulnerable = entry.BuffType == 2 && entry.BuffLevel < 0;
        var levelText = FormatLevel(entry.BuffType, entry.BuffLevel);
        var durationText = isPermanent ? "永久" : $"{Math.Max(entry.LeftTimeSeconds, 0)}s";
        var durationColor = isPermanent
            ? UiKit.Green
            : (entry.LeftTimeSeconds <= 5 ? UiKit.Red : UiKit.Muted);
        var duration = CreateInlineLabel(durationText, 12, durationColor);

        content.AddChild(icon);
        if (isVulnerable)
        {
            content.AddChild(CreateInlineLabel($"{Math.Abs(entry.BuffLevel)}% 易伤", 13, DebuffOrangeRed.Lightened(0.22f)));
        }
        else
        {
            var name = CreateInlineLabel(ResolveDisplayName(entry), 13, isDebuff ? DebuffOrangeRed.Lightened(0.22f) : UiKit.Text);
            content.AddChild(name);
            if (levelText.Length > 0)
            {
                content.AddChild(CreateInlineLabel(levelText, 13, accent.Lightened(0.18f)));
            }
        }
        content.AddChild(duration);

        return badge;
    }

    private static Label CreateInlineLabel(string text, int fontSize, Color color)
    {
        var label = new Label
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        label.AddThemeFontOverride("font", UiKit.Font());
        label.AddThemeFontSizeOverride("font_size", fontSize);
        label.AddThemeColorOverride("font_color", color);
        return label;
    }

    public static bool IsPermanent(RobotBuffEntry entry) =>
        entry.MaxTimeSeconds <= 0 && entry.LeftTimeSeconds <= 0;

    public static bool IsDebuff(RobotBuffEntry entry) =>
        entry.BuffLevel < 0;

    public static string ResolveDisplayName(RobotBuffEntry entry) => (entry.BuffType, entry.BuffLevel) switch
    {
        (2, < 0) => "易伤",
        (6, _) => "可兑弹",
        (7, _) => "跨地形",
        _ => DomainLabels.ToBuffDisplayName(entry.BuffType),
    };

    public static string FormatLevel(int buffType, int buffLevel) => buffType switch
    {
        1 or 5 => $"{buffLevel:+0;-0;0}%",
        2 => buffLevel < 0 ? $"{Math.Abs(buffLevel)}%" : $"{buffLevel:+0;-0;0}%",
        3 or 4 => Math.Abs(buffLevel) <= 10 ? $"{buffLevel}x" : $"{buffLevel:+0;-0;0}%",
        6 => buffLevel > 1 ? $"{buffLevel}发" : "可用",
        7 => buffLevel > 1 ? "生效" : "预备",
        _ => $"{buffLevel:+0;-0;0}",
    };

    public static string FormatSummaryItem(RobotBuffEntry entry)
    {
        var duration = IsPermanent(entry) ? "永久" : $"{Math.Max(entry.LeftTimeSeconds, 0)}s";
        if (entry.BuffType == 2 && entry.BuffLevel < 0)
        {
            return $"{Math.Abs(entry.BuffLevel)}% 易伤 ({duration})";
        }
        var name = ResolveDisplayName(entry);
        var level = FormatLevel(entry.BuffType, entry.BuffLevel);
        var sep = entry.BuffType is 6 or 7 ? " " : string.Empty;
        return $"{name}{sep}{level} ({duration})";
    }

    private static string ResolveGlyph(RobotBuffEntry entry) => (entry.BuffType, entry.BuffLevel) switch
    {
        (1, _) => "▲",
        (2, < 0) => "▼",
        (2, _) => "◆",
        (3, _) => "◈",
        (4, _) => "⚡",
        (5, _) => "✚",
        (6, _) => "◎",
        (7, _) => "△",
        _ => "★",
    };

    private static Color ResolveAccentColor(RobotBuffEntry entry) => (entry.BuffType, entry.BuffLevel) switch
    {
        (1, _) => UiKit.Red,
        (2, < 0) => DebuffOrangeRed,
        (2, _) => UiKit.Blue,
        (3, _) => UiKit.Cyan,
        (4, _) => UiKit.Gold,
        (5, _) => UiKit.Green,
        (6, _) => UiKit.Accent,
        (7, _) => UiKit.Cyan,
        _ => UiKit.Gold,
    };
}
