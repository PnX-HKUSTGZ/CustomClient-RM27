using RmClient.Core.Settings;
using RmClient.Transport.Protocol.Rm2027;

namespace RmClient.Transport.Mqtt;

public sealed class MqttTransportOptions
{
    public string Host { get; set; } = "192.168.12.1";
    public int Port { get; set; } = 3333;
    private string _clientId = "3";
    public string ClientId
    {
        get => _clientId;
        set => _clientId = Rm2027Ids.TryParseClientId(value, out _, out _)
            ? value.Trim()
            : throw new System.ArgumentException("Expected a valid RM2027 robot ID.", nameof(value));
    }
    public RadarWireFormat RadarWireFormat { get; set; } = RadarWireFormat.NestedMessage;
    public int KeepAliveSeconds { get; set; } = 20;
    public int ConnectTimeoutSeconds { get; set; } = 5;
    public int InitialReconnectDelayMs { get; set; } = 1000;
    public int MaxReconnectDelayMs { get; set; } = 5000;
    public bool EnableRateLimiting { get; set; } = true;

    public static MqttTransportOptions FromSettings(MqttConnectionConfig config)
    {
        System.ArgumentNullException.ThrowIfNull(config);
        return new MqttTransportOptions
        {
            Host = config.Host,
            Port = config.Port,
            ClientId = config.ClientId,
            RadarWireFormat = RadarWireFormatExtensions.Parse(config.RadarWireFormat),
        };
    }
}
