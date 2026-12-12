using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace RmClient.Transport.Mqtt;

/// <summary>
/// MQTTnet 5.x adapter configured strictly for RM2027 (MQTT 3.1.1, clean session, QoS 1).
/// </summary>
public sealed class MqttNetClientAdapter : IMqttClientAdapter
{
    private readonly IMqttClient _client;
    private int _disposed;

    public bool IsConnected => _client.IsConnected;

    public event Action<string, byte[]>? MessageReceived;
    public event Action<string>? Disconnected;

    public MqttNetClientAdapter()
    {
        _client = new MqttClientFactory().CreateMqttClient();
        _client.ApplicationMessageReceivedAsync += OnApplicationMessageReceivedAsync;
        _client.DisconnectedAsync += OnDisconnectedAsync;
    }

    public async Task ConnectAsync(MqttTransportOptions options, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(options);

        var clientOptions = new MqttClientOptionsBuilder()
            .WithTcpServer(options.Host, options.Port)
            .WithClientId(options.ClientId)
            .WithProtocolVersion(MqttProtocolVersion.V311)
            .WithCleanSession(true)
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(Math.Max(1, options.KeepAliveSeconds)))
            .WithTimeout(TimeSpan.FromSeconds(Math.Max(1, options.ConnectTimeoutSeconds)))
            .Build();

        var result = await _client.ConnectAsync(clientOptions, cancellationToken).ConfigureAwait(false);
        if (result.ResultCode != MqttClientConnectResultCode.Success)
        {
            throw new InvalidOperationException($"MQTT CONNACK rejected: {result.ResultCode} ({result.ReasonString})");
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_client.IsConnected)
        {
            return;
        }
        var disconnectOptions = new MqttClientDisconnectOptionsBuilder()
            .WithReason(MqttClientDisconnectOptionsReason.NormalDisconnection)
            .Build();
        await _client.DisconnectAsync(disconnectOptions, cancellationToken).ConfigureAwait(false);
    }

    public async Task SubscribeAllAsync(IReadOnlyList<string> topics, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (topics.Count == 0)
        {
            return;
        }

        var builder = new MqttClientSubscribeOptionsBuilder();
        foreach (var topic in topics)
        {
            builder.WithTopicFilter(f => f
                .WithTopic(topic)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce));
        }

        var result = await _client.SubscribeAsync(builder.Build(), cancellationToken).ConfigureAwait(false);
        foreach (var item in result.Items)
        {
            if (item.ResultCode != MqttClientSubscribeResultCode.GrantedQoS0
                && item.ResultCode != MqttClientSubscribeResultCode.GrantedQoS1
                && item.ResultCode != MqttClientSubscribeResultCode.GrantedQoS2)
            {
                throw new InvalidOperationException($"MQTT subscribe failed for {item.TopicFilter.Topic}: {item.ResultCode}");
            }
        }
    }

    public async Task PublishAsync(string topic, byte[] payload, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithRetainFlag(false)
            .Build();

        var result = await _client.PublishAsync(message, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException($"MQTT publish rejected: {result.ReasonCode} ({result.ReasonString})");
        }
    }

    private Task OnApplicationMessageReceivedAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.CompletedTask;
        }
        var topic = args.ApplicationMessage.Topic;
        var payload = args.ApplicationMessage.Payload.ToArray();
        MessageReceived?.Invoke(topic, payload);
        return Task.CompletedTask;
    }

    private Task OnDisconnectedAsync(MqttClientDisconnectedEventArgs args)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.CompletedTask;
        }
        var reason = string.IsNullOrWhiteSpace(args.ReasonString)
            ? args.Reason.ToString()
            : args.ReasonString;
        if (string.IsNullOrWhiteSpace(args.ReasonString) && args.Exception is not null)
        {
            reason = $"{reason}: {args.Exception.Message}";
        }
        Disconnected?.Invoke(reason);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _client.ApplicationMessageReceivedAsync -= OnApplicationMessageReceivedAsync;
        _client.DisconnectedAsync -= OnDisconnectedAsync;
        _client.Dispose();
    }
}
