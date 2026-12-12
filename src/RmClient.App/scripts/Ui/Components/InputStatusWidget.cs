using System;
using Godot;
using RmClient.App.Theme;

namespace RmClient.App.Ui.Components;

/// <summary>
/// Official-style bottom-right keyboard/mouse trigger and control activity indicator bars.
/// </summary>
public partial class InputStatusWidget : Control
{
    private BeveledBar _triggerBar = null!;
    private BeveledBar _controlBar = null!;
    private Label _keySummary = null!;
    private bool _built;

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

        var plate = new HudPlate
        {
            Name = "Plate",
            FillColor = new Color(0.031f, 0.047f, 0.071f, 0.72f),
            EdgeColor = new Color(0.32f, 0.37f, 0.43f, 0.6f),
            Cut = 8f,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(plate);
        plate.SetAnchorsPreset(LayoutPreset.FullRect);

        UiKit.CreateLabel(this, "触发", new Rect2(10f, 8f, 38f, 20f), 13, UiKit.Muted);
        _triggerBar = new BeveledBar
        {
            Tint = UiKit.Accent,
            Ratio = 0f,
            Segment = 0f,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(_triggerBar);
        UiKit.SetRect(_triggerBar, 52f, 12f, 204f, 12f);

        UiKit.CreateLabel(this, "控制", new Rect2(10f, 34f, 38f, 20f), 13, UiKit.Muted);
        _controlBar = new BeveledBar
        {
            Tint = UiKit.Cyan,
            Ratio = 0f,
            Segment = 0f,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(_controlBar);
        UiKit.SetRect(_controlBar, 52f, 38f, 204f, 12f);

        _keySummary = UiKit.CreateLabel(this, "—", new Rect2(262f, 8f, 70f, 46f), 13, UiKit.Text, HorizontalAlignment.Center);
    }

    public void UpdateInputSnapshot(float triggerRatio, float controlRatio, string keySummary)
    {
        if (!_built)
        {
            BuildUi();
        }
        _triggerBar.Ratio = Math.Clamp(triggerRatio, 0f, 1f);
        _controlBar.Ratio = Math.Clamp(controlRatio, 0f, 1f);
        var text = string.IsNullOrWhiteSpace(keySummary) ? "—" : keySummary;
        if (_keySummary.Text != text)
        {
            _keySummary.Text = text;
        }
    }
}
