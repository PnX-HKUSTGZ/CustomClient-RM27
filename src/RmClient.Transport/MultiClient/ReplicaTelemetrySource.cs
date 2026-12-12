using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using RmClient.Core.Commands;
using RmClient.Core.Events.Commands;
using RmClient.Core.State;
using RmClient.Transport.Abstractions;
using RmClient.Transport.Mqtt;
using RmClient.Transport.Protocol.Rm2027;

namespace RmClient.Transport.MultiClient;

/// <summary>
/// Secondary (Replica) telemetry source and command proxy communicating with LocalRelayServer
/// over loopback length-prefixed TCP. Decodes mirrored downlink frames into the local TerminalStore
/// and forwards operator commands / lease requests back to Primary.
/// </summary>
public sealed class ReplicaTelemetrySource : ITelemetrySource, ICommandTransport, IDisposable, IAsyncDisposable
{
    private const int InitialReconnectDelayMs = 200;
    private const int MaxReconnectDelayMs = 2000;
    private const int ControlQueueCapacity = 64;
    private const int StreamQueueCapacity = 128;
    private const int PingIntervalMs = 2000;
    private const int MaxPendingCommands = 256;
    private const int LateResponseRetentionMs = 10_000;

    private readonly TerminalStore _store;
    private readonly IMainThreadDispatcher _dispatcher;
    private readonly ClientSessionIdentity _identity;
    private readonly string _relayHost;
    private readonly int _relayPort;
    private readonly RadarWireFormat _radarWireFormat;
    private readonly int _commandTimeoutMs;
    private readonly Action<string, bool>? _onLeaseChanged;

    internal sealed class PendingCommand(string label, int timeoutMs, Action? onAccepted)
    {
        private const int Queued = 0;
        private const int Sending = 1;
        private const int Cancelled = 2;

        private readonly long _sendDeadlineMs =
            Environment.TickCount64 + Math.Min(timeoutMs, RelayProtocol.DiscreteCommandLifetimeMs);
        private readonly long _responseDeadlineMs = Environment.TickCount64 + timeoutMs;
        private int _state = Queued;
        public volatile bool HasResponse;
        public volatile bool ResponseTimedOut;
        public bool QueuedByPrimary { get; set; }

        public string Label { get; } = label;
        public Action? OnAccepted { get; } = onAccepted;
        public CancellationTokenSource TimeoutCts { get; } = new();
        public bool IsLate => ResponseTimedOut || Environment.TickCount64 >= _responseDeadlineMs;

        public bool TryBeginSend() =>
            Environment.TickCount64 < _sendDeadlineMs
            && Interlocked.CompareExchange(ref _state, Sending, Queued) == Queued;

        public bool CancelBeforeSend() =>
            Interlocked.CompareExchange(ref _state, Cancelled, Queued) != Sending;
    }

    private sealed class RelayConnection(long sessionId, Func<double>? clockSeconds) : IDisposable
    {
        public long SessionId { get; } = sessionId;
        public TopicFreshnessTracker Freshness { get; } = new(clockSeconds);
        public double FreshnessAccumulator { get; set; }
        private readonly SemaphoreSlim _pendingSlots = new(MaxPendingCommands, MaxPendingCommands);
        public RelayOutboundQueue Outbound { get; } = new(ControlQueueCapacity, StreamQueueCapacity);
        public ConcurrentDictionary<string, PendingCommand> PendingCommands { get; } = new(StringComparer.Ordinal);

        public void Dispose()
        {
            _pendingSlots.Dispose();
        }

        public bool TryTrackCommand(string id, PendingCommand command)
        {
            try
            {
                if (!_pendingSlots.Wait(0))
                {
                    return false;
                }
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            if (PendingCommands.TryAdd(id, command))
            {
                return true;
            }

            try { _pendingSlots.Release(); } catch (ObjectDisposedException) { }
            return false;
        }

        public PendingCommand? TakeCommand(string id)
        {
            if (!PendingCommands.TryRemove(id, out var command))
            {
                return null;
            }

            try { _pendingSlots.Release(); } catch (ObjectDisposedException) { }
            return command;
        }
    }

    private readonly object _lifecycleGate = new();
    private readonly Func<double> _clockSeconds;

