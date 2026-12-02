using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Google.Protobuf;
using RmClient.Core.Commands;
using RmClient.Core.State;
using RmClient.Transport.Abstractions;
using RmClient.Transport.Protocol.Rm2027;

namespace RmClient.Transport.Mqtt;

/// <summary>
/// Live RM2027 MQTT telemetry source and command transport.
/// Runs a single connection loop with exponential backoff, QoS 1 re-subscription, non-blocking uplink queue,
/// per-topic stale tracking, and main-thread event dispatching via IMainThreadDispatcher.
/// </summary>
public sealed class Rm2027MqttTelemetrySource : ITelemetrySource, ICommandTransport, IDisposable
{
    private const int PriorityQueueCapacity = 64;
    private const int StreamQueueCapacity = 16;
    private const double FreshnessCheckIntervalSeconds = 0.5;
    private const double DecodeErrorLogCooldownSeconds = 5.0;
    private const int StopDisconnectTimeoutMs = 1500;

    private readonly TerminalStore _store;
    private readonly IMainThreadDispatcher _dispatcher;
    private readonly MqttTransportOptions _options;
    private readonly IMqttClientAdapter _client;
    private readonly TopicFreshnessTracker _freshness;
    private readonly Func<double> _clockSeconds;

    private readonly object _lifecycleGate = new();
    private readonly Dictionary<string, double> _lastPublishAt = new(StringComparer.Ordinal);
    private readonly object _rateGate = new();
    private readonly Dictionary<string, double> _lastDecodeErrorLogAt = new(StringComparer.Ordinal);
    private readonly object _decodeLogGate = new();

    private CancellationTokenSource? _cts;
    private Task? _connectTask;
    private Task? _publishTask;
    private Channel<(string Topic, byte[] Payload)>? _priorityOutboundChannel;
    private Channel<(string Topic, byte[] Payload)>? _streamOutboundChannel;
    private SemaphoreSlim? _outboundSignal;
    private TaskCompletionSource<bool>? _disconnectSignal;

    private double _freshnessAccumulator;
    private long _sessionId;
    private volatile bool _isConnected;
    private volatile bool _disposed;

    private long _messagesReceived;
    private long _messagesSent;
    private long _decodeErrors;
    private long _publishErrors;

    public event Action<string, byte[]>? RawFrameObserved;

    public bool IsRunning { get; private set; }
    public bool IsPaused { get; private set; }
    public bool IsLive => true;
    public bool IsConnected => _isConnected;

    public long MessagesReceived => Interlocked.Read(ref _messagesReceived);
    public long MessagesSent => Interlocked.Read(ref _messagesSent);
    public long DecodeErrors => Interlocked.Read(ref _decodeErrors);
    public long PublishErrors => Interlocked.Read(ref _publishErrors);

    public Rm2027MqttTelemetrySource(
        TerminalStore store,
        IMainThreadDispatcher dispatcher,
        MqttTransportOptions? options = null,
        IMqttClientAdapter? clientAdapter = null,
        Func<double>? clockSeconds = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _options = options ?? new MqttTransportOptions();
        _clockSeconds = clockSeconds ?? (() => Environment.TickCount64 / 1000.0);
        _freshness = new TopicFreshnessTracker(_clockSeconds);
        _client = clientAdapter ?? new MqttNetClientAdapter();
        _client.MessageReceived += OnMessageReceived;
        _client.Disconnected += OnClientDisconnected;
    }

