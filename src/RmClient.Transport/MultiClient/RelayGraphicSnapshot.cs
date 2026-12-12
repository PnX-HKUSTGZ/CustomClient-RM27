using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Google.Protobuf;
using RmClient.Core.Protocol;
using RmClient.Transport.Protocol.Custom;
using RmClient.Transport.Protocol.Rm2027;
using RmClientDown;

namespace RmClient.Transport.MultiClient;

internal sealed class RelayGraphicSnapshot : IGraphicCommandSink
{
    private readonly GraphicLayerStore<byte[]> _store = new();
    private static readonly byte[] ClearFrame = Downlink(new byte[] { 0, 1, 2, 0 });

    public bool Observe(byte[] payload)
    {
        try
        {
            var data = CustomByteBlock.Parser.ParseFrom(payload).Data.Span;
            return !PnxBinCodec.HasDownlinkMagic(data) && !PnxBinCodec.HasSideChannelMagic(data)
                && GraphicCommandReader.Apply(data, this);
        }
        catch (InvalidProtocolBufferException)
        {
            return false;
        }
    }

    public void ClearGraphics(byte? layer)
    {
        if (layer is { } index) _store.ClearLayer(index);
        else _store.ClearAll();
    }

    public bool ApplyFigure(ReadOnlySpan<byte> figure, ReadOnlySpan<byte> text)
    {
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(figure[3..]);
        var layer = (bits >> 6) & 15;
        if (layer > GraphicCommandReader.MaxLayer) return false;
        var name = (uint)(figure[0] | figure[1] << 8 | figure[2] << 16);
        switch (bits & 7)
        {
            case 3:
                _store.Delete(layer, name);
                return true;
            case 1: case 2:
                if (!_store.CanSet(layer, name))
                {
                    return false;
                }

                var command = new byte[2 + figure.Length + text.Length];
                BinaryPrimitives.WriteUInt16LittleEndian(command, text.IsEmpty ? GraphicCommandReader.DrawOne : GraphicCommandReader.DrawChar);
                figure.CopyTo(command.AsSpan(2));
                command[5] = (byte)((command[5] & ~7) | 1);
                text.CopyTo(command.AsSpan(2 + figure.Length));

                byte[] frame;
                try
                {
                    frame = Downlink(command);
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
                {
                    return false;
                }
                if (frame.Length > RelayProtocol.MaxFrameLength)
                {
                    return false;
                }

                return _store.TrySet(layer, name, frame);
            default: return false;
        }
    }

    public List<byte[]> Capture()
    {
        // A reconnecting replica may still display figures deleted while it was offline.
        var frames = new List<byte[]> { ClearFrame };
        for (var i = 0; i <= GraphicCommandReader.MaxLayer; i++)
        {
            frames.AddRange(_store.GetLayer(i).Values);
        }
        return frames;
    }

    private static byte[] Downlink(byte[] command) => RelayProtocol.BuildFrameBytes(RelayMessageType.DownlinkFrame,
        RelayProtocol.EncodeDownlinkFrame(Rm2027Topics.CustomByteBlock,
            new CustomByteBlock { Data = ByteString.CopyFrom(command) }.ToByteArray()));
}
