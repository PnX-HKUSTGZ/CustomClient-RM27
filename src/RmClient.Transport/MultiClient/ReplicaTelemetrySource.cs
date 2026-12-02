using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using RmClient.Core.Commands;
using RmClient.Core.State;
using RmClient.Transport.Abstractions;
using RmClient.Transport.Protocol.Rm2027;

namespace RmClient.Transport.MultiClient;

/// <summary>
/// Secondary (Replica) telemetry source and command proxy communicating with LocalRelayServer
/// over loopback length-prefixed TCP. Decodes mirrored downlink frames into the local TerminalStore
/// and forwards operator commands / lease requests back to Primary.
/// </summary>
public sealed class ReplicaTelemetrySource : ITelemetrySource, ICommandTransport, IDisposable
{
    private const int InitialReconnectDelayMs = 200;
    private const int MaxReconnectDelayMs = 2000;
    private const int OutboundQueueCapacity = 128;
    private const int PingIntervalMs = 2000;

    private readonly TerminalStore _store;
    private readonly IMainThreadDispatcher _dispatcher;
    private readonly ClientSessionIdentity _identity;
    private readonly string _relayHost;
    private readonly int _relayPort;
    private readonly RadarWireFormat _radarWireFormat;
    private readonly int _commandTimeoutMs;
    private readonly Action<string, bool>? _onLeaseChanged;

    private readonly object _lifecycleGate = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<CommandDispatchResult>> _pendingCommands = new(StringComparer.Ordinal);

    private CancellationTokenSource? _cts;
    private Task? _connectionTask;
    private Channel<byte[]>? _outboundChannel;
    private long _sessionId;
    private long _framesReceived;
    private volatile bool _isConnected;
    private volatile bool _disposed;
    private volatile string _customControlOwnerId = string.Empty;

