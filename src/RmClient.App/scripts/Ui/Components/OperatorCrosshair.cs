using System;
using Godot;
using RmClient.App.Theme;

namespace RmClient.App.Ui.Components;

/// <summary>
/// Central aiming reticle with four ticks, accent pip, faint range brackets, and outer heat arc.
/// </summary>
[Tool]
public partial class OperatorCrosshair : Control
{
    private static readonly Vector2[] CardinalDirections = { Vector2.Left, Vector2.Right, Vector2.Up, Vector2.Down };
    private static readonly Vector2[] DiagonalDirections =
    {
        new(-1f, -1f),
        new(1f, -1f),
        new(-1f, 1f),
        new(1f, 1f),
    };
    private const float HitFlashDuration = 0.25f;

    private bool _hasValue;
    private float _displayHeat;
    private float _heatRatio;
    private bool _showHeatRing = true;
    private bool _lowAmmoWarning;
    private float _hitFlashRemaining;
    private string _runeHintText = string.Empty;

    [Export]
    public bool LowAmmoWarning
    {
        get => _lowAmmoWarning;
        set
        {
            if (_lowAmmoWarning == value)
            {
                return;
            }
            _lowAmmoWarning = value;
            QueueRedraw();
        }
    }

    [Export]
    public bool ShowHeatRing
    {
        get => _showHeatRing;
        set
        {
            if (_showHeatRing == value)
            {
                return;
            }
            _showHeatRing = value;
            QueueRedraw();
        }
    }

    public string RuneHintText
    {
        get => _runeHintText;
        set
        {
            if (_runeHintText == value)
            {
                return;
            }
            _runeHintText = value ?? string.Empty;
            QueueRedraw();
        }
    }

    public float DisplayHeat
    {
        get => _displayHeat;
        set
        {
            if (MathF.Abs(_displayHeat - value) < 0.0001f)
            {
                return;
            }
            _displayHeat = value;
            QueueRedraw();
        }
    }

