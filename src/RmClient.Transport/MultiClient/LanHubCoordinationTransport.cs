using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using RmClient.Core.Events.Tactical;
using RmClient.Core.Settings;
using RmClient.Core.State;
using RmClient.Transport.Abstractions;

namespace RmClient.Transport.MultiClient;

/// <summary>
/// Training-ground LAN tactical coordination hub using pure System.Net.Sockets length-prefixed TCP.
/// Disabled by default (TeamSyncMode.Off); explicitly started only when TeamSyncMode == LanHub.
/// Wire layout: [int32 big-endian bodyLen][byte msgType: 0x01=Macro, 0x02=PeerAim][payload].
/// </summary>
public sealed class LanHubCoordinationTransport : ICoordinationTransport
{
    public const byte MsgTypeMacro = 0x01;
    public const byte MsgTypePeerAim = 0x02;
    private const int ChannelCapacity = 64;
    private const int MaxFrameBodyBytes = 4096;
    private const int ReconnectDelayMs = 400;

    private sealed class ClientConnection
    {
        public ClientConnection(long id, TcpClient client, CancellationToken parentToken)
        {
            Id = id;
            Client = client;
            Outbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(ChannelCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
            });
            Cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        }

        public long Id { get; }
        public TcpClient Client { get; }
        public Channel<byte[]> Outbound { get; }
        public CancellationTokenSource Cts { get; }
    }

    private readonly TerminalStore _store;
    private readonly IMainThreadDispatcher? _dispatcher;
    private readonly string _host;
    private readonly int _port;
    private readonly bool _isHost;

    private readonly object _gate = new();
    private readonly List<ClientConnection> _clients = new();

    private CancellationTokenSource? _cts;
    private TcpListener? _listener;
    private Task? _workerTask;
    private Channel<byte[]>? _clientOutbound;
    private long _nextClientId;
    private volatile bool _isConnected;
    private volatile bool _disposed;

    public LanHubCoordinationTransport(
        TerminalStore store,
        IMainThreadDispatcher? dispatcher,
        string host,
        int port,
        bool isHost)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _dispatcher = dispatcher;
        _host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
        _port = port;
        _isHost = isHost;
    }

    public TeamSyncMode Mode => TeamSyncMode.LanHub;
    public bool IsActive { get; private set; }
    public int BoundPort { get; private set; }
    public int ConnectedClientsCount
    {
        get
        {
            lock (_gate)
            {
                return _clients.Count;
            }
        }
    }

    public string StatusText => !IsActive
        ? "LAN Hub 未启动"
        : (_isHost
            ? $"LAN Hub 主机监听 {_host}:{BoundPort} · 连接 {ConnectedClientsCount}"
            : (_isConnected ? $"LAN Hub 已连接 {_host}:{_port}" : $"LAN Hub 连接中 {_host}:{_port}"));

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || IsActive)
            {
                return;
            }

            _cts = new CancellationTokenSource();
            var ct = _cts.Token;

            if (_isHost)
            {
                var bindIp = IPAddress.TryParse(_host, out var parsedIp) ? parsedIp : IPAddress.Any;
                _listener = new TcpListener(bindIp, _port);
                _listener.Start();
                BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
                IsActive = true;
                _workerTask = Task.Run(() => AcceptLoopAsync(_listener, ct), ct);
            }
            else
            {
                BoundPort = _port;
                _clientOutbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(ChannelCapacity)
                {
                    SingleReader = true,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.DropOldest,
                });
                IsActive = true;
                _workerTask = Task.Run(() => ClientConnectLoopAsync(ct), ct);
            }
        }
    }

    public void Stop()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        List<ClientConnection> clients;
        Channel<byte[]>? clientOutbound;

        lock (_gate)
        {
            if (!IsActive && _cts is null)
            {
                return;
            }
            IsActive = false;
            _isConnected = false;
            listener = _listener;
            _listener = null;
            cts = _cts;
            _cts = null;
            clientOutbound = _clientOutbound;
            _clientOutbound = null;
            clients = new List<ClientConnection>(_clients);
            _clients.Clear();
        }

        try { listener?.Stop(); } catch { }
        try { cts?.Cancel(); } catch { }
        clientOutbound?.Writer.TryComplete();

        foreach (var conn in clients)
        {
            conn.Outbound.Writer.TryComplete();
            try { conn.Cts.Cancel(); } catch { }
            try { conn.Client.Close(); } catch { }
            conn.Cts.Dispose();
        }

        cts?.Dispose();
    }

    public void PublishMacro(TacticalMacroSignal signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        if (_disposed || !IsActive)
        {
            return;
        }
        var frame = BuildFrame(MsgTypeMacro, EncodeMacro(signal));
        EnqueueOutbound(frame, excludeClientId: -1);
    }

    public void PublishLocalAim(PeerAimSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        if (_disposed || !IsActive)
        {
            return;
        }
        var frame = BuildFrame(MsgTypePeerAim, EncodePeerAim(summary));
        EnqueueOutbound(frame, excludeClientId: -1);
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

    private void EnqueueOutbound(byte[] frame, long excludeClientId)
    {
        if (_isHost)
        {
            lock (_gate)
            {
                for (var i = 0; i < _clients.Count; i++)
                {
                    var conn = _clients[i];
                    if (conn.Id != excludeClientId)
                    {
                        conn.Outbound.Writer.TryWrite(frame);
                    }
                }
            }
        }
        else
        {
            _clientOutbound?.Writer.TryWrite(frame);
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient tcpClient;
            try
            {
                tcpClient = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }
                await Task.Delay(100, ct).ConfigureAwait(false);
                continue;
            }

            tcpClient.NoDelay = true;
            var id = Interlocked.Increment(ref _nextClientId);
            var conn = new ClientConnection(id, tcpClient, ct);
            lock (_gate)
            {
                if (!IsActive)
                {
                    tcpClient.Close();
                    conn.Cts.Dispose();
                    break;
                }
                _clients.Add(conn);
            }
            _ = Task.Run(() => RunHostConnectionAsync(conn), conn.Cts.Token);
        }
    }

    private async Task RunHostConnectionAsync(ClientConnection conn)
    {
        try
        {
            using var stream = conn.Client.GetStream();
            var writeTask = WriteLoopAsync(stream, conn.Outbound.Reader, conn.Cts.Token);
            var readTask = ReadLoopAsync(stream, (msgType, payload) =>
            {
                ApplyIncoming(msgType, payload);
                EnqueueOutbound(BuildFrame(msgType, payload), excludeClientId: conn.Id);
            }, conn.Cts.Token);
            await Task.WhenAny(writeTask, readTask).ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            lock (_gate)
            {
                _clients.Remove(conn);
            }
            conn.Outbound.Writer.TryComplete();
            try { conn.Cts.Cancel(); } catch { }
            try { conn.Client.Close(); } catch { }
            conn.Cts.Dispose();
        }
    }

    private async Task ClientConnectLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && IsActive)
        {
            TcpClient? tcp = null;
            try
            {
                tcp = new TcpClient { NoDelay = true };
                await tcp.ConnectAsync(_host, _port, ct).ConfigureAwait(false);
                _isConnected = true;

                using var stream = tcp.GetStream();
                var outbound = _clientOutbound;
                if (outbound is null)
                {
                    break;
                }

                using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var writeTask = WriteLoopAsync(stream, outbound.Reader, sessionCts.Token);
                var readTask = ReadLoopAsync(stream, (msgType, payload) => ApplyIncoming(msgType, payload), sessionCts.Token);
                await Task.WhenAny(writeTask, readTask).ConfigureAwait(false);
                sessionCts.Cancel();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }
            finally
            {
                _isConnected = false;
                try { tcp?.Close(); } catch { }
            }

            if (!ct.IsCancellationRequested && IsActive)
            {
                try { await Task.Delay(ReconnectDelayMs, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private static async Task WriteLoopAsync(Stream stream, ChannelReader<byte[]> reader, CancellationToken ct)
    {
        await foreach (var frame in reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            await stream.WriteAsync(frame, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task ReadLoopAsync(Stream stream, Action<byte, byte[]> onFrame, CancellationToken ct)
    {
        var lenBuf = new byte[4];
        while (!ct.IsCancellationRequested)
        {
            if (!await ReadExactAsync(stream, lenBuf, ct).ConfigureAwait(false))
            {
                break;
            }
            var bodyLen = BinaryPrimitives.ReadInt32BigEndian(lenBuf);
            if (bodyLen < 1 || bodyLen > MaxFrameBodyBytes)
            {
                break;
            }
            var body = new byte[bodyLen];
            if (!await ReadExactAsync(stream, body, ct).ConfigureAwait(false))
            {
                break;
            }
            var msgType = body[0];
            var payload = bodyLen > 1 ? body.AsSpan(1).ToArray() : Array.Empty<byte>();
            onFrame(msgType, payload);
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                return false;
            }
            offset += read;
        }
        return true;
    }

    private void ApplyIncoming(byte msgType, byte[] payload)
    {
        if (msgType == MsgTypeMacro && TryDecodeMacro(payload, out var signal))
        {
            void Apply()
            {
                if (_disposed || !IsActive)
                {
                    return;
                }
                _store.ApplyTacticalMacro(signal);
                if (signal.Kind == TacticalMacroKind.FocusTarget && signal.EnemyId > 0)
                {
                    var isSpin = signal.Note.Contains("陀螺", StringComparison.Ordinal);
                    _store.SetTeamFocus(new TeamFocusTarget(
                        signal.EnemyId,
                        signal.Position,
                        signal.SenderRobotId,
                        signal.LogicalClock,
                        signal.ExpiresAtUnixSeconds,
                        isSpin));
                }
                _store.Bus.Publish(new TacticalMacroReceivedEvent(signal));
            }
            PostToMainThread(Apply);
        }
        else if (msgType == MsgTypePeerAim && TryDecodePeerAim(payload, out var summary))
        {
            PostToMainThread(() =>
            {
                if (_disposed || !IsActive)
                {
                    return;
                }
                _store.UpdatePeerAimSummary(summary);
            });
        }
    }

    private void PostToMainThread(Action action)
    {
        if (_dispatcher is not null)
        {
            _dispatcher.Post(action);
        }
        else
        {
            action();
        }
    }

    private static byte[] BuildFrame(byte msgType, ReadOnlySpan<byte> payload)
    {
        var bodyLen = 1 + payload.Length;
        var frame = new byte[4 + bodyLen];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(0, 4), bodyLen);
        frame[4] = msgType;
        if (!payload.IsEmpty)
        {
            payload.CopyTo(frame.AsSpan(5));
        }
        return frame;
    }

    public static byte[] EncodeMacro(TacticalMacroSignal s)
    {
        var noteBytes = Encoding.UTF8.GetBytes(s.Note ?? string.Empty);
        var noteLen = Math.Min(noteBytes.Length, 255);
        // 1 (Kind) + 4 (Sender) + 4 (Enemy) + 4 (X) + 4 (Y) + 8 (Clock) + 8 (Expires) + 1 (NoteLen) + noteLen = 34 + noteLen
        var buf = new byte[34 + noteLen];
        buf[0] = (byte)s.Kind;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1, 4), s.SenderRobotId);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(5, 4), s.EnemyId);
        BinaryPrimitives.WriteSingleBigEndian(buf.AsSpan(9, 4), s.Position.X);
        BinaryPrimitives.WriteSingleBigEndian(buf.AsSpan(13, 4), s.Position.Y);
        BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(17, 8), s.LogicalClock);
        BinaryPrimitives.WriteDoubleBigEndian(buf.AsSpan(25, 8), s.ExpiresAtUnixSeconds);
        buf[33] = (byte)noteLen;
        if (noteLen > 0)
        {
            noteBytes.AsSpan(0, noteLen).CopyTo(buf.AsSpan(34));
        }
        return buf;
    }

    public static bool TryDecodeMacro(ReadOnlySpan<byte> data, out TacticalMacroSignal signal)
    {
        signal = default!;
        if (data.Length < 34)
        {
            return false;
        }
        var kind = (TacticalMacroKind)data[0];
        if (!Enum.IsDefined(kind))
        {
            return false;
        }
        var sender = BinaryPrimitives.ReadInt32BigEndian(data.Slice(1, 4));
        var enemy = BinaryPrimitives.ReadInt32BigEndian(data.Slice(5, 4));
        var x = BinaryPrimitives.ReadSingleBigEndian(data.Slice(9, 4));
        var y = BinaryPrimitives.ReadSingleBigEndian(data.Slice(13, 4));
        var clock = BinaryPrimitives.ReadInt64BigEndian(data.Slice(17, 8));
        var expires = BinaryPrimitives.ReadDoubleBigEndian(data.Slice(25, 8));
        var noteLen = data[33];
        if (data.Length != 34 + noteLen)
        {
            return false;
        }
        var note = noteLen > 0 ? Encoding.UTF8.GetString(data.Slice(34, noteLen)) : string.Empty;
        signal = new TacticalMacroSignal(
            kind,
            sender,
            enemy,
            new NormalizedPoint(x, y),
            clock,
            expires,
            note);
        return true;
    }

    public static byte[] EncodePeerAim(PeerAimSummary summary)
    {
        // 4 (RobotId) + 1 (LockedEnemyId) + 4 (Omega) + 1 (IsFiring) + 8 (Updated) = 18
        var buf = new byte[18];
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(0, 4), summary.RobotId);
        buf[4] = summary.LockedEnemyId;
        BinaryPrimitives.WriteSingleBigEndian(buf.AsSpan(5, 4), summary.TargetOmegaRadS);
        buf[9] = summary.IsFiring ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteDoubleBigEndian(buf.AsSpan(10, 8), summary.UpdatedUnixSeconds);
        return buf;
    }

    public static bool TryDecodePeerAim(ReadOnlySpan<byte> data, out PeerAimSummary summary)
    {
        summary = default!;
        if (data.Length != 18)
        {
            return false;
        }
        var robotId = BinaryPrimitives.ReadInt32BigEndian(data.Slice(0, 4));
        var locked = data[4];
        var omega = BinaryPrimitives.ReadSingleBigEndian(data.Slice(5, 4));
        var firing = data[9] != 0;
        var updated = BinaryPrimitives.ReadDoubleBigEndian(data.Slice(10, 8));
        summary = new PeerAimSummary(robotId, locked, omega, firing, updated);
        return true;
    }
}
