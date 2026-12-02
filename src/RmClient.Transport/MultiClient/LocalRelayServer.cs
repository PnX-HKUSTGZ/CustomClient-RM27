using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using RmClient.Transport.Protocol.Rm2027;

namespace RmClient.Transport.MultiClient;

/// <summary>
/// Loopback TCP relay server hosted by the Primary client.
/// Caches latest valid downlink frames per topic for first-frame alignment on replica handshake,
/// isolates per-replica backpressure with bounded DropOldest channels, and routes commands/leases through CommandArbiter.
/// </summary>
public sealed class LocalRelayServer : IDisposable
{
    private const int SessionQueueCapacity = 128;
    private const int HandshakeTimeoutMs = 5000;

    private static readonly string[] SnapshotPriorityTopics =
    {
        Rm2027Topics.GameStatus,
        Rm2027Topics.RobotStaticStatus,
        Rm2027Topics.RobotDynamicStatus,
    };

    private sealed class ReplicaSession
    {
        public ReplicaSession(long id, TcpClient client, string instanceId, string robotId, CancellationToken serverToken)
        {
            Id = id;
            Client = client;
            InstanceId = instanceId;
            RobotId = robotId;
            Outbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(SessionQueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
            });
            Cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        }

        public long Id { get; }
        public TcpClient Client { get; }
        public string InstanceId { get; }
        public string RobotId { get; }
        public Channel<byte[]> Outbound { get; }
        public CancellationTokenSource Cts { get; }
    }

    private readonly CommandArbiter _arbiter;
    private readonly IPAddress _bindAddress;
    private readonly int _requestedPort;
    private readonly Action<int, string>? _onTopologyChanged;
    private readonly int _leaseCheckIntervalMs;

    private readonly object _lifecycleGate = new();
    private readonly object _cacheGate = new();
    private readonly object _sessionsGate = new();

    private readonly Dictionary<string, byte[]> _latestDownlinkCache = new(StringComparer.Ordinal);
    private readonly Dictionary<long, ReplicaSession> _sessions = new();

    private long _nextSessionId;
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

        var payloadCopy = payload.Length == 0 ? Array.Empty<byte>() : (byte[])payload.Clone();
        lock (_cacheGate)
        {
            _latestDownlinkCache[topic] = payloadCopy;
        }

        if (!IsRunning)
        {
            return;
        }

        List<ReplicaSession>? targets;
        lock (_sessionsGate)
        {
            if (_sessions.Count == 0)
            {
                return;
            }
            targets = new List<ReplicaSession>(_sessions.Values);
        }

        var body = RelayProtocol.EncodeDownlinkFrame(topic, payloadCopy);
        var frameBytes = RelayProtocol.BuildFrameBytes(RelayMessageType.DownlinkFrame, body);
        foreach (var session in targets)
        {
            session.Outbound.Writer.TryWrite(frameBytes);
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
                || !RelayProtocol.TryDecodeHello(helloFrame.Value.Payload, out var instanceId, out var robotId))
            {
                client.Dispose();
                return;
            }

            var sessionId = Interlocked.Increment(ref _nextSessionId);
            session = new ReplicaSession(sessionId, client, instanceId, robotId, serverToken);

            lock (_sessionsGate)
            {
                if (!IsRunning || _disposed || serverToken.IsCancellationRequested)
                {
                    CloseSessionResources(session);
                    return;
                }
                _sessions[sessionId] = session;
            }

            EnqueueSnapshotAndLease(session);
            NotifyTopologyChanged(_arbiter.CustomControlOwnerId);

            var writeTask = RunSessionWriteLoopAsync(session, stream);
            await RunSessionReadLoopAsync(session, stream).ConfigureAwait(false);
            session.Outbound.Writer.TryComplete();
            await writeTask.ConfigureAwait(false);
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
                    removed = _sessions.Remove(session.Id);
                }

                CloseSessionResources(session);
                _arbiter.ReleaseCustomControlLease(session.InstanceId);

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

    private void EnqueueSnapshotAndLease(ReplicaSession session)
    {
        List<(string Topic, byte[] Payload)> orderedSnapshot;
        lock (_cacheGate)
        {
            orderedSnapshot = new List<(string Topic, byte[] Payload)>(_latestDownlinkCache.Count);
            var added = new HashSet<string>(StringComparer.Ordinal);
            foreach (var priorityTopic in SnapshotPriorityTopics)
            {
                if (_latestDownlinkCache.TryGetValue(priorityTopic, out var priorityPayload))
                {
                    orderedSnapshot.Add((priorityTopic, priorityPayload));
                    added.Add(priorityTopic);
                }
            }

            var remainingTopics = new List<string>(_latestDownlinkCache.Count);
            foreach (var topic in _latestDownlinkCache.Keys)
            {
                if (!added.Contains(topic))
                {
                    remainingTopics.Add(topic);
                }
            }
            remainingTopics.Sort(StringComparer.Ordinal);
            foreach (var topic in remainingTopics)
            {
                orderedSnapshot.Add((topic, _latestDownlinkCache[topic]));
            }
        }

        foreach (var (topic, payload) in orderedSnapshot)
        {
            var body = RelayProtocol.EncodeDownlinkFrame(topic, payload);
            var frameBytes = RelayProtocol.BuildFrameBytes(RelayMessageType.DownlinkFrame, body);
            session.Outbound.Writer.TryWrite(frameBytes);
        }

        var leasePayload = RelayProtocol.EncodeLeaseNotice(_arbiter.CustomControlOwnerId);
        var leaseFrame = RelayProtocol.BuildFrameBytes(RelayMessageType.LeaseNotice, leasePayload);
        session.Outbound.Writer.TryWrite(leaseFrame);
    }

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
                        var result = _arbiter.DispatchEnvelope(envelope);
                        if (!string.IsNullOrEmpty(envelope.CorrelationId))
                        {
                            var respPayload = RelayProtocol.EncodeCommandResponse(envelope.CorrelationId, result.Accepted, result.Message);
                            var respFrame = RelayProtocol.BuildFrameBytes(RelayMessageType.CommandResponse, respPayload);
                            session.Outbound.Writer.TryWrite(respFrame);
                        }
                    }
                    break;

                case RelayMessageType.LeaseRequest:
                    if (RelayProtocol.TryDecodeLeaseRequest(frame.Value.Payload, out var reqInstanceId, out var acquire))
                    {
                        var ownerBefore = _arbiter.CustomControlOwnerId;
                        if (acquire)
                        {
                            _arbiter.AcquireCustomControlLease(reqInstanceId);
                        }
                        else
                        {
                            _arbiter.ReleaseCustomControlLease(reqInstanceId);
                        }
                        var ownerAfter = _arbiter.CustomControlOwnerId;
                        // Ensure requester sees confirmation even when owner did not change (e.g. renewal).
                        if (string.Equals(ownerBefore, ownerAfter, StringComparison.Ordinal))
                        {
                            var noticePayload = RelayProtocol.EncodeLeaseNotice(ownerAfter);
                            var noticeFrame = RelayProtocol.BuildFrameBytes(RelayMessageType.LeaseNotice, noticePayload);
                            session.Outbound.Writer.TryWrite(noticeFrame);
                        }
                    }
                    break;

                case RelayMessageType.Ping:
                    var pongFrame = RelayProtocol.BuildFrameBytes(RelayMessageType.Pong, ReadOnlySpan<byte>.Empty);
                    session.Outbound.Writer.TryWrite(pongFrame);
                    break;
            }
        }
    }

    private static async Task RunSessionWriteLoopAsync(ReplicaSession session, NetworkStream stream)
    {
        try
        {
            await foreach (var frameBytes in session.Outbound.Reader.ReadAllAsync(session.Cts.Token).ConfigureAwait(false))
            {
                await stream.WriteAsync(frameBytes, session.Cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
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
                session.Outbound.Writer.TryWrite(noticeFrame);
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
        session.Outbound.Writer.TryComplete();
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
