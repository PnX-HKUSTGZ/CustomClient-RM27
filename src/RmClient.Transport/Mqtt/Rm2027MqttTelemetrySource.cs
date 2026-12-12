using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Google.Protobuf;
using RmClient.Core.Commands;
using RmClient.Core.Events.Commands;
using RmClient.Core.State;
using RmClient.Transport.Abstractions;
using RmClient.Transport.MultiClient;
using RmClient.Transport.Protocol.Rm2027;

namespace RmClient.Transport.Mqtt;

/// <summary>
/// Live RM2027 MQTT telemetry source and command transport.
/// Runs a single connection loop with exponential backoff, QoS 1 re-subscription, non-blocking uplink queue,
/// per-topic stale tracking, and main-thread event dispatching via IMainThreadDispatcher.
/// </summary>
public sealed class Rm2027MqttTelemetrySource : ITelemetrySource, ICommandTransport, IRelayCommandPublisher, IDisposable, IAsyncDisposable
{
    private const int PriorityQueueCapacity = 64;
    private const int StreamQueueCapacity = 16;
    private const double FreshnessCheckIntervalSeconds = 0.5;
    private const double TopicErrorLogCooldownSeconds = 5.0;
    private const int StopDisconnectTimeoutMs = 1500;
    private const int InitialReleaseRetryDelayMs = 50;
    private const int MaxReleaseRetryDelayMs = 1000;

    private readonly TerminalStore _store;
    private readonly IMainThreadDispatcher _dispatcher;
    private readonly MqttTransportOptions _options;
    private readonly IMqttClientAdapter _client;
    private readonly UplinkCommands _commands;
    private readonly TopicFreshnessTracker _freshness;
    private readonly Func<double> _clockSeconds;

    private readonly object _lifecycleGate = new();
    private readonly Dictionary<string, double> _lastPublishAt = new(StringComparer.Ordinal);
    private readonly object _rateGate = new();
    private readonly Dictionary<string, double> _lastDecodeErrorLogAt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _lastStreamPublishErrorLogAt = new(StringComparer.Ordinal);
    private readonly object _diagnosticLogGate = new();

    private readonly record struct OutboundItem(
        string Topic,
        byte[] Payload,
        bool IsDiscrete,
        bool IsKeyboardFrame,
        bool IsReleaseFrame,
        long KeyboardEpoch,
        long ConnectionGeneration,
        string Label,
        RelayCommandPublication? Publication);

    private CancellationTokenSource? _cts;
    private Task? _connectTask;
    private Task? _publishTask;
    private Channel<OutboundItem>? _priorityOutboundChannel;
    private Channel<OutboundItem>? _keyboardStreamChannel;
    private Channel<OutboundItem>? _customStreamChannel;
    private Channel<bool>? _outboundSignal;
    private TaskCompletionSource<bool>? _disconnectSignal;
    private byte[]? _pendingReleasePayload;
    private long _pendingReleaseEpoch;
    private long _pendingReleaseNextRetryAtMs;
    private int _pendingReleaseRetryDelayMs;
    private bool _connectionAcceptingMessages;

    private double _freshnessAccumulator;
    private long _sessionId;
    private long _connectionGeneration;
    private long _keyboardReleaseEpoch;
    private volatile bool _isConnected;
    private int _disposed;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private long _messagesReceived;
    private long _messagesSent;
    private long _decodeErrors;
    private long _publishErrors;
    private long _streamDropped;

    private volatile bool _isRunning;

    public event Action<string, byte[]>? RawFrameObserved;

    public bool IsRunning
    {
        get => _isRunning;
        private set => _isRunning = value;
    }
    // Live MQTT mode ignores pause because match timing is owned by the referee server.
    public bool IsPaused { get; private set; }
    public bool IsLive => true;
    public bool IsConnected => _isConnected;

