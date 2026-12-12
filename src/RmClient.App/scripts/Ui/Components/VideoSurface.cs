using System;
using Godot;
using RmClient.App.Theme;

namespace RmClient.App.Ui.Components;

/// <summary>
/// Video background container. Hosts a native decoder surface (RmVideoSurface) as a full-rect child,
/// while retaining Texture2D presentation for alternative sources and a placeholder backdrop when idle.
/// Exposes the actual displayed content rectangle so the UI frame locks to the real video bounds.
/// </summary>
[Tool]
public partial class VideoSurface : Control
{
    public event Action<Rect2>? ContentRectChanged;

    private Texture2D? _texture;
    private bool _reverse;
    private Control? _native;
    private bool _live;
    private Vector2I _videoFrameSize;
    private Rect2 _contentRect;

    public Rect2 ContentRect => _contentRect;
    public Vector2I VideoFrameSize => _videoFrameSize;

    public static Rect2 ComputeFittedRect(Vector2 containerSize, Vector2 contentSize)
    {
        if (containerSize.X <= 0f || containerSize.Y <= 0f)
        {
            return new Rect2(Vector2.Zero, Vector2.Zero);
        }

        if (contentSize.X <= 0f || contentSize.Y <= 0f)
        {
            return new Rect2(Vector2.Zero, containerSize);
        }

        var scale = MathF.Min(containerSize.X / contentSize.X, containerSize.Y / contentSize.Y);
        var fitted = contentSize * scale;
        var pos = (containerSize - fitted) * 0.5f;
        return new Rect2(pos, fitted);
    }

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        ClipContents = true;
        Resized += OnResized;
        UpdateContentRect();
    }

    public override void _ExitTree()
    {
        Resized -= OnResized;
    }

    public void PresentTexture(Texture2D? texture)
    {
        _texture = texture;
        UpdateContentRect();
        QueueRedraw();
    }

    public void AttachNativeSurface(Control? surface)
    {
        if (surface is null || surface == _native)
        {
            return;
        }
        if (_native is not null && IsInstanceValid(_native))
        {
            _native.QueueFree();
        }
        _native = surface;
        _native.MouseFilter = MouseFilterEnum.Ignore;
        AddChild(_native);
        _native.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        OnResized();
    }

    public bool HasNativeSurface => _native is not null && IsInstanceValid(_native);

    public bool IsLive => _live;

    public void SetLiveState(bool live, int width, int height)
    {
        var nextSize = live && width > 0 && height > 0 ? new Vector2I(width, height) : Vector2I.Zero;
        if (_live == live && _videoFrameSize == nextSize)
        {
            return;
        }
        _live = live;
        _videoFrameSize = nextSize;
        UpdateContentRect();
        QueueRedraw();
    }

    public void SetReversed(bool value)
    {
        if (_reverse != value)
        {
            _reverse = value;
            OnResized();
            QueueRedraw();
        }
    }

    private void OnResized()
    {
        if (_native is not null && IsInstanceValid(_native))
        {
            _native.PivotOffset = Size * 0.5f;
            _native.Scale = _reverse ? new Vector2(-1, -1) : Vector2.One;
        }
        UpdateContentRect();
        QueueRedraw();
    }

    private Rect2 ComputeCurrentContentRect()
    {
        if (_live && _videoFrameSize.X > 0 && _videoFrameSize.Y > 0)
        {
            return ComputeFittedRect(Size, new Vector2(_videoFrameSize.X, _videoFrameSize.Y));
        }

        if (!_live && _texture is not null && _texture.GetWidth() > 0 && _texture.GetHeight() > 0)
        {
            return ComputeFittedRect(Size, _texture.GetSize());
        }

        return new Rect2(Vector2.Zero, Size);
    }

    private void UpdateContentRect()
    {
        var next = ComputeCurrentContentRect();
        if (MathF.Abs(_contentRect.Position.X - next.Position.X) <= 0.05f
            && MathF.Abs(_contentRect.Position.Y - next.Position.Y) <= 0.05f
            && MathF.Abs(_contentRect.Size.X - next.Size.X) <= 0.05f
            && MathF.Abs(_contentRect.Size.Y - next.Size.Y) <= 0.05f)
        {
            return;
        }

        _contentRect = next;
        ContentRectChanged?.Invoke(_contentRect);
    }

    public override void _Draw()
    {
        if (Size.X <= 0f || Size.Y <= 0f)
        {
            return;
        }
        var bounds = new Rect2(Vector2.Zero, Size);
        if (_live)
        {
            DrawRect(bounds, Colors.Black);
            return;
        }

        if (_texture is not null && _texture.GetWidth() > 0 && _texture.GetHeight() > 0)
        {
            DrawRect(bounds, Colors.Black);
            var target = _contentRect;
            if (_reverse)
            {
                target.Position += target.Size;
                target.Size = -target.Size;
            }
            DrawTextureRect(_texture, target, false);
            return;
        }

        var horizon = Size.Y * 0.49f;
        DrawPolygon(
            new[] { new Vector2(0, 0), new Vector2(Size.X, 0), new Vector2(Size.X, horizon), new Vector2(0, horizon) },
            new[] { new Color("23272f"), new Color("23272f"), new Color("15181e"), new Color("15181e") });
        DrawPolygon(
            new[] { new Vector2(0, horizon), new Vector2(Size.X, horizon), new Vector2(Size.X, Size.Y), new Vector2(0, Size.Y) },
            new[] { new Color("0b0d11"), new Color("0b0d11"), new Color("161a21"), new Color("161a21") });

        var grid = new Color(UiKit.Accent, 0.05f);
        for (var x = 0; x <= (int)Size.X; x += 96)
        {
            DrawLine(new Vector2(x, horizon), new Vector2(x, Size.Y), grid);
        }
        for (var y = (int)horizon; y <= (int)Size.Y; y += 72)
        {
            DrawLine(new Vector2(0, y), new Vector2(Size.X, y), grid);
        }

        var shade = new Color(0, 0, 0, 0.45f);
        var clear = new Color(0, 0, 0, 0f);
        var band = MathF.Min(Size.X, Size.Y) * 0.22f;
        DrawPolygon(
            new[] { new Vector2(0, 0), new Vector2(band, 0), new Vector2(band, Size.Y), new Vector2(0, Size.Y) },
            new[] { shade, clear, clear, shade });
        DrawPolygon(
            new[] { new Vector2(Size.X - band, 0), new Vector2(Size.X, 0), new Vector2(Size.X, Size.Y), new Vector2(Size.X - band, Size.Y) },
            new[] { clear, shade, shade, clear });
        DrawPolygon(
            new[] { new Vector2(0, Size.Y - band), new Vector2(Size.X, Size.Y - band), new Vector2(Size.X, Size.Y), new Vector2(0, Size.Y) },
            new[] { clear, clear, shade, shade });
    }
}
