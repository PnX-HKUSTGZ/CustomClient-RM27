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
public sealed class LocalRelayServer : IDisposable, IAsyncDisposable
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
            if (Outbound.IsCompleted)
            {
                return;
            }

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

    private readonly RelayTelemetrySnapshot _telemetry;
    private readonly Dictionary<string, ReplicaSession> _sessions = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _activeClientTasks = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private Task? _leaseWatchTask;
    private volatile bool _isRunning;
    private int _disposed;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public bool IsRunning
    {
        get => _isRunning;
        private set => _isRunning = value;
    }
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
        int leaseCheckIntervalMs = 250,
        uint initialActiveRobot = 3)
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
        _telemetry = new RelayTelemetrySnapshot(initialActiveRobot);
        _arbiter.OwnerChanged += OnArbiterOwnerChanged;
    }

    public void Start()
    {
        lock (_lifecycleGate)
        {
            if (IsDisposed || IsRunning)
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
        if (!BeginStopCore(out var cts, out var shutdownTask))
        {
            return;
        }

        var exitedInTime = false;
        try
        {
            exitedInTime = shutdownTask.Wait(TimeSpan.FromSeconds(2));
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
            _ = shutdownTask.ContinueWith(
                _ => cts.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private bool BeginStopCore(out CancellationTokenSource? cts, out Task shutdownTask)
    {
        TcpListener? listener;
        Task? acceptTask;
        Task? leaseWatchTask;
        List<ReplicaSession> sessions;
        string? changedOwner = null;

        lock (_lifecycleGate)
        {
            if (!IsRunning)
            {
                cts = null;
                shutdownTask = Task.CompletedTask;
                return false;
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

            lock (_sessionsGate)
            {
                sessions = new List<ReplicaSession>(_sessions.Values);
                _sessions.Clear();
                foreach (var session in sessions)
                {
                    changedOwner = _arbiter.ChangeCustomControlLease(session.InstanceId, acquire: false, out _) ?? changedOwner;
                }
            }

            try { listener?.Stop(); } catch { }
            try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        }

        _arbiter.PublishOwnerChange(changedOwner);
        if (sessions.Count > 0 && changedOwner is null)
        {
            NotifyTopologyChanged(_arbiter.CustomControlOwnerId);
        }

        foreach (var session in sessions)
        {
            CancelSessionResources(session);
        }

        Task[] clientTasks;
        lock (_sessionsGate)
        {
            clientTasks = new Task[_activeClientTasks.Count];
            _activeClientTasks.CopyTo(clientTasks);
        }

        var allTasks = new List<Task>(clientTasks.Length + 2)
        {
            acceptTask ?? Task.CompletedTask,
            leaseWatchTask ?? Task.CompletedTask,
        };
        allTasks.AddRange(clientTasks);
        shutdownTask = Task.WhenAll(allTasks);
        return true;
    }

    public void BroadcastDownlink(string topic, byte[] payload)
    {
        if (IsDisposed || string.IsNullOrEmpty(topic) || payload is null)
        {
            return;
        }

        byte[] frame;
        try
        {
            frame = Downlink(topic, payload);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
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
                && meta.Direction == TopicDirection.Downlink && meta.CacheInRelaySnapshot)
            {
                _telemetry.Observe(topic, payload, Environment.TickCount64);
            }

            if (!IsRunning || _sessions.Count == 0) return;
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
                TrackClientTask(client, token);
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
                try { await Task.Delay(50, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
            catch
            {
                client?.Dispose();
                try { await Task.Delay(50, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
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
                if (!IsRunning || IsDisposed || serverToken.IsCancellationRequested || _sessions.ContainsKey(instanceId))
                {
                    return;
                }
                snapshot = CaptureSnapshotLocked();
                _sessions.Add(instanceId, session);
            }

            NotifyTopologyChanged(_arbiter.CustomControlOwnerId);

            var writeTask = RunSessionWriteLoopAsync(session, stream, snapshot);
            var readTask = RunSessionReadLoopAsync(session, stream);
            await Task.WhenAny(readTask, writeTask).ConfigureAwait(false);
            session.Outbound.Complete();
            try { session.Cts.Cancel(); } catch (ObjectDisposedException) { }
            client.Dispose();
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
                string? changedOwner = null;
                lock (_sessionsGate)
                {
                    if (IsRegisteredLocked(session))
                    {
                        _sessions.Remove(session.InstanceId);
                        changedOwner = _arbiter.ChangeCustomControlLease(session.InstanceId, acquire: false, out _);
                        removed = true;
                    }
                }

                _arbiter.PublishOwnerChange(changedOwner);
                CancelSessionResources(session);
                try
                {
                    session.Cts.Dispose();
                }
                catch (ObjectDisposedException)
                {
                }

                if (removed && changedOwner is null && IsRunning && !IsDisposed)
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

    private void TrackClientTask(TcpClient client, CancellationToken serverToken)
    {
        lock (_sessionsGate)
        {
            Task? task = null;
            task = Task.Run(async () =>
            {
                try
                {
                    await HandleClientAsync(client, serverToken).ConfigureAwait(false);
                }
                finally
                {
                    lock (_sessionsGate)
                    {
                        if (task is not null)
                        {
                            _activeClientTasks.Remove(task);
                        }
                    }
                }
            }, CancellationToken.None);

            _activeClientTasks.Add(task);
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
                    session.Outbound.TryWriteBestEffort(pongFrame);
                    break;
            }
        }
    }

    private void HandleLeaseRequest(ReplicaSession session, string requestedId, bool acquire)
    {
        string? changedOwner = null;
        lock (_sessionsGate)
        {
            if (!IsRunning || !IsRegisteredLocked(session)) return;

            string owner;
            if (string.Equals(requestedId, session.InstanceId, StringComparison.Ordinal))
            {
                changedOwner = _arbiter.ChangeCustomControlLease(session.InstanceId, acquire, out owner);
            }
            else
            {
                owner = _arbiter.ReadLeaseOwner();
            }
            if (changedOwner is null)
            {
                session.SendControl(RelayProtocol.BuildFrameBytes(RelayMessageType.LeaseNotice,
                    RelayProtocol.EncodeLeaseNotice(owner)));
            }
        }
        _arbiter.PublishOwnerChange(changedOwner);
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
        }
        return DispatchBoundCommand(envelope with { SenderInstanceId = session.InstanceId }, out publication);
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
        catch (Exception)
        {
            // Isolate response-forwarding faults from the relay server.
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
        if (IsDisposed || !IsRunning) return;
        // A snapshot or dispatch can discover lease expiry while holding the session lock.
        if (Monitor.IsEntered(_sessionsGate))
        {
            _ = Task.Run(() => OnArbiterOwnerChanged(ownerInstanceId));
            return;
        }

        lock (_sessionsGate)
        {
            // An older notification may arrive after a newer lease has been committed.
            ownerInstanceId = _arbiter.ReadLeaseOwner();
            if (_sessions.Count > 0)
            {
                var noticePayload = RelayProtocol.EncodeLeaseNotice(ownerInstanceId);
                var noticeFrame = RelayProtocol.BuildFrameBytes(RelayMessageType.LeaseNotice, noticePayload);
                foreach (var session in _sessions.Values)
                {
                    session.SendControl(noticeFrame);
                }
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

    private static void CancelSessionResources(ReplicaSession session)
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
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _arbiter.OwnerChanged -= OnArbiterOwnerChanged;
        Stop();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _arbiter.OwnerChanged -= OnArbiterOwnerChanged;
        if (!BeginStopCore(out var cts, out var shutdownTask))
        {
            return;
        }

        var completed = await Task.WhenAny(shutdownTask, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        if (ReferenceEquals(completed, shutdownTask))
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
}