    public long MessagesReceived => Interlocked.Read(ref _messagesReceived);
    public long MessagesSent => Interlocked.Read(ref _messagesSent);
    public long DecodeErrors => Interlocked.Read(ref _decodeErrors);
    public long PublishErrors => Interlocked.Read(ref _publishErrors);
    public long StreamDropped => Interlocked.Read(ref _streamDropped);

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
        _commands = new UplinkCommands((message, label) => EnqueueUplink(message, label, null));
        _client.MessageReceived += OnMessageReceived;
        _client.Disconnected += OnClientDisconnected;
    }

    public void Start()
    {
        long sessionId;
        lock (_lifecycleGate)
        {
            if (IsDisposed || IsRunning)
            {
                return;
            }

            IsRunning = true;
            sessionId = Interlocked.Increment(ref _sessionId);
            _freshnessAccumulator = 0.0;
            _cts = new CancellationTokenSource();
            _priorityOutboundChannel = Channel.CreateBounded<OutboundItem>(new BoundedChannelOptions(PriorityQueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
            });
            _keyboardStreamChannel = Channel.CreateBounded<OutboundItem>(
                new BoundedChannelOptions(StreamQueueCapacity)
                {
                    SingleReader = true,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.DropOldest,
                },
                itemDropped: _ => Interlocked.Increment(ref _streamDropped));
            _customStreamChannel = Channel.CreateBounded<OutboundItem>(
                new BoundedChannelOptions(StreamQueueCapacity)
                {
                    SingleReader = true,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.DropOldest,
                },
                itemDropped: _ => Interlocked.Increment(ref _streamDropped));
            var outboundSignal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropWrite,
            });
            _outboundSignal = outboundSignal;
            _pendingReleasePayload = null;
            _pendingReleaseEpoch = 0;
            _pendingReleaseNextRetryAtMs = 0;
            _pendingReleaseRetryDelayMs = 0;
            _connectionAcceptingMessages = false;

            var token = _cts.Token;
            var priorityReader = _priorityOutboundChannel.Reader;
            var keyboardReader = _keyboardStreamChannel.Reader;
            var customReader = _customStreamChannel.Reader;
            _connectTask = Task.Run(() => RunConnectionLoopAsync(sessionId, token), CancellationToken.None);
            _publishTask = Task.Run(
                () => RunPublishLoopAsync(sessionId, priorityReader, keyboardReader, customReader, outboundSignal, token),
                CancellationToken.None);
        }

        PostIfSessionActive(sessionId, () =>
            _store.SetConnectionStatus($"MQTT · 连接中 ({_options.Host}:{_options.Port})", false));
    }

    public void Stop()
    {
        if (!BeginStopCore(out var cts, out var shutdownTask, out var stopSessionId))
        {
            return;
        }

        var exitedInTime = false;
        try
        {
            exitedInTime = shutdownTask.Wait(TimeSpan.FromMilliseconds(StopDisconnectTimeoutMs));
        }
        catch
        {
            // Ignore background shutdown exceptions.
        }

        if (!exitedInTime)
        {
            try
            {
                using var disconnectCts = new CancellationTokenSource(500);
                _client.DisconnectAsync(disconnectCts.Token).GetAwaiter().GetResult();
            }
            catch
            {
                // Ignore disconnect errors or timeout during fallback shutdown.
            }
            try
            {
                exitedInTime = shutdownTask.Wait(TimeSpan.FromMilliseconds(StopDisconnectTimeoutMs));
            }
            catch
            {
            }
        }

        if (exitedInTime)
        {
            cts?.Dispose();
        }
        else if (cts is not null)
        {
            _ = shutdownTask.ContinueWith(
                _ => cts.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        PostIfSessionActive(stopSessionId, () =>
        {
            ReconcileStoreStaleness();
            _store.SetConnectionStatus("MQTT · 已断开", false);
        });
    }

    private bool BeginStopCore(
        out CancellationTokenSource? cts,
        out Task shutdownTask,
        out long stopSessionId)
    {
        Task? connectTask;
        Task? publishTask;
        Channel<OutboundItem>? priorityChannel;
        Channel<OutboundItem>? keyboardChannel;
        Channel<OutboundItem>? customChannel;
        Channel<bool>? outboundSignal;
        TaskCompletionSource<bool>? signal;

        lock (_lifecycleGate)
        {
            if (!IsRunning)
            {
                cts = null;
                shutdownTask = Task.CompletedTask;
                stopSessionId = 0;
                return false;
            }

            IsRunning = false;
            _isConnected = false;
            _connectionAcceptingMessages = false;
            stopSessionId = Interlocked.Increment(ref _sessionId);
            Interlocked.Increment(ref _connectionGeneration);
            cts = _cts;
            connectTask = _connectTask;
            publishTask = _publishTask;
            priorityChannel = _priorityOutboundChannel;
            keyboardChannel = _keyboardStreamChannel;
            customChannel = _customStreamChannel;
            outboundSignal = _outboundSignal;
            signal = _disconnectSignal;

            _cts = null;
            _connectTask = null;
            _publishTask = null;
            _priorityOutboundChannel = null;
            _keyboardStreamChannel = null;
            _customStreamChannel = null;
            _outboundSignal = null;
            _disconnectSignal = null;
            _pendingReleasePayload = null;
            _pendingReleaseEpoch = 0;
            _pendingReleaseNextRetryAtMs = 0;
            _pendingReleaseRetryDelayMs = 0;
        }

        lock (_rateGate)
        {
            _lastPublishAt.Clear();
        }
        lock (_diagnosticLogGate)
        {
            _lastDecodeErrorLogAt.Clear();
            _lastStreamPublishErrorLogAt.Clear();
        }

        signal?.TrySetResult(true);
        priorityChannel?.Writer.TryComplete();
        keyboardChannel?.Writer.TryComplete();
        customChannel?.Writer.TryComplete();
        outboundSignal?.Writer.TryComplete();
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _freshness.Reset();
        shutdownTask = Task.WhenAll(
            connectTask ?? Task.CompletedTask,
            publishTask ?? Task.CompletedTask);
        return true;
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

    public CommandDispatchResult PurchaseAmmo(int amount, int caliber) => _commands.PurchaseAmmo(amount, caliber);
    public CommandDispatchResult RemoteExchange(RemoteExchangeKind kind) => _commands.RemoteExchange(kind);
    public CommandDispatchResult SubmitMapMarker(NormalizedPoint position, MapMarkerKind kind, int receiverId, TeamSide activeTeam) =>
        _commands.SubmitMapMarker(position, kind, receiverId, activeTeam);

    public CommandDispatchResult SubmitMapMarker(
        NormalizedPoint position, MapMarkerKind kind, int receiverId, TeamSide activeTeam, int enemyId, int ascii) =>
        _commands.SubmitMapMarker(position, kind, receiverId, activeTeam, enemyId, ascii);

    public CommandDispatchResult TriggerRune() => _commands.TriggerRune();
    public CommandDispatchResult RequestRespawn(bool paid) => _commands.RequestRespawn(paid);
    public CommandDispatchResult SendAssembly(int operation, int difficulty) => _commands.SendAssembly(operation, difficulty);
    public CommandDispatchResult SendPerformanceSelection(int shooter, int chassis, int sentryControl) =>
        _commands.SendPerformanceSelection(shooter, chassis, sentryControl);

    public CommandDispatchResult SendSentryControl(int commandId) => _commands.SendSentryControl(commandId);
    public CommandDispatchResult SendDartCommand(int targetId, bool open, bool launchConfirm) =>
        _commands.SendDartCommand(targetId, open, launchConfirm);

    public CommandDispatchResult SendKeyboardMouse(
        int mouseX, int mouseY, int mouseZ, bool leftDown, bool rightDown, uint keyboardValue, bool midDown) =>
        _commands.SendKeyboardMouse(mouseX, mouseY, mouseZ, leftDown, rightDown, keyboardValue, midDown);

    public CommandDispatchResult SendCustomControl(byte[] data) => _commands.SendCustomControl(data);

    ICommandTransport IRelayCommandPublisher.CreateCommandTransport(RelayCommandPublication publication) =>
        new UplinkCommands((message, label) => EnqueueUplink(message, label, publication));

    private sealed class UplinkCommands(Func<IMessage, string, CommandDispatchResult> enqueue) : ICommandTransport
    {
        public bool IsLive => true;

        public CommandDispatchResult PurchaseAmmo(int amount, int caliber)
        {
            if (!Rm2027UplinkBuilder.TryBuildPurchaseAmmo(amount, caliber, out var cmd, out var error))
            {
                return new CommandDispatchResult(false, error);
            }
            return enqueue(cmd, $"{caliber} mm 补弹请求 (+{amount})");
        }

        public CommandDispatchResult RemoteExchange(RemoteExchangeKind kind)
        {
            if (!Rm2027UplinkBuilder.TryBuildRemoteExchange(kind, out var cmd, out var error))
            {
                return new CommandDispatchResult(false, error);
            }
            var label = kind == RemoteExchangeKind.Ammo ? "远程补弹" : "远程回血";
            return enqueue(cmd, $"{label}请求");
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
            return enqueue(cmd, $"地图标点 ({kind.ToCode()} -> {receiverLabel})");
        }

        public CommandDispatchResult TriggerRune()
        {
            return enqueue(Rm2027UplinkBuilder.BuildRuneActivate(), "能量机关激活指令");
        }

        public CommandDispatchResult RequestRespawn(bool paid)
        {
            return enqueue(Rm2027UplinkBuilder.BuildRespawn(paid), paid ? "买活请求" : "确认复活请求");
        }

        public CommandDispatchResult SendAssembly(int operation, int difficulty)
        {
            if (!Rm2027UplinkBuilder.TryBuildAssembly(operation, difficulty, out var cmd, out var error))
            {
                return new CommandDispatchResult(false, error);
            }
            return enqueue(cmd, $"装配指令 (op={operation}, diff={difficulty})");
        }

        public CommandDispatchResult SendPerformanceSelection(int shooter, int chassis, int sentryControl)
        {
            if (!Rm2027UplinkBuilder.TryBuildPerformanceSelection(shooter, chassis, sentryControl, out var cmd, out var error))
            {
                return new CommandDispatchResult(false, error);
            }
            return enqueue(cmd, "性能体系选择指令");
        }

        public CommandDispatchResult SendSentryControl(int commandId)
        {
            if (!Rm2027UplinkBuilder.TryBuildSentryControl(commandId, out var cmd, out var error))
            {
                return new CommandDispatchResult(false, error);
            }
            return enqueue(cmd, $"哨兵控制指令 #{commandId}");
        }

        public CommandDispatchResult SendDartCommand(int targetId, bool open, bool launchConfirm)
        {
            if (!Rm2027UplinkBuilder.TryBuildDartCommand(targetId, open, launchConfirm, out var cmd, out var error))
            {
                return new CommandDispatchResult(false, error);
            }
            return enqueue(cmd, $"飞镖指令 (target={targetId}, open={open}, launch={launchConfirm})");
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
            return enqueue(cmd, "已发送键鼠控制");
        }

        public CommandDispatchResult SendCustomControl(byte[] data)
        {
            if (!Rm2027UplinkBuilder.TryBuildCustomControl(data, out var cmd, out var error))
            {
                return new CommandDispatchResult(false, error);
            }
            return enqueue(cmd, $"已发送自定义控制 ({data.Length} B)");
        }
    }

    private CommandDispatchResult EnqueueUplink(
        IMessage message, string acceptedMessage, RelayCommandPublication? publication)
    {
        if (publication?.IsExpired == true)
        {
            return new CommandDispatchResult(false, "指令已过期，未进入 MQTT 队列");
        }

        if (!Rm2027Codec.TryEncodeUplink(message, out var topic, out var payload, out var error))
        {
            return new CommandDispatchResult(false, error);
        }

        var isKeyboard = topic == Rm2027Topics.KeyboardMouseControl;
        var isCustom = topic == Rm2027Topics.CustomControl;
        var isRelease = isKeyboard && IsKeyboardReleaseFrame(message);
        var isStream = (isKeyboard && !isRelease) || isCustom;
        var isDiscrete = !isKeyboard && !isCustom;
        Channel<OutboundItem>? targetChannel;
        Channel<bool>? signal;
        long connGen;
        lock (_lifecycleGate)
        {
            if (IsDisposed || !IsRunning || !_isConnected)
            {
                return new CommandDispatchResult(false, "MQTT 未连接，指令未发送");
            }
            connGen = Interlocked.Read(ref _connectionGeneration);
            targetChannel = isRelease
                ? _priorityOutboundChannel
                : isKeyboard
                    ? _keyboardStreamChannel
                    : isCustom
                        ? _customStreamChannel
                        : _priorityOutboundChannel;
            signal = _outboundSignal;
        }

        if (targetChannel is null || signal is null)
        {
            return new CommandDispatchResult(false, "MQTT 未连接，指令未发送");
        }

        long kbEpoch;
        if (isRelease)
        {
            kbEpoch = Interlocked.Increment(ref _keyboardReleaseEpoch);
        }
        else
        {
            kbEpoch = Interlocked.Read(ref _keyboardReleaseEpoch);
        }

        var item = new OutboundItem(topic, payload, isDiscrete, isKeyboard, isRelease, kbEpoch, connGen, acceptedMessage, publication);
        if (_options.EnableRateLimiting && !isRelease)
        {
            lock (_rateGate)
            {
                if (!CanAcquireRateLimitSlotLocked(topic, out var rateNow))
                {
                    return new CommandDispatchResult(false, $"{topic} 发送频率超过协议上限");
                }
                if (!targetChannel.Writer.TryWrite(item))
                {
                    return new CommandDispatchResult(
                        false,
                        isStream ? "MQTT 发送队列不可用" : "MQTT 离散指令队列已满，未提交");
                }
                CommitRateLimitSlotLocked(topic, rateNow);
            }
        }
        else if (!targetChannel.Writer.TryWrite(item))
        {
            if (isRelease)
            {
                lock (_lifecycleGate)
                {
                    if (!IsDisposed && IsRunning && kbEpoch >= _pendingReleaseEpoch)
                    {
                        _pendingReleasePayload = payload;
                        _pendingReleaseEpoch = kbEpoch;
                        _pendingReleaseNextRetryAtMs = 0;
                        _pendingReleaseRetryDelayMs = 0;
                    }
                }
                signal.Writer.TryWrite(true);
                return new CommandDispatchResult(true, acceptedMessage);
            }
            return new CommandDispatchResult(
                false,
                isStream ? "MQTT 发送队列不可用" : "MQTT 离散指令队列已满，未提交");
        }

        if (isRelease && _options.EnableRateLimiting)
        {
            lock (_rateGate)
            {
                CommitRateLimitSlotLocked(topic, _clockSeconds());
            }
        }

        signal.Writer.TryWrite(true);

        return new CommandDispatchResult(true, isStream ? acceptedMessage : $"已排队：{acceptedMessage}");
    }

    private static bool IsKeyboardReleaseFrame(IMessage message) =>
        message is RmClientUp.KeyboardMouseControl km
        && km.MouseX == 0
        && km.MouseY == 0
        && km.MouseZ == 0
        && !km.LeftButtonDown
        && !km.RightButtonDown
        && !km.MidButtonDown
        && km.KeyboardValue == 0;

    private bool CanAcquireRateLimitSlotLocked(string topic, out double now)
    {
        if (!Rm2027Topics.TryGetMetadata(topic, out var meta) || meta.MaxHz <= 0.0)
        {
            now = 0;
            return true;
        }

        var minInterval = 1.0 / meta.MaxHz;
        now = _clockSeconds();
        if (_lastPublishAt.TryGetValue(topic, out var last) && (now - last) < minInterval)
        {
            return false;
        }
        return true;
    }

    private void CommitRateLimitSlotLocked(string topic, double now)
    {
        if (!Rm2027Topics.TryGetMetadata(topic, out var meta) || meta.MaxHz <= 0.0)
        {
            return;
        }
        _lastPublishAt[topic] = now;
    }

    private async Task RunConnectionLoopAsync(long sessionId, CancellationToken token)
    {
        var backoffMs = Math.Max(100, _options.InitialReconnectDelayMs);
        var maxBackoffMs = Math.Max(backoffMs, _options.MaxReconnectDelayMs);

        try
        {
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

                    var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var abortOnStop = false;
                    long connGen = 0;
                    lock (_lifecycleGate)
                    {
                        if (!IsSessionActive(sessionId) || token.IsCancellationRequested)
                        {
                            abortOnStop = true;
                        }
                        else
                        {
                            _disconnectSignal = signal;
                            _connectionAcceptingMessages = true;
                            connGen = Interlocked.Increment(ref _connectionGeneration);
                            _freshness.MarkConnected();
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
                        catch (OperationCanceledException) when (token.IsCancellationRequested || !IsSessionActive(sessionId))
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

                    var stillConnected = false;
                    lock (_lifecycleGate)
                    {
                        stillConnected = IsSessionActive(sessionId)
                            && !token.IsCancellationRequested
                            && ReferenceEquals(_disconnectSignal, signal)
                            && !signal.Task.IsCompleted
                            && _client.IsConnected
                            && Interlocked.Read(ref _connectionGeneration) == connGen;
                        if (stillConnected)
                        {
                            _isConnected = true;
                            if (_pendingReleasePayload is not null)
                            {
                                _pendingReleaseNextRetryAtMs = 0;
                                _pendingReleaseRetryDelayMs = 0;
                                _outboundSignal?.Writer.TryWrite(true);
                            }
                        }
                        else
                        {
                            _isConnected = false;
                            _connectionAcceptingMessages = false;
                        }
                    }

                    if (!stillConnected)
                    {
                        await Task.Delay(backoffMs, token).ConfigureAwait(false);
                        backoffMs = Math.Min(backoffMs * 2, maxBackoffMs);
                        continue;
                    }

                    var connectedAtMs = Environment.TickCount64;
                    PostIfSessionAndConnectionActive(sessionId, connGen, () =>
                    {
                        ReconcileStoreStaleness();
                        _store.SetConnectionStatus($"MQTT · 已连接 ({_options.Host}:{_options.Port} · ID {_options.ClientId})", true);
                        _store.SetModuleStatus("custom_terminal", true);
                        _store.AppendSystemEvent($"MQTT 已连接 {_options.Host}:{_options.Port} (clientId={_options.ClientId})，已订阅 {Rm2027Topics.DownlinkTopics.Count} 条下行指令。");
                    });

                    using var reg = token.Register(() => signal.TrySetCanceled(token));
                    await signal.Task.ConfigureAwait(false);
                    lock (_lifecycleGate)
                    {
                        _isConnected = false;
                        _connectionAcceptingMessages = false;
                    }
                    if (token.IsCancellationRequested || !IsSessionActive(sessionId))
                    {
                        break;
                    }

                    if (Environment.TickCount64 - connectedAtMs >= 5000)
                    {
                        backoffMs = Math.Max(100, _options.InitialReconnectDelayMs);
                    }
                    await Task.Delay(backoffMs, token).ConfigureAwait(false);
                    backoffMs = Math.Min(backoffMs * 2, maxBackoffMs);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested || !IsSessionActive(sessionId))
                {
                    break;
                }
                catch (Exception ex)
                {
                    lock (_lifecycleGate)
                    {
                        _isConnected = false;
                        _connectionAcceptingMessages = false;
                    }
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
                    catch (OperationCanceledException) when (token.IsCancellationRequested || !IsSessionActive(sessionId))
                    {
                        break;
                    }
                    backoffMs = Math.Min(backoffMs * 2, maxBackoffMs);
                }
            }
        }
        finally
        {
            lock (_lifecycleGate)
            {
                _isConnected = false;
                _connectionAcceptingMessages = false;
            }
            await SafeDisconnectAsync().ConfigureAwait(false);
        }
    }

    private async Task RunPublishLoopAsync(
        long sessionId,
        ChannelReader<OutboundItem> priorityReader,
        ChannelReader<OutboundItem> keyboardReader,
        ChannelReader<OutboundItem> customReader,
        Channel<bool> signal,
        CancellationToken token)
    {
        var preferCustomNext = false;
        try
        {
            while (true)
            {
                byte[]? pendingRelease = null;
                long pendingReleaseEpoch = 0;
                var pendingReleaseWaitMs = 0;
                lock (_lifecycleGate)
                {
                    if (_isConnected && _pendingReleasePayload is not null)
                    {
                        var nowMs = Environment.TickCount64;
                        if (nowMs >= _pendingReleaseNextRetryAtMs)
                        {
                            pendingRelease = _pendingReleasePayload;
                            pendingReleaseEpoch = _pendingReleaseEpoch;
                            _pendingReleasePayload = null;
                        }
                        else
                        {
                            pendingReleaseWaitMs = (int)Math.Min(int.MaxValue, _pendingReleaseNextRetryAtMs - nowMs);
                        }
                    }
                }
                if (pendingRelease is not null)
                {
                    var retryItem = new OutboundItem(
                        Rm2027Topics.KeyboardMouseControl,
                        pendingRelease,
                        IsDiscrete: false,
                        IsKeyboardFrame: true,
                        IsReleaseFrame: true,
                        KeyboardEpoch: pendingReleaseEpoch,
                        ConnectionGeneration: Interlocked.Read(ref _connectionGeneration),
                        Label: "补发键鼠松开帧",
                        Publication: null);
                    await PublishOneAsync(sessionId, retryItem, token).ConfigureAwait(false);
                    continue;
                }

                // Drain priority discrete commands and release frames one at a time so pending release retries always preempt.
                if (priorityReader.TryRead(out var priorityItem))
                {
                    await PublishOneAsync(sessionId, priorityItem, token).ConfigureAwait(false);
                    continue;
                }

                // Alternate between keyboard and custom streams to prevent starvation under 75 Hz keyboard load.
                if (preferCustomNext)
                {
                    if (customReader.TryRead(out var customItem))
                    {
                        preferCustomNext = false;
                        await PublishOneAsync(sessionId, customItem, token).ConfigureAwait(false);
                        continue;
                    }
                    if (TryReadCurrentKeyboardFrame(keyboardReader, out var keyboardItem))
                    {
                        preferCustomNext = true;
                        await PublishOneAsync(sessionId, keyboardItem, token).ConfigureAwait(false);
                        continue;
                    }
                }
                else
                {
                    if (TryReadCurrentKeyboardFrame(keyboardReader, out var keyboardItem))
                    {
                        preferCustomNext = true;
                        await PublishOneAsync(sessionId, keyboardItem, token).ConfigureAwait(false);
                        continue;
                    }
                    if (customReader.TryRead(out var customItem))
                    {
                        preferCustomNext = false;
                        await PublishOneAsync(sessionId, customItem, token).ConfigureAwait(false);
                        continue;
                    }
                }

                if (priorityReader.Completion.IsCompleted
                    && keyboardReader.Completion.IsCompleted
                    && customReader.Completion.IsCompleted)
                {
                    break;
                }

                if (pendingReleaseWaitMs > 0)
                {
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var signalTask = signal.Reader.WaitToReadAsync(waitCts.Token).AsTask();
                    var delayTask = Task.Delay(pendingReleaseWaitMs, waitCts.Token);
                    var completed = await Task.WhenAny(signalTask, delayTask).ConfigureAwait(false);
                    waitCts.Cancel();
                    if (ReferenceEquals(completed, signalTask))
                    {
                        if (!await signalTask.ConfigureAwait(false))
                        {
                            break;
                        }
                        while (signal.Reader.TryRead(out _))
                        {
                        }
                    }
                    else
                    {
                        try { await signalTask.ConfigureAwait(false); }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                    }
                    continue;
                }

                if (!await signal.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    break;
                }
                while (signal.Reader.TryRead(out _))
                {
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Normal cancellation on Stop().
        }
        finally
        {
            while (priorityReader.TryRead(out var item))
            {
                item.Publication?.Complete(false, "MQTT 已停止，排队指令未发布");
            }
        }
    }

    private bool TryReadCurrentKeyboardFrame(ChannelReader<OutboundItem> keyboardReader, out OutboundItem item)
    {
        while (keyboardReader.TryRead(out var candidate))
        {
            if (candidate.KeyboardEpoch >= Interlocked.Read(ref _keyboardReleaseEpoch))
            {
                item = candidate;
                return true;
            }
        }
        item = default;
        return false;
    }

    private void TryRestorePendingRelease(long sessionId, OutboundItem item, CancellationToken token, bool applyBackoff)
    {
        if (item.IsReleaseFrame && !token.IsCancellationRequested && IsSessionActive(sessionId))
        {
            lock (_lifecycleGate)
            {
                if (IsSessionActive(sessionId)
                    && item.KeyboardEpoch >= Interlocked.Read(ref _keyboardReleaseEpoch)
                    && (_pendingReleasePayload is null || item.KeyboardEpoch >= _pendingReleaseEpoch))
                {
                    _pendingReleasePayload = item.Payload;
                    _pendingReleaseEpoch = item.KeyboardEpoch;
                    if (applyBackoff)
                    {
                        var nextDelay = _pendingReleaseRetryDelayMs <= 0
                            ? InitialReleaseRetryDelayMs
                            : Math.Min(_pendingReleaseRetryDelayMs * 2, MaxReleaseRetryDelayMs);
                        _pendingReleaseRetryDelayMs = nextDelay;
                        _pendingReleaseNextRetryAtMs = Environment.TickCount64 + nextDelay;
                    }
                    else
                    {
                        _pendingReleaseRetryDelayMs = 0;
                        _pendingReleaseNextRetryAtMs = 0;
                    }
                }
            }
        }
    }

    private async Task PublishOneAsync(long sessionId, OutboundItem item, CancellationToken token)
    {
        if (!_isConnected || !_client.IsConnected || token.IsCancellationRequested)
        {
            TryRestorePendingRelease(sessionId, item, token, applyBackoff: false);
            ReportPublishFailure(sessionId, item, "MQTT 已断开，排队指令未发布");
            return;
        }

        if (!item.IsReleaseFrame && item.ConnectionGeneration != Interlocked.Read(ref _connectionGeneration))
        {
            ReportPublishFailure(sessionId, item, "MQTT 已重连，旧连接排队指令已取消");
            return;
        }

        if (item.Publication?.IsExpired == true)
        {
            ReportPublishFailure(sessionId, item, "指令已过期，未发布");
            return;
        }

        try
        {
            await _client.PublishAsync(item.Topic, item.Payload, token).ConfigureAwait(false);
            Interlocked.Increment(ref _messagesSent);
            if (item.IsKeyboardFrame)
            {
                lock (_lifecycleGate)
                {
                    if (_pendingReleasePayload is not null && item.KeyboardEpoch >= _pendingReleaseEpoch)
                    {
                        _pendingReleasePayload = null;
                        _pendingReleaseRetryDelayMs = 0;
                        _pendingReleaseNextRetryAtMs = 0;
                    }
                    else if (item.IsReleaseFrame && item.KeyboardEpoch >= _pendingReleaseEpoch)
                    {
                        _pendingReleaseRetryDelayMs = 0;
                        _pendingReleaseNextRetryAtMs = 0;
                    }
                }
            }
            item.Publication?.Complete(true, item.Label);
            if (item.IsDiscrete)
            {
                PostIfSessionActive(sessionId, () =>
                    _store.Bus.Publish(new CommandFeedbackEvent($"实时已发布：{PublishLabel(item)}", true)));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            item.Publication?.Complete(false, "MQTT 发布因会话关闭而中断，结果未知");
            throw;
        }
        catch (Exception ex)
        {
            TryRestorePendingRelease(sessionId, item, token, applyBackoff: true);
            ReportPublishFailure(sessionId, item, $"MQTT 发送失败，结果未知：{ex.Message}");
        }
    }

    private void ReportPublishFailure(long sessionId, OutboundItem item, string reason)
    {
        Interlocked.Increment(ref _publishErrors);
        item.Publication?.Complete(false, reason);
        if (!item.IsDiscrete && !ShouldLogTopicError(_lastStreamPublishErrorLogAt, item.Topic))
        {
            return;
        }
        PostIfSessionActive(sessionId, () =>
        {
            var text = $"{reason} ({item.Topic} · {PublishLabel(item)})";
            _store.AppendSystemEvent(text);
            if (item.IsDiscrete)
            {
                _store.Bus.Publish(new CommandFeedbackEvent(text, false));
            }
        });
    }

    private static string PublishLabel(OutboundItem item) =>
        item.Publication is { } publication ? $"{item.Label} · #{publication.CorrelationId}" : item.Label;

    private void OnMessageReceived(string topic, byte[] payload)
    {
        long sessionId;
        long connGen;
        lock (_lifecycleGate)
        {
            sessionId = Interlocked.Read(ref _sessionId);
            if (!IsSessionActive(sessionId) || !_connectionAcceptingMessages)
            {
                return;
            }
            connGen = Interlocked.Read(ref _connectionGeneration);
        }
        var receivedAt = _clockSeconds();

        Interlocked.Increment(ref _messagesReceived);
        if (!Rm2027Codec.TryDecodeDownlink(topic, payload, _options.RadarWireFormat, out var decoded, out var error)
            || decoded is null)
        {
            Interlocked.Increment(ref _decodeErrors);
            if (ShouldLogTopicError(_lastDecodeErrorLogAt, topic))
            {
                PostIfSessionAndConnectionActive(sessionId, connGen, () => _store.AppendSystemEvent($"MQTT 解码失败：{error}"));
            }
            return;
        }

        PostIfSessionAndConnectionActive(sessionId, connGen, () =>
        {
            var ageSeconds = Math.Max(0.0, _clockSeconds() - receivedAt);
            var isStale = _freshness.RecordReceived(topic, ageSeconds);
            _store.SetTopicStaleness(topic, isStale);
            Rm2027DownlinkMapper.Apply(_store, decoded);
            try
            {
                RawFrameObserved?.Invoke(topic, payload);
            }
            catch
            {
                // Never let a passive relay observer break MQTT downlink ingestion.
            }
        });
    }

    private void OnClientDisconnected(string reason)
    {
        var sessionId = Interlocked.Read(ref _sessionId);
        TaskCompletionSource<bool>? signal;
        long connGen;
        var shouldPost = false;
        lock (_lifecycleGate)
        {
            _isConnected = false;
            _connectionAcceptingMessages = false;
            connGen = Interlocked.Increment(ref _connectionGeneration);
            signal = _disconnectSignal;
            if (IsSessionActive(sessionId))
            {
                _freshness.Reset();
                shouldPost = true;
            }
        }
        signal?.TrySetResult(true);

        if (!shouldPost || !IsSessionActive(sessionId))
        {
            return;
        }

        PostIfSessionAndConnectionActive(sessionId, connGen, () =>
        {
            ReconcileStoreStaleness();
            _store.SetConnectionStatus("MQTT · 断开重连中", false);
            _store.SetModuleStatus("custom_terminal", false);
            _store.AppendSystemEvent($"MQTT 连接断开（{reason}），准备自动重连。");
        });
    }

    private void ReconcileStoreStaleness()
    {
        List<string>? toClear = null;
        foreach (var pair in _store.State.StaleTopics)
        {
            if (pair.Value && !_freshness.IsTopicStale(pair.Key))
            {
                (toClear ??= new List<string>()).Add(pair.Key);
            }
        }
        if (toClear is not null)
        {
            foreach (var topic in toClear)
            {
                _store.SetTopicStaleness(topic, false);
            }
        }
    }

    private bool IsSessionActive(long sessionId) =>
        !IsDisposed && IsRunning && Interlocked.Read(ref _sessionId) == sessionId;

    private void PostIfSessionActive(long sessionId, Action action)
    {
        _dispatcher.Post(() =>
        {
            if (IsDisposed || Interlocked.Read(ref _sessionId) != sessionId)
            {
                return;
            }
            action();
        });
    }

    private void PostIfSessionAndConnectionActive(long sessionId, long connGen, Action action)
    {
        _dispatcher.Post(() =>
        {
            if (IsDisposed
                || Interlocked.Read(ref _sessionId) != sessionId
                || Interlocked.Read(ref _connectionGeneration) != connGen)
            {
                return;
            }
            action();
        });
    }

    private bool ShouldLogTopicError(Dictionary<string, double> lastLogAt, string topic)
    {
        var now = _clockSeconds();
        lock (_diagnosticLogGate)
        {
            if (lastLogAt.TryGetValue(topic, out var last)
                && (now - last) < TopicErrorLogCooldownSeconds)
            {
                return false;
            }
            lastLogAt[topic] = now;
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _client.MessageReceived -= OnMessageReceived;
        _client.Disconnected -= OnClientDisconnected;
        Stop();
        _client.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _client.MessageReceived -= OnMessageReceived;
        _client.Disconnected -= OnClientDisconnected;
        var hasTasks = BeginStopCore(out var cts, out var shutdownTask, out _);
        await FinishShutdownAndDisposeClientAsync(hasTasks, cts, shutdownTask).ConfigureAwait(false);
    }

    private async Task FinishShutdownAndDisposeClientAsync(
        bool hasTasks,
        CancellationTokenSource? cts,
        Task shutdownTask)
    {
        if (hasTasks)
        {
            var completed = await Task.WhenAny(
                shutdownTask,
                Task.Delay(StopDisconnectTimeoutMs)).ConfigureAwait(false);
            var exitedInTime = ReferenceEquals(completed, shutdownTask);
            if (!exitedInTime)
            {
                await SafeDisconnectAsync().ConfigureAwait(false);
                var secondWait = await Task.WhenAny(
                    shutdownTask,
                    Task.Delay(StopDisconnectTimeoutMs)).ConfigureAwait(false);
                exitedInTime = ReferenceEquals(secondWait, shutdownTask);
            }
            if (exitedInTime)
            {
                cts?.Dispose();
            }
            else if (cts is not null)
            {
                _ = shutdownTask.ContinueWith(
                    _ => cts.Dispose(),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        _client.Dispose();
    }
}