    [Export]
    public float HeatRatio
    {
        get => _heatRatio;
        set
        {
            var next = Math.Clamp(value, 0f, 1f);
            if (MathF.Abs(_heatRatio - next) < 0.0001f)
            {
                _hasValue = _hasValue || IsNodeReady();
                return;
            }
            _heatRatio = next;
            if (!_hasValue || !IsNodeReady() || !IsVisibleInTree())
            {
                SnapToValue();
            }
            else
            {
                UiMotion.Animate(this, new NodePath(nameof(DisplayHeat)), Variant.From(_heatRatio), UiMotion.ValueTime, "value");
            }
            _hasValue = IsNodeReady();
        }
    }

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SetProcess(false);
        Resized += QueueRedraw;
        VisibilityChanged += OnVisibilityChanged;
    }

    public override void _ExitTree()
    {
        Resized -= QueueRedraw;
        VisibilityChanged -= OnVisibilityChanged;
    }

    public void TriggerHitFlash()
    {
        _hitFlashRemaining = HitFlashDuration;
        SetProcess(true);
        QueueRedraw();
    }

    public override void _Process(double delta)
    {
        if (_hitFlashRemaining <= 0f)
        {
            SetProcess(false);
            return;
        }
        _hitFlashRemaining = MathF.Max(0f, _hitFlashRemaining - (float)delta);
        if (_hitFlashRemaining <= 0f)
        {
            SetProcess(false);
        }
        QueueRedraw();
    }

    public void SnapToValue()
    {
        UiMotion.Cancel(this, "value");
        DisplayHeat = _heatRatio;
    }

    private void OnVisibilityChanged()
    {
        if (!IsVisibleInTree())
        {
            SnapToValue();
        }
    }

    public override void _Draw()
    {
        var center = Size * 0.5f;
        var shade = new Color(0.02f, 0.03f, 0.045f, 0.7f);
        var hitAlpha = _hitFlashRemaining > 0f ? _hitFlashRemaining / HitFlashDuration : 0f;
        var ink = hitAlpha > 0f
            ? new Color(0.93f, 0.95f, 0.97f, 0.92f).Lerp(UiKit.Red.Lightened(0.22f), hitAlpha * 0.85f)
            : new Color(0.93f, 0.95f, 0.97f, 0.92f);

        var frame = new Rect2(center - new Vector2(150f, 96f), new Vector2(300f, 192f));
        UiKit.DrawBrackets(this, frame, new Color(1f, 1f, 1f, 0.1f), 18f, 1f);
        DrawArc(center, 20f, 0f, Mathf.Tau, 64, shade, 5f, true);
        DrawArc(center, 20f, 0f, Mathf.Tau, 64, ink, 1.8f, true);

        foreach (var direction in CardinalDirections)
        {
            DrawLine(center + direction * 36f, center + direction * 51f, shade, 5f);
            DrawLine(center + direction * 36f, center + direction * 51f, ink, 2.2f);
        }

        if (hitAlpha > 0f)
        {
            var hitColor = new Color(UiKit.Red.Lightened(0.25f), 0.9f * hitAlpha);
            foreach (var diag in DiagonalDirections)
            {
                var dir = diag.Normalized();
                DrawLine(center + dir * 24f, center + dir * 35f, hitColor, 2.4f);
            }
        }

        DrawRect(new Rect2(center - new Vector2(2.5f, 2.5f), new Vector2(5f, 5f)), UiKit.Accent);

        if (_showHeatRing)
        {
            const float ringRadius = 78f;
            const float trackWidth = 14f;
            const float fillWidth = 12f;
            const float innerRimRadius = 71f;
            const float outerRimRadius = 85f;
            const int segments = 96;
            const float startAngle = -MathF.PI / 2f;

            DrawArc(center, ringRadius, 0f, Mathf.Tau, segments, new Color(0.14f, 0.17f, 0.22f, 0.34f), trackWidth, true);

            var outerRimColor = _heatRatio >= 0.90f
                ? new Color(UiKit.Red, 0.90f)
                : new Color(0.86f, 0.90f, 0.95f, 0.24f);
            DrawArc(center, outerRimRadius, 0f, Mathf.Tau, segments, outerRimColor, 1.2f, true);
            DrawArc(center, innerRimRadius, 0f, Mathf.Tau, segments, new Color(0.86f, 0.90f, 0.95f, 0.20f), 1.2f, true);
            DrawLine(center + new Vector2(0f, -outerRimRadius), center + new Vector2(0f, -innerRimRadius), new Color(0.93f, 0.95f, 0.97f, 0.45f), 1.5f);

            if (_displayHeat > 0.001f)
            {
                var color = _displayHeat >= 0.75f
                    ? UiKit.Red
                    : (_displayHeat >= 0.5f ? UiKit.Gold : UiKit.Cyan);
                var alpha = _displayHeat >= 0.75f ? 0.94f : (_displayHeat >= 0.5f ? 0.86f : 0.78f);
                DrawArc(center, ringRadius, startAngle, startAngle + Mathf.Tau * _displayHeat, segments, new Color(color, alpha), fillWidth, true);
            }
        }

        var showOverheatWarning = _heatRatio >= 0.90f || _displayHeat >= 0.90f;
        if (showOverheatWarning)
        {
            var font = UiKit.Font();
            const string warningText = "▲ 过热警告";
            const int warningFontSize = 15;
            var warningSize = font.GetStringSize(warningText, HorizontalAlignment.Left, -1, warningFontSize);
            var pillWidth = warningSize.X + 20f;
            const float pillHeight = 24f;
            var pillRect = new Rect2(center.X - pillWidth * 0.5f, center.Y + 98f, pillWidth, pillHeight);
            DrawRect(pillRect, new Color(0.28f, 0.04f, 0.04f, 0.90f));
            DrawRect(pillRect, new Color(UiKit.Red, 0.95f), false, 1.5f);
            DrawString(
                font,
                new Vector2(center.X - warningSize.X * 0.5f, pillRect.Position.Y + 17f),
                warningText,
                HorizontalAlignment.Left,
                -1,
                warningFontSize,
                UiKit.Red.Lightened(0.28f));
        }

        if (_lowAmmoWarning)
        {
            var font = UiKit.Font();
            const string lowAmmoText = "▲ 低弹";
            const int lowAmmoFontSize = 13;
            var textSize = font.GetStringSize(lowAmmoText, HorizontalAlignment.Left, -1, lowAmmoFontSize);
            var pillWidth = textSize.X + 16f;
            const float pillHeight = 22f;
            var pillRect = new Rect2(center.X - 96f - pillWidth, center.Y - pillHeight * 0.5f, pillWidth, pillHeight);
            DrawRect(pillRect, new Color(0.24f, 0.08f, 0.04f, 0.86f));
            DrawRect(pillRect, new Color(UiKit.Gold, 0.90f), false, 1.2f);
            DrawString(
                font,
                new Vector2(pillRect.Position.X + 8f, pillRect.Position.Y + 15.5f),
                lowAmmoText,
                HorizontalAlignment.Left,
                -1,
                lowAmmoFontSize,
                UiKit.Gold.Lightened(0.22f));
        }

        if (!string.IsNullOrEmpty(_runeHintText))
        {
            var font = UiKit.Font();
            var textSize = font.GetStringSize(_runeHintText, HorizontalAlignment.Left, -1, 14);
            var hintY = showOverheatWarning ? center.Y + 140f : center.Y + 110f;
            DrawString(font, new Vector2(center.X - textSize.X * 0.5f, hintY), _runeHintText, HorizontalAlignment.Left, -1, 14, UiKit.Cyan);
        }
    }
}