    private CancellationTokenSource? _cts;
    private Task? _connectionTask;
    private volatile RelayConnection? _connection;
    private long _sessionId;
    private long _framesReceived;
    private long _decodeErrors;
    private long _lastDiagnosticAtMs;
    private int _disposed;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    private volatile string _customControlOwnerId = string.Empty;
    private volatile bool _isRunning;

    public bool IsRunning
    {
        get => _isRunning;
        private set => _isRunning = value;
    }
    public bool IsPaused { get; private set; }
    public bool IsLive => true;
    public bool IsConnected => _connection is not null;
    public long FramesReceived => Interlocked.Read(ref _framesReceived);
    public long DecodeErrors => Interlocked.Read(ref _decodeErrors);
    public string CustomControlOwnerId => _customControlOwnerId;
    public bool IsLocalCustomControlOwner => string.Equals(_customControlOwnerId, _identity.InstanceId, StringComparison.Ordinal);

    public ReplicaTelemetrySource(
        TerminalStore store,
        IMainThreadDispatcher dispatcher,
        ClientSessionIdentity identity,
        string relayHost = "127.0.0.1",
        int relayPort = 13333,
        RadarWireFormat radarWireFormat = RadarWireFormat.NestedMessage,
        int commandTimeoutMs = 800,
        Action<string, bool>? onLeaseChanged = null,
        Func<double>? clockSeconds = null)
    {
        if (relayPort is <= 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(relayPort), relayPort, "Relay port must be between 1 and 65535.");
        }
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _relayHost = string.IsNullOrWhiteSpace(relayHost) ? "127.0.0.1" : relayHost.Trim();
        _relayPort = relayPort;
        _radarWireFormat = radarWireFormat;
        _commandTimeoutMs = Math.Max(100, commandTimeoutMs);
        _onLeaseChanged = onLeaseChanged;
        _clockSeconds = clockSeconds ?? (() => Environment.TickCount64 / 1000.0);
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
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _connectionTask = Task.Run(() => RunConnectionLoopAsync(sessionId, token), CancellationToken.None);
        }

