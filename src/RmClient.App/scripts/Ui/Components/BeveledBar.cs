using System;
using Godot;
using RmClient.App.Theme;

namespace RmClient.App.Ui.Components;

/// <summary>
/// Segmented status bar for health, shields, and energy strips.
/// </summary>
[Tool]
public partial class BeveledBar : Control
{
    private bool _hasValue;
    private float _displayRatio = 1f;
    private float _trailRatio = 1f;
    private float _shieldRatio;
    private float _pulsePhase;
    private Color _tint = new("cc6a60");
    private float _ratio = 1f;
    private float _segment = 20f;
    private float _gap = 3f;

    public float DisplayRatio
    {
        get => _displayRatio;
        set
        {
            if (MathF.Abs(_displayRatio - value) < 0.0001f)
            {
                return;
            }
            _displayRatio = value;
            QueueRedraw();
        }
    }

    [Export]
    public Color Tint
    {
        get => _tint;
        set
        {
            if (_tint == value)
            {
                return;
            }
            _tint = value;
            QueueRedraw();
        }
    }

    [Export(PropertyHint.Range, "0.0,1.0")]
    public float Ratio
    {
        get => _ratio;
        set
        {
            var next = float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f;
            if (MathF.Abs(_ratio - next) < 0.0001f)
            {
                _hasValue = _hasValue || IsNodeReady();
                return;
            }
            _ratio = next;
            if (!_hasValue || !IsNodeReady() || !IsVisibleInTree())
            {
                SnapToValue();
            }
            else
            {
                UiMotion.Animate(this, new NodePath(nameof(DisplayRatio)), Variant.From(_ratio), UiMotion.ValueTime, "value");
            }
            _hasValue = IsNodeReady();
        }
    }

    [Export(PropertyHint.Range, "0.0,1.0")]
    public float ShieldRatio
    {
        get => _shieldRatio;
        set
        {
            var next = float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f;
            if (MathF.Abs(_shieldRatio - next) < 0.0001f)
            {
                return;
            }
            _shieldRatio = next;
            QueueRedraw();
        }
    }

    private bool _enableTrailingDamage;
    private bool _lowHealthAlert;
    private bool _reverse;
    private bool _invulnerable;

    [Export]
    public bool EnableTrailingDamage
    {
        get => _enableTrailingDamage;
        set
        {
            if (_enableTrailingDamage != value)
            {
                _enableTrailingDamage = value;
                SyncProcessingState();
                QueueRedraw();
            }
        }
    }

    [Export]
    public bool LowHealthAlert
    {
        get => _lowHealthAlert;
        set
        {
            if (_lowHealthAlert != value)
            {
                _lowHealthAlert = value;
                SyncProcessingState();
                QueueRedraw();
            }
        }
    }

    [Export]
    public bool Reverse
    {
        get => _reverse;
        set
        {
            if (_reverse != value)
            {
                _reverse = value;
                QueueRedraw();
            }
        }
    }

    [Export]
    public bool Invulnerable
    {
        get => _invulnerable;
        set
        {
            if (_invulnerable != value)
            {
                _invulnerable = value;
                QueueRedraw();
            }
        }
    }

    [Export]
    public float Segment
    {
        get => _segment;
        set
        {
            _segment = MathF.Max(value, 0f);
            QueueRedraw();
        }
    }

