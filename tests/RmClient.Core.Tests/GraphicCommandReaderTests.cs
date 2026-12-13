using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using RmClient.Core.Protocol;
using Xunit;

namespace RmClient.Core.Tests;

public sealed class GraphicCommandReaderTests
{
    private sealed class RecordingSink : IGraphicCommandSink
    {
        public List<byte?> ClearedLayers { get; } = new();
        public List<(byte[] Figure, byte[] Text)> Figures { get; } = new();

        public void ClearGraphics(byte? layer) => ClearedLayers.Add(layer);

        public bool ApplyFigure(ReadOnlySpan<byte> figure, ReadOnlySpan<byte> text)
        {
            Figures.Add((figure.ToArray(), text.ToArray()));
            return true;
        }
    }

    private static byte[] MakeFigure(byte idByte, byte layer = 1)
    {
        var fig = new byte[GraphicCommandReader.FigureBytes];
        fig[0] = idByte;
        fig[3] = (byte)(layer << 4);
        return fig;
    }

    private static byte[] Build0xA5InteractionFrame(ushort dataCmdId, ReadOnlySpan<byte> body)
    {
        var dataLen = 6 + body.Length;
        var frame = new byte[9 + dataLen];
        frame[0] = 0xA5;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(1, 2), (ushort)dataLen);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(5, 2), GraphicCommandReader.InteractionCmdId);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(7, 2), dataCmdId);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(9, 2), 3);   // sender
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(11, 2), 103); // receiver
        body.CopyTo(frame.AsSpan(13));
        return frame;
    }

    [Fact]
    public void Apply_ThrowsOnNullSink()
    {
        var fig = MakeFigure(1);
        Assert.Throws<ArgumentNullException>(() => GraphicCommandReader.Apply(fig, null!));
    }

    [Fact]
    public void Apply_Standard0xA5InteractionSingleFigure30Bytes_DoesNotCorruptHeaderOrCrc()
    {
        var fig = MakeFigure(0x42);
        var frame = Build0xA5InteractionFrame(GraphicCommandReader.DrawOne, fig);
        Assert.Equal(30, frame.Length);

        var sink = new RecordingSink();
        Assert.True(GraphicCommandReader.Apply(frame, sink));

        Assert.Single(sink.Figures);
        Assert.Equal(0x42, sink.Figures[0].Figure[0]);
        Assert.Empty(sink.Figures[0].Text);
    }

    [Fact]
    public void Apply_Standard0xA5InteractionCharAndDeleteLayer_Succeeds()
    {
        var sink = new RecordingSink();

        var charBody = new byte[GraphicCommandReader.FigureBytes + GraphicCommandReader.TextBytes];
        MakeFigure(0x55).CopyTo(charBody, 0);
        charBody[GraphicCommandReader.FigureBytes] = (byte)'A';
        var charFrame = Build0xA5InteractionFrame(GraphicCommandReader.DrawChar, charBody);
        Assert.True(GraphicCommandReader.Apply(charFrame, sink));
        Assert.Single(sink.Figures);
        Assert.Equal(0x55, sink.Figures[0].Figure[0]);
        Assert.Equal((byte)'A', sink.Figures[0].Text[0]);

        var delFrame = Build0xA5InteractionFrame(GraphicCommandReader.DeleteLayer, [1, 3]);
        Assert.True(GraphicCommandReader.Apply(delFrame, sink));
        Assert.Equal([(byte?)3], sink.ClearedLayers);
    }

    [Fact]
    public void Apply_UnwrappedInteractionPayload_Strips4ByteRouteHeaderCorrectly()
    {
        // [data_cmd_id(2B)=0x0101][sender(2B)][receiver(2B)][figure(15B)] = 21 bytes
        var payload = new byte[2 + 4 + GraphicCommandReader.FigureBytes];
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(0, 2), GraphicCommandReader.DrawOne);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2, 2), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(4, 2), 103);
        MakeFigure(0x77).CopyTo(payload, 6);

        var sink = new RecordingSink();
        Assert.True(GraphicCommandReader.Apply(payload, sink));
        Assert.Single(sink.Figures);
        Assert.Equal(0x77, sink.Figures[0].Figure[0]);
    }

    [Fact]
    public void Apply_Malformed0x0301Frame_ReturnsFalseInsteadOfFallingBackToModulo15()
    {
        // 30 bytes starting with 0xA5 and cmdId=0x0301 but invalid dataCmdId=0x9999
        var frame = Build0xA5InteractionFrame(0x9999, MakeFigure(0x11));
        Assert.Equal(30, frame.Length);

        var sink = new RecordingSink();
        Assert.False(GraphicCommandReader.Apply(frame, sink));
        Assert.Empty(sink.Figures);
    }

    [Fact]
    public void Apply_RawFiguresStartingWithCommandIdPrefix_FallsBackToRawFigures()
    {
        // 15-byte raw figure whose first two bytes happen to equal DrawOne (0x0101 LE)
        var raw = MakeFigure(0x01);
        raw[1] = 0x01;
        Assert.Equal(GraphicCommandReader.FigureBytes, raw.Length);

        var sink = new RecordingSink();
        Assert.True(GraphicCommandReader.Apply(raw, sink));
        Assert.Single(sink.Figures);
        Assert.Equal(0x01, sink.Figures[0].Figure[0]);
        Assert.Equal(0x01, sink.Figures[0].Figure[1]);
    }

    [Fact]
    public void Apply_Oversized0xA5InteractionFrame_ReturnsFalseWithoutDoubleStrip()
    {
        // Build 0xA5 interaction frame with a 19-byte body (4B route + 15B figure) so header strip is not allowed to retry.
        var body = new byte[4 + GraphicCommandReader.FigureBytes];
        MakeFigure(0x22).CopyTo(body, 4);
        var frame = Build0xA5InteractionFrame(GraphicCommandReader.DrawOne, body);

        var sink = new RecordingSink();
        Assert.False(GraphicCommandReader.Apply(frame, sink));
        Assert.Empty(sink.Figures);
    }

    [Fact]
    public void GraphicLayerStore_CrossLayerMove_Cap256_AndAtomicRejectWhenTargetFull()
    {
        var store = new GraphicLayerStore<string>();
        Assert.True(store.TrySet(1, 0x1001u, "layer1-v1"));
        Assert.Equal(1, store.TotalCount);

        // Moving same name to layer 2 removes it from layer 1.
        Assert.True(store.TrySet(2, 0x1001u, "layer2-v1"));
        Assert.Equal(1, store.TotalCount);
        Assert.Empty(store.GetLayer(1));
        Assert.Equal("layer2-v1", store.GetLayer(2)[0x1001u]);

        // Fill layer 3 to capacity (256).
        for (uint i = 1; i <= GraphicLayerStore<string>.MaxFiguresPerLayer; i++)
        {
            Assert.True(store.TrySet(3, 0x2000u + i, $"item-{i}"));
        }
        Assert.Equal(GraphicLayerStore<string>.MaxFiguresPerLayer, store.GetLayer(3).Count);

        // Moving 0x1001u from layer 2 into full layer 3 must fail atomically without deleting layer 2.
        Assert.False(store.TrySet(3, 0x1001u, "should-fail"));
        Assert.True(store.GetLayer(2).ContainsKey(0x1001u));
        Assert.False(store.GetLayer(3).ContainsKey(0x1001u));

        // Existing key update in full layer succeeds; cross-layer delete removes moved name regardless of layer param.
        Assert.True(store.TrySet(3, 0x2001u, "updated"));
        Assert.True(store.Delete(0, 0x1001u));
        Assert.Empty(store.GetLayer(2));
        Assert.True(store.ClearLayer(3));
        Assert.Equal(0, store.TotalCount);

        // Out-of-range layers return empty dictionary without throwing.
        Assert.Empty(store.GetLayer(-1));
        Assert.Empty(store.GetLayer(GraphicCommandReader.MaxLayer + 1));
    }
}
