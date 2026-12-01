using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Events;
using RmClient.Core.Events.Robot;

namespace RmClient.App.Ui.CustomProtocol;

/// <summary>
/// Incremental CanvasItem renderer for standard RoboMaster custom graphic drawing payloads
/// forwarded out of CustomByteBlockDemuxer (non-"PX"/"PV" traffic).
/// Supports layers 0..9, add/modify/delete operations, line/rect/circle/ellipse/arc/float/int/char primitives,
/// and zero child-node allocations per frame.
/// </summary>
public partial class CustomProtocolRenderer : Control
{
    public const float ReferenceWidth = 1920f;
    public const float ReferenceHeight = 1080f;
    public const int MaxLayerIndex = 9;

    public const ushort CmdDeleteLayer = 0x0100;
    public const ushort CmdDrawOne = 0x0101;
    public const ushort CmdDrawTwo = 0x0102;
    public const ushort CmdDrawFive = 0x0103;
    public const ushort CmdDrawSeven = 0x0104;
    public const ushort CmdDrawChar = 0x0110;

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

    private const int FigureBytes = 15;
    private const int CharTextBytes = 30;

    private readonly Dictionary<uint, GraphicPrimitive>[] _layers = CreateLayerArray();
    private IDisposable? _subscription;

    public int PrimitiveCount
    {
        get
        {
            var total = 0;
            foreach (var layer in _layers)
            {
                total += layer.Count;
            }
            return total;
        }
    }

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

    public void Bind(IEventBus bus)
    {
        ArgumentNullException.ThrowIfNull(bus);
        Unbind();
        _subscription = bus.Subscribe<CustomGraphicPayloadReceivedEvent>(OnGraphicPayload);
    }

    public void Unbind()
    {
        _subscription?.Dispose();
        _subscription = null;
    }

    public void ClearAll()
    {
        foreach (var layer in _layers)
        {
            layer.Clear();
        }
        QueueRedraw();
    }

    public void ClearLayer(int layerIndex)
    {
        if (layerIndex is < 0 or > MaxLayerIndex)
        {
            return;
        }
        if (_layers[layerIndex].Count > 0)
        {
            _layers[layerIndex].Clear();
            QueueRedraw();
        }
    }

    public bool IngestPayload(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 2)
        {
            return false;
        }

