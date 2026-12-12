using Godot;

namespace RmClient.App.Ui.Components;

/// <summary>
/// Container that locks all HUD, custom UI, and modal panels directly to VideoSurface's
/// actual displayed ContentRect without assuming a fixed aspect ratio.
/// </summary>
[Tool]
public partial class VideoViewportFrame : Control
{
    private VideoSurface? _videoSurface;

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        ClipContents = true;
        SetAnchorsPreset(LayoutPreset.TopLeft);
    }

    public override void _ExitTree()
    {
        if (_videoSurface is not null && IsInstanceValid(_videoSurface))
        {
            _videoSurface.ContentRectChanged -= ApplyContentRect;
        }
        _videoSurface = null;
    }

    public void BindVideoSurface(VideoSurface? surface)
    {
        if (_videoSurface is not null && IsInstanceValid(_videoSurface))
        {
            _videoSurface.ContentRectChanged -= ApplyContentRect;
        }
        _videoSurface = surface;
        if (_videoSurface is not null && IsInstanceValid(_videoSurface))
        {
            _videoSurface.ContentRectChanged += ApplyContentRect;
            ApplyContentRect(_videoSurface.ContentRect);
        }
    }

    public void ApplyContentRect(Rect2 contentRect)
    {
        Position = contentRect.Position;
        Size = contentRect.Size;
    }
}
