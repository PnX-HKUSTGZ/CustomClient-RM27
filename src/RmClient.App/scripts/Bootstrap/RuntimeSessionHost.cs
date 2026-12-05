using System;
using System.Net;
using System.Threading;
using RmClient.Core.Commands;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Settings;
using RmClient.Core.State;
using RmClient.Transport.Abstractions;
using RmClient.Transport.Demo;
using RmClient.Transport.Mqtt;
using RmClient.Transport.MultiClient;
using RmClient.Transport.Protocol.Rm2027;

namespace RmClient.App.Bootstrap;

/// <summary>
/// Manages telemetry source, multi-client relay/replica arbitration, and LAN hub coordination transport.
/// </summary>
public sealed class RuntimeSessionHost : IDisposable
{
    private readonly TerminalStore _store;
    private readonly TerminalCommands _commands;
    private readonly GodotMainThreadDispatcher _dispatcher;
    private readonly Action _onSnapshotLoaded;
    private readonly Action<string> _onSessionIdentityChanged;
    private readonly Action<string> _onFeedback;

    private MqttConnectionConfig? _mqttConfig;
    private MultiClientConfig? _multiClientConfig;
    private LocalRelayServer? _relayServer;
    private CommandArbiter? _commandArbiter;
    private Rm2027MqttTelemetrySource? _activeMqttSource;
    private long _lastPublishedMacroClock;
    private long _sessionGeneration;
    private bool _disposed;

    public RuntimeSessionHost(
        TerminalStore store,
        TerminalCommands commands,
        GodotMainThreadDispatcher dispatcher,
        Action onSnapshotLoaded,
        Action<string> onSessionIdentityChanged,
        Action<string> onFeedback)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _commands = commands ?? throw new ArgumentNullException(nameof(commands));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _onSnapshotLoaded = onSnapshotLoaded ?? throw new ArgumentNullException(nameof(onSnapshotLoaded));
        _onSessionIdentityChanged = onSessionIdentityChanged ?? throw new ArgumentNullException(nameof(onSessionIdentityChanged));
        _onFeedback = onFeedback ?? throw new ArgumentNullException(nameof(onFeedback));

