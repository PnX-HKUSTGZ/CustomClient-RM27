using System;

namespace RmClient.Transport.Protocol.Rm2027;

/// <summary>
/// Wire encoding format for RadarInfoToClient.
/// </summary>
public enum RadarWireFormat
{
    NestedMessage = 0,
    FlatPackedUint32 = 1,
}

public static class RadarWireFormatExtensions
{
    public static RadarWireFormat Parse(string? value)
    {
        return string.Equals(value?.Trim(), "flat", StringComparison.OrdinalIgnoreCase)
            ? RadarWireFormat.FlatPackedUint32
            : RadarWireFormat.NestedMessage;
    }

    public static string ToCode(this RadarWireFormat format) => format switch
    {
        RadarWireFormat.FlatPackedUint32 => "flat",
        _ => "nested",
    };
}
