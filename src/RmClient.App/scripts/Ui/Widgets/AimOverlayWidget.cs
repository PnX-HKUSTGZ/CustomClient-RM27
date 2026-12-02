using System;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Events.Robot;
using RmClient.Core.Profiles;
using RmClient.Core.State;

namespace RmClient.App.Ui.Widgets;

/// <summary>
/// Fullscreen transparent aim-assist overlay driven directly by AimOverlayFrameReceivedEvent.
/// Fades and hides automatically after 0.5 s without a fresh frame.
/// </summary>
public partial class AimOverlayWidget : Control, IHudWidget
{
    public const double FrameTimeoutSeconds = 0.5;
    private const double FadeWindowSeconds = 0.2;

    public string WidgetId => VehicleProfileRegistry.OverlayAimBox;

    private IDisposable? _subscription;
    private AimOverlayFrame? _latestFrame;
    private double _elapsedSinceFrame = FrameTimeoutSeconds + 1.0;

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        Resized += QueueRedraw;
    }

    public override void _ExitTree()
    {
        Unbind();
    }

    public void Bind(TerminalStore store)
    {
        Unbind();
        MouseFilter = MouseFilterEnum.Ignore;
        _subscription = store.Bus.Subscribe<AimOverlayFrameReceivedEvent>(OnAimFrame);
    }

    public void Unbind()
    {
        _subscription?.Dispose();
        _subscription = null;
    }

    public override void _Process(double delta)
    {
        if (_latestFrame is null)
        {
            return;
        }

        _elapsedSinceFrame += delta;
        if (_elapsedSinceFrame >= FrameTimeoutSeconds)
        {
            _latestFrame = null;
            QueueRedraw();
            return;
        }

        if (_elapsedSinceFrame >= FrameTimeoutSeconds - FadeWindowSeconds)
        {
            QueueRedraw();
        }
    }

    private void OnAimFrame(AimOverlayFrameReceivedEvent e)
    {
        if (e.Frame.AimState == 0)
        {
            _latestFrame = null;
            _elapsedSinceFrame = FrameTimeoutSeconds + 1.0;
            QueueRedraw();
            return;
        }

        _latestFrame = e.Frame;
        _elapsedSinceFrame = 0.0;
        QueueRedraw();
    }

    public override void _Draw()
    {
        if (_latestFrame is null || Size.X <= 1f || Size.Y <= 1f)
        {
            return;
        }

        var alpha = 1.0f;
        var fadeStart = FrameTimeoutSeconds - FadeWindowSeconds;
        if (_elapsedSinceFrame > fadeStart)
        {
            alpha = Math.Clamp((float)((FrameTimeoutSeconds - _elapsedSinceFrame) / FadeWindowSeconds), 0f, 1f);
        }
        if (alpha <= 0.01f)
        {
            return;
        }

        var cx = Math.Clamp(_latestFrame.CenterXNormalized, 0f, 1f) * Size.X;
        var cy = Math.Clamp(_latestFrame.CenterYNormalized, 0f, 1f) * Size.Y;
        var w = MathF.Max(26f, Math.Clamp(_latestFrame.WidthNormalized, 0.01f, 1f) * Size.X);
        var h = MathF.Max(26f, Math.Clamp(_latestFrame.HeightNormalized, 0.01f, 1f) * Size.Y);

        var rect = new Rect2(cx - w * 0.5f, cy - h * 0.5f, w, h);
        var baseColor = _latestFrame.AimState >= 2 ? UiKit.Red : UiKit.Cyan;
        var stroke = new Color(baseColor, 0.92f * alpha);
        var fill = new Color(baseColor, 0.08f * alpha);

        DrawRect(rect, fill, filled: true);
        UiKit.DrawBrackets(this, rect, stroke, length: MathF.Min(16f, MathF.Min(w, h) * 0.35f), width: 2.0f);
        DrawCircle(new Vector2(cx, cy), 3.0f, stroke);

        var targetTag = _latestFrame.TargetId > 0 ? $"#{_latestFrame.TargetId} · " : string.Empty;
        var label = $"{targetTag}{_latestFrame.DistanceMeters:0.0} m";
        if (_latestFrame.Mpc is { } mpc)
        {
            var px = Math.Clamp(mpc.PredXNormalized, 0f, 1f) * Size.X;
            var py = Math.Clamp(mpc.PredYNormalized, 0f, 1f) * Size.Y;
            var predColor = new Color(mpc.CanFire ? UiKit.Red : UiKit.Cyan, 0.95f * alpha);
            var linkColor = new Color(mpc.CanFire ? UiKit.Gold : UiKit.Cyan, 0.55f * alpha);
            DrawDashedLine(new Vector2(cx, cy), new Vector2(px, py), linkColor, width: 1.5f, dash: 5.0f);
            const float crossSize = 8.0f;
            DrawLine(new Vector2(px - crossSize, py), new Vector2(px + crossSize, py), predColor, 2.0f);
            DrawLine(new Vector2(px, py - crossSize), new Vector2(px, py + crossSize), predColor, 2.0f);
            DrawArc(new Vector2(px, py), 4.5f, 0f, Mathf.Tau, 16, predColor, 1.5f);

            var absOmega = MathF.Abs(mpc.TargetOmegaRadPerSec);
            if (absOmega >= 1.0f)
            {
                label += $" · {absOmega:0.0} rad/s";
            }
            if (mpc.IsHighSpeedSpin)
            {
                label += " [陀螺]";
            }
        }

        DrawString(
            UiKit.Font(),
            new Vector2(rect.Position.X, MathF.Max(18f, rect.Position.Y - 6f)),
            label,
            HorizontalAlignment.Left,
            -1,
            14,
            new Color(UiKit.Text, alpha));
    }
}
