using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Commands;
using RmClient.Core.Settings;
using RmClient.Core.State;

namespace RmClient.App.Ui.Panels.Settings;

/// <summary>
/// Interactive click-to-capture panel hotkeys and quick macro bindings with conflict detection.
/// </summary>
public sealed partial class HotkeysMacrosSettingsPage : SettingsPageBase
{
    public override string PageId => "hotkeys";
    public override string NavTitle => "快捷键与宏";
    public override string NavSubtitle => "按键录制与一键宏";

    private readonly Dictionary<string, Button> _hotkeyButtons = new(StringComparer.Ordinal);
    private readonly List<(CheckButton Enabled, Button HotkeyButton, LineEdit? Amount, Label Info)> _macroRows = new();

    public override Control? GetInitialFocusControl()
    {
        foreach (var btn in _hotkeyButtons.Values)
        {
            return btn;
        }
        return null;
    }

    public override void OnDeactivated()
    {
        Ctx.CancelKeyCapture();
    }

    private VBoxContainer _macroList = null!;

    protected override void BuildUi()
    {
        var columns = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        columns.AddThemeConstantOverride("separation", 16);
        AddChild(columns);

        // Left card: Panel hotkeys
        var (_, left) = SettingsUiBuilder.CreateCard(
            columns,
            "常用面板快捷键",
            $"点击右侧按钮后按下目标按键（支持 Ctrl/Alt/Shift 组合键，Esc 取消）。提示：{HotkeyFormatter.CaptureRestrictionHint}。");

        var hotkeyScroll = new ScrollContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        left.AddChild(hotkeyScroll);

        var grid = new GridContainer
        {
            Columns = 2,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        grid.AddThemeConstantOverride("h_separation", 14);
        grid.AddThemeConstantOverride("v_separation", 8);
        hotkeyScroll.AddChild(grid);

        _hotkeyButtons.Clear();
        foreach (var (actionId, _, displayName) in UserSettingsData.DefaultHotkeyDefinitions)
        {
            var row = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            row.AddThemeConstantOverride("separation", 8);
            grid.AddChild(row);

            var label = new Label
            {
                Text = displayName,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                VerticalAlignment = VerticalAlignment.Center,
                ClipText = true,
                TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            };
            label.AddThemeFontOverride("font", UiKit.Font());
            label.AddThemeFontSizeOverride("font_size", 14);
            label.AddThemeColorOverride("font_color", UiKit.Text);
            row.AddChild(label);

            var capturedAction = actionId;
            var capturedDisplay = displayName;
            var btn = SettingsUiBuilder.CreateKeyCaptureButton(row, () => BeginCaptureHotkey(capturedAction, capturedDisplay));
            btn.CustomMinimumSize = new Vector2(148f, 32f);
            _hotkeyButtons[actionId] = btn;
        }

        SettingsUiBuilder.CreateActionButton(left, "恢复默认快捷键", OnResetHotkeys);

        // Right card: Quick macros
        var (_, right) = SettingsUiBuilder.CreateCard(
            columns,
            "一键买弹与远程兑换宏",
            "局内无需打开面板即可触发；一键远程兑换默认关闭，开启后需 2.5 秒内连按两次热键确认防误触。");

        var macroScroll = new ScrollContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        right.AddChild(macroScroll);

        var macroList = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        macroList.AddThemeConstantOverride("separation", 10);
        macroScroll.AddChild(macroList);
        _macroList = macroList;

        RebuildMacroRows(UserSettingsData.CreateDefaultQuickMacros());

        SettingsUiBuilder.CreateActionButton(right, "恢复默认宏配置", OnResetMacros);
    }

    private bool MacroStructureMatches(IReadOnlyList<QuickMacroBinding> macros)
    {
        if (_macroRows.Count != macros.Count)
        {
            return false;
        }
        for (var i = 0; i < macros.Count; i++)
        {
            var isAmmo = macros[i].ActionType == "purchase_ammo";
            if ((_macroRows[i].Amount is not null) != isAmmo)
            {
                return false;
            }
        }
        return true;
    }

    private void RebuildMacroRows(IReadOnlyList<QuickMacroBinding> macros)
    {
        foreach (var child in _macroList.GetChildren())
        {
            _macroList.RemoveChild(child);
            child.QueueFree();
        }
        _macroRows.Clear();
        for (var i = 0; i < macros.Count; i++)
        {
            var def = macros[i];
            var idx = i;

            var row = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            row.AddThemeConstantOverride("separation", 8);
            _macroList.AddChild(row);

            var toggle = SettingsUiBuilder.CreateToggle(row, def.Name, pressed => OnToggleMacroEnabled(idx, pressed), fontSize: 14);
            toggle.CustomMinimumSize = new Vector2(220f, 32f);
            toggle.SizeFlagsHorizontal = SizeFlags.ExpandFill;

            var hotkeyBtn = SettingsUiBuilder.CreateKeyCaptureButton(row, () => BeginCaptureMacro(idx));
            hotkeyBtn.CustomMinimumSize = new Vector2(138f, 32f);

            LineEdit? amountEdit = null;
            Label infoLabel;
            if (def.ActionType == "purchase_ammo")
            {
                amountEdit = SettingsUiBuilder.CreateLineEdit(row, def.Param1.ToString(), () => ApplyMacroAmount(idx), compact: true);
                amountEdit.CustomMinimumSize = new Vector2(68f, 32f);
                amountEdit.SizeFlagsHorizontal = SizeFlags.ShrinkEnd;

                infoLabel = new Label
                {
                    Text = $"发 · {def.Param2}mm",
                    CustomMinimumSize = new Vector2(82f, 32f),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                infoLabel.AddThemeFontOverride("font", UiKit.Font());
                infoLabel.AddThemeFontSizeOverride("font_size", 13);
                infoLabel.AddThemeColorOverride("font_color", UiKit.Cyan);
                row.AddChild(infoLabel);
            }
            else
            {
                var actionDesc = def.ActionType == "remote_exchange" ? "远程兑换 · 双击确认" : "战术宏";
                infoLabel = new Label
                {
                    Text = actionDesc,
                    CustomMinimumSize = new Vector2(158f, 32f),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                infoLabel.AddThemeFontOverride("font", UiKit.Font());
                infoLabel.AddThemeFontSizeOverride("font_size", 13);
                infoLabel.AddThemeColorOverride("font_color", UiKit.Muted);
                row.AddChild(infoLabel);
            }

            _macroRows.Add((toggle, hotkeyBtn, amountEdit, infoLabel));
        }
    }

    protected override void SyncUi(UserSettingsData cfg, MatchState state)
    {
        if (!MacroStructureMatches(cfg.QuickMacros))
        {
            RebuildMacroRows(cfg.QuickMacros);
        }
        foreach (var (actionId, btn) in _hotkeyButtons)
        {
            var targetId = $"hotkey:{actionId}";
            SettingsUiBuilder.UpdateKeyCaptureVisual(btn, cfg.GetHotkey(actionId), Ctx.IsCapturingTarget(targetId));
        }

        for (var i = 0; i < _macroRows.Count && i < cfg.QuickMacros.Count; i++)
        {
            var row = _macroRows[i];
            var macro = cfg.QuickMacros[i];
            row.Enabled.SetPressedNoSignal(macro.Enabled);
            if (row.Enabled.Text != macro.Name)
            {
                row.Enabled.Text = macro.Name;
            }
            var targetId = $"macro:{macro.Id}";
            SettingsUiBuilder.UpdateKeyCaptureVisual(row.HotkeyButton, macro.Hotkey, Ctx.IsCapturingTarget(targetId));
            if (row.Amount is not null)
            {
                var amtText = macro.Param1.ToString();
                if (!row.Amount.HasFocus() && row.Amount.Text != amtText)
                {
                    row.Amount.Text = amtText;
                }
                UiKit.SetLabelText(row.Info, $"发 · {macro.Param2}mm");
            }
        }
    }

    public void BeginCaptureHotkey(string actionId, string displayName)
    {
        var settings = Ctx.GetSettings();
        if (settings is null || !_hotkeyButtons.TryGetValue(actionId, out var btn))
        {
            return;
        }
        var targetId = $"hotkey:{actionId}";
        Ctx.BeginKeyCapture(
            targetId,
            canonical =>
            {
                var conflict = HotkeyFormatter.FindConflict(settings.Current, canonical, excludeActionId: actionId);
                if (conflict is not null)
                {
                    if (GodotObject.IsInstanceValid(btn))
                    {
                        SettingsUiBuilder.UpdateKeyCaptureVisual(btn, settings.Current.GetHotkey(actionId), capturing: false);
                    }
                    Ctx.SetFeedback($"键位 {HotkeyFormatter.ToDisplayLabel(canonical)} 与{conflict}冲突，未修改。", true);
                    return;
                }
                settings.Current.CustomHotkeys[actionId] = canonical;
                if (GodotObject.IsInstanceValid(btn))
                {
                    SettingsUiBuilder.UpdateKeyCaptureVisual(btn, canonical, capturing: false);
                }
                Ctx.ScheduleSave();
                Ctx.SetFeedback($"已将「{displayName}」绑定为 {HotkeyFormatter.ToDisplayLabel(canonical)}。", false);
            },
            () =>
            {
                if (GodotObject.IsInstanceValid(btn))
                {
                    SettingsUiBuilder.UpdateKeyCaptureVisual(btn, settings.Current.GetHotkey(actionId), capturing: false);
                }
                Ctx.SetFeedback($"已取消修改「{displayName}」快捷键。", false);
            });
        Ctx.SetFeedback($"正在录制「{displayName}」快捷键，请按下目标按键（Esc 取消；{HotkeyFormatter.CaptureRestrictionHint}）…", false);
        SettingsUiBuilder.UpdateKeyCaptureVisual(btn, settings.Current.GetHotkey(actionId), capturing: true);
    }

    public void BeginCaptureMacro(int index)
    {
        var settings = Ctx.GetSettings();
        if (settings is null || index < 0 || index >= settings.Current.QuickMacros.Count || index >= _macroRows.Count)
        {
            return;
        }
        var macro = settings.Current.QuickMacros[index];
        var btn = _macroRows[index].HotkeyButton;
        var targetId = $"macro:{macro.Id}";
        Ctx.BeginKeyCapture(
            targetId,
            canonical =>
            {
                var conflict = HotkeyFormatter.FindConflict(settings.Current, canonical, excludeMacroId: macro.Id);
                if (conflict is not null)
                {
                    if (GodotObject.IsInstanceValid(btn))
                    {
                        SettingsUiBuilder.UpdateKeyCaptureVisual(btn, macro.Hotkey, capturing: false);
                    }
                    Ctx.SetFeedback($"键位 {HotkeyFormatter.ToDisplayLabel(canonical)} 与{conflict}冲突，未修改。", true);
                    return;
                }
                macro.Hotkey = canonical;
                if (GodotObject.IsInstanceValid(btn))
                {
                    SettingsUiBuilder.UpdateKeyCaptureVisual(btn, canonical, capturing: false);
                }
                Ctx.ScheduleSave();
                Ctx.SetFeedback($"已将「{macro.Name}」绑定为 {HotkeyFormatter.ToDisplayLabel(canonical)}。", false);
            },
            () =>
            {
                if (GodotObject.IsInstanceValid(btn))
                {
                    SettingsUiBuilder.UpdateKeyCaptureVisual(btn, macro.Hotkey, capturing: false);
                }
                Ctx.SetFeedback($"已取消修改「{macro.Name}」热键。", false);
            });
        Ctx.SetFeedback($"正在录制「{macro.Name}」热键，请按下目标按键（Esc 取消；{HotkeyFormatter.CaptureRestrictionHint}）…", false);
        SettingsUiBuilder.UpdateKeyCaptureVisual(btn, macro.Hotkey, capturing: true);
    }

    private void OnResetHotkeys()
    {
        var settings = Ctx.GetSettings();
        if (settings is null)
        {
            return;
        }
        Ctx.CancelKeyCapture();
        settings.Current.ResetCustomHotkeys();
        var disabled = DisableConflictingMacros(settings.Current);
        if (Ctx.GetStore() is { } store)
        {
            Sync(settings.Current, store.State);
        }
        Ctx.ScheduleSave();
        Ctx.SetFeedback(
            disabled.Count > 0
                ? $"已恢复默认面板快捷键，并禁用冲突宏：{string.Join("、", disabled)}。"
                : "已恢复默认面板快捷键。",
            false);
    }

    private void OnToggleMacroEnabled(int index, bool enabled)
    {
        if (IsSyncing)
        {
            return;
        }
        var settings = Ctx.GetSettings();
        if (settings is null || index < 0 || index >= settings.Current.QuickMacros.Count)
        {
            return;
        }
        var macro = settings.Current.QuickMacros[index];
        if (enabled && !string.IsNullOrWhiteSpace(macro.Hotkey))
        {
            var conflict = HotkeyFormatter.FindConflict(settings.Current, macro.Hotkey, excludeMacroId: macro.Id);
            if (conflict is not null)
            {
                if (index < _macroRows.Count)
                {
                    _macroRows[index].Enabled.SetPressedNoSignal(false);
                }
                Ctx.SetFeedback($"无法启用「{macro.Name}」：热键 {HotkeyFormatter.ToDisplayLabel(macro.Hotkey)} 与{conflict}冲突。", true);
                return;
            }
        }
        macro.Enabled = enabled;
        Ctx.ScheduleSave();
    }

    private void ApplyMacroAmount(int index)
    {
        if (IsSyncing)
        {
            return;
        }
        var settings = Ctx.GetSettings();
        if (settings is null || index < 0 || index >= settings.Current.QuickMacros.Count || index >= _macroRows.Count)
        {
            return;
        }
        var row = _macroRows[index];
        var macro = settings.Current.QuickMacros[index];
        if (row.Amount is null)
        {
            return;
        }
        if (!int.TryParse(row.Amount.Text.Trim(), out var amount) || amount < 1 || amount > TerminalCommands.MaxPurchaseAmount)
        {
            row.Amount.Text = macro.Param1.ToString();
            Ctx.SetFeedback($"一键买弹数量须在 1..{TerminalCommands.MaxPurchaseAmount}。", true);
            return;
        }
        if (macro.Param2 == 17 && amount % 10 != 0)
        {
            row.Amount.Text = macro.Param1.ToString();
            Ctx.SetFeedback("17 mm 一键买弹数量须为 10 的倍数。", true);
            return;
        }
        if (amount == macro.Param1)
        {
            return;
        }
        macro.Param1 = amount;
        Ctx.ScheduleSave();
    }

    private void OnResetMacros()
    {
        var settings = Ctx.GetSettings();
        if (settings is null)
        {
            return;
        }
        Ctx.CancelKeyCapture();
        settings.Current.ResetQuickMacros();
        var disabled = DisableConflictingMacros(settings.Current);
        if (Ctx.GetStore() is { } store)
        {
            Sync(settings.Current, store.State);
        }
        Ctx.ScheduleSave();
        Ctx.SetFeedback(
            disabled.Count > 0
                ? $"已恢复默认宏配置，并禁用与当前快捷键冲突的宏：{string.Join("、", disabled)}。"
                : "已恢复默认一键买弹与远程兑换宏配置。",
            false);
    }

    private static List<string> DisableConflictingMacros(UserSettingsData cfg)
    {
        var disabled = new List<string>();
        foreach (var macro in cfg.QuickMacros)
        {
            if (!macro.Enabled || string.IsNullOrWhiteSpace(macro.Hotkey))
            {
                continue;
            }
            if (HotkeyFormatter.FindConflict(cfg, macro.Hotkey, excludeMacroId: macro.Id) is not null)
            {
                macro.Enabled = false;
                disabled.Add(macro.Name);
            }
        }
        return disabled;
    }
}
