using Godot;

namespace RmClient.App.Theme;

/// <summary>
/// Per-button micro-feedback controller attached by <see cref="UiMotion.AttachButtons"/>.
/// Smoothly blends normal, hover, and pressed colors while respecting disabled state and cleaning up on exit.
/// </summary>
public partial class ButtonFeedback : Node
{
    internal BaseButton? TargetButton { get; set; }

    private StyleBoxFlat? _style;
    private Color _normal;
    private Color _normalEdge;
    private Color _hover;
    private Color _hoverEdge;
    private Color _pressed;
    private Color _pressedEdge;
    private Color _from;
    private Color _fromEdge;
    private Color _to;
    private Color _toEdge;
    private bool _hovered;
    private bool _down;
    private bool _subscribed;
    private float _blend = 1f;

    public float Blend
    {
        get => _blend;
        set
        {
            _blend = value;
            if (_style is not null)
            {
                _style.BgColor = _from.Lerp(_to, value);
                _style.BorderColor = _fromEdge.Lerp(_toEdge, value);
            }
        }
    }

    public override void _Ready()
    {
        if (TargetButton is null || !IsInstanceValid(TargetButton))
        {
            return;
        }
        var original = TargetButton.GetThemeStylebox("normal");
        if (original is not StyleBoxFlat flatOriginal || (TargetButton is Button btn && btn.Flat))
        {
            return;
        }

        _style = flatOriginal.Duplicate() as StyleBoxFlat;
        if (_style is null)
        {
            return;
        }
        _normal = _style.BgColor;
        _normalEdge = _style.BorderColor;

        var hover = TargetButton.GetThemeStylebox("hover") as StyleBoxFlat;
        var pressed = TargetButton.GetThemeStylebox("pressed") as StyleBoxFlat;
        _hover = hover?.BgColor ?? _normal.Lightened(0.12f);
        _hoverEdge = hover?.BorderColor ?? _normalEdge;
        _pressed = pressed?.BgColor ?? _hover;
        _pressedEdge = pressed?.BorderColor ?? _hoverEdge;

        foreach (var state in new[] { "normal", "hover", "pressed", "hover_pressed" })
        {
            TargetButton.AddThemeStyleboxOverride(state, _style);
        }

        TargetButton.MouseEntered += OnMouseEntered;
        TargetButton.MouseExited += OnMouseExited;
        TargetButton.ButtonDown += OnButtonDown;
        TargetButton.ButtonUp += OnButtonUp;
        TargetButton.FocusEntered += UpdateState;
        TargetButton.FocusExited += UpdateState;
        TargetButton.Toggled += OnToggled;
        TargetButton.VisibilityChanged += OnVisibilityChanged;
        _subscribed = true;
        UpdateState();
    }

    public override void _ExitTree()
    {
        UiMotion.Cancel(this, "state");
        if (_subscribed && TargetButton is not null && IsInstanceValid(TargetButton))
        {
            TargetButton.MouseEntered -= OnMouseEntered;
            TargetButton.MouseExited -= OnMouseExited;
            TargetButton.ButtonDown -= OnButtonDown;
            TargetButton.ButtonUp -= OnButtonUp;
            TargetButton.FocusEntered -= UpdateState;
            TargetButton.FocusExited -= UpdateState;
            TargetButton.Toggled -= OnToggled;
            TargetButton.VisibilityChanged -= OnVisibilityChanged;
        }
        _subscribed = false;
    }

    private void OnMouseEntered()
    {
        _hovered = true;
        UpdateState();
    }

    private void OnMouseExited()
    {
        _hovered = false;
        UpdateState();
    }

    private void OnButtonDown()
    {
        _down = true;
        UpdateState();
    }

    private void OnButtonUp()
    {
        _down = false;
        UpdateState();
    }

    private void OnToggled(bool _)
    {
        UpdateState();
    }

    private void UpdateState()
    {
        if (_style is null || TargetButton is null || !IsInstanceValid(TargetButton))
        {
            return;
        }
        UiMotion.Cancel(this, "state");
        _from = _style.BgColor;
        _fromEdge = _style.BorderColor;
        if (TargetButton.Disabled)
        {
            _hovered = false;
            _down = false;
            _to = _normal;
            _toEdge = _normalEdge;
            if (_from == _to && _fromEdge == _toEdge)
            {
                return;
            }
            Blend = 1f;
            return;
        }
        var down = _down || (TargetButton.ToggleMode && TargetButton.ButtonPressed);
        var hover = _hovered || TargetButton.HasFocus();
        _to = down ? _pressed : (hover ? _hover : _normal);
        _toEdge = down ? _pressedEdge : (hover ? _hoverEdge : _normalEdge);
        if (_from == _to && _fromEdge == _toEdge)
        {
            return;
        }
        Blend = 0f;
        UiMotion.Animate(this, new NodePath(nameof(Blend)), Variant.From(1f), UiMotion.FeedbackTime, "state");
    }

    private void OnVisibilityChanged()
    {
        if (TargetButton is null || !IsInstanceValid(TargetButton))
        {
            return;
        }
        if (TargetButton.IsVisibleInTree())
        {
            UpdateState();
            return;
        }
        UiMotion.Cancel(this, "state");
        _hovered = false;
        _down = false;
        _to = _normal;
        _toEdge = _normalEdge;
        Blend = 1f;
    }
}
