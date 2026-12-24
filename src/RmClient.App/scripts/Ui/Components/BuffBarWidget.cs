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

    private static PanelContainer CreateBadge(RobotBuffEntry entry)
    {
        var accent = ResolveAccentColor(entry.BuffType);
        var isPermanent = IsPermanent(entry);

        var style = new StyleBoxFlat
        {
            BgColor = new Color(accent.Darkened(0.76f), 0.90f),
            BorderColor = new Color(accent, 0.85f),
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

        var icon = CreateInlineLabel(ResolveGlyph(entry.BuffType), 13, accent);
        var name = CreateInlineLabel(DomainLabels.ToBuffDisplayName(entry.BuffType), 13, UiKit.Text);
        var value = CreateInlineLabel(FormatLevel(entry.BuffType, entry.BuffLevel), 13, accent.Lightened(0.18f));
        var durationText = isPermanent ? "永久" : $"{entry.LeftTimeSeconds}s";
        var durationColor = isPermanent
            ? UiKit.Gold
            : (entry.LeftTimeSeconds <= 5 ? UiKit.Red : UiKit.Muted);
        var duration = CreateInlineLabel(durationText, 12, durationColor);

        content.AddChild(icon);
        content.AddChild(name);
        content.AddChild(value);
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
        entry.MaxTimeSeconds == 0 && entry.LeftTimeSeconds == 0 && entry.BuffLevel != 0;

    public static string FormatLevel(int buffType, int buffLevel) => buffType switch
    {
        1 or 2 or 3 or 4 or 5 => $"{buffLevel:+0;-0;0}%",
        _ => $"{buffLevel:+0;-0;0}",
    };

    public static string FormatSummaryItem(RobotBuffEntry entry)
    {
        var name = DomainLabels.ToBuffDisplayName(entry.BuffType);
        var level = FormatLevel(entry.BuffType, entry.BuffLevel);
        var duration = IsPermanent(entry) ? "永久" : $"{entry.LeftTimeSeconds}s";
        return $"{name}{level} ({duration})";
    }

    private static string ResolveGlyph(int buffType) => buffType switch
    {
        1 => "▲",
        2 => "◆",
        3 => "◈",
        4 => "⚡",
        5 => "✚",
        6 => "◎",
        7 => "△",
        _ => "★",
    };

    private static Color ResolveAccentColor(int buffType) => buffType switch
    {
        1 => UiKit.Red,
        2 => UiKit.Blue,
        3 => UiKit.Cyan,
        4 => UiKit.Gold,
        5 => UiKit.Green,
        6 => UiKit.Accent,
        7 => UiKit.Cyan,
        _ => UiKit.Gold,
    };
}
