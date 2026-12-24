using System;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Settings;
using RmClient.Core.State;

namespace RmClient.App.Ui.Panels.Settings;

/// <summary>
/// Input sensitivity, audio volumes, display toggles, and HUD visibility settings.
/// </summary>
public sealed partial class ControlsInterfaceSettingsPage : SettingsPageBase
{
    private static readonly int[] FpsValues = { 30, 60, 120, 144, 240, 0 };
    private static readonly string[] ControlSourceValues =
    {
        UserSettingsData.ControlSourceHybrid,
        UserSettingsData.ControlSourceKeyboardMouseOnly,
        UserSettingsData.ControlSourcePeripheralOnly,
    };
    private static readonly string[] ControlSourceLabels =
    {
        "键鼠+外设（自定义终端）",
        "仅键鼠",
        "仅自定义控制器",
    };

    public override string PageId => "controls";
    public override string NavTitle => "操控与界面";
    public override string NavSubtitle => "官方操控参数与界面显隐";

    private HSlider _sensitivitySlider = null!;
    private Label _sensitivityValue = null!;
    private HSlider _volumeSlider = null!;
    private Label _volumeValue = null!;
    private HSlider _effectVolumeSlider = null!;
    private Label _effectVolumeValue = null!;

    private CheckButton _fullscreen = null!;
    private CheckButton _reverseVideo = null!;
    private CheckButton _vsync = null!;
    private CheckButton _voiceHints = null!;
    private OptionButton _fps = null!;
    private OptionButton _controlSource = null!;

    private CheckButton _showCrosshair = null!;
    private CheckButton _showCrosshairHeatRing = null!;
    private CheckButton _showMinimap = null!;
    private CheckButton _showCustomUi = null!;
    private Label _crosshairHint = null!;

    public override Control? GetInitialFocusControl() => _sensitivitySlider;