        Telemetry = new DemoTelemetrySource(_store);
    }

    public ITelemetrySource Telemetry { get; private set; }
    public ClientSessionIdentity? SessionIdentity { get; private set; }
    public ICoordinationTransport? CoordinationTransport { get; private set; }

    public void Sync(MqttConnectionConfig wantedMqtt, MultiClientConfig wantedMulti, bool staticDemo)
    {
        if (_disposed)
        {
            return;
        }

        var prevMqtt = _mqttConfig;
        var prevMulti = _multiClientConfig;
        var coordinationChanged = HasCoordinationChanged(prevMulti, wantedMulti);
        var transportChanged = HasTransportChanged(prevMqtt, wantedMqtt, prevMulti, wantedMulti);

        if (!coordinationChanged && !transportChanged)
        {
            return;
        }

        _mqttConfig = wantedMqtt;
        _multiClientConfig = wantedMulti;

        if (coordinationChanged)
        {
            SyncCoordinationTransport(wantedMulti);
        }

        if (!transportChanged)
        {
            return;
        }

        var generation = Interlocked.Increment(ref _sessionGeneration);
        StopRelayAndMqtt();
        Telemetry?.Stop();
        (Telemetry as IDisposable)?.Dispose();

        var initialSide = TeamSide.Red;
        var initialId = 3;
        if (Rm2027Ids.TryParseClientId(wantedMqtt.ClientId, out var parsedSide, out var parsedId))
        {
            initialSide = parsedSide;
            initialId = parsedId;
        }

        var session = ClientSessionIdentity.Create(wantedMqtt.ClientId, initialSide, wantedMulti.Role);
        SessionIdentity = session;
        _onSessionIdentityChanged(session.InstanceId);

        switch (wantedMulti.Role)
        {
            case ClientRole.Secondary:
                SwitchToSecondary(wantedMqtt, wantedMulti, session, initialSide, initialId, generation);
                break;
            case ClientRole.Primary:
                SwitchToPrimary(wantedMqtt, wantedMulti, session, initialSide, initialId, staticDemo, generation);
                break;
            default:
                SwitchToStandalone(wantedMqtt, session, initialSide, initialId, staticDemo);
                break;
        }
    }

    private static bool HasCoordinationChanged(MultiClientConfig? a, MultiClientConfig b) =>
        a is null
        || a.TeamSyncMode != b.TeamSyncMode
        || !string.Equals(a.LanHubHost, b.LanHubHost, StringComparison.Ordinal)
        || a.LanHubPort != b.LanHubPort
        || a.LanHubIsHost != b.LanHubIsHost;

    private static bool HasTransportChanged(
        MqttConnectionConfig? prevMqtt,
        MqttConnectionConfig nextMqtt,
        MultiClientConfig? prevMulti,
        MultiClientConfig nextMulti) =>
        prevMqtt != nextMqtt
        || prevMulti is null
        || prevMulti.Role != nextMulti.Role
        || !string.Equals(prevMulti.RelayHost, nextMulti.RelayHost, StringComparison.Ordinal)
        || prevMulti.RelayPort != nextMulti.RelayPort;

    private void PostIfGenerationActive(long generation, Action action)
    {
        _dispatcher.Post(() =>
        {
            if (_disposed || Volatile.Read(ref _sessionGeneration) != generation)
            {
                return;
            }
            action();
        });
    }

    public void Tick(double delta)
    {
        if (!_disposed)
        {
            Telemetry?.Tick(delta);
        }
    }

    public void PublishLocalAim(PeerAimSummary summary)
    {
        if (!_disposed && CoordinationTransport?.Mode == TeamSyncMode.LanHub)
        {
            CoordinationTransport.PublishLocalAim(summary);
        }
    }

    public void PublishLocalMacro(TacticalMacroSignal signal)
    {
        if (!_disposed
            && CoordinationTransport?.Mode == TeamSyncMode.LanHub
            && signal.SenderRobotId == _store.State.ActiveRobotId
            && signal.LogicalClock > _lastPublishedMacroClock)
        {
            _lastPublishedMacroClock = signal.LogicalClock;
            CoordinationTransport.PublishMacro(signal);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        StopCoordinationTransport();
        StopRelayAndMqtt();
        Telemetry?.Stop();
        (Telemetry as IDisposable)?.Dispose();
    }

    private void SwitchToSecondary(
        MqttConnectionConfig wantedMqtt,
        MultiClientConfig wantedMulti,
        ClientSessionIdentity session,
        TeamSide initialSide,
        int initialId,
        long generation)
    {
        _store.LoadSnapshot(LiveScenario.CreateInitialState(initialSide, initialId));
        _onSnapshotLoaded();

        var radarFormat = RadarWireFormatExtensions.Parse(wantedMqtt.RadarWireFormat);
        var replica = new ReplicaTelemetrySource(
            _store,
            _dispatcher,
            session,
            wantedMulti.RelayHost,
            wantedMulti.RelayPort,
            radarFormat,
            onLeaseChanged: (ownerId, isLocal) =>
            {
                if (_disposed || Volatile.Read(ref _sessionGeneration) != generation)
                {
                    return;
                }
                _store.Bus.Publish(new MultiClientControlLeaseChangedEvent(Rm2027Topics.CustomControl, ownerId, isLocal));
                _store.Bus.Publish(new MultiClientTopologyChangedEvent(ClientRole.Secondary, 0, ownerId));
            });
        Telemetry = replica;
        _commands.SetTransport(replica);
        _store.Bus.Publish(new MultiClientTopologyChangedEvent(ClientRole.Secondary, 0, string.Empty));
        _store.Bus.Publish(new MultiClientControlLeaseChangedEvent(Rm2027Topics.CustomControl, string.Empty, false));
        replica.Start();
    }

    private void SwitchToPrimary(
        MqttConnectionConfig wantedMqtt,
        MultiClientConfig wantedMulti,
        ClientSessionIdentity session,
        TeamSide initialSide,
        int initialId,
        bool staticDemo,
        long generation)
    {
        if (wantedMqtt.Enabled)
        {
            _store.LoadSnapshot(LiveScenario.CreateInitialState(initialSide, initialId));
            _onSnapshotLoaded();

            var mqttSource = new Rm2027MqttTelemetrySource(
                _store,
                _dispatcher,
                MqttTransportOptions.FromSettings(wantedMqtt));
            var arbiter = new CommandArbiter(mqttSource, session.InstanceId);
            var arbitratedTransport = new ArbitratedCommandTransport(arbiter, session.InstanceId);
            var relayServer = new LocalRelayServer(
                arbiter,
                wantedMulti.RelayPort,
                IPAddress.Loopback,
                (replicas, ownerId) => PostIfGenerationActive(generation, () =>
                {
                    _store.Bus.Publish(new MultiClientTopologyChangedEvent(ClientRole.Primary, replicas, ownerId));
                    _store.Bus.Publish(new MultiClientControlLeaseChangedEvent(
                        Rm2027Topics.CustomControl,
                        ownerId,
                        string.Equals(ownerId, session.InstanceId, StringComparison.Ordinal)));
                }));

            mqttSource.RawFrameObserved += relayServer.BroadcastDownlink;
            _activeMqttSource = mqttSource;
            _commandArbiter = arbiter;
            _relayServer = relayServer;

            TryStartRelayServer(relayServer, wantedMulti.RelayPort);

            Telemetry = mqttSource;
            _commands.SetTransport(arbitratedTransport);
            _store.Bus.Publish(new MultiClientTopologyChangedEvent(ClientRole.Primary, 0, arbiter.CustomControlOwnerId));
            _store.Bus.Publish(new MultiClientControlLeaseChangedEvent(Rm2027Topics.CustomControl, arbiter.CustomControlOwnerId, true));
            mqttSource.Start();
            return;
        }

        var offlineArbiter = new CommandArbiter(new OfflineRelayCommandTransport(), session.InstanceId);
        var offlineRelay = new LocalRelayServer(
            offlineArbiter,
            wantedMulti.RelayPort,
            IPAddress.Loopback,
            (replicas, ownerId) => PostIfGenerationActive(generation, () =>
                _store.Bus.Publish(new MultiClientTopologyChangedEvent(ClientRole.Primary, replicas, ownerId))));
        _commandArbiter = offlineArbiter;
        _relayServer = offlineRelay;
        TryStartRelayServer(offlineRelay, wantedMulti.RelayPort);

        EnsureDemoTelemetry(staticDemo, forceReloadSnapshot: false);
        _store.AppendSystemEvent($"主控主机已在 127.0.0.1:{wantedMulti.RelayPort} 监听，请启用 MQTT 实时通信以转发实况遥测。");
        _store.Bus.Publish(new MultiClientTopologyChangedEvent(ClientRole.Primary, 0, offlineArbiter.CustomControlOwnerId));
    }

    private void SwitchToStandalone(
        MqttConnectionConfig wantedMqtt,
        ClientSessionIdentity session,
        TeamSide initialSide,
        int initialId,
        bool staticDemo)
    {
        _store.Bus.Publish(new MultiClientTopologyChangedEvent(ClientRole.Standalone, 0, session.InstanceId));

        if (wantedMqtt.Enabled)
        {
            _store.LoadSnapshot(LiveScenario.CreateInitialState(initialSide, initialId));
            _onSnapshotLoaded();

            var mqttSource = new Rm2027MqttTelemetrySource(
                _store,
                _dispatcher,
                MqttTransportOptions.FromSettings(wantedMqtt));
            Telemetry = mqttSource;
            _commands.SetTransport(mqttSource);
            mqttSource.Start();
            return;
        }

        EnsureDemoTelemetry(staticDemo, forceReloadSnapshot: _commands.IsLiveTransport);
    }

    private void EnsureDemoTelemetry(bool staticDemo, bool forceReloadSnapshot)
    {
        if (forceReloadSnapshot || Telemetry is not DemoTelemetrySource)
        {
            _commands.SetTransport(null);
            _store.LoadSnapshot(DemoScenario.CreateInitialState());
            _onSnapshotLoaded();
            Telemetry = new DemoTelemetrySource(_store);
        }
        if (!staticDemo && !Telemetry.IsRunning)
        {
            Telemetry.Start();
        }
    }

    private void StopRelayAndMqtt()
    {
        if (_activeMqttSource is not null && _relayServer is not null)
        {
            _activeMqttSource.RawFrameObserved -= _relayServer.BroadcastDownlink;
        }
        _activeMqttSource = null;

        if (_relayServer is not null)
        {
            _relayServer.Stop();
            _relayServer.Dispose();
            _relayServer = null;
        }
        _commandArbiter = null;
    }

    private void SyncCoordinationTransport(MultiClientConfig cfg)
    {
        StopCoordinationTransport();
        CoordinationTransport = cfg.TeamSyncMode switch
        {
            TeamSyncMode.MapClickMacro => new MapClickCoordinationTransport(_store),
            TeamSyncMode.LanHub => new LanHubCoordinationTransport(
                _store,
                _dispatcher,
                cfg.LanHubHost,
                cfg.LanHubPort,
                cfg.LanHubIsHost),
            _ => null,
        };
        if (CoordinationTransport is not null)
        {
            try
            {
                CoordinationTransport.Start();
            }
            catch (Exception ex)
            {
                _store.AppendSystemEvent($"跨车协同传输启动失败：{ex.Message}");
                _onFeedback($"跨车协同启动失败：{ex.Message}");
            }
        }
    }

    private void StopCoordinationTransport()
    {
        if (CoordinationTransport is null)
        {
            return;
        }
        CoordinationTransport.Stop();
        CoordinationTransport.Dispose();
        CoordinationTransport = null;
    }

    private void TryStartRelayServer(LocalRelayServer server, int port)
    {
        try
        {
            server.Start();
        }
        catch (Exception ex)
        {
            _store.AppendSystemEvent($"多端中继服务监听 127.0.0.1:{port} 失败：{ex.Message}");
            _onFeedback($"多端中继端口 {port} 启动失败：{ex.Message}");
        }
    }

    private sealed class OfflineRelayCommandTransport : ICommandTransport
    {
        private static readonly CommandDispatchResult Unavailable = new(false, "主端未启用 MQTT 实时通信");

        public bool IsLive => false;
        public CommandDispatchResult PurchaseAmmo(int amount, int caliber) => Unavailable;
        public CommandDispatchResult RemoteExchange(RemoteExchangeKind kind) => Unavailable;
        public CommandDispatchResult SubmitMapMarker(NormalizedPoint position, MapMarkerKind kind, int receiverId, TeamSide activeTeam) => Unavailable;
        public CommandDispatchResult TriggerRune() => Unavailable;
        public CommandDispatchResult RequestRespawn(bool paid) => Unavailable;
        public CommandDispatchResult SendAssembly(int operation, int difficulty) => Unavailable;
        public CommandDispatchResult SendPerformanceSelection(int shooter, int chassis, int sentryControl) => Unavailable;
        public CommandDispatchResult SendSentryControl(int commandId) => Unavailable;
        public CommandDispatchResult SendDartCommand(int targetId, bool open, bool launchConfirm) => Unavailable;
        public CommandDispatchResult SendKeyboardMouse(int mouseX, int mouseY, int mouseZ, bool leftDown, bool rightDown, uint keyboardValue, bool midDown) => Unavailable;
        public CommandDispatchResult SendCustomControl(byte[] data) => Unavailable;
    }
}