    public bool IsRunning { get; private set; }
    public bool IsPaused { get; private set; }
    public bool IsLive => true;
    public bool IsConnected => _isConnected;
    public long FramesReceived => Interlocked.Read(ref _framesReceived);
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
        Action<string, bool>? onLeaseChanged = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _relayHost = string.IsNullOrWhiteSpace(relayHost) ? "127.0.0.1" : relayHost.Trim();
        _relayPort = relayPort;
        _radarWireFormat = radarWireFormat;
        _commandTimeoutMs = Math.Max(100, commandTimeoutMs);
        _onLeaseChanged = onLeaseChanged;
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
            _cts = new CancellationTokenSource();
            _outboundChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(OutboundQueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
            });
            var token = _cts.Token;
            _connectionTask = Task.Run(() => RunConnectionLoopAsync(sessionId, token), CancellationToken.None);
        }

        PostIfSessionActive(sessionId, () =>
            _store.SetConnectionStatus("代理 · 重连中", false));
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Task? connectionTask;
        Channel<byte[]>? outboundChannel;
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
            connectionTask = _connectionTask;
            outboundChannel = _outboundChannel;
            _cts = null;
            _connectionTask = null;
            _outboundChannel = null;
        }

        outboundChannel?.Writer.TryComplete();
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        FailPendingCommands("代理连接已关闭");

        try
        {
            (connectionTask ?? Task.CompletedTask).Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
        }

        cts?.Dispose();
        PostIfSessionActive(stopSessionId, () =>
            _store.SetConnectionStatus("代理 · 已断开", false));
    }

    public void SetPaused(bool paused)
    {
        IsPaused = paused;
    }

    public void Tick(double deltaSeconds)
    {
    }

    public Task<bool> RequestCustomControlLeaseAsync(bool acquire, CancellationToken ct = default)
    {
        if (!_isConnected || !IsRunning || _disposed)
        {
            return Task.FromResult(false);
        }

        var channel = _outboundChannel;
        if (channel is null)
        {
            return Task.FromResult(false);
        }

        var payload = RelayProtocol.EncodeLeaseRequest(_identity.InstanceId, acquire);
        var frameBytes = RelayProtocol.BuildFrameBytes(RelayMessageType.LeaseRequest, payload);
        return Task.FromResult(channel.Writer.TryWrite(frameBytes));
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
        SendStreamCommand(
            RelayCommandKind.SendKeyboardMouse,
            RelayProtocol.EncodeKeyboardMousePayload(mouseX, mouseY, mouseZ, leftDown, rightDown, keyboardValue, midDown),
            "已转发键鼠控制");

    public CommandDispatchResult SendCustomControl(byte[] data)
    {
        if (data is null)
        {
            return new CommandDispatchResult(false, "自定义控制数据不能为空");
        }
        return SendStreamCommand(RelayCommandKind.SendCustomControl, data, $"已转发自定义控制 ({data.Length} B)");
    }

    private CommandDispatchResult SendStreamCommand(RelayCommandKind kind, byte[] payload, string acceptedMessage)
    {
        if (!_isConnected || !IsRunning || _disposed)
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

        var channel = _outboundChannel;
        if (channel is null)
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
        return channel.Writer.TryWrite(frameBytes)
            ? new CommandDispatchResult(true, acceptedMessage)
            : new CommandDispatchResult(false, "代理发送队列已满");
    }

    private CommandDispatchResult SendDiscreteCommand(RelayCommandKind kind, string idempotencyKey, byte[] payload)
    {
        if (!_isConnected || !IsRunning || _disposed)
        {
            return new CommandDispatchResult(false, "代理未连接主端，指令未发送");
        }

        var channel = _outboundChannel;
        if (channel is null)
        {
            return new CommandDispatchResult(false, "代理发送队列不可用");
        }

        var correlationId = Guid.NewGuid().ToString("N")[..12];
        var tcs = new TaskCompletionSource<CommandDispatchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingCommands[correlationId] = tcs;

        try
        {
            var envelope = new CommandEnvelope(
                correlationId,
                idempotencyKey,
                _identity.InstanceId,
                kind,
                payload,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var reqBytes = RelayProtocol.EncodeCommandRequest(envelope);
            var frameBytes = RelayProtocol.BuildFrameBytes(RelayMessageType.CommandRequest, reqBytes);
            if (!channel.Writer.TryWrite(frameBytes))
            {
                return new CommandDispatchResult(false, "代理发送队列已满");
            }

            if (tcs.Task.Wait(_commandTimeoutMs))
            {
                return tcs.Task.Result;
            }
            return new CommandDispatchResult(false, $"等待主端指令回执超时 ({_commandTimeoutMs} ms)");
        }
        finally
        {
            _pendingCommands.TryRemove(correlationId, out _);
        }
    }

    private async Task RunConnectionLoopAsync(long sessionId, CancellationToken token)
    {
        var backoffMs = InitialReconnectDelayMs;
        while (!token.IsCancellationRequested && IsSessionActive(sessionId))
        {
            TcpClient? client = null;
            CancellationTokenSource? linkCts = null;
            try
            {
                client = new TcpClient { NoDelay = true };
                await client.ConnectAsync(_relayHost, _relayPort, token).ConfigureAwait(false);

                var stream = client.GetStream();
                var helloPayload = RelayProtocol.EncodeHello(_identity.InstanceId, _identity.RobotId);
                await RelayProtocol.WriteFrameAsync(stream, RelayMessageType.Hello, helloPayload, token).ConfigureAwait(false);

                backoffMs = InitialReconnectDelayMs;
                _isConnected = true;
                PostIfSessionActive(sessionId, () =>
                {
                    _store.SetConnectionStatus("代理 · 已连接主端", true);
                    _store.SetModuleStatus("custom_terminal", true);
                });

                DrainStaleOutbound();
                linkCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                var linkToken = linkCts.Token;

                var readTask = RunReadLoopAsync(sessionId, stream, linkToken);
                var writeTask = RunWriteLoopAsync(stream, linkToken);
                var pingTask = RunPingLoopAsync(linkToken);

                await Task.WhenAny(readTask, writeTask, pingTask).ConfigureAwait(false);
                linkCts.Cancel();
                await Task.WhenAll(IgnoreErrorsAsync(readTask), IgnoreErrorsAsync(writeTask), IgnoreErrorsAsync(pingTask)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch
            {
            }
            finally
            {
                _isConnected = false;
                linkCts?.Dispose();
                client?.Dispose();
                FailPendingCommands("代理连接已断开");
            }

            if (token.IsCancellationRequested || !IsSessionActive(sessionId))
            {
                break;
            }

            PostIfSessionActive(sessionId, () =>
            {
                _store.SetConnectionStatus("代理 · 重连中", false);
                _store.SetModuleStatus("custom_terminal", false);
            });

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

    private async Task RunReadLoopAsync(long sessionId, NetworkStream stream, CancellationToken token)
    {
        while (!token.IsCancellationRequested && IsSessionActive(sessionId))
        {
            var frame = await RelayProtocol.TryReadFrameAsync(stream, token).ConfigureAwait(false);
            if (frame is null)
            {
                break;
            }

            switch (frame.Value.Type)
            {
                case RelayMessageType.DownlinkFrame:
                    if (RelayProtocol.TryDecodeDownlinkFrame(frame.Value.Payload, out var topic, out var rawPayload)
                        && Rm2027Codec.TryDecodeDownlink(topic, rawPayload, _radarWireFormat, out var decoded, out _)
                        && decoded is not null)
                    {
                        Interlocked.Increment(ref _framesReceived);
                        var capturedTopic = topic;
                        var capturedDecoded = decoded;
                        PostIfSessionActive(sessionId, () =>
                        {
                            _store.SetTopicStaleness(capturedTopic, false);
                            Rm2027DownlinkMapper.Apply(_store, capturedDecoded);
                        });
                    }
                    break;

                case RelayMessageType.CommandResponse:
                    if (RelayProtocol.TryDecodeCommandResponse(frame.Value.Payload, out var corrId, out var accepted, out var msg)
                        && _pendingCommands.TryRemove(corrId, out var pending))
                    {
                        pending.TrySetResult(new CommandDispatchResult(accepted, msg));
                    }
                    break;

                case RelayMessageType.LeaseNotice:
                    if (RelayProtocol.TryDecodeLeaseNotice(frame.Value.Payload, out var ownerInstanceId))
                    {
                        _customControlOwnerId = ownerInstanceId;
                        var isLocal = string.Equals(ownerInstanceId, _identity.InstanceId, StringComparison.Ordinal);
                        PostIfSessionActive(sessionId, () => _onLeaseChanged?.Invoke(ownerInstanceId, isLocal));
                    }
                    break;
            }
        }
    }

    private async Task RunWriteLoopAsync(NetworkStream stream, CancellationToken token)
    {
        var channel = _outboundChannel;
        if (channel is null)
        {
            return;
        }
        while (!token.IsCancellationRequested)
        {
            var frameBytes = await channel.Reader.ReadAsync(token).ConfigureAwait(false);
            await stream.WriteAsync(frameBytes, token).ConfigureAwait(false);
        }
    }

    private async Task RunPingLoopAsync(CancellationToken token)
    {
        var pingFrame = RelayProtocol.BuildFrameBytes(RelayMessageType.Ping, ReadOnlySpan<byte>.Empty);
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(PingIntervalMs, token).ConfigureAwait(false);
            _outboundChannel?.Writer.TryWrite(pingFrame);
        }
    }

    private void DrainStaleOutbound()
    {
        var channel = _outboundChannel;
        if (channel is null)
        {
            return;
        }
        while (channel.Reader.TryRead(out _))
        {
        }
    }

    private void FailPendingCommands(string reason)
    {
        foreach (var pair in _pendingCommands)
        {
            if (_pendingCommands.TryRemove(pair.Key, out var tcs))
            {
                tcs.TrySetResult(new CommandDispatchResult(false, reason));
            }
        }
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
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Stop();
    }
}
