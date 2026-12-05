using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using RmClient.Core.Commands;
using RmClient.Transport.Protocol.Rm2027;

namespace RmClient.Transport.MultiClient;

/// <summary>
/// Loopback TCP relay server hosted by the Primary client.
/// Caches latest valid downlink frames per topic for first-frame alignment on replica handshake,
/// isolates per-replica backpressure with separate bounded control and telemetry queues, and routes commands/leases through CommandArbiter.
/// </summary>
public sealed class LocalRelayServer : IDisposable
{
    private const int ControlQueueCapacity = 64;
    private const int TelemetryQueueCapacity = 128;
    private const int HandshakeTimeoutMs = 5000;

    private sealed class ReplicaSession
    {
        public ReplicaSession(TcpClient client, string instanceId, CancellationToken serverToken)
        {
            Client = client;
            InstanceId = instanceId;
            Outbound = new RelayOutboundQueue(ControlQueueCapacity, TelemetryQueueCapacity);
            Cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        }

        public TcpClient Client { get; }
        public string InstanceId { get; }
        public RelayOutboundQueue Outbound { get; }
        public CancellationTokenSource Cts { get; }

        public void SendControl(byte[] frame)
        {
            if (!Outbound.TryWriteControl(frame))
            {
                // The replica will resolve pending commands when it observes the disconnect.
                Client.Dispose();
            }
        }
    }

    private readonly CommandArbiter _arbiter;
    private readonly IPAddress _bindAddress;
    private readonly int _requestedPort;
    private readonly Action<int, string>? _onTopologyChanged;
    private readonly int _leaseCheckIntervalMs;

    private readonly object _lifecycleGate = new();
    private readonly RelayGraphicSnapshot _graphics = new();
    private readonly object _sessionsGate = new();

    private readonly RelayTelemetrySnapshot _telemetry = new();
    private readonly Dictionary<string, ReplicaSession> _sessions = new(StringComparer.Ordinal);
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private Task? _leaseWatchTask;
    private volatile bool _disposed;

    public bool IsRunning { get; private set; }
    public int BoundPort { get; private set; }

    public int ConnectedReplicaCount
    {
        get
        {
            lock (_sessionsGate)
            {
                return _sessions.Count;
            }
        }
    }

    public string CustomControlOwnerId => _arbiter.CustomControlOwnerId;

