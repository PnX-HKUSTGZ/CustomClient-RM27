using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using RmClient.Core.Commands;
using RmClient.Core.State;
using RmClient.Transport.Abstractions;
using RmClient.Transport.Mqtt;
using RmClient.Transport.Protocol.Rm2027;
using RmClientDown;
using RmClientUp;
using Xunit;

namespace RmClient.Transport.Tests;

public sealed class Rm2027MqttTelemetrySourceTests
{
    [Fact]
    public async Task ReconnectsResubscribesRateLimitsAndMarshalsToMainThread()
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        var dispatcher = new RecordingDispatcher();
        var fakeClient = new FakeMqttAdapter();
        var now = 10.0;
        var options = new MqttTransportOptions
        {
            Host = "127.0.0.1",
            Port = 3333,
            ClientId = "3",
            InitialReconnectDelayMs = 50,
            MaxReconnectDelayMs = 100,
        };

        using var source = new Rm2027MqttTelemetrySource(store, dispatcher, options, fakeClient, () => now);

        // Unconnected command rejects cleanly.
        var rejected = source.PurchaseAmmo(10, 17);
        Assert.False(rejected.Accepted);

        // Fail first connect, succeed second.
        fakeClient.FailNextConnects = 1;
        source.Start();

        await WaitUntilAsync(() => source.IsConnected && fakeClient.SubscribeCalls >= 1, TimeSpan.FromSeconds(5));
        Assert.Equal(23, fakeClient.LastSubscribedTopics.Count);
        dispatcher.Drain();

        // Simulate incoming message -> must go through dispatcher.
        var gs = new GameStatus { CurrentRound = 2, StageCountdownSec = 180, RedScore = 55 };
        fakeClient.EmitMessage(Rm2027Topics.GameStatus, gs.ToByteArray());
        Assert.Equal(1, dispatcher.PendingCount);
        dispatcher.Drain();
        Assert.Equal(2, store.State.RoundIndex);
        Assert.Equal(180, store.State.RemainingSeconds);
        Assert.Equal(55, store.State.Red.Score);

        // Rate limiting: CommonCommand max 10Hz => second immediate send within 100ms rejected.
        Assert.True(source.PurchaseAmmo(10, 17).Accepted);
        Assert.False(source.PurchaseAmmo(10, 17).Accepted);
        now += 0.2;
        Assert.True(source.PurchaseAmmo(20, 17).Accepted);

        await WaitUntilAsync(() => fakeClient.Published.Count == 2, TimeSpan.FromSeconds(3));

        // Disconnect triggers automatic reconnect and full resubscription.
        fakeClient.SimulateDisconnect("broker restart");
        await WaitUntilAsync(() => fakeClient.SubscribeCalls >= 2 && source.IsConnected, TimeSpan.FromSeconds(5));