        // Unwrap optional 0xA5 SOF header or raw RoboMaster sub-cmd_id frame.
        var span = payload;
        if (span[0] == 0xA5 && span.Length >= 9)
        {
            var dataLen = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(1, 2));
            if (5 + 2 + dataLen + 2 <= span.Length)
            {
                var subCmdId = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(5, 2));
                if (IsSupportedDataCmd(subCmdId))
                {
                    var body = span.Slice(7, dataLen);
                    // Skip 6-byte interaction header (data_cmd_id, sender_id, receiver_id) if present inside data.
                    return DispatchCommand(subCmdId, body);
                }
            }
        }

        var cmdId = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(0, 2));
        if (IsSupportedDataCmd(cmdId))
        {
            return DispatchCommand(cmdId, span.Slice(2));
        }

        // Also support standard interaction payload prefixed with [data_cmd_id(2), sender_id(2), receiver_id(2)]
        if (span.Length >= 8)
        {
            var interactionCmd = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(0, 2));
            if (IsSupportedDataCmd(interactionCmd))
            {
                return DispatchCommand(interactionCmd, span.Slice(6));
            }
        }

        // Fallback: raw 15-byte figure structs directly packed without command header.
        if (span.Length % FigureBytes == 0)
        {
            return ApplyFigures(span, span.Length / FigureBytes);
        }

        return false;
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

    private bool DispatchCommand(ushort cmdId, ReadOnlySpan<byte> body)
    {
        // Strip optional 6-byte [data_cmd(2), sender(2), receiver(2)] envelope if body starts with interaction header.
        if (cmdId == CmdDeleteLayer && body.Length == 8)
        {
            body = body.Slice(6, 2);
        }
        else if (cmdId == CmdDrawOne && body.Length == 6 + FigureBytes)
        {
            body = body.Slice(6);
        }
        else if (cmdId == CmdDrawTwo && body.Length == 6 + FigureBytes * 2)
        {
            body = body.Slice(6);
        }
        else if (cmdId == CmdDrawFive && body.Length == 6 + FigureBytes * 5)
        {
            body = body.Slice(6);
        }
        else if (cmdId == CmdDrawSeven && body.Length == 6 + FigureBytes * 7)
        {
            body = body.Slice(6);
        }
        else if (cmdId == CmdDrawChar && body.Length == 6 + FigureBytes + CharTextBytes)
        {
            body = body.Slice(6);
        }

        switch (cmdId)
        {
            case CmdDeleteLayer:
                if (body.Length < 2)
                {
                    return false;
                }
                if (body[0] == 2)
                {
                    ClearAll();
                    return true;
                }
                if (body[0] == 1)
                {
                    ClearLayer(body[1]);
                    return true;
                }
                return false;

            case CmdDrawOne:
                return ApplyFigures(body, 1);

            case CmdDrawTwo:
                return ApplyFigures(body, 2);

            case CmdDrawFive:
                return ApplyFigures(body, 5);

            case CmdDrawSeven:
                return ApplyFigures(body, 7);

            case CmdDrawChar:
                return ApplyCharFigure(body);

            default:
                return false;
        }
    }

    private bool ApplyFigures(ReadOnlySpan<byte> data, int count)
    {
        if (data.Length < count * FigureBytes)
        {
            return false;
        }

        var changed = false;
        for (var i = 0; i < count; i++)
        {
            var primitive = ParseFigure(data.Slice(i * FigureBytes, FigureBytes), text: string.Empty);
            changed |= ApplyPrimitive(primitive);
        }

        if (changed)
        {
            QueueRedraw();
        }
        return changed;
    }

    private bool ApplyCharFigure(ReadOnlySpan<byte> data)
    {
        if (data.Length < FigureBytes + CharTextBytes)
        {
            return false;
        }

        var textSlice = data.Slice(FigureBytes, CharTextBytes);
        var zeroIdx = textSlice.IndexOf((byte)0);
        if (zeroIdx >= 0)
        {
            textSlice = textSlice.Slice(0, zeroIdx);
        }
        var text = Encoding.UTF8.GetString(textSlice);
        var primitive = ParseFigure(data.Slice(0, FigureBytes), text);
        if (ApplyPrimitive(primitive))
        {
            QueueRedraw();
            return true;
        }
        return false;
    }

    private bool ApplyPrimitive(GraphicPrimitive primitive)
    {
        if (primitive.Layer > MaxLayerIndex)
        {
            return false;
        }

        var layer = _layers[primitive.Layer];
        switch (primitive.OperateType)
        {
            case OpNone:
                return false;
            case OpDelete:
                return layer.Remove(primitive.NameKey);
            case OpAdd:
            case OpModify:
                layer[primitive.NameKey] = primitive;
                return true;
            default:
                return false;
        }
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
            var layer = _layers[layerIdx];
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
                var startRad = Mathf.DegToRad(p.DetailsA - 90f);
                var endRad = Mathf.DegToRad(p.DetailsB - 90f);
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
                var fontSize = Math.Clamp((int)(p.DetailsA * strokeScale), 10, 64);
                var digits = Math.Clamp((int)p.DetailsB, 0, 6);
                DrawString(UiKit.Font(), start, value.ToString($"F{digits}"), HorizontalAlignment.Left, -1, fontSize, color);
                break;
            }

            case FigureInt:
            {
                var fontSize = Math.Clamp((int)(p.DetailsA * strokeScale), 10, 64);
                DrawString(UiKit.Font(), start, p.RawInt32.ToString(), HorizontalAlignment.Left, -1, fontSize, color);
                break;
            }

            case FigureChar:
            {
                if (!string.IsNullOrEmpty(p.Text))
                {
                    var fontSize = Math.Clamp((int)(p.DetailsA * strokeScale), 10, 64);
                    DrawString(UiKit.Font(), start, p.Text, HorizontalAlignment.Left, -1, fontSize, color);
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

    private static bool IsSupportedDataCmd(ushort cmdId) =>
        cmdId is CmdDeleteLayer or CmdDrawOne or CmdDrawTwo or CmdDrawFive or CmdDrawSeven or CmdDrawChar;

    private static Color ResolveColor(byte colorId) => colorId switch
    {
        0 => UiKit.Red,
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

    private static Dictionary<uint, GraphicPrimitive>[] CreateLayerArray()
    {
        var arr = new Dictionary<uint, GraphicPrimitive>[MaxLayerIndex + 1];
        for (var i = 0; i < arr.Length; i++)
        {
            arr[i] = new Dictionary<uint, GraphicPrimitive>();
        }
        return arr;
    }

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