    public LocalRelayServer(
        CommandArbiter arbiter,
        int port = 13333,
        IPAddress? bindAddress = null,
        Action<int, string>? onTopologyChanged = null,
        int leaseCheckIntervalMs = 250)
    {
        _arbiter = arbiter ?? throw new ArgumentNullException(nameof(arbiter));
        if (port is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), "Relay port must be in 0..65535.");
        }
        _requestedPort = port;
        _bindAddress = bindAddress ?? IPAddress.Loopback;
        _onTopologyChanged = onTopologyChanged;
        _leaseCheckIntervalMs = Math.Max(50, leaseCheckIntervalMs);
        _arbiter.OwnerChanged += OnArbiterOwnerChanged;
    }

    public void Start()
    {
        lock (_lifecycleGate)
        {
            if (_disposed || IsRunning)
            {
                return;
            }

            var listener = new TcpListener(_bindAddress, _requestedPort);
            listener.Start();
            BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;

            var cts = new CancellationTokenSource();
            _listener = listener;
            _cts = cts;
            IsRunning = true;

            _acceptTask = Task.Run(() => AcceptLoopAsync(listener, cts.Token), CancellationToken.None);
            _leaseWatchTask = Task.Run(() => LeaseWatchLoopAsync(cts.Token), CancellationToken.None);
        }

        NotifyTopologyChanged(_arbiter.CustomControlOwnerId);
    }

    public void Stop()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        Task? acceptTask;
        Task? leaseWatchTask;
        List<ReplicaSession> sessions;

        lock (_lifecycleGate)
        {
            if (!IsRunning)
            {
                return;
            }

            IsRunning = false;
            BoundPort = 0;
            listener = _listener;
            cts = _cts;
            acceptTask = _acceptTask;
            leaseWatchTask = _leaseWatchTask;
            _listener = null;
            _cts = null;
            _acceptTask = null;
            _leaseWatchTask = null;
        }

        try
        {
            listener?.Stop();
        }
        catch
        {
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        lock (_sessionsGate)
        {
            sessions = new List<ReplicaSession>(_sessions.Values);
            _sessions.Clear();
            foreach (var session in sessions)
                _arbiter.ReleaseCustomControlLease(session.InstanceId);
        }

        foreach (var session in sessions)
        {
            CloseSessionResources(session);
        }

        try
        {
            Task.WhenAll(
                acceptTask ?? Task.CompletedTask,
                leaseWatchTask ?? Task.CompletedTask)
                .Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
        }

        cts?.Dispose();
    }

    public void BroadcastDownlink(string topic, byte[] payload)
    {
        if (_disposed || string.IsNullOrEmpty(topic) || payload is null)
        {
            return;
        }

        lock (_sessionsGate)
        {
            var persistentGraphic = false;
            if (topic == Rm2027Topics.CustomByteBlock)
            {
                persistentGraphic = _graphics.Observe(payload);
            }
            else if (Rm2027Topics.TryGetMetadata(topic, out var meta)
                && meta.Direction == TopicDirection.Downlink && !meta.IsTriggered)
            {
                _telemetry.Observe(topic, payload, Environment.TickCount64);
            }

            if (!IsRunning || _sessions.Count == 0) return;
            var frame = Downlink(topic, payload);
            foreach (var session in _sessions.Values)
            {
                if (persistentGraphic) session.SendControl(frame);
                else session.Outbound.TryWriteStream(frame);
            }
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                client.NoDelay = true;
                _ = Task.Run(() => HandleClientAsync(client, token), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                client?.Dispose();
                break;
            }
            catch (ObjectDisposedException)
            {
                client?.Dispose();
                break;
            }
            catch (SocketException)
            {
                client?.Dispose();
                if (token.IsCancellationRequested)
                {
                    break;
                }
            }
            catch
            {
                client?.Dispose();
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverToken)
    {
        ReplicaSession? session = null;
        try
        {
            var stream = client.GetStream();
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
            handshakeCts.CancelAfter(HandshakeTimeoutMs);

            var helloFrame = await RelayProtocol.TryReadFrameAsync(stream, handshakeCts.Token).ConfigureAwait(false);
            if (helloFrame is null
                || helloFrame.Value.Type != RelayMessageType.Hello
                || !RelayProtocol.TryDecodeHello(helloFrame.Value.Payload, out var instanceId, out _)
                || string.Equals(instanceId, _arbiter.PrimaryInstanceId, StringComparison.Ordinal))
            {
                client.Dispose();
                return;
            }

            session = new ReplicaSession(client, instanceId, serverToken);

            InitialSnapshot snapshot;
            lock (_sessionsGate)
            {
                if (!IsRunning || _disposed || serverToken.IsCancellationRequested || _sessions.ContainsKey(instanceId))
                {
                    return;
                }
                snapshot = CaptureSnapshotLocked();
                _sessions.Add(instanceId, session);
            }

            NotifyTopologyChanged(_arbiter.CustomControlOwnerId);

            var writeTask = RunSessionWriteLoopAsync(session, stream, snapshot);
            var readTask = RunSessionReadLoopAsync(session, stream);
            var first = await Task.WhenAny(readTask, writeTask).ConfigureAwait(false);
            if (first != readTask || !readTask.IsCompletedSuccessfully)
            {
                client.Dispose();
            }
            session.Outbound.Complete();
            await Task.WhenAll(readTask, writeTask).ConfigureAwait(false);
        }
        catch
        {
            // Isolate replica faults from Primary and other replicas.
        }
        finally
        {
            if (session is not null)
            {
                var removed = false;
                lock (_sessionsGate)
                {
                    if (IsRegisteredLocked(session))
                    {
                        _sessions.Remove(session.InstanceId);
                        _arbiter.ReleaseCustomControlLease(session.InstanceId);
                        removed = true;
                    }
                }

                CloseSessionResources(session);

                if (removed && IsRunning && !_disposed)
                {
                    NotifyTopologyChanged(_arbiter.CustomControlOwnerId);
                }
            }
            else
            {
                try
                {
                    client.Dispose();
                }
                catch
                {
                }
            }
        }
    }

    private sealed record InitialSnapshot(string Owner, List<RelayTelemetrySnapshot.Sample> Topics, List<byte[]> Graphics);

    private InitialSnapshot CaptureSnapshotLocked() =>
        new(_arbiter.CustomControlOwnerId, _telemetry.Capture(), _graphics.Capture());

    private bool IsRegisteredLocked(ReplicaSession session) =>
        _sessions.TryGetValue(session.InstanceId, out var registered) && ReferenceEquals(registered, session);

    private static byte[] Downlink(string topic, byte[] payload) => RelayProtocol.BuildFrameBytes(
        RelayMessageType.DownlinkFrame, RelayProtocol.EncodeDownlinkFrame(topic, payload));

    private async Task RunSessionReadLoopAsync(ReplicaSession session, NetworkStream stream)
    {
        var token = session.Cts.Token;
        while (!token.IsCancellationRequested)
        {
            var frame = await RelayProtocol.TryReadFrameAsync(stream, token).ConfigureAwait(false);
            if (frame is null)
            {
                break;
            }

            switch (frame.Value.Type)
            {
                case RelayMessageType.CommandRequest:
                    if (RelayProtocol.TryDecodeCommandRequest(frame.Value.Payload, out var envelope) && envelope is not null)
                    {
                        var result = DispatchCommand(session, envelope, out var publication);
                        if (!string.IsNullOrEmpty(envelope.CorrelationId))
                        {
                            if (result.Accepted && publication is not null)
                            {
                                SendCommandResponse(session, RelayMessageType.CommandQueued, envelope.CorrelationId,
                                    new CommandDispatchResult(true, "等待 MQTT 发布"));
                                _ = ForwardPublicationResultAsync(session, publication, token);
                            }
                            else
                            {
                                SendCommandResponse(session, RelayMessageType.CommandResponse, envelope.CorrelationId, result);
                            }
                        }
                    }
                    break;

                case RelayMessageType.LeaseRequest:
                    if (RelayProtocol.TryDecodeLeaseRequest(frame.Value.Payload, out var reqInstanceId, out var acquire))
                    {
                        HandleLeaseRequest(session, reqInstanceId, acquire);
                    }
                    break;

                case RelayMessageType.Ping:
                    var pongFrame = RelayProtocol.BuildFrameBytes(RelayMessageType.Pong, ReadOnlySpan<byte>.Empty);
                    session.Outbound.TryWriteStream(pongFrame);
                    break;
            }
        }
    }

    private void HandleLeaseRequest(ReplicaSession session, string requestedId, bool acquire)
    {
        lock (_sessionsGate)
        {
            if (!IsRunning || !IsRegisteredLocked(session)) return;
            var ownerBefore = _arbiter.CustomControlOwnerId;
            if (string.Equals(requestedId, session.InstanceId, StringComparison.Ordinal))
            {
                if (acquire) _arbiter.AcquireCustomControlLease(session.InstanceId);
                else _arbiter.ReleaseCustomControlLease(session.InstanceId);
            }
            var ownerAfter = _arbiter.CustomControlOwnerId;
            if (string.Equals(ownerBefore, ownerAfter, StringComparison.Ordinal))
            {
                session.SendControl(RelayProtocol.BuildFrameBytes(RelayMessageType.LeaseNotice,
                    RelayProtocol.EncodeLeaseNotice(ownerAfter)));
            }
        }
    }

    private CommandDispatchResult DispatchCommand(ReplicaSession session, CommandEnvelope envelope, out RelayCommandPublication? publication)
    {
        lock (_sessionsGate)
        {
            if (!IsRunning || !IsRegisteredLocked(session)
                || !string.Equals(envelope.SenderInstanceId, session.InstanceId, StringComparison.Ordinal))
            {
                publication = null;
                return new CommandDispatchResult(false, "指令身份与当前副端会话不匹配");
            }
            if (envelope.Kind == RelayCommandKind.SendKeyboardMouse)
            {
                publication = null;
                return new CommandDispatchResult(false, "仅主端允许发送键鼠控制流");
            }
            return DispatchBoundCommand(envelope with { SenderInstanceId = session.InstanceId }, out publication);
        }
    }

    private CommandDispatchResult DispatchBoundCommand(CommandEnvelope envelope, out RelayCommandPublication? publication)
    {
        publication = null;
        if (envelope.Kind == RelayCommandKind.SendCustomControl)
        {
            return _arbiter.DispatchEnvelope(envelope);
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (envelope.SentAtUnixMs <= now - RelayProtocol.DiscreteCommandLifetimeMs
            || envelope.SentAtUnixMs > now + RelayProtocol.DiscreteCommandLifetimeMs)
        {
            return new CommandDispatchResult(false, "指令已过期或时间戳无效，未执行");
        }

        var remainingMs = RelayProtocol.DiscreteCommandLifetimeMs - Math.Max(0, now - envelope.SentAtUnixMs);
        return _arbiter.DispatchEnvelope(envelope, Environment.TickCount64 + remainingMs, out publication);
    }

    private static async Task ForwardPublicationResultAsync(
        ReplicaSession session, RelayCommandPublication publication, CancellationToken token)
    {
        try
        {
            var result = await publication.Completion.WaitAsync(token).ConfigureAwait(false);
            SendCommandResponse(session, RelayMessageType.CommandResponse, publication.CorrelationId, result);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A closed replica connection cannot receive the terminal result.
        }
    }

    private static void SendCommandResponse(
        ReplicaSession session, RelayMessageType type, string correlationId, CommandDispatchResult result)
    {
        var payload = RelayProtocol.EncodeCommandResponse(correlationId, result.Accepted, result.Message);
        session.SendControl(RelayProtocol.BuildFrameBytes(type, payload));
    }

    private static async Task RunSessionWriteLoopAsync(ReplicaSession session, NetworkStream stream, InitialSnapshot snapshot)
    {
        var token = session.Cts.Token;
        await RelayProtocol.WriteFrameAsync(stream, RelayMessageType.LeaseNotice,
            RelayProtocol.EncodeLeaseNotice(snapshot.Owner), token).ConfigureAwait(false);
        foreach (var (topic, payload, receivedAt) in snapshot.Topics)
        {
            var age = (int)Math.Clamp(Environment.TickCount64 - receivedAt, 0, int.MaxValue);
            if (age > 0)
            {
                var metadata = RelayProtocol.EncodeDownlinkFrame(topic, Array.Empty<byte>(), age);
                await RelayProtocol.WriteFrameAsync(stream, RelayMessageType.SnapshotAge, metadata, token).ConfigureAwait(false);
            }
            await stream.WriteAsync(Downlink(topic, payload), token).ConfigureAwait(false);
        }
        foreach (var graphic in snapshot.Graphics)
            await stream.WriteAsync(graphic, token).ConfigureAwait(false);

        await foreach (var frameBytes in session.Outbound.ReadAllAsync(token).ConfigureAwait(false))
        {
            await stream.WriteAsync(frameBytes, token).ConfigureAwait(false);
        }
    }

    private async Task LeaseWatchLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(_leaseCheckIntervalMs, token).ConfigureAwait(false);
                _arbiter.EvaluateLeaseExpiration();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void OnArbiterOwnerChanged(string ownerInstanceId)
    {
        List<ReplicaSession> targets;
        lock (_sessionsGate)
        {
            targets = new List<ReplicaSession>(_sessions.Values);
        }

        if (targets.Count > 0)
        {
            var noticePayload = RelayProtocol.EncodeLeaseNotice(ownerInstanceId);
            var noticeFrame = RelayProtocol.BuildFrameBytes(RelayMessageType.LeaseNotice, noticePayload);
            foreach (var session in targets)
            {
                session.SendControl(noticeFrame);
            }
        }

        NotifyTopologyChanged(ownerInstanceId);
    }

    private void NotifyTopologyChanged(string ownerInstanceId)
    {
        try
        {
            _onTopologyChanged?.Invoke(ConnectedReplicaCount, ownerInstanceId);
        }
        catch
        {
        }
    }

    private static void CloseSessionResources(ReplicaSession session)
    {
        session.Outbound.Complete();
        try
        {
            session.Cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        try
        {
            session.Client.Dispose();
        }
        catch
        {
        }
        session.Cts.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _arbiter.OwnerChanged -= OnArbiterOwnerChanged;
        Stop();
    }
}
