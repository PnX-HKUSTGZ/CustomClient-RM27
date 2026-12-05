using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RmClient.Core.Commands;
using RmClient.Core.State;

namespace RmClient.Transport.MultiClient;

public enum RelayMessageType : byte
{
    Hello = 0x01,
    DownlinkFrame = 0x02,
    CommandRequest = 0x03,
    CommandResponse = 0x04,
    LeaseRequest = 0x05,
    LeaseNotice = 0x06,
    Ping = 0x07,
    Pong = 0x08,
    CommandQueued = 0x09,
    SnapshotAge = 0x0A,
}

public readonly record struct RelayFrame(RelayMessageType Type, byte[] Payload);

/// <summary>
/// Pure BinaryPrimitives length-prefixed TCP frame protocol for single-machine multi-client relay.
/// Wire layout: [int32 big-endian length (1..MaxFrameLength)][byte type][byte[length - 1] payload].
/// </summary>
public static class RelayProtocol
{
    public const int MaxFrameLength = 64 * 1024;
    internal const int DiscreteCommandLifetimeMs = 2_000;
    private const int LengthPrefixBytes = 4;

    public static byte[] BuildFrameBytes(RelayMessageType type, ReadOnlySpan<byte> payload)
    {
        var totalBodyLength = 1 + payload.Length;
        if (totalBodyLength > MaxFrameLength)
        {
            throw new InvalidOperationException($"Relay frame length {totalBodyLength} exceeds limit {MaxFrameLength}.");
        }

        var buffer = new byte[LengthPrefixBytes + totalBodyLength];
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(0, LengthPrefixBytes), totalBodyLength);
        buffer[LengthPrefixBytes] = (byte)type;
        if (!payload.IsEmpty)
        {
            payload.CopyTo(buffer.AsSpan(LengthPrefixBytes + 1));
        }
        return buffer;
    }

    public static async ValueTask WriteFrameAsync(
        Stream stream,
        RelayMessageType type,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var bytes = BuildFrameBytes(type, payload.Span);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async ValueTask<RelayFrame?> TryReadFrameAsync(Stream stream, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var header = new byte[LengthPrefixBytes];
        var firstRead = await ReadHeaderOrEofAsync(stream, header, ct).ConfigureAwait(false);
        if (!firstRead)
        {
            return null;
        }

        var bodyLength = BinaryPrimitives.ReadInt32BigEndian(header);
        if (bodyLength < 1 || bodyLength > MaxFrameLength)
        {
            throw new InvalidDataException($"Invalid relay frame length: {bodyLength}.");
        }

        var body = new byte[bodyLength];
        await ReadExactAsync(stream, body, ct).ConfigureAwait(false);
        var type = (RelayMessageType)body[0];
        var payload = bodyLength == 1 ? Array.Empty<byte>() : body.AsSpan(1).ToArray();
        return new RelayFrame(type, payload);
    }

    public static byte[] EncodeHello(string instanceId, string robotId)
    {
        var idBytes = Encoding.UTF8.GetBytes(instanceId ?? string.Empty);
        var robotBytes = Encoding.UTF8.GetBytes(robotId ?? string.Empty);
        var buffer = new byte[2 + idBytes.Length + 2 + robotBytes.Length];
        var offset = 0;
        WriteUInt16String(buffer, ref offset, idBytes);
        WriteUInt16String(buffer, ref offset, robotBytes);
        return buffer;
    }

    public static bool TryDecodeHello(ReadOnlySpan<byte> payload, out string instanceId, out string robotId)
    {
        instanceId = string.Empty;
        robotId = string.Empty;
        var offset = 0;
        if (!TryReadUInt16String(payload, ref offset, out instanceId)
            || !TryReadUInt16String(payload, ref offset, out robotId)
            || offset != payload.Length)
        {
            return false;
        }
        return !string.IsNullOrWhiteSpace(instanceId);
    }

    public static byte[] EncodeDownlinkFrame(string topic, ReadOnlySpan<byte> payload)
        => EncodeDownlinkFrame(topic, payload, 0);

    public static byte[] EncodeDownlinkFrame(string topic, ReadOnlySpan<byte> payload, int ageMs)
    {
        var topicBytes = Encoding.UTF8.GetBytes(topic ?? string.Empty);
        var hasAge = ageMs > 0;
        var buffer = new byte[2 + topicBytes.Length + 4 + payload.Length + (hasAge ? 4 : 0)];
        var offset = 0;
        WriteUInt16String(buffer, ref offset, topicBytes);
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(offset, 4), payload.Length);
        offset += 4;
        payload.CopyTo(buffer.AsSpan(offset));
        offset += payload.Length;
        if (hasAge)
        {
            BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(offset, 4), ageMs);
        }
        return buffer;
    }

    public static bool TryDecodeDownlinkFrame(ReadOnlySpan<byte> framePayload, out string topic, out byte[] rawPayload)
        => TryDecodeDownlinkFrame(framePayload, out topic, out rawPayload, out _);

    public static bool TryDecodeDownlinkFrame(ReadOnlySpan<byte> framePayload, out string topic, out byte[] rawPayload, out int ageMs)
    {
        topic = string.Empty;
        rawPayload = Array.Empty<byte>();
        ageMs = 0;
        var offset = 0;
        if (!TryReadUInt16String(framePayload, ref offset, out topic) || offset + 4 > framePayload.Length)
        {
            return false;
        }
        var len = BinaryPrimitives.ReadInt32BigEndian(framePayload.Slice(offset, 4));
        offset += 4;
        if (len < 0)
        {
            return false;
        }
        if (offset + len == framePayload.Length)
        {
            ageMs = 0;
        }
        else if (offset + len + 4 == framePayload.Length)
        {
            ageMs = Math.Max(0, BinaryPrimitives.ReadInt32BigEndian(framePayload.Slice(offset + len, 4)));
        }
        else
        {
            return false;
        }
        rawPayload = len == 0 ? Array.Empty<byte>() : framePayload.Slice(offset, len).ToArray();
        return !string.IsNullOrEmpty(topic);
    }

    public static byte[] EncodeCommandRequest(CommandEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var corrBytes = Encoding.UTF8.GetBytes(envelope.CorrelationId ?? string.Empty);
        var idemBytes = Encoding.UTF8.GetBytes(envelope.IdempotencyKey ?? string.Empty);
        var senderBytes = Encoding.UTF8.GetBytes(envelope.SenderInstanceId ?? string.Empty);
        var body = envelope.Payload ?? Array.Empty<byte>();

        var buffer = new byte[2 + corrBytes.Length + 2 + idemBytes.Length + 2 + senderBytes.Length + 1 + 8 + 4 + body.Length];
        var offset = 0;
        WriteUInt16String(buffer, ref offset, corrBytes);
        WriteUInt16String(buffer, ref offset, idemBytes);
        WriteUInt16String(buffer, ref offset, senderBytes);
        buffer[offset++] = (byte)envelope.Kind;
        BinaryPrimitives.WriteInt64BigEndian(buffer.AsSpan(offset, 8), envelope.SentAtUnixMs);
        offset += 8;
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(offset, 4), body.Length);
        offset += 4;
        if (body.Length > 0)
        {
            body.AsSpan().CopyTo(buffer.AsSpan(offset));
        }
        return buffer;
    }

    public static bool TryDecodeCommandRequest(ReadOnlySpan<byte> payload, out CommandEnvelope? envelope)
    {
        envelope = null;
        var offset = 0;
        if (!TryReadUInt16String(payload, ref offset, out var correlationId)
            || !TryReadUInt16String(payload, ref offset, out var idempotencyKey)
            || !TryReadUInt16String(payload, ref offset, out var senderInstanceId)
            || offset + 1 + 8 + 4 > payload.Length)
        {
            return false;
        }

        var kind = (RelayCommandKind)payload[offset++];
        var sentAtUnixMs = BinaryPrimitives.ReadInt64BigEndian(payload.Slice(offset, 8));
        offset += 8;
        var bodyLength = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset, 4));
        offset += 4;
        if (bodyLength < 0 || offset + bodyLength != payload.Length)
        {
            return false;
        }

        var body = bodyLength == 0 ? Array.Empty<byte>() : payload.Slice(offset, bodyLength).ToArray();
        envelope = new CommandEnvelope(correlationId, idempotencyKey, senderInstanceId, kind, body, sentAtUnixMs);
        return !string.IsNullOrWhiteSpace(senderInstanceId);
    }

    public static byte[] EncodeCommandResponse(string correlationId, bool accepted, string message)
    {
        var corrBytes = Encoding.UTF8.GetBytes(correlationId ?? string.Empty);
        var msgBytes = Encoding.UTF8.GetBytes(message ?? string.Empty);
        var buffer = new byte[2 + corrBytes.Length + 1 + 2 + msgBytes.Length];
        var offset = 0;
        WriteUInt16String(buffer, ref offset, corrBytes);
        buffer[offset++] = accepted ? (byte)1 : (byte)0;
        WriteUInt16String(buffer, ref offset, msgBytes);
        return buffer;
    }

    public static bool TryDecodeCommandResponse(
        ReadOnlySpan<byte> payload,
        out string correlationId,
        out bool accepted,
        out string message)
    {
        correlationId = string.Empty;
        accepted = false;
        message = string.Empty;
        var offset = 0;
        if (!TryReadUInt16String(payload, ref offset, out correlationId) || offset >= payload.Length)
        {
            return false;
        }
        accepted = payload[offset++] != 0;
        if (!TryReadUInt16String(payload, ref offset, out message) || offset != payload.Length)
        {
            return false;
        }
        return true;
    }

    public static byte[] EncodeLeaseRequest(string instanceId, bool acquire)
    {
        var idBytes = Encoding.UTF8.GetBytes(instanceId ?? string.Empty);
        var buffer = new byte[2 + idBytes.Length + 1];
        var offset = 0;
        WriteUInt16String(buffer, ref offset, idBytes);
        buffer[offset] = acquire ? (byte)1 : (byte)0;
        return buffer;
    }

    public static bool TryDecodeLeaseRequest(ReadOnlySpan<byte> payload, out string instanceId, out bool acquire)
    {
        instanceId = string.Empty;
        acquire = false;
        var offset = 0;
        if (!TryReadUInt16String(payload, ref offset, out instanceId) || offset + 1 != payload.Length)
        {
            return false;
        }
        acquire = payload[offset] != 0;
        return !string.IsNullOrWhiteSpace(instanceId);
    }

    public static byte[] EncodeLeaseNotice(string ownerInstanceId)
    {
        var ownerBytes = Encoding.UTF8.GetBytes(ownerInstanceId ?? string.Empty);
        var buffer = new byte[2 + ownerBytes.Length];
        var offset = 0;
        WriteUInt16String(buffer, ref offset, ownerBytes);
        return buffer;
    }

    public static bool TryDecodeLeaseNotice(ReadOnlySpan<byte> payload, out string ownerInstanceId)
    {
        ownerInstanceId = string.Empty;
        var offset = 0;
        return TryReadUInt16String(payload, ref offset, out ownerInstanceId) && offset == payload.Length;
    }

    public static byte[] EncodePurchaseAmmoPayload(int amount, int caliber)
    {
        var buffer = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(0, 4), amount);
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(4, 4), caliber);
        return buffer;
    }

    public static bool TryDecodePurchaseAmmoPayload(ReadOnlySpan<byte> payload, out int amount, out int caliber)
    {
        if (payload.Length != 8)
        {
            amount = 0;
            caliber = 0;
            return false;
        }
        amount = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(0, 4));
        caliber = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(4, 4));
        return true;
    }

    public static byte[] EncodeRemoteExchangePayload(RemoteExchangeKind kind) => new[] { (byte)kind };

    public static bool TryDecodeRemoteExchangePayload(ReadOnlySpan<byte> payload, out RemoteExchangeKind kind)
    {
        if (payload.Length != 1)
        {
            kind = default;
            return false;
        }
        kind = (RemoteExchangeKind)payload[0];
        return Enum.IsDefined(kind);
    }

    public static byte[] EncodeMapMarkerPayload(NormalizedPoint position, MapMarkerKind kind, int receiverId, TeamSide activeTeam)
    {
        var buffer = new byte[14];
        BinaryPrimitives.WriteSingleBigEndian(buffer.AsSpan(0, 4), position.X);
        BinaryPrimitives.WriteSingleBigEndian(buffer.AsSpan(4, 4), position.Y);
        buffer[8] = (byte)kind;
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(9, 4), receiverId);
        buffer[13] = (byte)activeTeam;
        return buffer;
    }

    public static byte[] EncodeMapMarkerPayload(
        NormalizedPoint position,
        MapMarkerKind kind,
        int receiverId,
        TeamSide activeTeam,
        int enemyId,
        int ascii)
    {
        var buffer = new byte[18];
        BinaryPrimitives.WriteSingleBigEndian(buffer.AsSpan(0, 4), position.X);
        BinaryPrimitives.WriteSingleBigEndian(buffer.AsSpan(4, 4), position.Y);
        buffer[8] = (byte)kind;
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(9, 4), receiverId);
        buffer[13] = (byte)activeTeam;
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(14, 2), (ushort)Math.Clamp(enemyId, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(16, 2), (ushort)Math.Clamp(ascii, 0, ushort.MaxValue));
        return buffer;
    }

    public static bool TryDecodeMapMarkerPayload(
        ReadOnlySpan<byte> payload,
        out NormalizedPoint position,
        out MapMarkerKind kind,
        out int receiverId,
        out TeamSide activeTeam) =>
        TryDecodeMapMarkerPayload(payload, out position, out kind, out receiverId, out activeTeam, out _, out _);

    public static bool TryDecodeMapMarkerPayload(
        ReadOnlySpan<byte> payload,
        out NormalizedPoint position,
        out MapMarkerKind kind,
        out int receiverId,
        out TeamSide activeTeam,
        out int enemyId,
        out int ascii)
    {
        if (payload.Length != 14 && payload.Length != 18)
        {
            position = NormalizedPoint.Zero;
            kind = default;
            receiverId = 0;
            activeTeam = default;
            enemyId = 0;
            ascii = 0;
            return false;
        }
        var x = BinaryPrimitives.ReadSingleBigEndian(payload.Slice(0, 4));
        var y = BinaryPrimitives.ReadSingleBigEndian(payload.Slice(4, 4));
        position = new NormalizedPoint(x, y);
        kind = (MapMarkerKind)payload[8];
        receiverId = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(9, 4));
        activeTeam = (TeamSide)payload[13];
        if (payload.Length == 18)
        {
            enemyId = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(14, 2));
            ascii = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(16, 2));
        }
        else
        {
            enemyId = 0;
            ascii = 0;
        }
        return Enum.IsDefined(kind) && Enum.IsDefined(activeTeam);
    }

    public static byte[] EncodeRespawnPayload(bool paid) => new[] { paid ? (byte)1 : (byte)0 };

    public static bool TryDecodeRespawnPayload(ReadOnlySpan<byte> payload, out bool paid)
    {
        if (payload.Length != 1)
        {
            paid = false;
            return false;
        }
        paid = payload[0] != 0;
        return true;
    }

    public static byte[] EncodeAssemblyPayload(int operation, int difficulty)
    {
        var buffer = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(0, 4), operation);
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(4, 4), difficulty);
        return buffer;
    }

    public static bool TryDecodeAssemblyPayload(ReadOnlySpan<byte> payload, out int operation, out int difficulty)
    {
        if (payload.Length != 8)
        {
            operation = 0;
            difficulty = 0;
            return false;
        }
        operation = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(0, 4));
        difficulty = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(4, 4));
        return true;
    }

    public static byte[] EncodePerformanceSelectionPayload(int shooter, int chassis, int sentryControl)
    {
        var buffer = new byte[12];
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(0, 4), shooter);
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(4, 4), chassis);
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(8, 4), sentryControl);
        return buffer;
    }

    public static bool TryDecodePerformanceSelectionPayload(
        ReadOnlySpan<byte> payload,
        out int shooter,
        out int chassis,
        out int sentryControl)
    {
        if (payload.Length != 12)
        {
            shooter = 0;
            chassis = 0;
            sentryControl = 0;
            return false;
        }
        shooter = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(0, 4));
        chassis = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(4, 4));
        sentryControl = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(8, 4));
        return true;
    }

    public static byte[] EncodeSentryControlPayload(int commandId)
    {
        var buffer = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buffer, commandId);
        return buffer;
    }

    public static bool TryDecodeSentryControlPayload(ReadOnlySpan<byte> payload, out int commandId)
    {
        if (payload.Length != 4)
        {
            commandId = 0;
            return false;
        }
        commandId = BinaryPrimitives.ReadInt32BigEndian(payload);
        return true;
    }

    public static byte[] EncodeDartCommandPayload(int targetId, bool open, bool launchConfirm)
    {
        var buffer = new byte[6];
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(0, 4), targetId);
        buffer[4] = open ? (byte)1 : (byte)0;
        buffer[5] = launchConfirm ? (byte)1 : (byte)0;
        return buffer;
    }

    public static bool TryDecodeDartCommandPayload(
        ReadOnlySpan<byte> payload,
        out int targetId,
        out bool open,
        out bool launchConfirm)
    {
        if (payload.Length != 6)
        {
            targetId = 0;
            open = false;
            launchConfirm = false;
            return false;
        }
        targetId = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(0, 4));
        open = payload[4] != 0;
        launchConfirm = payload[5] != 0;
        return true;
    }

    public static byte[] EncodeKeyboardMousePayload(
        int mouseX,
        int mouseY,
        int mouseZ,
        bool leftDown,
        bool rightDown,
        uint keyboardValue,
        bool midDown)
    {
        var buffer = new byte[19];
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(0, 4), mouseX);
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(4, 4), mouseY);
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(8, 4), mouseZ);
        buffer[12] = leftDown ? (byte)1 : (byte)0;
        buffer[13] = rightDown ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(14, 4), keyboardValue);
        buffer[18] = midDown ? (byte)1 : (byte)0;
        return buffer;
    }

    public static bool TryDecodeKeyboardMousePayload(
        ReadOnlySpan<byte> payload,
        out int mouseX,
        out int mouseY,
        out int mouseZ,
        out bool leftDown,
        out bool rightDown,
        out uint keyboardValue,
        out bool midDown)
    {
        if (payload.Length != 19)
        {
            mouseX = 0;
            mouseY = 0;
            mouseZ = 0;
            leftDown = false;
            rightDown = false;
            keyboardValue = 0;
            midDown = false;
            return false;
        }
        mouseX = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(0, 4));
        mouseY = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(4, 4));
        mouseZ = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(8, 4));
        leftDown = payload[12] != 0;
        rightDown = payload[13] != 0;
        keyboardValue = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(14, 4));
        midDown = payload[18] != 0;
        return true;
    }

    private static void WriteUInt16String(byte[] buffer, ref int offset, byte[] utf8Bytes)
    {
        if (utf8Bytes.Length > ushort.MaxValue)
        {
            throw new InvalidOperationException("String exceeds 65535-byte relay limit.");
        }
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(offset, 2), (ushort)utf8Bytes.Length);
        offset += 2;
        if (utf8Bytes.Length > 0)
        {
            utf8Bytes.AsSpan().CopyTo(buffer.AsSpan(offset));
            offset += utf8Bytes.Length;
        }
    }

    private static bool TryReadUInt16String(ReadOnlySpan<byte> source, ref int offset, out string value)
    {
        value = string.Empty;
        if (offset + 2 > source.Length)
        {
            return false;
        }
        var len = BinaryPrimitives.ReadUInt16BigEndian(source.Slice(offset, 2));
        offset += 2;
        if (offset + len > source.Length)
        {
            return false;
        }
        value = len == 0 ? string.Empty : Encoding.UTF8.GetString(source.Slice(offset, len));
        offset += len;
        return true;
    }

    private static async ValueTask<bool> ReadHeaderOrEofAsync(Stream stream, byte[] header, CancellationToken ct)
    {
        var total = 0;
        while (total < header.Length)
        {
            var read = await stream.ReadAsync(header.AsMemory(total), ct).ConfigureAwait(false);
            if (read == 0)
            {
                if (total == 0)
                {
                    return false;
                }
                throw new InvalidDataException("Unexpected EOF while reading relay frame header.");
            }
            total += read;
        }
        return true;
    }

    private static async ValueTask ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new InvalidDataException("Unexpected EOF while reading relay frame body.");
            }
            total += read;
        }
    }
}