    public void Start()
    {
        long sessionId;
        lock (_lifecycleGate)
        {
            if (_disposed || IsRunning)
            {
                return;
            }

            IsRunning = true;
            sessionId = Interlocked.Increment(ref _sessionId);
            _freshnessAccumulator = 0.0;
            _cts = new CancellationTokenSource();
            _priorityOutboundChannel = Channel.CreateBounded<(string Topic, byte[] Payload)>(new BoundedChannelOptions(PriorityQueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
            });
            _streamOutboundChannel = Channel.CreateBounded<(string Topic, byte[] Payload)>(new BoundedChannelOptions(StreamQueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
            });
            var outboundSignal = new SemaphoreSlim(0);
            _outboundSignal = outboundSignal;

            var token = _cts.Token;
            var priorityReader = _priorityOutboundChannel.Reader;
            var streamReader = _streamOutboundChannel.Reader;
            _connectTask = Task.Run(() => RunConnectionLoopAsync(sessionId, token), CancellationToken.None);
            _publishTask = Task.Run(() => RunPublishLoopAsync(sessionId, priorityReader, streamReader, outboundSignal, token), CancellationToken.None);
        }

        PostIfSessionActive(sessionId, () =>
            _store.SetConnectionStatus($"MQTT · 连接中 ({_options.Host}:{_options.Port})", false));
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Task? connectTask;
        Task? publishTask;
        Channel<(string Topic, byte[] Payload)>? priorityChannel;
        Channel<(string Topic, byte[] Payload)>? streamChannel;
        SemaphoreSlim? outboundSignal;
        TaskCompletionSource<bool>? signal;
        long stopSessionId;

        lock (_lifecycleGate)
        {
            if (!IsRunning)
            {
                return;
            }

            IsRunning = false;
            _isConnected = false;
            stopSessionId = Interlocked.Increment(ref _sessionId);
            cts = _cts;
            connectTask = _connectTask;
            publishTask = _publishTask;
            priorityChannel = _priorityOutboundChannel;
            streamChannel = _streamOutboundChannel;
            outboundSignal = _outboundSignal;
            signal = _disconnectSignal;

            _cts = null;
            _connectTask = null;
            _publishTask = null;
            _priorityOutboundChannel = null;
            _streamOutboundChannel = null;
            _outboundSignal = null;
            _disconnectSignal = null;
        }

        lock (_rateGate)
        {
            _lastPublishAt.Clear();
        }
        lock (_decodeLogGate)
        {
            _lastDecodeErrorLogAt.Clear();
        }

        signal?.TrySetResult(true);
        priorityChannel?.Writer.TryComplete();
        streamChannel?.Writer.TryComplete();
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            using var disconnectCts = new CancellationTokenSource(StopDisconnectTimeoutMs);
            _client.DisconnectAsync(disconnectCts.Token).GetAwaiter().GetResult();
        }
        catch
        {
            // Ignore disconnect errors or timeout during shutdown.
        }

        try
        {
            Task.WhenAll(
                connectTask ?? Task.CompletedTask,
                publishTask ?? Task.CompletedTask)
                .Wait(TimeSpan.FromSeconds(3));
        }
        catch
        {
            // Ignore background shutdown exceptions.
        }

