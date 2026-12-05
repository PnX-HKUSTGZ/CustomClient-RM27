using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Google.Protobuf;
using RmClient.Transport.Protocol.Custom;
using RmClient.Transport.Protocol.Rm2027;
using RmClientDown;

namespace RmClient.Transport.MultiClient;

internal sealed class RelayGraphicSnapshot : IGraphicCommandSink
{
    private readonly Dictionary<int, byte[]>?[] _layers = new Dictionary<int, byte[]>?[GraphicCommandReader.MaxLayer + 1];
    private static readonly byte[] ClearFrame = Downlink(new byte[] { 0, 1, 2, 0 });

    public bool Observe(byte[] payload)
    {
        var data = CustomByteBlock.Parser.ParseFrom(payload).Data.Span;
        return !PnxBinCodec.HasDownlinkMagic(data) && !PnxBinCodec.HasSideChannelMagic(data)
            && GraphicCommandReader.Apply(data, this);
    }

    public void ClearGraphics(byte? layer)
    {
        if (layer is { } index) _layers[index] = null;
        else Array.Clear(_layers);
    }

    public bool ApplyFigure(ReadOnlySpan<byte> figure, ReadOnlySpan<byte> text)
    {
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(figure[3..]);
        var layer = (bits >> 6) & 15;
        if (layer > GraphicCommandReader.MaxLayer) return false;
        var name = figure[0] | figure[1] << 8 | figure[2] << 16;
        switch (bits & 7)
        {
            case 3:
                _layers[layer]?.Remove(name);
                return true;
            case 1: case 2:
                var command = new byte[2 + figure.Length + text.Length];
                BinaryPrimitives.WriteUInt16LittleEndian(command, text.IsEmpty ? GraphicCommandReader.DrawOne : GraphicCommandReader.DrawChar);
                figure.CopyTo(command.AsSpan(2));
                command[5] = (byte)((command[5] & ~7) | 1);
                text.CopyTo(command.AsSpan(2 + figure.Length));
                (_layers[layer] ??= new())[name] = Downlink(command);
                return true;
            default: return false;
        }
    }

    public List<byte[]> Capture()
    {
        // A reconnecting replica may still display figures deleted while it was offline.
        var frames = new List<byte[]> { ClearFrame };
        foreach (var layer in _layers)
        {
            if (layer is not null) frames.AddRange(layer.Values);
        }
        return frames;
    }

    private static byte[] Downlink(byte[] command) => RelayProtocol.BuildFrameBytes(RelayMessageType.DownlinkFrame,
        RelayProtocol.EncodeDownlinkFrame(Rm2027Topics.CustomByteBlock,
            new CustomByteBlock { Data = ByteString.CopyFrom(command) }.ToByteArray()));
}