        source.Stop();
        dispatcher.Drain();
        Assert.False(source.IsConnected);
    }

    [Fact]
    public async Task RealMqttNetClientInteroperatesWithLoopbackMqtt311Broker()
    {
        await using var broker = new LoopbackMqtt311Broker();
        broker.Start();

        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        var dispatcher = new ImmediateDispatcher();
        var options = new MqttTransportOptions
        {
            Host = "127.0.0.1",
            Port = broker.Port,
            ClientId = "3",
            InitialReconnectDelayMs = 100,
            MaxReconnectDelayMs = 250,
            KeepAliveSeconds = 5,
            ConnectTimeoutSeconds = 3,
        };

        using var source = new Rm2027MqttTelemetrySource(store, dispatcher, options);
        var commands = new TerminalCommands(store, source);
        source.Start();

        await WaitUntilAsync(() => source.IsConnected && broker.SubscribedTopics.Count >= 23, TimeSpan.FromSeconds(8));
        Assert.Equal("MQTT", broker.LastProtocolName);
        Assert.Equal(4, broker.LastProtocolLevel);
        Assert.Equal("3", broker.LastClientId);

        // Broker pushes downlink protobuf payloads.
        await broker.PublishToClientAsync(Rm2027Topics.GameStatus, new GameStatus
        {
            CurrentRound = 1,
            CurrentStage = 4,
            StageCountdownSec = 240,
            RedScore = 120,
            BlueScore = 80,
        }.ToByteArray());

        await broker.PublishToClientAsync(Rm2027Topics.GlobalLogisticsStatus, new GlobalLogisticsStatus
        {
            RemainingEconomy = 900,
        }.ToByteArray());

        await broker.PublishToClientAsync(Rm2027Topics.RobotDynamicStatus, new RobotDynamicStatus
        {
            CurrentHealth = 195,
            CurrentHeat = 64f,
            RemainingAmmo = 220,
        }.ToByteArray());

        await WaitUntilAsync(() =>
            store.State.RemainingSeconds == 240
            && store.State.Credits == 900
            && store.State.GetActiveRobot()!.Health == 195
            && store.State.GetActiveRobot()!.Ammo == 220,
            TimeSpan.FromSeconds(5));

        // Client publishes uplink commands through TerminalCommands over real MQTTnet QoS 1.
        Assert.True(commands.PurchaseAmmo(20, 17));
        await WaitUntilAsync(() => broker.ReceivedPublishes.Count >= 1, TimeSpan.FromSeconds(5));
        var pub1 = broker.ReceivedPublishes.TryDequeue(out var first) ? first : default;
        Assert.Equal(Rm2027Topics.CommonCommand, pub1.Topic);
        var cmd1 = CommonCommand.Parser.ParseFrom(pub1.Payload);
        Assert.Equal(1u, cmd1.CmdType);
        Assert.Equal(20u, cmd1.Param);

        Assert.True(commands.SubmitMapMarker(new NormalizedPoint(0.5f, 0.5f), MapMarkerKind.Defend, 3));
        await WaitUntilAsync(() => broker.ReceivedPublishes.Count >= 1, TimeSpan.FromSeconds(5));
        var pub2 = broker.ReceivedPublishes.TryDequeue(out var second) ? second : default;
        Assert.Equal(Rm2027Topics.MapClickCmd, pub2.Topic);
        var mapCmd = MapClickCmd.Parser.ParseFrom(pub2.Payload);
        Assert.Equal(7, mapCmd.RobotId.Length);
        Assert.Equal(3, mapCmd.RobotId[0]);
        Assert.Equal(2u, mapCmd.Mode);

        // Drop client connection from broker side and verify automatic reconnect + resubscribe.
        var connectsBefore = broker.ConnectCount;
        broker.DropActiveClients();
        await WaitUntilAsync(() => broker.ConnectCount > connectsBefore && source.IsConnected, TimeSpan.FromSeconds(8));

        source.Stop();
    }

    [Fact]
    public async Task PriorityCommandsJumpAheadOfStreamAndSessionGuardBlocksStaleStopCallbacks()
    {
        var store = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        var dispatcher = new RecordingDispatcher();
        var fakeClient = new FakeMqttAdapter();
        var now = 100.0;
        var options = new MqttTransportOptions
        {
            Host = "127.0.0.1",
            Port = 3333,
            ClientId = "3",
            EnableRateLimiting = false,
            InitialReconnectDelayMs = 50,
            MaxReconnectDelayMs = 100,
        };

        var source = new Rm2027MqttTelemetrySource(store, dispatcher, options, fakeClient, () => now);
        source.Start();
        await WaitUntilAsync(() => source.IsConnected, TimeSpan.FromSeconds(5));
        dispatcher.Drain();

        // Repeated malformed payloads must increment DecodeErrors but rate-limit system log entries.
        for (var i = 0; i < 10; i++)
        {
            fakeClient.EmitMessage(Rm2027Topics.GameStatus, new byte[] { 0xFF, 0xFF, 0xFF, 0x01 });
        }
        Assert.Equal(10, source.DecodeErrors);
        dispatcher.Drain();
        Assert.Equal(1, store.State.Events.Count(e => e.Contains("MQTT 解码失败")));

        // Flood stream queue then enqueue a priority command; priority command must drain ahead of stream items.
        fakeClient.HoldNextPublish();
        Assert.True(source.SendKeyboardMouse(1, 0, 0, false, false, 0, false).Accepted);
        for (var i = 0; i < 8; i++)
        {
            Assert.True(source.SendKeyboardMouse(i + 2, 0, 0, false, false, 0, false).Accepted);
        }
        Assert.True(source.PurchaseAmmo(10, 17).Accepted);
        fakeClient.ReleasePublish();

        await WaitUntilAsync(() => fakeClient.Published.Any(p => p.Topic == Rm2027Topics.CommonCommand), TimeSpan.FromSeconds(3));
        var commonIndex = fakeClient.Published.FindIndex(p => p.Topic == Rm2027Topics.CommonCommand);
        Assert.InRange(commonIndex, 0, 2);

        // Dispose queues Stop's "MQTT · 已断开" on dispatcher; switching store back to demo before Drain must not be overwritten!
        source.Dispose();
        store.LoadSnapshot(DemoScenario.CreateInitialState());
        dispatcher.Drain();
        Assert.Equal("演示数据 · 未连接", store.State.ConnectionLabel);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition was not met within timeout.");
            }
            await Task.Delay(20);
        }
    }

    private sealed class RecordingDispatcher : IMainThreadDispatcher
    {
        private readonly ConcurrentQueue<Action> _queue = new();
        public int PendingCount => _queue.Count;

        public void Post(Action action) => _queue.Enqueue(action);

        public void Drain()
        {
            while (_queue.TryDequeue(out var action))
            {
                action();
            }
        }
    }

    private sealed class FakeMqttAdapter : IMqttClientAdapter
    {
        public int FailNextConnects { get; set; }
        public int SubscribeCalls { get; private set; }
        public IReadOnlyList<string> LastSubscribedTopics { get; private set; } = Array.Empty<string>();
        public List<(string Topic, byte[] Payload)> Published { get; } = new();
        public bool IsConnected { get; private set; }
        private TaskCompletionSource<bool>? _publishGate;

        public event Action<string, byte[]>? MessageReceived;
        public event Action<string>? Disconnected;

        public void HoldNextPublish()
        {
            _publishGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void ReleasePublish()
        {
            _publishGate?.TrySetResult(true);
            _publishGate = null;
        }

        public Task ConnectAsync(MqttTransportOptions options, CancellationToken cancellationToken)
        {
            if (FailNextConnects > 0)
            {
                FailNextConnects--;
                throw new IOException("Simulated broker unavailable");
            }
            IsConnected = true;
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken)
        {
            IsConnected = false;
            return Task.CompletedTask;
        }

        public Task SubscribeAllAsync(IReadOnlyList<string> topics, CancellationToken cancellationToken)
        {
            SubscribeCalls++;
            LastSubscribedTopics = topics;
            return Task.CompletedTask;
        }

        public async Task PublishAsync(string topic, byte[] payload, CancellationToken cancellationToken)
        {
            var gate = _publishGate;
            if (gate is not null)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }
            Published.Add((topic, payload));
        }

        public void EmitMessage(string topic, byte[] payload) => MessageReceived?.Invoke(topic, payload);

        public void SimulateDisconnect(string reason)
        {
            IsConnected = false;
            Disconnected?.Invoke(reason);
        }

        public void Dispose() => IsConnected = false;
    }

    /// <summary>
    /// Minimal in-process MQTT 3.1.1 TCP broker matching rm2027-comm-backend protocol expectations (level=4, QoS 1).
    /// </summary>
    private sealed class LoopbackMqtt311Broker : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentBag<TcpClient> _clients = new();
        private Task? _acceptTask;
        private ushort _nextPacketId = 1;

        public int Port { get; private set; }
        public string LastProtocolName { get; private set; } = string.Empty;
        public int LastProtocolLevel { get; private set; }
        public string LastClientId { get; private set; } = string.Empty;
        public int ConnectCount { get; private set; }
        public ConcurrentBag<string> SubscribedTopics { get; } = new();
        public ConcurrentQueue<(string Topic, byte[] Payload)> ReceivedPublishes { get; } = new();

        public void Start()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptTask = Task.Run(AcceptLoopAsync);
        }

        public void DropActiveClients()
        {
            while (_clients.TryTake(out var c))
            {
                try { c.Close(); } catch { }
            }
        }

        public async Task PublishToClientAsync(string topic, byte[] payload)
        {
            var topicBytes = Encoding.UTF8.GetBytes(topic);
            var body = new List<byte>(2 + topicBytes.Length + 2 + payload.Length);
            WriteU16(body, (ushort)topicBytes.Length);
            body.AddRange(topicBytes);
            var pid = _nextPacketId++;
            if (pid == 0) pid = _nextPacketId++;
            WriteU16(body, pid);
            body.AddRange(payload);

            var packet = BuildPacket(0x32, body.ToArray()); // PUBLISH QoS 1
            foreach (var client in _clients)
            {
                if (!client.Connected) continue;
                try
                {
                    var stream = client.GetStream();
                    await stream.WriteAsync(packet, _cts.Token);
                    await stream.FlushAsync(_cts.Token);
                }
                catch
                {
                }
            }
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    _clients.Add(client);
                    _ = Task.Run(() => ServeClientAsync(client));
                }
                catch
                {
                    break;
                }
            }
        }

        private async Task ServeClientAsync(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                while (!_cts.IsCancellationRequested && client.Connected)
                {
                    var header = new byte[1];
                    if (!await ReadExactAsync(stream, header, 1)) break;

                    var type = (header[0] >> 4) & 0x0F;
                    var flags = header[0] & 0x0F;
                    var remaining = await ReadRemainingLengthAsync(stream);
                    if (remaining < 0) break;

                    var body = new byte[remaining];
                    if (remaining > 0 && !await ReadExactAsync(stream, body, remaining)) break;

                    switch (type)
                    {
                        case 1: // CONNECT
                        {
                            var pos = 0;
                            var nameLen = ReadU16(body, ref pos);
                            LastProtocolName = Encoding.UTF8.GetString(body, pos, nameLen);
                            pos += nameLen;
                            LastProtocolLevel = body[pos++];
                            pos++; // flags
                            pos += 2; // keepalive
                            var cidLen = ReadU16(body, ref pos);
                            LastClientId = Encoding.UTF8.GetString(body, pos, cidLen);
                            ConnectCount++;

                            var connack = BuildPacket(0x20, new byte[] { 0x00, (byte)(LastProtocolName == "MQTT" && LastProtocolLevel == 4 ? 0x00 : 0x01) });
                            await stream.WriteAsync(connack, _cts.Token);
                            break;
                        }
                        case 8: // SUBSCRIBE
                        {
                            var pos = 0;
                            var pid = ReadU16(body, ref pos);
                            var granted = new List<byte>();
                            while (pos < body.Length)
                            {
                                var len = ReadU16(body, ref pos);
                                var topic = Encoding.UTF8.GetString(body, pos, len);
                                pos += len;
                                var qos = body[pos++];
                                SubscribedTopics.Add(topic);
                                granted.Add(Math.Min(qos, (byte)1));
                            }
                            var ackBody = new List<byte>(2 + granted.Count);
                            WriteU16(ackBody, pid);
                            ackBody.AddRange(granted);
                            await stream.WriteAsync(BuildPacket(0x90, ackBody.ToArray()), _cts.Token);
                            break;
                        }
                        case 3: // PUBLISH
                        {
                            var qos = (flags >> 1) & 0x03;
                            var pos = 0;
                            var topicLen = ReadU16(body, ref pos);
                            var topic = Encoding.UTF8.GetString(body, pos, topicLen);
                            pos += topicLen;
                            ushort pid = 0;
                            if (qos > 0)
                            {
                                pid = ReadU16(body, ref pos);
                            }
                            var payload = new byte[body.Length - pos];
                            Buffer.BlockCopy(body, pos, payload, 0, payload.Length);
                            ReceivedPublishes.Enqueue((topic, payload));
                            if (qos == 1)
                            {
                                var pubackBody = new List<byte>(2);
                                WriteU16(pubackBody, pid);
                                await stream.WriteAsync(BuildPacket(0x40, pubackBody.ToArray()), _cts.Token);
                            }
                            break;
                        }
                        case 12: // PINGREQ
                            await stream.WriteAsync(BuildPacket(0xD0, Array.Empty<byte>()), _cts.Token);
                            break;
                        case 14: // DISCONNECT
                            return;
                    }
                }
            }
        }

        private async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buf, int count)
        {
            var offset = 0;
            while (offset < count)
            {
                var read = await stream.ReadAsync(buf.AsMemory(offset, count - offset), _cts.Token);
                if (read <= 0) return false;
                offset += read;
            }
            return true;
        }

        private async Task<int> ReadRemainingLengthAsync(NetworkStream stream)
        {
            var multiplier = 1;
            var value = 0;
            var b = new byte[1];
            while (true)
            {
                if (!await ReadExactAsync(stream, b, 1)) return -1;
                value += (b[0] & 0x7F) * multiplier;
                if ((b[0] & 0x80) == 0) return value;
                multiplier *= 128;
            }
        }

        private static ushort ReadU16(byte[] buf, ref int pos)
        {
            var v = (ushort)((buf[pos] << 8) | buf[pos + 1]);
            pos += 2;
            return v;
        }

        private static void WriteU16(List<byte> buf, ushort v)
        {
            buf.Add((byte)(v >> 8));
            buf.Add((byte)(v & 0xFF));
        }

        private static byte[] BuildPacket(byte firstByte, byte[] body)
        {
            var lenBytes = new List<byte>();
            var len = body.Length;
            do
            {
                var encoded = (byte)(len % 128);
                len /= 128;
                if (len > 0) encoded |= 0x80;
                lenBytes.Add(encoded);
            } while (len > 0);

            var packet = new byte[1 + lenBytes.Count + body.Length];
            packet[0] = firstByte;
            lenBytes.CopyTo(packet, 1);
            Buffer.BlockCopy(body, 0, packet, 1 + lenBytes.Count, body.Length);
            return packet;
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            DropActiveClients();
            if (_acceptTask is not null)
            {
                try { await _acceptTask; } catch { }
            }
            _cts.Dispose();
        }
    }
}