        outboundSignal?.Dispose();
        cts?.Dispose();
        var staleReset = _freshness.Reset();
        PostIfSessionActive(stopSessionId, () =>
        {
            foreach (var topic in staleReset)
            {
                _store.SetTopicStaleness(topic, false);
            }
            _store.SetConnectionStatus("MQTT · 已断开", false);
        });
    }

    public void SetPaused(bool paused)
    {
        IsPaused = paused;
    }

    public void Tick(double deltaSeconds)
    {
        if (!IsRunning || !_isConnected || !double.IsFinite(deltaSeconds) || deltaSeconds <= 0.0)
        {
            return;
        }

        _freshnessAccumulator += deltaSeconds;
        if (_freshnessAccumulator < FreshnessCheckIntervalSeconds)
        {
            return;
        }
        _freshnessAccumulator = 0.0;

        var changes = _freshness.Evaluate();
        foreach (var change in changes)
        {
            _store.SetTopicStaleness(change.Topic, change.IsStale);
        }
    }

    public CommandDispatchResult PurchaseAmmo(int amount, int caliber)
    {
        if (!Rm2027UplinkBuilder.TryBuildPurchaseAmmo(amount, caliber, out var cmd, out var error))
        {
            return new CommandDispatchResult(false, error);
        }
        return EnqueueUplink(cmd, $"已发送 {caliber} mm 补弹请求 (+{amount})");
    }

    public CommandDispatchResult RemoteExchange(RemoteExchangeKind kind)
    {
        if (!Rm2027UplinkBuilder.TryBuildRemoteExchange(kind, out var cmd, out var error))
        {
            return new CommandDispatchResult(false, error);
        }
        var label = kind == RemoteExchangeKind.Ammo ? "远程补弹" : "远程回血";
        return EnqueueUplink(cmd, $"已发送{label}请求");
    }

    public CommandDispatchResult SubmitMapMarker(NormalizedPoint position, MapMarkerKind kind, int receiverId, TeamSide activeTeam) =>
        SubmitMapMarker(position, kind, receiverId, activeTeam, 0, 0);

    public CommandDispatchResult SubmitMapMarker(
        NormalizedPoint position,
        MapMarkerKind kind,
        int receiverId,
        TeamSide activeTeam,
        int enemyId,
        int ascii)
    {
        if (!Rm2027UplinkBuilder.TryBuildMapClick(position, kind, receiverId, activeTeam, enemyId, ascii, out var cmd, out var error))
        {
            return new CommandDispatchResult(false, error);
        }
        var receiverLabel = receiverId == TerminalCommands.TeamReceiver ? "全队" : $"{receiverId} 号";
        return EnqueueUplink(cmd, $"已发送地图标点 ({kind.ToCode()} -> {receiverLabel})");
    }

    public CommandDispatchResult TriggerRune()
    {
        return EnqueueUplink(Rm2027UplinkBuilder.BuildRuneActivate(), "已发送能量机关激活指令");
    }

    public CommandDispatchResult RequestRespawn(bool paid)
    {
        return EnqueueUplink(Rm2027UplinkBuilder.BuildRespawn(paid), paid ? "已发送买活请求" : "已发送确认复活请求");
    }

    public CommandDispatchResult SendAssembly(int operation, int difficulty)
    {
        if (!Rm2027UplinkBuilder.TryBuildAssembly(operation, difficulty, out var cmd, out var error))
        {
            return new CommandDispatchResult(false, error);
        }
        return EnqueueUplink(cmd, $"已发送装配指令 (op={operation}, diff={difficulty})");
    }

    public CommandDispatchResult SendPerformanceSelection(int shooter, int chassis, int sentryControl)
    {
        if (!Rm2027UplinkBuilder.TryBuildPerformanceSelection(shooter, chassis, sentryControl, out var cmd, out var error))
        {
            return new CommandDispatchResult(false, error);
        }
        return EnqueueUplink(cmd, "已发送性能体系选择指令");
    }

    public CommandDispatchResult SendSentryControl(int commandId)
    {
        if (!Rm2027UplinkBuilder.TryBuildSentryControl(commandId, out var cmd, out var error))
        {
            return new CommandDispatchResult(false, error);
        }
        return EnqueueUplink(cmd, $"已发送哨兵控制指令 #{commandId}");
    }

    public CommandDispatchResult SendDartCommand(int targetId, bool open, bool launchConfirm)
    {
        var cmd = Rm2027UplinkBuilder.BuildDartCommand(targetId, open, launchConfirm);
        return EnqueueUplink(cmd, $"已发送飞镖指令 (target={targetId}, open={open}, launch={launchConfirm})");
    }

    public CommandDispatchResult SendKeyboardMouse(
        int mouseX,
        int mouseY,
        int mouseZ,
        bool leftDown,
        bool rightDown,
        uint keyboardValue,
        bool midDown)
    {
        if (!Rm2027UplinkBuilder.TryBuildKeyboardMouse(mouseX, mouseY, mouseZ, leftDown, rightDown, keyboardValue, midDown, out var cmd, out var error))
        {
            return new CommandDispatchResult(false, error);
        }
        return EnqueueUplink(cmd, "已发送键鼠控制");
    }

    public CommandDispatchResult SendCustomControl(byte[] data)
    {
        if (!Rm2027UplinkBuilder.TryBuildCustomControl(data, out var cmd, out var error))
        {
            return new CommandDispatchResult(false, error);
        }
        return EnqueueUplink(cmd, $"已发送自定义控制 ({data.Length} B)");
    }

    private CommandDispatchResult EnqueueUplink(IMessage message, string acceptedMessage)
    {
        if (!Rm2027Codec.TryEncodeUplink(message, out var topic, out var payload, out var error))
        {
            return new CommandDispatchResult(false, error);
        }

        var isStream = topic == Rm2027Topics.KeyboardMouseControl || topic == Rm2027Topics.CustomControl;
        Channel<(string Topic, byte[] Payload)>? targetChannel;
        SemaphoreSlim? signal;
        lock (_lifecycleGate)
        {
            if (_disposed || !IsRunning || !_isConnected)
            {
                return new CommandDispatchResult(false, "MQTT 未连接，指令未发送");
            }
            targetChannel = isStream ? _streamOutboundChannel : _priorityOutboundChannel;
            signal = _outboundSignal;
        }

        if (targetChannel is null || signal is null)
        {
            return new CommandDispatchResult(false, "MQTT 未连接，指令未发送");
        }

        if (_options.EnableRateLimiting && !TryAcquireRateLimitSlot(topic))
        {
            return new CommandDispatchResult(false, $"{topic} 发送频率超过协议上限");
        }

        if (!targetChannel.Writer.TryWrite((topic, payload)))
        {
            return new CommandDispatchResult(false, "MQTT 发送队列不可用");
        }

        try
        {
            signal.Release();
        }
        catch (ObjectDisposedException)
        {
            return new CommandDispatchResult(false, "MQTT 发送队列已关闭");
        }

        return new CommandDispatchResult(true, acceptedMessage);
    }

    private bool TryAcquireRateLimitSlot(string topic)
    {
        if (!Rm2027Topics.TryGetMetadata(topic, out var meta) || meta.MaxHz <= 0.0)
        {
            return true;
        }

        var minInterval = 1.0 / meta.MaxHz;
        var now = _clockSeconds();
        lock (_rateGate)
        {
            if (_lastPublishAt.TryGetValue(topic, out var last) && (now - last) < minInterval)
            {
                return false;
            }
            _lastPublishAt[topic] = now;
            return true;
        }
    }

    private async Task RunConnectionLoopAsync(long sessionId, CancellationToken token)
    {
        var backoffMs = Math.Max(100, _options.InitialReconnectDelayMs);
        var maxBackoffMs = Math.Max(backoffMs, _options.MaxReconnectDelayMs);

        while (!token.IsCancellationRequested && IsSessionActive(sessionId))
        {
            try
            {
                await _client.ConnectAsync(_options, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || !IsSessionActive(sessionId))
                {
                    await SafeDisconnectAsync().ConfigureAwait(false);
                    return;
                }

                backoffMs = Math.Max(100, _options.InitialReconnectDelayMs);

                var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var abortOnStop = false;
                lock (_lifecycleGate)
                {
                    if (!IsSessionActive(sessionId) || token.IsCancellationRequested)
                    {
                        abortOnStop = true;
                    }
                    else
                    {
                        _disconnectSignal = signal;
                    }
                }
                if (abortOnStop)
                {
                    await SafeDisconnectAsync().ConfigureAwait(false);
                    return;
                }

                // Subscribe to all 23 downlink topics with QoS 1; retry while still connected.
                while (!token.IsCancellationRequested && IsSessionActive(sessionId) && _client.IsConnected)
                {
                    try
                    {
                        await _client.SubscribeAllAsync(Rm2027Topics.DownlinkTopics, token).ConfigureAwait(false);
                        break;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        PostIfSessionActive(sessionId, () =>
                            _store.AppendSystemEvent($"MQTT 订阅失败，准备重试：{ex.Message}"));
                        await Task.Delay(500, token).ConfigureAwait(false);
                    }
                }

                if (token.IsCancellationRequested || !IsSessionActive(sessionId))
                {
                    await SafeDisconnectAsync().ConfigureAwait(false);
                    return;
                }

                if (!_client.IsConnected)
                {
                    continue;
                }

                _isConnected = true;
                _freshness.MarkConnected();
                PostIfSessionActive(sessionId, () =>
                {
                    _store.SetConnectionStatus($"MQTT · 已连接 ({_options.Host}:{_options.Port} · ID {_options.ClientId})", true);
                    _store.SetModuleStatus("custom_terminal", true);
                    _store.AppendSystemEvent($"MQTT 已连接 {_options.Host}:{_options.Port} (clientId={_options.ClientId})，已订阅 {Rm2027Topics.DownlinkTopics.Count} 条下行指令。");
                });

                using var reg = token.Register(() => signal.TrySetCanceled(token));
                await signal.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _isConnected = false;
                var delayMs = backoffMs;
                PostIfSessionActive(sessionId, () =>
                {
                    _store.SetConnectionStatus($"MQTT · 重连中 ({delayMs / 1000.0:F1}s)", false);
                    _store.SetModuleStatus("custom_terminal", false);
                    _store.AppendSystemEvent($"MQTT 连接失败：{ex.Message}");
                });
                try
                {
                    await Task.Delay(delayMs, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                backoffMs = Math.Min(backoffMs * 2, maxBackoffMs);
            }
        }
    }

    private async Task RunPublishLoopAsync(
        long sessionId,
        ChannelReader<(string Topic, byte[] Payload)> priorityReader,
        ChannelReader<(string Topic, byte[] Payload)> streamReader,
        SemaphoreSlim signal,
        CancellationToken token)
    {
        try
        {
            while (true)
            {
                // Drain all queued priority discrete commands before sending any stream frames.
                while (priorityReader.TryRead(out var priorityItem))
                {
                    await PublishOneAsync(sessionId, priorityItem, token).ConfigureAwait(false);
                }

                if (streamReader.TryRead(out var streamItem))
                {
                    await PublishOneAsync(sessionId, streamItem, token).ConfigureAwait(false);
                    continue;
                }

                if (priorityReader.Completion.IsCompleted && streamReader.Completion.IsCompleted)
                {
                    break;
                }

                await signal.WaitAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal cancellation on Stop().
        }
    }

    private async Task PublishOneAsync(long sessionId, (string Topic, byte[] Payload) item, CancellationToken token)
    {
        if (!_isConnected || !_client.IsConnected)
        {
            Interlocked.Increment(ref _publishErrors);
            return;
        }

        try
        {
            await _client.PublishAsync(item.Topic, item.Payload, token).ConfigureAwait(false);
            Interlocked.Increment(ref _messagesSent);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _publishErrors);
            PostIfSessionActive(sessionId, () =>
                _store.AppendSystemEvent($"MQTT 发送失败 ({item.Topic})：{ex.Message}"));
        }
    }

    private void OnMessageReceived(string topic, byte[] payload)
    {
        var sessionId = Interlocked.Read(ref _sessionId);
        if (!IsSessionActive(sessionId))
        {
            return;
        }

        Interlocked.Increment(ref _messagesReceived);
        if (!Rm2027Codec.TryDecodeDownlink(topic, payload, _options.RadarWireFormat, out var decoded, out var error)
            || decoded is null)
        {
            Interlocked.Increment(ref _decodeErrors);
            if (ShouldLogDecodeError(topic))
            {
                PostIfSessionActive(sessionId, () => _store.AppendSystemEvent($"MQTT 解码失败：{error}"));
            }
            return;
        }

        try
        {
            RawFrameObserved?.Invoke(topic, payload);
        }
        catch
        {
            // Never let a passive relay observer break MQTT downlink ingestion.
        }

        PostIfSessionActive(sessionId, () =>
        {
            _freshness.RecordReceived(topic);
            _store.SetTopicStaleness(topic, false);
            Rm2027DownlinkMapper.Apply(_store, decoded);
        });
    }

    private void OnClientDisconnected(string reason)
    {
        var sessionId = Interlocked.Read(ref _sessionId);
        _isConnected = false;
        TaskCompletionSource<bool>? signal;
        lock (_lifecycleGate)
        {
            signal = _disconnectSignal;
        }
        signal?.TrySetResult(true);

        if (!IsSessionActive(sessionId))
        {
            return;
        }

        var staleReset = _freshness.Reset();
        PostIfSessionActive(sessionId, () =>
        {
            foreach (var topic in staleReset)
            {
                _store.SetTopicStaleness(topic, false);
            }
            _store.SetConnectionStatus("MQTT · 断开重连中", false);
            _store.SetModuleStatus("custom_terminal", false);
            _store.AppendSystemEvent($"MQTT 连接断开（{reason}），准备自动重连。");
        });
    }

    private bool IsSessionActive(long sessionId) =>
        !_disposed && IsRunning && Interlocked.Read(ref _sessionId) == sessionId;

    private void PostIfSessionActive(long sessionId, Action action)
    {
        _dispatcher.Post(() =>
        {
            if (_disposed || Interlocked.Read(ref _sessionId) != sessionId)
            {
                return;
            }
            action();
        });
    }

    private bool ShouldLogDecodeError(string topic)
    {
        var now = _clockSeconds();
        lock (_decodeLogGate)
        {
            if (_lastDecodeErrorLogAt.TryGetValue(topic, out var last)
                && (now - last) < DecodeErrorLogCooldownSeconds)
            {
                return false;
            }
            _lastDecodeErrorLogAt[topic] = now;
            return true;
        }
    }

    private async Task SafeDisconnectAsync()
    {
        try
        {
            using var disconnectCts = new CancellationTokenSource(StopDisconnectTimeoutMs);
            await _client.DisconnectAsync(disconnectCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Stop();
        _client.MessageReceived -= OnMessageReceived;
        _client.Disconnected -= OnClientDisconnected;
        _client.Dispose();
    }
}
