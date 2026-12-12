using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;

namespace RmClient.App.Ui.Panels.Settings;

/// <summary>
/// Container-based UI factory for settings pages, keeping layout responsive and free of hardcoded pixel coordinates.
/// </summary>
public static class SettingsUiBuilder
{
    public static (PanelContainer Card, VBoxContainer Content) CreateCard(
        Control parent,
        string title,
        string? subtitle = null)
    {
        var card = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Pass,
        };
        var panelStyle = UiKit.CreateStyle(
            new Color(0.082f, 0.118f, 0.168f, 0.94f),
            new Color(0.55f, 0.68f, 0.80f, 0.24f),
            radius: 4);
        panelStyle.ContentMarginLeft = 22;
        panelStyle.ContentMarginRight = 22;
        panelStyle.ContentMarginTop = 16;
        panelStyle.ContentMarginBottom = 16;
        card.AddThemeStyleboxOverride("panel", panelStyle);
        parent.AddChild(card);

        var vbox = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
        };
        vbox.AddThemeConstantOverride("separation", 12);
        card.AddChild(vbox);

        var headerRow = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        headerRow.AddThemeConstantOverride("separation", 10);
        vbox.AddChild(headerRow);

        var accentBar = new ColorRect
        {
            Color = new Color(0.30f, 0.80f, 0.95f),
            CustomMinimumSize = new Vector2(4f, 22f),
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        headerRow.AddChild(accentBar);

        var header = new Label
        {
            Text = title,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        header.AddThemeFontOverride("font", UiKit.Font());
        header.AddThemeFontSizeOverride("font_size", 20);
        header.AddThemeColorOverride("font_color", new Color(0.95f, 0.97f, 0.99f));
        headerRow.AddChild(header);

        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var sub = CreateHintLabel(vbox, subtitle, new Color(0.64f, 0.72f, 0.80f));
            sub.AddThemeFontSizeOverride("font_size", 13);
        }

        var divider = new ColorRect
        {
            Color = new Color(0.55f, 0.68f, 0.80f, 0.20f),
            CustomMinimumSize = new Vector2(0f, 1f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        vbox.AddChild(divider);

        return (card, vbox);
    }

    public static Label CreateSectionLabel(Control parent, string text, Color? color = null)
    {
        var label = new Label
        {
            Text = text,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        label.AddThemeFontOverride("font", UiKit.Font());
        label.AddThemeFontSizeOverride("font_size", 15);
        label.AddThemeColorOverride("font_color", color ?? UiKit.Cyan);
        parent.AddChild(label);
        return label;
    }

    public static Label CreateHintLabel(Control parent, string text, Color? color = null)
    {
        var label = new Label
        {
            Text = text,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 20f),
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
        };
        label.AddThemeFontOverride("font", UiKit.Font());
        label.AddThemeFontSizeOverride("font_size", 13);
        label.AddThemeColorOverride("font_color", color ?? UiKit.Muted);
        parent.AddChild(label);
        return label;
    }

    public static HBoxContainer CreateLabeledRow(
        Control parent,
        string labelText,
        Control field,
        float labelWidth = 132f)
    {
        var row = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        row.AddThemeConstantOverride("separation", 12);
        parent.AddChild(row);

        var label = new Label
        {
            Text = labelText,
            CustomMinimumSize = new Vector2(labelWidth, 32f),
            VerticalAlignment = VerticalAlignment.Center,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
        };
        label.AddThemeFontOverride("font", UiKit.Font());
        label.AddThemeFontSizeOverride("font_size", 15);
        label.AddThemeColorOverride("font_color", UiKit.Text);
        row.AddChild(label);

        if (field.GetParent() is Node existingParent)
        {
            existingParent.RemoveChild(field);
        }
        field.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        row.AddChild(field);
        return row;
    }

    public static (HSlider Slider, Label ValueLabel) CreateSliderRow(
        Control parent,
        string title,
        float min,
        float max,
        float step,
        string suffix,
        Action<float> onChanged,
        Action onDragEnded)
    {
        var box = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        box.AddThemeConstantOverride("separation", 4);
        parent.AddChild(box);

        var top = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        box.AddChild(top);

        var titleLabel = new Label
        {
            Text = title,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        titleLabel.AddThemeFontOverride("font", UiKit.Font());
        titleLabel.AddThemeFontSizeOverride("font_size", 16);
        titleLabel.AddThemeColorOverride("font_color", UiKit.Text);
        top.AddChild(titleLabel);

        var valueLabel = new Label
        {
            Text = $"0{suffix}",
            HorizontalAlignment = HorizontalAlignment.Right,
            CustomMinimumSize = new Vector2(68f, 24f),
        };
        valueLabel.AddThemeFontOverride("font", UiKit.Font());
        valueLabel.AddThemeFontSizeOverride("font_size", 16);
        valueLabel.AddThemeColorOverride("font_color", UiKit.Cyan);
        top.AddChild(valueLabel);

        var slider = new HSlider
        {
            MinValue = min,
            MaxValue = max,
            Step = step,
            CustomMinimumSize = new Vector2(0f, 24f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            FocusMode = Control.FocusModeEnum.All,
        };
        slider.ValueChanged += val =>
        {
            valueLabel.Text = $"{Mathf.RoundToInt((float)val)}{suffix}";
            onChanged((float)val);
        };
        slider.DragEnded += _ => onDragEnded();
        box.AddChild(slider);

        return (slider, valueLabel);
    }

    public static CheckButton CreateToggle(Control parent, string text, Action<bool> onToggled, int fontSize = 16)
    {
        var control = new CheckButton
        {
            Text = text,
            FocusMode = Control.FocusModeEnum.All,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 34f),
        };
        control.AddThemeFontOverride("font", UiKit.Font());
        control.AddThemeFontSizeOverride("font_size", fontSize);
        control.Toggled += pressed => onToggled(pressed);
        parent.AddChild(control);
        return control;
    }

    public static OptionButton CreateChoice(
        Control parent,
        IReadOnlyList<string> items,
        Action<long> onSelected,
        bool compact = true)
    {
        var option = new OptionButton
        {
            FocusMode = Control.FocusModeEnum.All,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 36f),
            FitToLongestItem = false,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
        };
        foreach (var item in items)
        {
            option.AddItem(item);
        }
        option.AddThemeFontOverride("font", UiKit.Font());
        option.AddThemeFontSizeOverride("font_size", compact ? 14 : 16);
        option.AddThemeColorOverride("font_color", UiKit.Text);
        ApplyOptionStyles(option);
        option.ItemSelected += idx => onSelected(idx);
        parent.AddChild(option);
        return option;
    }

    public static LineEdit CreateLineEdit(Control parent, string placeholder, Action onCommit, bool compact = false)
    {
        var edit = new LineEdit
        {
            PlaceholderText = placeholder,
            FocusMode = Control.FocusModeEnum.All,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, compact ? 32f : 36f),
        };
        edit.AddThemeFontOverride("font", UiKit.Font());
        edit.AddThemeFontSizeOverride("font_size", compact ? 14 : 15);
        var normalStyle = UiKit.CreateStyle(
            new Color(0.039f, 0.059f, 0.086f, 0.96f),
            new Color(0.40f, 0.54f, 0.68f, 0.55f),
            radius: 3);
        normalStyle.ContentMarginTop = compact ? 4 : 6;
        normalStyle.ContentMarginBottom = compact ? 4 : 6;
        normalStyle.ContentMarginLeft = 10;
        normalStyle.ContentMarginRight = 10;
        edit.AddThemeColorOverride("font_color", new Color(0.95f, 0.97f, 0.99f));
        edit.AddThemeStyleboxOverride("normal", normalStyle);
        edit.AddThemeStyleboxOverride("focus", UiKit.CreateFocusStyle(new Color(0.30f, 0.80f, 0.95f)));
        edit.TextSubmitted += _ => onCommit();
        edit.FocusExited += () =>
        {
            if (GodotObject.IsInstanceValid(edit) && edit.IsInsideTree())
            {
                onCommit();
            }
        };
        parent.AddChild(edit);
        return edit;
    }

    public static Button CreateActionButton(Control parent, string text, Action onPressed, bool primary = false)
    {
        var btn = new Button
        {
            Text = text,
            FocusMode = Control.FocusModeEnum.All,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 38f),
        };
        btn.AddThemeFontOverride("font", UiKit.Font());
        btn.AddThemeFontSizeOverride("font_size", 16);
        btn.AddThemeColorOverride("font_hover_color", Colors.White);
        btn.AddThemeColorOverride("font_disabled_color", UiKit.Dim);

        var rail = primary ? new Color(0.30f, 0.80f, 0.95f) : new Color(0.55f, 0.68f, 0.80f, 0.7f);
        var normalBg = primary ? new Color(0.10f, 0.31f, 0.42f, 0.98f) : new Color(0.12f, 0.16f, 0.22f, 0.94f);
        var hoverBg = primary ? new Color(0.14f, 0.39f, 0.52f, 1f) : new Color(0.16f, 0.22f, 0.29f, 0.98f);
        btn.AddThemeColorOverride("font_color", new Color(0.95f, 0.97f, 0.99f));
        btn.AddThemeStyleboxOverride("normal", UiKit.CreateButtonStyle(normalBg, rail));
        btn.AddThemeStyleboxOverride("hover", UiKit.CreateButtonStyle(hoverBg, rail));
        btn.AddThemeStyleboxOverride("pressed", UiKit.CreateButtonStyle(normalBg.Darkened(0.25f), rail));
        btn.AddThemeStyleboxOverride("disabled", UiKit.CreateButtonStyle(new Color(0.06f, 0.07f, 0.09f, 0.85f), new Color(UiKit.Dim, 0.4f)));
        btn.AddThemeStyleboxOverride("focus", UiKit.CreateFocusStyle(new Color(0.30f, 0.80f, 0.95f)));
        btn.Pressed += onPressed;
        parent.AddChild(btn);
        return btn;
    }

    public static Button CreateKeyCaptureButton(Control parent, Action onPressed)
    {
        var btn = new Button
        {
            FocusMode = Control.FocusModeEnum.All,
            CustomMinimumSize = new Vector2(138f, 32f),
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
        };
        btn.AddThemeFontOverride("font", UiKit.Font());
        btn.AddThemeFontSizeOverride("font_size", 14);
        btn.AddThemeStyleboxOverride("focus", UiKit.CreateFocusStyle());
        UiMotion.SkipButtonFeedback(btn);
        btn.Pressed += onPressed;
        UpdateKeyCaptureVisual(btn, string.Empty, capturing: false);
        parent.AddChild(btn);
        return btn;
    }

    public static void UpdateKeyCaptureVisual(Button btn, string canonicalKey, bool capturing)
    {
        if (capturing)
        {
            btn.Text = "按下按键… (Esc取消)";
            btn.AddThemeColorOverride("font_color", UiKit.Gold);
            btn.AddThemeStyleboxOverride("normal", UiKit.CreateButtonStyle(new Color(0.18f, 0.14f, 0.06f, 0.95f), UiKit.Gold));
            btn.AddThemeStyleboxOverride("hover", UiKit.CreateButtonStyle(new Color(0.22f, 0.17f, 0.08f, 0.98f), UiKit.Gold));
        }
        else
        {
            btn.Text = HotkeyFormatter.ToDisplayLabel(canonicalKey);
            btn.AddThemeColorOverride("font_color", UiKit.Cyan);
            btn.AddThemeStyleboxOverride("normal", UiKit.CreateButtonStyle(new Color(0.07f, 0.09f, 0.12f, 0.9f), new Color(UiKit.Cyan, 0.5f)));
            btn.AddThemeStyleboxOverride("hover", UiKit.CreateButtonStyle(new Color(0.11f, 0.13f, 0.17f, 0.95f), UiKit.Cyan));
        }
    }

    public static PanelContainer CreateStatusBox(Control parent, float minHeight = 64f)
    {
        var box = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, minHeight),
        };
        var style = UiKit.CreateStyle(
            new Color(0.039f, 0.059f, 0.086f, 0.96f),
            new Color(0.40f, 0.54f, 0.68f, 0.35f),
            radius: 3);
        style.ContentMarginLeft = 12;
        style.ContentMarginRight = 12;
        style.ContentMarginTop = 8;
        style.ContentMarginBottom = 8;
        box.AddThemeStyleboxOverride("panel", style);
        parent.AddChild(box);
        return box;
    }

    private static void ApplyOptionStyles(OptionButton option)
    {
        var brightCyan = new Color(0.30f, 0.80f, 0.95f);
        var states = new (string Name, Color Bg, Color Border)[]
        {
            ("normal", new Color(0.039f, 0.059f, 0.086f, 0.96f), new Color(0.40f, 0.54f, 0.68f, 0.55f)),
            ("hover", new Color(0.07f, 0.11f, 0.16f, 0.98f), brightCyan),
            ("pressed", new Color(0.11f, 0.18f, 0.25f, 0.98f), brightCyan),
            ("disabled", new Color(0.05f, 0.065f, 0.085f, 0.85f), new Color(UiKit.Dim, 0.4f)),
        };
        foreach (var (name, bg, border) in states)
        {
            var style = UiKit.CreateButtonStyle(bg, border);
            style.ContentMarginTop = 4;
            style.ContentMarginBottom = 4;
            style.ContentMarginLeft = 8;
            style.ContentMarginRight = 8;
            option.AddThemeStyleboxOverride(name, style);
        }
        option.AddThemeStyleboxOverride("focus", UiKit.CreateFocusStyle());
    }

    public static bool TryApplyStringField(
        LineEdit edit,
        string currentValue,
        Func<string, bool> validator,
        Action<string> setter,
        SettingsPageContext ctx,
        string errorMessage)
    {
        var candidate = edit.Text.Trim();
        if (validator(candidate))
        {
            if (!string.Equals(currentValue, candidate, StringComparison.Ordinal))
            {
                setter(candidate);
                return true;
            }
            return false;
        }
        edit.Text = currentValue;
        ctx.SetFeedback(errorMessage, true);
        return false;
    }

    public static bool TryApplyPortField(
        LineEdit edit,
        int currentPort,
        Action<int> setter,
        SettingsPageContext ctx,
        string errorMessage)
    {
        if (int.TryParse(edit.Text.Trim(), out var port) && port is >= 1 and <= 65535)
        {
            if (currentPort != port)
            {
                setter(port);
                return true;
            }
            return false;
        }
        edit.Text = currentPort.ToString();
        ctx.SetFeedback(errorMessage, true);
        return false;
    }
}
