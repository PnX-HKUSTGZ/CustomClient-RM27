using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;

namespace RmClient.App.Ui.Components;

/// <summary>
/// Collapsible diagnostic/debug log drawer reserved in the lower-left HUD area.
/// Collapsed by default to keep the combat HUD clean; exposes AppendLog and SetLogs
/// for wiring DiagnosticLogs during integration.
/// </summary>
public partial class DebugLogDrawer : Control
{
    public const int MaxEntries = 200;

    private const float CollapsedWidth = 136f;
    private const float CollapsedHeight = 26f;
    private const float ExpandedWidth = 404f;
    private const float ExpandedHeight = 212f;

    private readonly List<string> _logs = new();
    private Panel _drawerPanel = null!;
    private Label _headerLabel = null!;
    private Button _clearButton = null!;
    private RichTextLabel _logView = null!;
    private Button _toggleButton = null!;
    private bool _built;

    public bool IsExpanded { get; private set; }
    public int LogCount => _logs.Count;

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Pass;
        BuildUi();
        ApplyExpandedState();
    }

    public void AppendLog(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }
        BuildUi();
        _logs.Add(text.Trim());
        while (_logs.Count > MaxEntries)
        {
            _logs.RemoveAt(0);
        }
        RefreshView();
    }

    public void SetLogs(IReadOnlyList<string>? logs)
    {
        BuildUi();
        _logs.Clear();
        if (logs is not null)
        {
            var start = Math.Max(0, logs.Count - MaxEntries);
            for (var i = start; i < logs.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(logs[i]))
                {
                    _logs.Add(logs[i].Trim());
                }
            }
        }
        RefreshView();
    }

    public void ClearLogs()
    {
        BuildUi();
        _logs.Clear();
        RefreshView();
    }

    public void SetExpanded(bool expanded)
    {
        BuildUi();
        if (IsExpanded == expanded)
        {
            return;
        }
        IsExpanded = expanded;
        ApplyExpandedState();
    }

    public void ToggleExpanded() => SetExpanded(!IsExpanded);

    private void BuildUi()
    {
        if (_built)
        {
            return;
        }
        _built = true;

        _drawerPanel = new Panel
        {
            Name = "DrawerPanel",
            Visible = false,
            MouseFilter = MouseFilterEnum.Stop,
            AnchorLeft = 0f,
            AnchorRight = 0f,
            AnchorTop = 1f,
            AnchorBottom = 1f,
            OffsetLeft = 0f,
            OffsetTop = -(CollapsedHeight + 6f + ExpandedHeight),
            OffsetRight = ExpandedWidth,
            OffsetBottom = -(CollapsedHeight + 6f),
        };
        var panelStyle = UiKit.CreateStyle(
            new Color(0.031f, 0.047f, 0.071f, 0.92f),
            new Color(UiKit.Cyan, 0.45f),
            radius: 3);
        panelStyle.BorderWidthLeft = 2;
        _drawerPanel.AddThemeStyleboxOverride("panel", panelStyle);
        AddChild(_drawerPanel);

        _headerLabel = UiKit.CreateLabel(
            _drawerPanel,
            "调试日志 · DEBUG (0)",
            new Rect2(10f, 6f, ExpandedWidth - 84f, 22f),
            12,
            UiKit.Cyan);

        _clearButton = new Button
        {
            Name = "ClearButton",
            Text = "清空",
            FocusMode = FocusModeEnum.None,
            Position = new Vector2(ExpandedWidth - 68f, 4f),
            Size = new Vector2(58f, 24f),
        };
        StyleCompactButton(_clearButton, UiKit.Muted);
        _clearButton.Pressed += ClearLogs;
        _drawerPanel.AddChild(_clearButton);

        _logView = new RichTextLabel
        {
            Name = "LogView",
            BbcodeEnabled = false,
            ScrollFollowing = true,
            SelectionEnabled = true,
            FitContent = false,
            Position = new Vector2(10f, 32f),
            Size = new Vector2(ExpandedWidth - 20f, ExpandedHeight - 40f),
        };
        _logView.AddThemeFontOverride("normal_font", UiKit.Font());
        _logView.AddThemeFontSizeOverride("normal_font_size", 12);
        _logView.AddThemeColorOverride("default_color", UiKit.Muted);
        _drawerPanel.AddChild(_logView);

        _toggleButton = new Button
        {
            Name = "ToggleButton",
            Text = "▸ 调试日志",
            FocusMode = FocusModeEnum.None,
            AnchorLeft = 0f,
            AnchorRight = 0f,
            AnchorTop = 1f,
            AnchorBottom = 1f,
            OffsetLeft = 0f,
            OffsetTop = -CollapsedHeight,
            OffsetRight = CollapsedWidth,
            OffsetBottom = 0f,
        };
        StyleCompactButton(_toggleButton, UiKit.Cyan);
        _toggleButton.Pressed += ToggleExpanded;
        AddChild(_toggleButton);

        RefreshView();
    }

    private void ApplyExpandedState()
    {
        if (!_built)
        {
            return;
        }
        _drawerPanel.Visible = IsExpanded;
        RefreshToggleLabel();
    }

    private void RefreshView()
    {
        if (!_built)
        {
            return;
        }
        _headerLabel.Text = $"调试日志 · DEBUG ({_logs.Count})";
        _logView.Text = _logs.Count == 0
            ? "暂无诊断日志"
            : string.Join("\n", _logs);
        RefreshToggleLabel();
    }

    private void RefreshToggleLabel()
    {
        var arrow = IsExpanded ? "▾" : "▸";
        var countSuffix = _logs.Count > 0 ? $" ({_logs.Count})" : string.Empty;
        _toggleButton.Text = $"{arrow} 调试日志{countSuffix}";
    }

    private static void StyleCompactButton(Button button, Color accent)
    {
        button.AddThemeFontOverride("font", UiKit.Font());
        button.AddThemeFontSizeOverride("font_size", 12);
        button.AddThemeColorOverride("font_color", UiKit.Text);
        button.AddThemeColorOverride("font_hover_color", Colors.White);

        var normal = new StyleBoxFlat
        {
            BgColor = new Color(0.031f, 0.047f, 0.071f, 0.82f),
            BorderColor = new Color(accent, 0.45f),
            BorderWidthLeft = 2,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 3,
            CornerRadiusTopRight = 3,
            CornerRadiusBottomRight = 3,
            CornerRadiusBottomLeft = 3,
            ContentMarginLeft = 8,
            ContentMarginRight = 8,
            ContentMarginTop = 2,
            ContentMarginBottom = 2,
            AntiAliasing = false,
        };
        var hover = (StyleBoxFlat)normal.Duplicate();
        hover.BgColor = new Color(0.08f, 0.11f, 0.16f, 0.92f);
        hover.BorderColor = accent;

        button.AddThemeStyleboxOverride("normal", normal);
        button.AddThemeStyleboxOverride("hover", hover);
        button.AddThemeStyleboxOverride("pressed", hover);
        button.AddThemeStyleboxOverride("focus", UiKit.CreateFocusStyle());
    }
}
