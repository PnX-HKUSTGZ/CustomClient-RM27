using System;
using System.Buffers.Binary;

namespace RmClient.Core.Protocol;

public interface IGraphicCommandSink
{
    void ClearGraphics(byte? layer);
    bool ApplyFigure(ReadOnlySpan<byte> figure, ReadOnlySpan<byte> text);
}

public static class GraphicCommandReader
{
    public const ushort InteractionCmdId = 0x0301;
    public const ushort DeleteLayer = 0x0100, DrawOne = 0x0101, DrawTwo = 0x0102,
        DrawFive = 0x0103, DrawSeven = 0x0104, DrawChar = 0x0110;
    public const int FigureBytes = 15, TextBytes = 30, MaxLayer = 9;
    private const int InteractionHeaderBytes = 6;
    private const int InteractionRouteHeaderBytes = 4;

    public static bool Apply(ReadOnlySpan<byte> payload, IGraphicCommandSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        if (payload.Length < 2) return false;
        if (payload[0] == 0xA5 && payload.Length >= 9)
        {
            int length = BinaryPrimitives.ReadUInt16LittleEndian(payload[1..]);
            var wrapped = BinaryPrimitives.ReadUInt16LittleEndian(payload[5..]);
            if (wrapped == InteractionCmdId)
            {
                if (length < InteractionHeaderBytes || 9 + length > payload.Length) return false;
                var dataCmdId = BinaryPrimitives.ReadUInt16LittleEndian(payload[7..]);
                if (BodyLength(dataCmdId) == 0) return false;
                return Dispatch(dataCmdId, payload.Slice(7 + InteractionHeaderBytes, length - InteractionHeaderBytes), sink, allowRouteHeader: false);
            }
            if (9 + length <= payload.Length && BodyLength(wrapped) != 0)
                return Dispatch(wrapped, payload.Slice(7, length), sink, allowRouteHeader: false);
        }
        var command = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        if (BodyLength(command) != 0 && Dispatch(command, payload[2..], sink, allowRouteHeader: true))
            return true;
        return payload.Length % FigureBytes == 0 && ApplyFigures(payload, sink);
    }

    private static int BodyLength(ushort command) => command switch
    {
        DeleteLayer => 2, DrawOne => FigureBytes, DrawTwo => 2 * FigureBytes,
        DrawFive => 5 * FigureBytes, DrawSeven => 7 * FigureBytes,
        DrawChar => FigureBytes + TextBytes, _ => 0,
    };

    private static bool Dispatch(ushort command, ReadOnlySpan<byte> body, IGraphicCommandSink sink, bool allowRouteHeader)
    {
        var length = BodyLength(command);
        if (allowRouteHeader && body.Length == length + InteractionRouteHeaderBytes)
        {
            body = body[InteractionRouteHeaderBytes..];
        }
        else if (body.Length != length)
        {
            return false;
        }
        if (command == DeleteLayer)
        {
            if (body[0] == 2) sink.ClearGraphics(null);
            else if (body[0] == 1 && body[1] <= MaxLayer) sink.ClearGraphics(body[1]);
            else return false;
            return true;
        }
        if (command == DrawChar) return sink.ApplyFigure(body[..FigureBytes], body[FigureBytes..]);
        return ApplyFigures(body, sink);
    }

    private static bool ApplyFigures(ReadOnlySpan<byte> body, IGraphicCommandSink sink)
    {
        bool changed = false;
        for (int i = 0; i < body.Length; i += FigureBytes)
            changed |= sink.ApplyFigure(body.Slice(i, FigureBytes), ReadOnlySpan<byte>.Empty);
        return changed;
    }
}
