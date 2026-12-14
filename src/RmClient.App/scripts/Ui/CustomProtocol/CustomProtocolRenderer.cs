using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Events;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Protocol;
using RmClient.Core.State;

namespace RmClient.App.Ui.CustomProtocol;

/// <summary>
/// Incremental CanvasItem renderer for standard RoboMaster custom graphic drawing payloads
/// forwarded out of CustomByteBlockDemuxer (non-"PX"/"PV" traffic).
/// Supports layers 0..9, add/modify/delete operations, line/rect/circle/ellipse/arc/float/int/char primitives,
/// and zero child-node allocations per frame.
/// </summary>
public partial class CustomProtocolRenderer : Control, IGraphicCommandSink
{
    public const float ReferenceWidth = 1920f;
    public const float ReferenceHeight = 1080f;
    public const int MaxLayerIndex = GraphicCommandReader.MaxLayer;

    public const ushort CmdDeleteLayer = GraphicCommandReader.DeleteLayer;
    public const ushort CmdDrawOne = GraphicCommandReader.DrawOne;
    public const ushort CmdDrawTwo = GraphicCommandReader.DrawTwo;
    public const ushort CmdDrawFive = GraphicCommandReader.DrawFive;
    public const ushort CmdDrawSeven = GraphicCommandReader.DrawSeven;
    public const ushort CmdDrawChar = GraphicCommandReader.DrawChar;

    private const byte OpNone = 0;
    private const byte OpAdd = 1;
    private const byte OpModify = 2;
    private const byte OpDelete = 3;

    private const byte FigureLine = 0;
    private const byte FigureRect = 1;
    private const byte FigureCircle = 2;
    private const byte FigureEllipse = 3;
    private const byte FigureArc = 4;
    private const byte FigureFloat = 5;
    private const byte FigureInt = 6;
    private const byte FigureChar = 7;

    private const int FigureBytes = GraphicCommandReader.FigureBytes;

    private readonly GraphicLayerStore<GraphicPrimitive> _storeLayers = new();
    private IDisposable? _subscription;
    private IDisposable? _resetSubscription;
    private IDisposable? _teamSubscription;
    private TerminalStore? _store;