    [Export]
    public float Gap
    {
        get => _gap;
        set
        {
            _gap = MathF.Max(value, 0f);
            QueueRedraw();
        }
    }

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        Resized += QueueRedraw;
        VisibilityChanged += OnVisibilityChanged;
        SyncProcessingState();
    }

    public override void _ExitTree()
    {
        Resized -= QueueRedraw;
        VisibilityChanged -= OnVisibilityChanged;
    }

    private void SyncProcessingState()
    {
        SetProcess(_enableTrailingDamage || _lowHealthAlert);
    }

    public void SnapToValue()
    {
        UiMotion.Cancel(this, "value");
        var trailChanged = MathF.Abs(_trailRatio - _ratio) >= 0.0001f;
        DisplayRatio = _ratio;
        _trailRatio = _ratio;
        if (trailChanged)
        {
            QueueRedraw();
        }
    }

    public override void _Process(double delta)
    {
        if (!IsVisibleInTree())
        {
            return;
        }
        var needRedraw = false;
        if (EnableTrailingDamage)
        {
            if (_trailRatio < _displayRatio)
            {
                _trailRatio = _displayRatio;
            }
            else if (_trailRatio > _displayRatio)
            {
                _trailRatio = MathF.Max(_displayRatio, _trailRatio - (float)delta * 0.45f);
                needRedraw = true;
            }
        }
        if (LowHealthAlert && _displayRatio > 0f && _displayRatio < 0.2f)
        {
            _pulsePhase += (float)delta * 5f;
            needRedraw = true;
        }
        else if (_pulsePhase != 0f)
        {
            _pulsePhase = 0f;
            needRedraw = true;
        }
        if (needRedraw)
        {
            QueueRedraw();
        }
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
        if (Size.X <= 0f || Size.Y <= 0f)
        {
            return;
        }
        var fillWidth = Size.X * _displayRatio;
        var baseColor = LowHealthAlert && _displayRatio > 0f && _displayRatio < 0.2f
            ? _tint.Darkened(0.25f + 0.15f * MathF.Sin(_pulsePhase))
            : _tint;
        var fillColor = new Color(baseColor, 0.92f);
        if (_segment <= 0f || _segment <= _gap + 1f)
        {
            DrawRect(new Rect2(Vector2.Zero, Size), UiKit.Track);
            if (EnableTrailingDamage && _trailRatio > _displayRatio)
            {
                DrawSpan(fillWidth, Size.X * _trailRatio, new Color(UiKit.Gold, 0.72f));
            }
            DrawSpan(0f, fillWidth, fillColor);
        }
        else
        {
            var x = 0f;
            while (x < Size.X - 0.5f)
            {
                var cellW = MathF.Min(_segment - _gap, Size.X - x);
                var cellX = Reverse ? Size.X - x - cellW : x;
                var cell = new Rect2(cellX, 0f, cellW, Size.Y);
                DrawRect(cell, UiKit.Track);
                var start = x;
                var end = MathF.Min(x + cellW, fillWidth);
                if (EnableTrailingDamage && _trailRatio > _displayRatio)
                {
                    var trailStart = MathF.Max(start, fillWidth);
                    var trailEnd = MathF.Min(x + cellW, Size.X * _trailRatio);
                    if (trailEnd > trailStart)
                    {
                        DrawSpan(trailStart, trailEnd, new Color(UiKit.Gold, 0.72f));
                    }
                }
                if (end > start)
                {
                    DrawSpan(start, end, fillColor);
                }
                x += _segment;
            }
        }

        if (_shieldRatio > 0f)
        {
            var shieldWidth = Size.X * _shieldRatio;
            var shieldH = MathF.Max(2f, Size.Y * 0.28f);
            var shieldX = Reverse ? Size.X - shieldWidth : 0f;
            DrawRect(new Rect2(shieldX, 0f, shieldWidth, shieldH), new Color(0.82f, 0.92f, 0.98f, 0.78f));
        }

        if (Invulnerable)
        {
            DrawRect(new Rect2(new Vector2(-1f, -1f), Size + new Vector2(2f, 2f)), UiKit.Gold, false, 1.5f);
        }
    }

    private void DrawSpan(float start, float end, Color color)
    {
        if (end <= start)
        {
            return;
        }
        var rect = new Rect2(start, 0f, end - start, Size.Y);
        if (Reverse)
        {
            rect.Position = new Vector2(Size.X - end, 0f);
        }
        DrawRect(rect, color);
        DrawRect(new Rect2(rect.Position, new Vector2(rect.Size.X, MathF.Min(1f, Size.Y * 0.2f))), new Color(1f, 1f, 1f, 0.18f));
    }
}