        PostLinkStatus(sessionId, null, "代理 · 重连中");
    }

    public void Stop()
    {
        if (!BeginStopCore(out var cts, out var connectionTask, out var stopSessionId))
        {
            return;
        }

        var exitedInTime = false;
        try
        {
            exitedInTime = connectionTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
        }

        if (exitedInTime)
        {
            cts?.Dispose();
        }
        else if (cts is not null)
        {
            _ = connectionTask.ContinueWith(
                _ => cts.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        PostLinkStatus(stopSessionId, null, "代理 · 已断开", clearLease: true);
    }

    private bool BeginStopCore(
        out CancellationTokenSource? cts,
        out Task connectionTask,
        out long stopSessionId)
    {
        RelayConnection? connection;

        lock (_lifecycleGate)
        {
            if (!IsRunning)
            {
                cts = null;
                connectionTask = Task.CompletedTask;
                stopSessionId = 0;
                return false;
            }

            IsRunning = false;
            stopSessionId = Interlocked.Increment(ref _sessionId);
            cts = _cts;
            connectionTask = _connectionTask ?? Task.CompletedTask;
            connection = _connection;
            _cts = null;
            _connectionTask = null;
            _connection = null;
            _customControlOwnerId = string.Empty;
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        if (connection is not null)
        {
            connection.Outbound.Complete();
            FailPendingCommands(connection, stopSessionId, "代理连接已关闭");
        }
        return true;
    }

    public void SetPaused(bool paused)
    {
        IsPaused = paused;
    }

    public void Tick(double deltaSeconds)
    {
        var connection = _connection;
        if (connection is null || IsPaused || !double.IsFinite(deltaSeconds) || deltaSeconds <= 0)
        {
            return;
        }

        connection.FreshnessAccumulator += deltaSeconds;
        if (connection.FreshnessAccumulator < 0.5)
        {
            return;
        }

        connection.FreshnessAccumulator = 0.0;
        var changes = connection.Freshness.Evaluate();
        if (changes.Count > 0)
        {
            PostIfLinkCurrent(connection.SessionId, connection, () =>
            {
                foreach (var change in changes)
                {
                    _store.SetTopicStaleness(change.Topic, connection.Freshness.IsTopicStale(change.Topic));
                }
            });
        }
    }

    public Task<bool> RequestCustomControlLeaseAsync(bool acquire, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<bool>(ct);
        }
        if (!IsConnected || !IsRunning || IsDisposed)
        {
            return Task.FromResult(false);
        }

        var connection = _connection;
        if (connection is null)
        {
            return Task.FromResult(false);
        }

        var payload = RelayProtocol.EncodeLeaseRequest(_identity.InstanceId, acquire);
        var frameBytes = RelayProtocol.BuildFrameBytes(RelayMessageType.LeaseRequest, payload);
        return Task.FromResult(connection.Outbound.TryWriteControl(frameBytes));
    }

    public CommandDispatchResult PurchaseAmmo(int amount, int caliber) =>
        SendDiscreteCommand(
            RelayCommandKind.PurchaseAmmo,
            CommandArbiter.BuildPurchaseAmmoKey(amount, caliber),
            RelayProtocol.EncodePurchaseAmmoPayload(amount, caliber));

    public CommandDispatchResult RemoteExchange(RemoteExchangeKind kind) =>
        SendDiscreteCommand(
            RelayCommandKind.RemoteExchange,
            CommandArbiter.BuildRemoteExchangeKey(kind),
            RelayProtocol.EncodeRemoteExchangePayload(kind));

    public CommandDispatchResult SubmitMapMarker(NormalizedPoint position, MapMarkerKind kind, int receiverId, TeamSide activeTeam) =>
        SubmitMapMarker(position, kind, receiverId, activeTeam, 0, 0);

    public CommandDispatchResult SubmitMapMarker(
        NormalizedPoint position,
        MapMarkerKind kind,
        int receiverId,
        TeamSide activeTeam,
        int enemyId,
        int ascii) =>
        SendDiscreteCommand(
            RelayCommandKind.SubmitMapMarker,
            string.Empty,
            RelayProtocol.EncodeMapMarkerPayload(position, kind, receiverId, activeTeam, enemyId, ascii));

    public CommandDispatchResult SubmitMapMarker(
        NormalizedPoint position,
        MapMarkerKind kind,
        int receiverId,
        TeamSide activeTeam,
        int enemyId,
        int ascii,
        Action onAccepted) =>
        SendDiscreteCommand(
            RelayCommandKind.SubmitMapMarker,
            string.Empty,
            RelayProtocol.EncodeMapMarkerPayload(position, kind, receiverId, activeTeam, enemyId, ascii),
            onAccepted);

    public CommandDispatchResult TriggerRune() =>
        SendDiscreteCommand(
            RelayCommandKind.TriggerRune,
            string.Empty,
            Array.Empty<byte>());

    public CommandDispatchResult RequestRespawn(bool paid) =>
        SendDiscreteCommand(
            RelayCommandKind.RequestRespawn,
            CommandArbiter.BuildRespawnKey(paid),
            RelayProtocol.EncodeRespawnPayload(paid));

    public CommandDispatchResult SendAssembly(int operation, int difficulty) =>
        SendDiscreteCommand(
            RelayCommandKind.SendAssembly,
            string.Empty,
            RelayProtocol.EncodeAssemblyPayload(operation, difficulty));

    public CommandDispatchResult SendPerformanceSelection(int shooter, int chassis, int sentryControl) =>
        SendDiscreteCommand(
            RelayCommandKind.SendPerformanceSelection,
            string.Empty,
            RelayProtocol.EncodePerformanceSelectionPayload(shooter, chassis, sentryControl));

    public CommandDispatchResult SendSentryControl(int commandId) =>
        SendDiscreteCommand(
            RelayCommandKind.SendSentryControl,
            string.Empty,
            RelayProtocol.EncodeSentryControlPayload(commandId));

    public CommandDispatchResult SendDartCommand(int targetId, bool open, bool launchConfirm) =>
        SendDiscreteCommand(
            RelayCommandKind.SendDartCommand,
            CommandArbiter.BuildDartCommandKey(targetId, open, launchConfirm),
            RelayProtocol.EncodeDartCommandPayload(targetId, open, launchConfirm));

    public CommandDispatchResult SendKeyboardMouse(
        int mouseX,
        int mouseY,
        int mouseZ,
        bool leftDown,
        bool rightDown,
        uint keyboardValue,
        bool midDown) =>
        new(false, "副端不可发送键鼠控制流");

    public CommandDispatchResult SendCustomControl(byte[] data)
    {
        if (data is null)
        {
            return new CommandDispatchResult(false, "自定义控制数据不能为空");
        }
        if (data.Length > Rm2027Validator.CustomControlMaxBytes)
        {
            return new CommandDispatchResult(false, $"自定义控制载荷超出 {Rm2027Validator.CustomControlMaxBytes} 字节上限");
        }
        return SendStreamCommand(RelayCommandKind.SendCustomControl, data, $"已转发自定义控制 ({data.Length} B)");
    }

    private CommandDispatchResult SendStreamCommand(RelayCommandKind kind, byte[] payload, string acceptedMessage)
    {
        if (!IsConnected || !IsRunning || IsDisposed)
        {
            return new CommandDispatchResult(false, "代理未连接主端");
        }
        if (kind == RelayCommandKind.SendKeyboardMouse)
        {
            return new CommandDispatchResult(false, "副端不可发送键鼠控制流");
        }
        if (kind == RelayCommandKind.SendCustomControl && !IsLocalCustomControlOwner)
        {
            return new CommandDispatchResult(false, "当前未持有自定义控制权");
        }

        var connection = _connection;
        if (connection is null)
        {
            return new CommandDispatchResult(false, "代理发送队列不可用");
        }

        var envelope = new CommandEnvelope(
            string.Empty,
            string.Empty,
            _identity.InstanceId,
            kind,
            payload,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var reqBytes = RelayProtocol.EncodeCommandRequest(envelope);
        var frameBytes = RelayProtocol.BuildFrameBytes(RelayMessageType.CommandRequest, reqBytes);
        return connection.Outbound.TryWriteStream(frameBytes)
            ? new CommandDispatchResult(true, acceptedMessage)
            : new CommandDispatchResult(false, "代理发送队列已满");
    }

    private CommandDispatchResult SendDiscreteCommand(
        RelayCommandKind kind, string idempotencyKey, byte[] payload, Action? onAccepted = null)
    {
        if (!IsConnected || !IsRunning || IsDisposed)
        {
            return new CommandDispatchResult(false, "代理未连接主端，指令未发送");
        }

        var connection = _connection;
        if (connection is null)
        {
            return new CommandDispatchResult(false, "代理发送队列不可用");
        }

        var correlationId = Guid.NewGuid().ToString("N")[..12];
        var label = GetCommandLabel(kind);
        var sessionId = connection.SessionId;
        var envelope = new CommandEnvelope(
            correlationId,
            idempotencyKey,
            _identity.InstanceId,
            kind,
            payload,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var reqBytes = RelayProtocol.EncodeCommandRequest(envelope);
        var frameBytes = RelayProtocol.BuildFrameBytes(RelayMessageType.CommandRequest, reqBytes);
        var pending = new PendingCommand(label, _commandTimeoutMs, onAccepted);
        var timeoutToken = pending.TimeoutCts.Token;
        if (!connection.TryTrackCommand(correlationId, pending))
        {
            pending.TimeoutCts.Dispose();
            return new CommandDispatchResult(false, "代理待回执指令已满，未提交");
        }
        if (!connection.Outbound.TryWriteControl(frameBytes, pending.TryBeginSend))
        {
            connection.TakeCommand(correlationId)?.TimeoutCts.Dispose();
            return new CommandDispatchResult(false, "代理指令队列已满或连接已关闭，未提交");
        }

        _ = WatchCommandTimeoutAsync(connection, sessionId, correlationId, pending, timeoutToken);
        return new CommandDispatchResult(true, $"已排队，等待主端回执（{label} · #{correlationId}）");
    }

    private async Task WatchCommandTimeoutAsync(
        RelayConnection connection,
        long sessionId,
        string correlationId,
        PendingCommand pending,
        CancellationToken timeoutToken)
    {
        try
        {
            await Task.Delay(_commandTimeoutMs, timeoutToken).ConfigureAwait(false);
            if (pending.CancelBeforeSend())
            {
                if (connection.TakeCommand(correlationId) is { } unsent)
                {
                    unsent.TimeoutCts.Dispose();
                    var text = $"代理指令排队超时，未发送（{pending.Label} · #{correlationId}）";
                    PostIfSessionActive(sessionId, () => PublishCommandFeedback(text, false));
                }
                return;
            }

            pending.ResponseTimedOut = true;
            PostIfSessionActive(sessionId, () =>
            {
                if (!pending.HasResponse)
                {
                    PublishCommandFeedback($"代理回执超时，结果未知（{pending.Label} · #{correlationId}）", false);
                }
            });

            // A command already passed to the socket can still receive a definitive response.
            await Task.Delay(LateResponseRetentionMs, timeoutToken).ConfigureAwait(false);
            connection.TakeCommand(correlationId)?.TimeoutCts.Dispose();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
    }

    private static string GetCommandLabel(RelayCommandKind kind) => kind switch
    {
        RelayCommandKind.PurchaseAmmo => "补弹",
        RelayCommandKind.RemoteExchange => "远程兑换",
        RelayCommandKind.SubmitMapMarker => "地图标点",
        RelayCommandKind.TriggerRune => "能量机关",
        RelayCommandKind.RequestRespawn => "复活",
        RelayCommandKind.SendAssembly => "重装装配",
        RelayCommandKind.SendPerformanceSelection => "性能体系",
        RelayCommandKind.SendSentryControl => "哨兵控制",
        RelayCommandKind.SendDartCommand => "飞镖指令",
        RelayCommandKind.SendKeyboardMouse => "键鼠控制",
        RelayCommandKind.SendCustomControl => "自定义控制",
        _ => kind.ToString(),
    };

    private async Task RunConnectionLoopAsync(long sessionId, CancellationToken token)
    {
        var backoffMs = InitialReconnectDelayMs;
        while (!token.IsCancellationRequested && IsSessionActive(sessionId))
        {
            TcpClient? client = null;
            CancellationTokenSource? linkCts = null;
            RelayConnection? connection = null;
            var clearLeaseOnDisconnect = false;
            try
            {
                client = new TcpClient { NoDelay = true };
                await client.ConnectAsync(_relayHost, _relayPort, token).ConfigureAwait(false);

                var stream = client.GetStream();
                var helloPayload = RelayProtocol.EncodeHello(_identity.InstanceId, _identity.RobotId);
                await RelayProtocol.WriteFrameAsync(stream, RelayMessageType.Hello, helloPayload, token).ConfigureAwait(false);

                linkCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                var linkToken = linkCts.Token;
                connection = new RelayConnection(sessionId, _clockSeconds);
                var writeTask = RunWriteLoopAsync(connection, stream, linkToken);

                lock (_lifecycleGate)
                {
                    if (IsSessionActive(sessionId))
                    {
                        connection.Freshness.MarkConnected();
                        _connection = connection;
                    }
                }

                if (!ReferenceEquals(_connection, connection))
                {
                    linkCts.Cancel();
                    await IgnoreErrorsAsync(writeTask).ConfigureAwait(false);
                    break;
                }

                PostLinkStatus(sessionId, connection, "代理 · 已连接主端");

                var receivedValidFrame = false;
                var readTask = RunReadLoopAsync(connection, sessionId, stream, () => Volatile.Write(ref receivedValidFrame, true), linkToken);
                var pingTask = RunPingLoopAsync(connection, linkToken);

                await Task.WhenAny(readTask, writeTask, pingTask).ConfigureAwait(false);
                if (Volatile.Read(ref receivedValidFrame))
                {
                    backoffMs = InitialReconnectDelayMs;
                }
                linkCts.Cancel();
                await Task.WhenAll(IgnoreErrorsAsync(readTask), IgnoreErrorsAsync(writeTask), IgnoreErrorsAsync(pingTask)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                ReportDiagnosticRateLimited(sessionId, connection, $"代理连接异常：{ex.Message}");
            }
            finally
            {
                if (connection is not null)
                {
                    lock (_lifecycleGate)
                    {
                        if (ReferenceEquals(_connection, connection))
                        {
                            _connection = null;
                            clearLeaseOnDisconnect = !string.IsNullOrEmpty(_customControlOwnerId);
                            _customControlOwnerId = string.Empty;
                        }
                    }

                    connection.Outbound.Complete();
                    FailPendingCommands(connection, sessionId, "代理连接已断开");
                    connection.Dispose();
                }
                linkCts?.Dispose();
                client?.Dispose();
            }

            if (token.IsCancellationRequested || !IsSessionActive(sessionId))
            {
                break;
            }

            PostLinkStatus(sessionId, null, "代理 · 重连中", clearLease: clearLeaseOnDisconnect);

            try
            {
                await Task.Delay(backoffMs, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            backoffMs = Math.Min(backoffMs * 2, MaxReconnectDelayMs);
        }
    }

    private async Task RunReadLoopAsync(
        RelayConnection connection, long sessionId, NetworkStream stream, Action onValidFrame, CancellationToken token)
    {
        (string Topic, int AgeMs)? pendingAge = null;
        while (!token.IsCancellationRequested && IsSessionActive(sessionId))
        {
            var frame = await RelayProtocol.TryReadFrameAsync(stream, token).ConfigureAwait(false);
            if (frame is null)
            {
                break;
            }
            onValidFrame();

            var previousAge = pendingAge;
            pendingAge = null;
            switch (frame.Value.Type)
            {
                case RelayMessageType.SnapshotAge:
                    if (RelayProtocol.TryDecodeDownlinkFrame(frame.Value.Payload, out var ageTopic, out var empty, out var snapshotAgeMs)
                        && empty.Length == 0)
                    {
                        pendingAge = (ageTopic, snapshotAgeMs);
                    }
                    break;

                case RelayMessageType.DownlinkFrame:
                    if (RelayProtocol.TryDecodeDownlinkFrame(frame.Value.Payload, out var topic, out var rawPayload, out var ageMs))
                    {
                        if (Rm2027Codec.TryDecodeDownlink(topic, rawPayload, _radarWireFormat, out var decoded, out var decodeError)
                            && decoded is not null)
                        {
                            if (previousAge is { } snapshot && snapshot.Topic == topic)
                            {
                                ageMs = Math.Max(ageMs, snapshot.AgeMs);
                            }
                            var receivedAt = _clockSeconds();
                            var initialAgeSeconds = Math.Max(0.0, ageMs / 1000.0);
                            Interlocked.Increment(ref _framesReceived);
                            PostIfLinkCurrent(sessionId, connection, () =>
                            {
                                var dispatchDelaySeconds = Math.Max(0.0, _clockSeconds() - receivedAt);
                                var isStale = connection.Freshness.RecordReceived(topic, initialAgeSeconds + dispatchDelaySeconds);
                                _store.SetTopicStaleness(topic, isStale);
                                Rm2027DownlinkMapper.Apply(_store, decoded);
                            });
                        }
                        else
                        {
                            Interlocked.Increment(ref _decodeErrors);
                            ReportDiagnosticRateLimited(sessionId, connection, $"代理下行解码失败 ({topic})：{decodeError}");
                        }
                    }
                    break;

                case RelayMessageType.CommandQueued:
                    if (RelayProtocol.TryDecodeCommandResponse(frame.Value.Payload, out var queuedId, out var queued, out _)
                        && queued && connection.PendingCommands.TryGetValue(queuedId, out var queuedCommand))
                    {
                        queuedCommand.QueuedByPrimary = true;
                        var text = $"主端已排队，等待 MQTT 发布（{queuedCommand.Label} · #{queuedId}）";
                        PostIfSessionActive(sessionId, () => PublishCommandFeedback(text, true));
                    }
                    break;

                case RelayMessageType.CommandResponse:
                    if (RelayProtocol.TryDecodeCommandResponse(frame.Value.Payload, out var corrId, out var accepted, out var msg)
                        && connection.TakeCommand(corrId) is { } pending)
                    {
                        pending.HasResponse = true;
                        pending.TimeoutCts.Cancel();
                        pending.TimeoutCts.Dispose();
                        var status = pending.QueuedByPrimary
                            ? (accepted ? "MQTT 已发布" : "MQTT 发布失败")
                            : (accepted ? "主端已受理" : "主端拒绝");
                        var late = pending.IsLate ? " · 迟到回执" : string.Empty;
                        var text = $"{status}（{pending.Label} · #{corrId}{late}）：{msg}";
                        PostIfSessionActive(sessionId, () => PublishCommandFeedback(text, accepted, pending.OnAccepted));
                    }
                    break;

                case RelayMessageType.LeaseNotice:
                    if (RelayProtocol.TryDecodeLeaseNotice(frame.Value.Payload, out var ownerInstanceId))
                    {
                        _customControlOwnerId = ownerInstanceId;
                        var isLocal = string.Equals(ownerInstanceId, _identity.InstanceId, StringComparison.Ordinal);
                        PostIfLinkCurrent(sessionId, connection, () => _onLeaseChanged?.Invoke(ownerInstanceId, isLocal));
                    }
                    break;
            }
        }
    }

    private static async Task RunWriteLoopAsync(
        RelayConnection connection, NetworkStream stream, CancellationToken token)
    {
        await foreach (var frameBytes in connection.Outbound.ReadAllAsync(token).ConfigureAwait(false))
        {
            await stream.WriteAsync(frameBytes, token).ConfigureAwait(false);
        }
    }

    private static async Task RunPingLoopAsync(RelayConnection connection, CancellationToken token)
    {
        var pingFrame = RelayProtocol.BuildFrameBytes(RelayMessageType.Ping, ReadOnlySpan<byte>.Empty);
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(PingIntervalMs, token).ConfigureAwait(false);
            connection.Outbound.TryWriteStream(pingFrame);
        }
    }

    private void FailPendingCommands(RelayConnection connection, long sessionId, string reason)
    {
        var unsentCount = 0;
        var unknownCount = 0;
        foreach (var correlationId in connection.PendingCommands.Keys)
        {
            if (connection.TakeCommand(correlationId) is { } pending)
            {
                if (pending.CancelBeforeSend())
                {
                    unsentCount++;
                }
                else
                {
                    unknownCount++;
                }
                pending.TimeoutCts.Cancel();
                pending.TimeoutCts.Dispose();
            }
        }

        if (unsentCount + unknownCount > 0)
        {
            var text = $"{reason}，未发送 {unsentCount} 条，结果未知 {unknownCount} 条";
            PostIfSessionActive(sessionId, () => PublishCommandFeedback(text, false));
        }
    }

    private void PublishCommandFeedback(string text, bool accepted, Action? onAccepted = null)
    {
        _store.AppendSystemEvent(text);
        if (accepted)
        {
            onAccepted?.Invoke();
        }
        _store.Bus.Publish(new CommandFeedbackEvent(text, accepted));
    }

    private void PostLinkStatus(long sessionId, RelayConnection? connection, string status, bool clearLease = false) =>
        PostIfLinkCurrent(sessionId, connection, () =>
        {
            if (clearLease)
            {
                _onLeaseChanged?.Invoke(string.Empty, false);
            }
            // Reconcile what actually reached the HUD. A fresh frame or the previous link's
            // cleanup may still be in the dispatcher when Stop/Start or reconnect takes over.
            foreach (var (topic, stale) in _store.State.StaleTopics.ToArray())
            {
                if (stale && connection?.Freshness.IsTopicStale(topic) != true)
                {
                    _store.SetTopicStaleness(topic, false);
                }
            }
            _store.SetConnectionStatus(status, connection is not null);
            _store.SetModuleStatus("custom_terminal", connection is not null);
        });

    private void PostIfLinkCurrent(long sessionId, RelayConnection? connection, Action action) =>
        PostIfSessionActive(sessionId, () =>
        {
            if (ReferenceEquals(_connection, connection))
            {
                action();
            }
        });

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

    private void ReportDiagnosticRateLimited(long sessionId, RelayConnection? connection, string message)
    {
        var nowMs = Environment.TickCount64;
        var prevMs = Interlocked.Read(ref _lastDiagnosticAtMs);
        if (nowMs - prevMs < 3000 || Interlocked.CompareExchange(ref _lastDiagnosticAtMs, nowMs, prevMs) != prevMs)
        {
            return;
        }

        _dispatcher.Post(() =>
        {
            if (IsDisposed || Interlocked.Read(ref _sessionId) != sessionId)
            {
                return;
            }
            if (connection is not null && !ReferenceEquals(_connection, connection))
            {
                return;
            }
            _store.AppendSystemEvent(message);
        });
    }

    private static async Task IgnoreErrorsAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        Stop();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        if (!BeginStopCore(out var cts, out var connectionTask, out _))
        {
            return;
        }

        var completed = await Task.WhenAny(connectionTask, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        if (ReferenceEquals(completed, connectionTask))
        {
            cts?.Dispose();
        }
        else if (cts is not null)
        {
            _ = connectionTask.ContinueWith(
                _ => cts.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}