    public int PrimitiveCount => _storeLayers.TotalCount;

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        Resized += QueueRedraw;
    }

    public override void _ExitTree()
    {
        Resized -= QueueRedraw;
        Unbind();
    }

    public void Bind(IEventBus bus, TerminalStore? store = null)
    {
        ArgumentNullException.ThrowIfNull(bus);
        Unbind();
        _store = store;
        _subscription = bus.Subscribe<CustomGraphicPayloadReceivedEvent>(OnGraphicPayload);
        _resetSubscription = bus.Subscribe<DemoStateResetEvent>(_ => ClearAll());
        _teamSubscription = bus.Subscribe<ActiveRobotChangedEvent>(_ => QueueRedraw());
    }

    public void Unbind()
    {
        _subscription?.Dispose();
        _subscription = null;
        _resetSubscription?.Dispose();
        _resetSubscription = null;
        _teamSubscription?.Dispose();
        _teamSubscription = null;
        _store = null;
    }

    public void ClearAll()
    {
        _storeLayers.ClearAll();
        QueueRedraw();
    }

    public void ClearLayer(int layerIndex)
    {
        if (_storeLayers.ClearLayer(layerIndex))
        {
            QueueRedraw();
        }
    }

    internal bool TryGetPrimitiveText(int layer, uint nameKey, out string text)
    {
        if (layer >= 0 && layer <= MaxLayerIndex && _storeLayers.GetLayer(layer).TryGetValue(nameKey, out var primitive))
        {
            text = primitive.Text;
            return true;
        }
        text = string.Empty;
        return false;
    }

    public bool IngestPayload(ReadOnlySpan<byte> payload)
    {
        var changed = GraphicCommandReader.Apply(payload, this);
        if (changed) QueueRedraw();
        return changed;
    }

    /// <summary>
    /// Helper for tests and self-test: builds a single-figure command payload (CmdDrawOne + 15 B figure).
    /// </summary>
    public static byte[] BuildSingleFigureCommand(
        uint nameId,
        byte operateType,
        byte figureType,
        byte layer,
        byte colorId,
        ushort width,
        ushort startX,
        ushort startY,
        ushort detailsCOrRadius,
        ushort endX,
        ushort endY)
    {
        var buffer = new byte[2 + FigureBytes];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(0, 2), CmdDrawOne);
        WriteFigureStruct(
            buffer.AsSpan(2, FigureBytes),
            nameId,
            operateType,
            figureType,
            layer,
            colorId,
            0,
            0,
            width,
            startX,
            startY,
            detailsCOrRadius,
            endX,
            endY);
        return buffer;
    }

    private void OnGraphicPayload(CustomGraphicPayloadReceivedEvent e)
    {
        if (e.Payload is { Length: > 0 })
        {
            IngestPayload(e.Payload);
        }
    }

    void IGraphicCommandSink.ClearGraphics(byte? layer)
    {
        if (layer is { } index) ClearLayer(index);
        else ClearAll();
    }

    bool IGraphicCommandSink.ApplyFigure(ReadOnlySpan<byte> figure, ReadOnlySpan<byte> text)
    {
        var detailsB = (int)((BinaryPrimitives.ReadUInt32LittleEndian(figure.Slice(3, 4)) >> 23) & 0x1FFu);
        var bounded = detailsB > 0 && detailsB < text.Length ? text[..detailsB] : text;
        var end = bounded.IndexOf((byte)0);
        var decoded = Encoding.UTF8.GetString(end < 0 ? bounded : bounded[..end]);
        return ApplyPrimitive(ParseFigure(figure, decoded));
    }

    private bool ApplyPrimitive(GraphicPrimitive primitive)
    {
        if (primitive.Layer > MaxLayerIndex)
        {
            return false;
        }

        return primitive.OperateType switch
        {
            OpNone => false,
            OpDelete => _storeLayers.Delete(primitive.Layer, primitive.NameKey),
            OpAdd or OpModify => _storeLayers.TrySet(primitive.Layer, primitive.NameKey, primitive),
            _ => false,
        };
    }

    public override void _Draw()
    {
        if (Size.X <= 1f || Size.Y <= 1f)
        {
            return;
        }

        var scaleX = Size.X / ReferenceWidth;
        var scaleY = Size.Y / ReferenceHeight;
        var strokeScale = MathF.Min(scaleX, scaleY);

        for (var layerIdx = 0; layerIdx <= MaxLayerIndex; layerIdx++)
        {
            var layer = _storeLayers.GetLayer(layerIdx);
            if (layer.Count == 0)
            {
                continue;
            }

            foreach (var p in layer.Values)
            {
                DrawPrimitive(p, scaleX, scaleY, strokeScale);
            }
        }
    }

    private void DrawPrimitive(GraphicPrimitive p, float sx, float sy, float strokeScale)
    {
        var color = ResolveColor(p.ColorId);
        var width = MathF.Max(1f, p.Width * strokeScale);
        // Official RoboMaster coordinates have origin at bottom-left of 1920x1080.
        var start = new Vector2(p.StartX * sx, Size.Y - p.StartY * sy);
        var end = new Vector2(p.EndX * sx, Size.Y - p.EndY * sy);

        switch (p.FigureType)
        {
            case FigureLine:
                DrawLine(start, end, color, width, antialiased: true);
                break;

            case FigureRect:
            {
                var topLeft = new Vector2(MathF.Min(start.X, end.X), MathF.Min(start.Y, end.Y));
                var rectSize = new Vector2(MathF.Abs(end.X - start.X), MathF.Abs(end.Y - start.Y));
                DrawRect(new Rect2(topLeft, rectSize), color, filled: false, width: width);
                break;
            }

            case FigureCircle:
                DrawArc(start, MathF.Max(1f, p.DetailsC * strokeScale), 0f, Mathf.Tau, 32, color, width, antialiased: true);
                break;

            case FigureEllipse:
            {
                var rx = MathF.Max(1f, p.EndX * sx);
                var ry = MathF.Max(1f, p.EndY * sy);
                var pts = new Vector2[33];
                for (var i = 0; i <= 32; i++)
                {
                    var ang = i * Mathf.Tau / 32f;
                    pts[i] = start + new Vector2(MathF.Cos(ang) * rx, MathF.Sin(ang) * ry);
                }
                DrawPolyline(pts, color, width, antialiased: true);
                break;
            }

            case FigureArc:
            {
                var rx = MathF.Max(1f, p.EndX * sx);
                var ry = MathF.Max(1f, p.EndY * sy);
                var sweepDeg = ((int)p.DetailsB - (int)p.DetailsA) % 360;
                if (sweepDeg <= 0)
                {
                    sweepDeg += 360;
                }
                var startRad = Mathf.DegToRad(p.DetailsA - 90f);
                var endRad = startRad + Mathf.DegToRad((float)sweepDeg);
                const int segs = 24;
                var pts = new Vector2[segs + 1];
                for (var i = 0; i <= segs; i++)
                {
                    var t = i / (float)segs;
                    var ang = Mathf.Lerp(startRad, endRad, t);
                    pts[i] = start + new Vector2(MathF.Cos(ang) * rx, MathF.Sin(ang) * ry);
                }
                DrawPolyline(pts, color, width, antialiased: true);
                break;
            }

            case FigureFloat:
            {
                var value = p.RawInt32 / 1000f;
                var font = UiKit.Font();
                var fontSize = Math.Clamp((int)(p.DetailsA * strokeScale), 10, 64);
                var digits = p.DetailsB == 0 ? 3 : Math.Clamp((int)p.DetailsB, 1, 6);
                var pos = start + new Vector2(0f, font.GetAscent(fontSize));
                DrawString(font, pos, value.ToString($"F{digits}", CultureInfo.InvariantCulture), HorizontalAlignment.Left, -1, fontSize, color);
                break;
            }

            case FigureInt:
            {
                var font = UiKit.Font();
                var fontSize = Math.Clamp((int)(p.DetailsA * strokeScale), 10, 64);
                var pos = start + new Vector2(0f, font.GetAscent(fontSize));
                DrawString(font, pos, p.RawInt32.ToString(), HorizontalAlignment.Left, -1, fontSize, color);
                break;
            }

            case FigureChar:
            {
                if (!string.IsNullOrEmpty(p.Text))
                {
                    var font = UiKit.Font();
                    var fontSize = Math.Clamp((int)(p.DetailsA * strokeScale), 10, 64);
                    var pos = start + new Vector2(0f, font.GetAscent(fontSize));
                    DrawString(font, pos, p.Text, HorizontalAlignment.Left, -1, fontSize, color);
                }
                break;
            }
        }
    }

    private static GraphicPrimitive ParseFigure(ReadOnlySpan<byte> s, string text)
    {
        var nameKey = (uint)(s[0] | (s[1] << 8) | (s[2] << 16));
        var word1 = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(3, 4));
        var word2 = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(7, 4));
        var word3 = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(11, 4));

        var operateType = (byte)(word1 & 0x7u);
        var figureType = (byte)((word1 >> 3) & 0x7u);
        var layer = (byte)((word1 >> 6) & 0xFu);
        var colorId = (byte)((word1 >> 10) & 0xFu);
        var detailsA = (ushort)((word1 >> 14) & 0x1FFu);
        var detailsB = (ushort)((word1 >> 23) & 0x1FFu);

        var width = (ushort)(word2 & 0x3FFu);
        var startX = (ushort)((word2 >> 10) & 0x7FFu);
        var startY = (ushort)((word2 >> 21) & 0x7FFu);

        var detailsC = (ushort)(word3 & 0x3FFu);
        var endX = (ushort)((word3 >> 10) & 0x7FFu);
        var endY = (ushort)((word3 >> 21) & 0x7FFu);
        var rawInt32 = unchecked((int)word3);

        return new GraphicPrimitive(
            nameKey,
            operateType,
            figureType,
            layer,
            colorId,
            detailsA,
            detailsB,
            width,
            startX,
            startY,
            detailsC,
            endX,
            endY,
            rawInt32,
            text);
    }

    private static void WriteFigureStruct(
        Span<byte> dst,
        uint nameId,
        byte operateType,
        byte figureType,
        byte layer,
        byte colorId,
        ushort detailsA,
        ushort detailsB,
        ushort width,
        ushort startX,
        ushort startY,
        ushort detailsC,
        ushort endX,
        ushort endY)
    {
        dst[0] = (byte)(nameId & 0xFF);
        dst[1] = (byte)((nameId >> 8) & 0xFF);
        dst[2] = (byte)((nameId >> 16) & 0xFF);

        uint word1 = (operateType & 0x7u)
            | ((uint)(figureType & 0x7u) << 3)
            | ((uint)(layer & 0xFu) << 6)
            | ((uint)(colorId & 0xFu) << 10)
            | ((uint)(detailsA & 0x1FFu) << 14)
            | ((uint)(detailsB & 0x1FFu) << 23);

        uint word2 = (width & 0x3FFu)
            | ((uint)(startX & 0x7FFu) << 10)
            | ((uint)(startY & 0x7FFu) << 21);

        uint word3 = (detailsC & 0x3FFu)
            | ((uint)(endX & 0x7FFu) << 10)
            | ((uint)(endY & 0x7FFu) << 21);

        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(3, 4), word1);
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(7, 4), word2);
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(11, 4), word3);
    }

    private Color ResolveColor(byte colorId) => colorId switch
    {
        0 => _store?.State.ActiveTeam == TeamSide.Blue ? UiKit.Blue : UiKit.Red,
        1 => UiKit.Gold,
        2 => UiKit.Green,
        3 => UiKit.Accent,
        4 => new Color("c874d9"),
        5 => new Color("d9689a"),
        6 => UiKit.Cyan,
        7 => new Color("161c24"),
        8 => UiKit.Text,
        _ => UiKit.Blue,
    };

    private readonly record struct GraphicPrimitive(
        uint NameKey,
        byte OperateType,
        byte FigureType,
        byte Layer,
        byte ColorId,
        ushort DetailsA,
        ushort DetailsB,
        ushort Width,
        ushort StartX,
        ushort StartY,
        ushort DetailsC,
        ushort EndX,
        ushort EndY,
        int RawInt32,
        string Text);
}
