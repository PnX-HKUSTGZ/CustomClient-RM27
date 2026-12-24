using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.State;

namespace RmClient.App.Ui.Components;

/// <summary>
/// Squad status row displaying hex number badge, role name, continuous health bar, and numeric health.
/// Blue rows mirror horizontally so both columns face inward.
/// </summary>
[Tool]
public partial class RobotCard : Button
{
    private const float Slant = 14f;
    private const float PixelIconWidth = 32f;
    private const float PixelIconHeight = 20f;

    private string _side = "red";
    private float _hoverAmount;
    private RobotState? _robot;
    private bool _selected;
    private bool _isLiveMode;
    private bool _isEnemy;
    private int _penaltyType;
    private string _drawSignature = string.Empty;
    private readonly Vector2[] _plateScratch = new Vector2[4];

    [Export]
    public int RobotId { get; set; } = 3;

    [Export]
    public string RobotTitle { get; set; } = "步兵";

    [Export]
    public string Side
    {
        get => _side;
        set
        {
            _side = value;
            QueueRedraw();
        }
    }

    [Export(PropertyHint.Range, "0.0,1.0")]
    public float HoverAmount
    {
        get => _hoverAmount;
        set
        {
            var next = Math.Clamp(value, 0f, 1f);
            if (MathF.Abs(_hoverAmount - next) < 0.0001f)
            {
                return;
            }
            _hoverAmount = next;
            QueueRedraw();
        }
    }

    public static Texture2D? GetScoreboardPortrait(int robotId, TeamSide side) =>
        RobotIconCatalog.GetScoreboardIcon(robotId, side);

    public override void _Ready()
    {
        Flat = true;
        FocusMode = FocusModeEnum.None;
        TextureFilter = TextureFilterEnum.Nearest;
        MouseDefaultCursorShape = CursorShape.PointingHand;
        TooltipText = "切换查看此机器人";
        MouseEntered += OnCardMouseEntered;
        MouseExited += OnCardMouseExited;
        Pressed += OnCardPressed;
        Resized += QueueRedraw;
    }

    public override void _ExitTree()
    {
        MouseEntered -= OnCardMouseEntered;
        MouseExited -= OnCardMouseExited;
        Pressed -= OnCardPressed;
        Resized -= QueueRedraw;
    }

    private void OnCardMouseEntered()
    {
        if (!_isLiveMode)
        {
            UiMotion.Animate(this, new NodePath(nameof(HoverAmount)), Variant.From(1f), UiMotion.FeedbackTime, "hover");
        }
    }

    private void OnCardMouseExited()
    {
        if (!_isLiveMode || _hoverAmount > 0f)
        {
            UiMotion.Animate(this, new NodePath(nameof(HoverAmount)), Variant.From(0f), UiMotion.FeedbackTime, "hover");
        }
    }

    private void OnCardPressed()
    {
        if (!_isLiveMode)
        {
            UiMotion.Pulse(this);
        }
    }

    public static (string Text, Color Color) FormatPenaltyBadge(bool isPenalized, int penaltyType)
    {
        var effectiveType = penaltyType > 0 ? penaltyType : (isPenalized ? 1 : 0);
        return effectiveType switch
        {
            1 => ("[黄牌]", UiKit.Gold),
            2 => ("[双黄牌]", UiKit.Gold),
            3 => ("[红牌]", UiKit.Red),
            4 => ("[判负]", UiKit.Red),
            > 0 => ("[判罚]", UiKit.Gold),
            _ => (string.Empty, UiKit.Muted),
        };
    }

    public void UpdateRobot(RobotState value, bool active, bool isLiveMode = false, int penaltyType = 0, bool isEnemy = false)
    {
        _isLiveMode = isLiveMode;
        _isEnemy = isEnemy;
        if (_isLiveMode && _hoverAmount > 0f)
        {
            UiMotion.Cancel(this, "hover");
            HoverAmount = 0f;
        }
        var nextTooltip = isLiveMode
            ? $"{(_side == "red" ? "红方" : "蓝方")} {value.Id}号 · {value.Title}"
            : "切换查看此机器人";
        if (TooltipText != nextTooltip)
        {
            TooltipText = nextTooltip;
        }
        var nextCursor = isLiveMode ? CursorShape.Arrow : CursorShape.PointingHand;
        if (MouseDefaultCursorShape != nextCursor)
        {
            MouseDefaultCursorShape = nextCursor;
        }
        var signature = $"{value.Id}|{value.Title}|{_side}|{value.HasHealthSample}|{value.Health}|{value.MaxHealth}|{value.Ammo}|{value.Level}|{value.Online}|{value.FieldState}|{value.IsInvincible}|{value.IsPenalized}|{penaltyType}|{active}|{isLiveMode}|{isEnemy}";
        _robot = value;
        _penaltyType = penaltyType;
        RobotId = value.Id;
        RobotTitle = value.Title;
        _selected = active;
        if (signature != _drawSignature)
        {
            _drawSignature = signature;
            QueueRedraw();
        }
    }