    protected override void BuildUi()
    {
        var columns = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        columns.AddThemeConstantOverride("separation", 16);
        AddChild(columns);

        // Left card: Controls & display
        var (_, left) = SettingsUiBuilder.CreateCard(columns, "操控与画面 · 官方基础", "【官方基础配置】调整键鼠灵敏度、音量与显示输出参数");

        (_sensitivitySlider, _sensitivityValue) = SettingsUiBuilder.CreateSliderRow(
            left, "控制灵敏度", UserSettingsData.MinSensitivity, UserSettingsData.MaxSensitivity, 1f, string.Empty,
            val => UpdateSetting(cfg => cfg.Sensitivity = Math.Clamp(val, UserSettingsData.MinSensitivity, UserSettingsData.MaxSensitivity)),
            () => Ctx.FlushSave(false));

        (_volumeSlider, _volumeValue) = SettingsUiBuilder.CreateSliderRow(
            left, "音量", 0f, 100f, 1f, "%",
            val => UpdateSetting(cfg => cfg.Volume = val),
            () => Ctx.FlushSave(false));

        (_effectVolumeSlider, _effectVolumeValue) = SettingsUiBuilder.CreateSliderRow(
            left, "音效音量", 0f, 100f, 1f, "%",
            val => UpdateSetting(cfg => cfg.EffectVolume = val),
            () => Ctx.FlushSave(false));

        var toggleRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        toggleRow.AddThemeConstantOverride("separation", 16);
        left.AddChild(toggleRow);

        _fullscreen = SettingsUiBuilder.CreateToggle(toggleRow, "全屏显示", pressed => UpdateSetting(cfg => cfg.Fullscreen = pressed));
        _reverseVideo = SettingsUiBuilder.CreateToggle(toggleRow, "反向图传", pressed => UpdateSetting(cfg => cfg.ReverseVideo = pressed));

        var toggleRow2 = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        toggleRow2.AddThemeConstantOverride("separation", 16);
        left.AddChild(toggleRow2);

        _vsync = SettingsUiBuilder.CreateToggle(toggleRow2, "垂直同步 (VSync)", pressed => UpdateSetting(cfg => cfg.VSync = pressed));
        _voiceHints = SettingsUiBuilder.CreateToggle(toggleRow2, "事件提示音", pressed => UpdateSetting(cfg => cfg.VoiceHintsEnabled = pressed));
        SettingsUiBuilder.CreateHintLabel(left, "关闭垂直同步可降低图传与操控延迟，开启可减少画面撕裂。");

        _fps = SettingsUiBuilder.CreateChoice(
            left,
            new[] { "30 FPS", "60 FPS", "120 FPS", "144 FPS", "240 FPS", "不限制" },
            OnSelectFps,
            compact: false);
        SettingsUiBuilder.CreateLabeledRow(left, "帧率上限", _fps, 108f);

        _controlSource = SettingsUiBuilder.CreateChoice(
            left,
            ControlSourceLabels,
            OnSelectControlSource,
            compact: false);
        SettingsUiBuilder.CreateLabeledRow(left, "控制指令来源", _controlSource, 108f);

        // Right card: HUD & Custom UI
        var (_, right) = SettingsUiBuilder.CreateCard(columns, "HUD 显示与车端图层", "【混合配置】准心与小地图属官方基础显示，自定义 UI 属队内车端扩展");

        SettingsUiBuilder.CreateSectionLabel(right, "官方基础 HUD", UiKit.Cyan);

        _showCrosshair = SettingsUiBuilder.CreateToggle(right, "显示准心", OnCrosshairToggled);
        _showCrosshairHeatRing = SettingsUiBuilder.CreateToggle(
            right,
            "显示准心热量环",
            pressed => UpdateSetting(cfg => cfg.ShowCrosshairHeatRing = pressed));
        _crosshairHint = SettingsUiBuilder.CreateHintLabel(right, "已开启准心显示，热量环随枪口热量实时联动。");

        _showMinimap = SettingsUiBuilder.CreateToggle(right, "显示小地图", pressed =>
        {
            UpdateSetting(cfg =>
            {
                cfg.ShowMinimap = pressed;
                cfg.GetHudLayout(HudElementIds.Minimap).Visible = pressed;
            });
        });

        SettingsUiBuilder.CreateSectionLabel(right, "队内自定义扩展", UiKit.Gold);

        _showCustomUi = SettingsUiBuilder.CreateToggle(
            right,
            "显示自定义 UI 图层",
            pressed => UpdateSetting(cfg => cfg.ShowCustomUi = pressed));
        SettingsUiBuilder.CreateHintLabel(right, "叠加显示车端自定义字节块或调试脚本绘制的图形。");

        var spacer = new Control { SizeFlagsVertical = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        right.AddChild(spacer);

        var actions = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        actions.AddThemeConstantOverride("separation", 12);
        right.AddChild(actions);

        SettingsUiBuilder.CreateActionButton(actions, "清除自定义 UI", OnRequestClear);
        SettingsUiBuilder.CreateActionButton(actions, "HUD 布局自定义 ›", () => Ctx.NavigateToPage("layout"), primary: true);
    }

    protected override void SyncUi(UserSettingsData cfg, MatchState state)
    {
        _sensitivitySlider.SetValueNoSignal(cfg.Sensitivity);
        UiKit.SetLabelText(_sensitivityValue, $"{cfg.Sensitivity:F0}");

        _volumeSlider.SetValueNoSignal(cfg.Volume);
        UiKit.SetLabelText(_volumeValue, $"{cfg.Volume:F0}%");

        _effectVolumeSlider.SetValueNoSignal(cfg.EffectVolume);
        UiKit.SetLabelText(_effectVolumeValue, $"{cfg.EffectVolume:F0}%");

        _fullscreen.SetPressedNoSignal(cfg.Fullscreen);
        _reverseVideo.SetPressedNoSignal(cfg.ReverseVideo);
        _vsync.SetPressedNoSignal(cfg.VSync);
        _voiceHints.SetPressedNoSignal(cfg.VoiceHintsEnabled);
        UiKit.SelectOption(_fps, Math.Max(Array.IndexOf(FpsValues, cfg.FpsLimit), 0));
        UiKit.SelectOption(_controlSource, ResolveControlSourceIndex(cfg.ControlSource));

        _showCrosshair.SetPressedNoSignal(cfg.ShowCrosshair);
        _showCrosshairHeatRing.SetPressedNoSignal(cfg.ShowCrosshairHeatRing);
        _showCrosshairHeatRing.Disabled = !cfg.ShowCrosshair;
        _crosshairHint.Text = cfg.ShowCrosshair
            ? "热量环会随当前主枪口热量百分比动态缩放。"
            : "需先开启「显示准心」才可展示热量环。";

        _showMinimap.SetPressedNoSignal(cfg.ShowMinimap);
        _showCustomUi.SetPressedNoSignal(cfg.ShowCustomUi);
    }

    private void OnCrosshairToggled(bool pressed)
    {
        if (IsSyncing)
        {
            return;
        }
        _showCrosshairHeatRing.Disabled = !pressed;
        _crosshairHint.Text = pressed
            ? "热量环会随当前主枪口热量百分比动态缩放。"
            : "需先开启「显示准心」才可展示热量环。";
        UpdateSetting(cfg => cfg.ShowCrosshair = pressed);
    }

    private void OnSelectFps(long index)
    {
        if (IsSyncing || index < 0 || index >= FpsValues.Length)
        {
            return;
        }
        UpdateSetting(cfg => cfg.FpsLimit = FpsValues[index]);
    }

    private void OnSelectControlSource(long index)
    {
        if (IsSyncing || index < 0 || index >= ControlSourceValues.Length)
        {
            return;
        }
        UpdateSetting(cfg => cfg.ControlSource = ControlSourceValues[index]);
    }

    private static int ResolveControlSourceIndex(string? source) => source switch
    {
        UserSettingsData.ControlSourceKeyboardMouseOnly => 1,
        UserSettingsData.ControlSourcePeripheralOnly => 2,
        _ => 0,
    };

    private void OnRequestClear()
    {
        Ctx.RequestClearCustomUi();
        Ctx.SetFeedback("已请求主场景清除自定义 UI。", false);
    }
}
