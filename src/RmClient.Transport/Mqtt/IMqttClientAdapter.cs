using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace RmClient.Transport.Mqtt;

public interface IMqttClientAdapter : IDisposable
{
    bool IsConnected { get; }

    event Action<string, byte[]>? MessageReceived;
    event Action<string>? Disconnected;

    Task ConnectAsync(MqttTransportOptions options, CancellationToken cancellationToken);
    Task DisconnectAsync(CancellationToken cancellationToken);
    Task SubscribeAllAsync(IReadOnlyList<string> topics, CancellationToken cancellationToken);
    Task PublishAsync(string topic, byte[] payload, CancellationToken cancellationToken);
}
