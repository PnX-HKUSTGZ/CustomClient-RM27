using System;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Settings;
using RmClient.Core.State;

namespace RmClient.App.Ui.Panels.Settings;

/// <summary>
/// HUD element visibility, scale, opacity, and live drag-edit entry page.
/// </summary>
public sealed partial class HudLayoutSettingsPage : SettingsPageBase
{
    public override string PageId => "layout";
    public override string NavTitle => "HUD 布局";
    public override string NavSubtitle => "拖拽编辑与模块微调";

    private Button _enterEditButton = null!;
    private OptionButton _layoutTarget = null!;
    private CheckButton _layoutVisible = null!;
    private Label _layoutOffsetInfo = null!;
    private HSlider _layoutScale = null!;
    private Label _layoutScaleValue = null!;
    private HSlider _layoutOpacity = null!;
    private Label _layoutOpacityValue = null!;

    public override Control? GetInitialFocusControl() => _enterEditButton;

    protected override void BuildUi()
    {
        var columns = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        columns.AddThemeConstantOverride("separation", 16);
        AddChild(columns);

        // Left card: Target module & live drag edit
        var (_, left) = SettingsUiBuilder.CreateCard(columns, "模块选择与拖拽编辑", "进入实时拖拽模式可直接拖动 HUD 分区位置");

        _enterEditButton = SettingsUiBuilder.CreateActionButton(left, "进入 HUD 实时拖拽编辑", () => Ctx.RequestLayoutEdit(), primary: true);

        var layoutNames = new string[HudElementIds.All.Length];
        for (var i = 0; i < HudElementIds.All.Length; i++)
        {
            layoutNames[i] = HudElementIds.All[i].Label;
        }
        _layoutTarget = SettingsUiBuilder.CreateChoice(left, layoutNames, _ => SyncTargetControls());
        SettingsUiBuilder.CreateLabeledRow(left, "目标模块", _layoutTarget, 108f);

        _layoutVisible = SettingsUiBuilder.CreateToggle(left, "显示该模块", OnLayoutVisibleToggled);
        _layoutOffsetInfo = SettingsUiBuilder.CreateHintLabel(left, "位置偏移: (0, 0)", UiKit.Cyan);

        var spacer = new Control { SizeFlagsVertical = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        left.AddChild(spacer);

        var resetRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        resetRow.AddThemeConstantOverride("separation", 12);
        left.AddChild(resetRow);

        SettingsUiBuilder.CreateActionButton(resetRow, "重置当前模块", OnResetCurrentLayout);
        SettingsUiBuilder.CreateActionButton(resetRow, "全部重置", OnResetAllLayouts);

        // Right card: Scale & Opacity
        var (_, right) = SettingsUiBuilder.CreateCard(columns, "缩放与不透明度微调", "针对上方选中的 HUD 模块进行精细化数值调节");

        (_layoutScale, _layoutScaleValue) = SettingsUiBuilder.CreateSliderRow(
            right,
            "缩放比例",
            (float)Math.Round(HudElementLayout.MinScale * 100f),
            (float)Math.Round(HudElementLayout.MaxScale * 100f),
            1f,
            "%",
            OnLayoutScaleChanged,
            () => Ctx.FlushSave(false));

        (_layoutOpacity, _layoutOpacityValue) = SettingsUiBuilder.CreateSliderRow(
            right,
            "不透明度",
            (float)Math.Round(HudElementLayout.MinOpacity * 100f),
            (float)Math.Round(HudElementLayout.MaxOpacity * 100f),
            1f,
            "%",
            OnLayoutOpacityChanged,
            () => Ctx.FlushSave(false));

        var guideBox = SettingsUiBuilder.CreateStatusBox(right, 92f);
        var guide = new Label
        {
            Text = "拖拽模式操作说明：\n• 鼠标左键直接拖动任意 HUD 分区或弹窗面板\n• 拖动靠近画面中心自动吸附并显示居中虚线（按住 Alt 可临时关闭吸附）\n• 方向键逐像素微调，按住 Shift + 方向键步进 10px\n• 按 Esc 退出拖拽模式并自动保存当前布局",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            ClipText = true,
        };
        guide.AddThemeFontOverride("font", UiKit.Font());
        guide.AddThemeFontSizeOverride("font_size", 13);
        guide.AddThemeColorOverride("font_color", UiKit.Muted);
        guide.AddThemeConstantOverride("line_spacing", 3);
        guideBox.AddChild(guide);
    }

    protected override void SyncUi(UserSettingsData cfg, MatchState state)
    {
        SyncTargetControls();
    }

    private string SelectedLayoutId()
    {
        var idx = Math.Clamp(_layoutTarget.Selected, 0, HudElementIds.All.Length - 1);
        return HudElementIds.All[idx].Id;
    }

    private void SyncTargetControls()
    {
        var settings = Ctx.GetSettings();
        if (settings is null || _layoutTarget is null)
        {
            return;
        }
        var cfg = settings.Current;
        var selectedId = SelectedLayoutId();
        var layout = cfg.GetHudLayout(selectedId);
        var isPanel = HudElementIds.IsPanelZone(selectedId);
        var isVisible = isPanel
            || (selectedId == HudElementIds.Minimap
                ? (cfg.ShowMinimap && layout.Visible)
                : layout.Visible);

        _layoutScale.SetValueNoSignal(Math.Round(layout.Scale * 100f));
        UiKit.SetLabelText(_layoutScaleValue, $"{layout.Scale * 100f:F0}%");
        _layoutOpacity.SetValueNoSignal(Math.Round(layout.Opacity * 100f));
        UiKit.SetLabelText(_layoutOpacityValue, $"{layout.Opacity * 100f:F0}%");

        _layoutVisible.Disabled = isPanel;
        var visibleText = isPanel ? "快捷键唤醒（面板区不可常驻隐藏）" : "显示该模块";
        if (_layoutVisible.Text != visibleText)
        {
            _layoutVisible.Text = visibleText;
        }
        _layoutVisible.SetPressedNoSignal(isVisible);
        UiKit.SetLabelText(_layoutOffsetInfo, $"位置偏移: ({layout.OffsetX:F0}, {layout.OffsetY:F0})");
    }

    private void OnLayoutScaleChanged(float value)
    {
        if (IsSyncing)
        {
            return;
        }
        var settings = Ctx.GetSettings();
        if (settings is null)
        {
            return;
        }
        var selectedId = SelectedLayoutId();
        var layout = settings.Current.GetHudLayout(selectedId);
        layout.Scale = value / 100f;
        layout.Clamp();
        if (Ctx.ClampHudOffset is not null)
        {
            var clamped = Ctx.ClampHudOffset(selectedId, layout.OffsetX, layout.OffsetY, layout.Scale);
            layout.OffsetX = clamped.X;
            layout.OffsetY = clamped.Y;
            UiKit.SetLabelText(_layoutOffsetInfo, $"位置偏移: ({layout.OffsetX:F0}, {layout.OffsetY:F0})");
        }
        UiKit.SetLabelText(_layoutScaleValue, $"{layout.Scale * 100f:F0}%");
        Ctx.ScheduleSave();
    }

    private void OnLayoutOpacityChanged(float value)
    {
        if (IsSyncing)
        {
            return;
        }
        var settings = Ctx.GetSettings();
        if (settings is null)
        {
            return;
        }
        var layout = settings.Current.GetHudLayout(SelectedLayoutId());
        layout.Opacity = value / 100f;
        layout.Clamp();
        UiKit.SetLabelText(_layoutOpacityValue, $"{layout.Opacity * 100f:F0}%");
        Ctx.ScheduleSave();
    }

    private void OnLayoutVisibleToggled(bool pressed)
    {
        if (IsSyncing)
        {
            return;
        }
        var settings = Ctx.GetSettings();
        if (settings is null)
        {
            return;
        }
        var selectedId = SelectedLayoutId();
        if (HudElementIds.IsPanelZone(selectedId))
        {
            return;
        }
        settings.Current.GetHudLayout(selectedId).Visible = pressed;
        if (selectedId == HudElementIds.Minimap)
        {
            settings.Current.ShowMinimap = pressed;
        }
        Ctx.ScheduleSave();
    }

    private void OnResetCurrentLayout()
    {
        var settings = Ctx.GetSettings();
        if (settings is null)
        {
            return;
        }
        var selectedId = SelectedLayoutId();
        settings.Current.ResetHudLayout(selectedId);
        if (selectedId == HudElementIds.Minimap)
        {
            settings.Current.ShowMinimap = true;
        }
        SyncTargetControls();
        Ctx.ScheduleSave();
    }

    private void OnResetAllLayouts()
    {
        var settings = Ctx.GetSettings();
        if (settings is null)
        {
            return;
        }
        settings.Current.ResetAllHudLayouts();
        settings.Current.ShowMinimap = true;
        SyncTargetControls();
        Ctx.ScheduleSave();
    }
}