    private float MirrorX(float value) => _side == "blue" ? Size.X - value : value;

    public override void _Draw()
    {
        var w = Size.X;
        var h = Size.Y;
        if (w <= Slant || h <= 0f)
        {
            return;
        }
        var teamColor = _side == "red" ? UiKit.Red : UiKit.Blue;
        _plateScratch[0] = new Vector2(MirrorX(0f), 0f);
        _plateScratch[1] = new Vector2(MirrorX(w - Slant), 0f);
        _plateScratch[2] = new Vector2(MirrorX(w), h);
        _plateScratch[3] = new Vector2(MirrorX(0f), h);

        var fill = new Color(0.031f, 0.047f, 0.071f, 0.78f);
        if (_selected)
        {
            fill = new Color(0.07f, 0.075f, 0.08f, 0.88f);
        }
        else if (!_isLiveMode && _hoverAmount > 0f)
        {
            fill = fill.Lerp(new Color(0.09f, 0.11f, 0.14f, 0.86f), _hoverAmount);
        }
        DrawColoredPolygon(_plateScratch, fill);

        if (_selected)
        {
            DrawRect(new Rect2(MirrorX(0f) - (_side == "blue" ? 3f : 0f), 0f, 3f, h), UiKit.Accent);
        }

        var online = _robot is null || _robot.Online;
        var isNotDeployed = _isLiveMode && _robot is { FieldState: 0, Online: false };
        var isDead = online && _robot is { IsDead: true };
        var isAerial = RobotId == 6;
        var isDimmed = !online || isDead;
        var health = _robot?.Health ?? 0;
        var maxHealth = _robot is null ? 1 : Math.Max(_robot.MaxHealth, 1);
        var ratio = Math.Clamp((float)health / maxHealth, 0f, 1f);
        var badgeRadius = MathF.Min(h * 0.36f, 19f);

        UiKit.DrawHexBadge(
            this,
            new Vector2(MirrorX(12f + badgeRadius), h * 0.5f),
            badgeRadius,
            isDimmed ? UiKit.Dim : teamColor,
            RobotId.ToString(),
            Math.Max(8, (int)(badgeRadius * 0.95f)));

        var iconLeft = 18f + badgeRadius * 2f;
        var iconX = _side == "red" ? iconLeft : w - iconLeft - PixelIconWidth;
        var iconY = (h - PixelIconHeight) * 0.5f;
        var pixelBox = new Rect2(iconX - 2f, iconY - 2f, PixelIconWidth + 4f, PixelIconHeight + 4f);
        DrawRect(pixelBox, new Color(0.08f, 0.11f, 0.16f, 0.55f));
        DrawRect(pixelBox, UiKit.Line, false, 1f);
        var pixelIcon = RobotIconCatalog.GetSquadPixelIcon(RobotId, _side);
        if (pixelIcon is not null)
        {
            var iconTint = isDimmed ? new Color(0.65f, 0.68f, 0.72f, 0.45f) : Colors.White;
            DrawTextureRect(pixelIcon, new Rect2(iconX, iconY, PixelIconWidth, PixelIconHeight), false, iconTint);
        }

        var font = UiKit.Font();
        var textLeft = iconLeft + PixelIconWidth + 10f;
        var barWidth = MathF.Max(0f, w - textLeft - 72f);
        var levelTag = _robot is { Level: > 0 } && (_robot.HasExperience || _robot.Id == 1)
            ? $" Lv.{_robot.Level}"
            : string.Empty;
        var baseName = $"{RobotTitle} {RobotId}{levelTag}";
        var baseNameSize = font.GetStringSize(baseName, HorizontalAlignment.Left, -1, 16);
        var (penaltyText, penaltyColor) = FormatPenaltyBadge(_robot?.IsPenalized == true, _penaltyType);
        var deadTag = isDead ? "[阵亡]" : string.Empty;
        var tagParts = new List<(string Text, Color Color)>(2);
        if (deadTag.Length > 0)
        {
            tagParts.Add((deadTag, UiKit.Red));
        }
        if (penaltyText.Length > 0)
        {
            tagParts.Add((penaltyText, penaltyColor));
        }

        var totalTagsWidth = 0f;
        for (var i = 0; i < tagParts.Count; i++)
        {
            totalTagsWidth += 5f + font.GetStringSize(tagParts[i].Text, HorizontalAlignment.Left, -1, 13).X;
        }

        var nameColor = isDimmed ? UiKit.Dim : UiKit.Text;
        var nameStartX = _side == "red"
            ? textLeft
            : w - textLeft - baseNameSize.X - totalTagsWidth;
        DrawString(font, new Vector2(nameStartX, h * 0.42f), baseName, HorizontalAlignment.Left, -1, 16, nameColor);
        var tagCursorX = nameStartX + baseNameSize.X;
        for (var i = 0; i < tagParts.Count; i++)
        {
            tagCursorX += 5f;
            DrawString(font, new Vector2(tagCursorX, h * 0.42f), tagParts[i].Text, HorizontalAlignment.Left, -1, 13, tagParts[i].Color);
            tagCursorX += font.GetStringSize(tagParts[i].Text, HorizontalAlignment.Left, -1, 13).X;
        }

        if (!_isEnemy)
        {
            var ammoText = $"≡ {_robot?.Ammo ?? 0}";
            var ammoSize = font.GetStringSize(ammoText, HorizontalAlignment.Left, -1, 12);
            if (baseNameSize.X + totalTagsWidth + ammoSize.X + 4f <= barWidth)
            {
                var ammoX = _side == "red" ? textLeft + barWidth - ammoSize.X : w - textLeft - barWidth;
                DrawString(font, new Vector2(ammoX, h * 0.42f), ammoText, HorizontalAlignment.Left, -1, 12, UiKit.Muted);
            }
        }

        var barY = h * 0.58f;
        var barX = _side == "red" ? textLeft : w - textLeft - barWidth;
        string valueText;
        Color valueColor;
        var valueFontSize = 20;

        if (isAerial)
        {
            var (statusLabel, shortStatus, statusColor) = isNotDeployed
                ? ("● 未上场", "未上场", UiKit.Dim)
                : !online
                    ? ("● 离线", "离线", UiKit.Dim)
                    : isDead
                        ? ("✕ 不可用", "停用", UiKit.Red)
                        : _robot is { Ammo: > 0 }
                            ? ("▲ 空中支援", "支援", UiKit.Cyan)
                            : ("● 在线待命", "在线", UiKit.Green);

            var pillRect = new Rect2(barX, barY - 4f, barWidth, 16f);
            DrawRect(pillRect, new Color(statusColor.Darkened(0.75f), 0.72f));
            DrawRect(pillRect, new Color(statusColor, 0.55f), false, 1f);
            var statusSize = font.GetStringSize(statusLabel, HorizontalAlignment.Left, -1, 12);
            var statusX = _side == "red" ? barX + 6f : barX + barWidth - statusSize.X - 6f;
            DrawString(font, new Vector2(statusX, barY + 8f), statusLabel, HorizontalAlignment.Left, -1, 12, statusColor);

            valueText = shortStatus;
            valueColor = statusColor;
            valueFontSize = 15;
        }
        else
        {
            var barColor = UiKit.Text.Darkened(0.08f);
            if (ratio <= 0.3f)
            {
                barColor = UiKit.Red;
            }
            else if (ratio <= 0.6f)
            {
                barColor = UiKit.Gold;
            }

            DrawRect(new Rect2(barX, barY, barWidth, 7f), UiKit.Track);
            var filledWidth = barWidth * ratio;
            if (filledWidth > 0f && !isDead)
            {
                var filledX = _side == "red" ? barX : barX + barWidth - filledWidth;
                DrawRect(new Rect2(filledX, barY, filledWidth, 7f), new Color(barColor, 0.92f));
                DrawRect(new Rect2(filledX, barY, filledWidth, 1f), new Color(1f, 1f, 1f, 0.18f));
            }
            if (_robot is not null && _robot.IsInvincible && !isDead)
            {
                DrawRect(new Rect2(barX - 1f, barY - 1f, barWidth + 2f, 9f), UiKit.Gold, false, 1.5f);
            }

            if (isNotDeployed)
            {
                valueText = "未上场";
                valueColor = UiKit.Dim;
                valueFontSize = 15;
            }
            else if (!online)
            {
                valueText = "离线";
                valueColor = UiKit.Dim;
                valueFontSize = 16;
            }
            else if (isDead)
            {
                valueText = "阵亡";
                valueColor = UiKit.Red;
                valueFontSize = 16;
            }
            else if (_robot is { HasHealthSample: false })
            {
                valueText = "—";
                valueColor = UiKit.Muted;
            }
            else
            {
                valueText = health.ToString();
                valueColor = ratio <= 0.3f ? UiKit.Red.Lightened(0.15f) : UiKit.Text;
            }
        }

        var valueSize = font.GetStringSize(valueText, HorizontalAlignment.Left, -1, valueFontSize);
        var valueX = _side == "red" ? w - Slant - 8f - valueSize.X : Slant + 8f;
        DrawString(font, new Vector2(valueX, h * 0.5f + valueFontSize * 0.35f), valueText, HorizontalAlignment.Left, -1, valueFontSize, valueColor);

        if (isDimmed)
        {
            DrawColoredPolygon(_plateScratch, new Color(0f, 0f, 0f, isDead ? 0.38f : 0.35f));
        }
    }
}
