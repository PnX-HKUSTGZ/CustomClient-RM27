using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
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
    private readonly Action<string> _onSessionIdentityChanged;
    private readonly Action<string> _onFeedback;

    private MqttConnectionConfig? _mqttConfig;
    private MultiClientConfig? _multiClientConfig;
    private LocalRelayServer? _relayServer;
    private Rm2027MqttTelemetrySource? _activeMqttSource;
    private CommandArbiter? _primaryArbiter;
    private uint _primaryInitialRobotId = 3;
    private string _lastRelayError = string.Empty;
    private string _lastCoordinationError = string.Empty;
    private long _lastPublishedMacroClock;
    private long _sessionGeneration;
    private IDisposable? _resetSubscription;
    private bool _disposed;

    public RuntimeSessionHost(
        TerminalStore store,
        TerminalCommands commands,
        GodotMainThreadDispatcher dispatcher,
        Action<string> onSessionIdentityChanged,
        Action<string> onFeedback)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _commands = commands ?? throw new ArgumentNullException(nameof(commands));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _onSessionIdentityChanged = onSessionIdentityChanged ?? throw new ArgumentNullException(nameof(onSessionIdentityChanged));
        _onFeedback = onFeedback ?? throw new ArgumentNullException(nameof(onFeedback));

        Telemetry = new DemoTelemetrySource(_store);
        _resetSubscription = _store.Bus.Subscribe<RmClient.Core.Events.Match.DemoStateResetEvent>(_ =>
            _lastPublishedMacroClock = 0);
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
        var retryCoordination = !coordinationChanged
            && wantedMulti.TeamSyncMode != TeamSyncMode.Off
            && CoordinationTransport is null;
        var retryPrimaryRelay = !transportChanged
            && wantedMulti.Role == ClientRole.Primary
            && _relayServer is null;

        if (!coordinationChanged && !retryCoordination && !transportChanged && !retryPrimaryRelay)
        {
            return;
        }

        _mqttConfig = wantedMqtt;
        _multiClientConfig = wantedMulti;

        if (coordinationChanged || retryCoordination)
        {
            SyncCoordinationTransport(wantedMulti, isRetry: retryCoordination);
        }

        if (!transportChanged)
        {
            if (retryPrimaryRelay)
            {
                RetryPrimaryRelay(wantedMulti);
            }
            return;
        }

        var generation = Interlocked.Increment(ref _sessionGeneration);
        _lastPublishedMacroClock = 0;
        var staysDemo = wantedMulti.Role != ClientRole.Secondary
            && !wantedMqtt.Enabled
            && Telemetry is DemoTelemetrySource;
        var wasNonDemo = !staysDemo || _commands.IsLiveTransport || _store.State.IsLiveMode;
        if (!staysDemo)
        {
            StopRelayAndMqtt(blocking: false);
            _commands.SetTransport(null);
            RetireResource(Telemetry, blocking: false);
            Telemetry = null!;
        }
        else
        {
            StopRelayAndMqtt(blocking: false);
        }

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
                SwitchToPrimary(wantedMqtt, wantedMulti, session, initialSide, initialId, staticDemo, wasNonDemo, generation);
                break;
            default:
                SwitchToStandalone(wantedMqtt, session, initialSide, initialId, staticDemo, forceReloadDemo: wasNonDemo);
                break;
        }
    }

    private static bool HasCoordinationChanged(MultiClientConfig? a, MultiClientConfig b) =>
        a is null
        || a.TeamSyncMode != b.TeamSyncMode
        || !string.Equals(a.LanHubHost, b.LanHubHost, StringComparison.Ordinal)
        || a.LanHubPort != b.LanHubPort
        || a.LanHubIsHost != b.LanHubIsHost;

    internal static bool HasTransportChanged(
        MqttConnectionConfig? prevMqtt,
        MqttConnectionConfig nextMqtt,
        MultiClientConfig? prevMulti,
        MultiClientConfig nextMulti)
    {
        if (prevMqtt is null || prevMulti is null || prevMulti.Role != nextMulti.Role)
        {
            return true;
        }

        if (nextMulti.Role == ClientRole.Secondary)
        {
            if (!string.Equals(prevMulti.RelayHost, nextMulti.RelayHost, StringComparison.Ordinal)
                || prevMulti.RelayPort != nextMulti.RelayPort
                || RadarWireFormatExtensions.Parse(prevMqtt.RadarWireFormat) != RadarWireFormatExtensions.Parse(nextMqtt.RadarWireFormat))
            {
                return true;
            }
        }
        else if (nextMulti.Role == ClientRole.Primary && prevMulti.RelayPort != nextMulti.RelayPort)
        {
            return true;
        }

        if (nextMulti.Role != ClientRole.Standalone
            && !string.Equals(prevMqtt.ClientId, nextMqtt.ClientId, StringComparison.Ordinal))
        {
            return true;
        }

        if (prevMqtt.Enabled != nextMqtt.Enabled)
        {
            return true;
        }

        return nextMqtt.Enabled && prevMqtt != nextMqtt;
    }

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
        _resetSubscription?.Dispose();
        _resetSubscription = null;
        StopCoordinationTransport(blocking: true);
        StopRelayAndMqtt(blocking: true);
        RetireResource(Telemetry, blocking: true);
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
        bool wasNonDemo,
        long generation)
    {
        var initialProtoId = (uint)Rm2027Ids.ToProtocolRobotId(initialSide, initialId);
        if (initialProtoId == 0)
        {
            initialProtoId = 3;
        }
        _primaryInitialRobotId = initialProtoId;

        if (wantedMqtt.Enabled)
        {
            _store.LoadSnapshot(LiveScenario.CreateInitialState(initialSide, initialId));

            var mqttSource = new Rm2027MqttTelemetrySource(
                _store,
                _dispatcher,
                MqttTransportOptions.FromSettings(wantedMqtt));
            var arbiter = new CommandArbiter(mqttSource, session.InstanceId);
            var arbitratedTransport = new ArbitratedCommandTransport(arbiter, session.InstanceId);
            _primaryArbiter = arbiter;
            _activeMqttSource = mqttSource;

            var relayStarted = TryStartPrimaryRelayServer(
                arbiter,
                session.InstanceId,
                wantedMulti.RelayPort,
                initialProtoId,
                generation,
                mqttSource,
                isRetry: false,
                out var endpoint,
                out var relayError);

            Telemetry = mqttSource;
            _commands.SetTransport(arbitratedTransport);
            _store.Bus.Publish(new MultiClientTopologyChangedEvent(
                ClientRole.Primary,
                0,
                arbiter.CustomControlOwnerId,
                relayStarted ? RelayRuntimeState.Listening : RelayRuntimeState.Failed,
                endpoint,
                relayError));
            _store.Bus.Publish(new MultiClientControlLeaseChangedEvent(Rm2027Topics.CustomControl, arbiter.CustomControlOwnerId, true));
            mqttSource.Start();
            return;
        }

        var offlineArbiter = new CommandArbiter(new OfflineRelayCommandTransport(), session.InstanceId);
        _primaryArbiter = offlineArbiter;
        var offlineStarted = TryStartPrimaryRelayServer(
            offlineArbiter,
            session.InstanceId,
            wantedMulti.RelayPort,
            initialProtoId,
            generation,
            mqttSource: null,
            isRetry: false,
            out var offlineEndpoint,
            out var offlineError);

        EnsureDemoTelemetry(staticDemo, forceReloadSnapshot: wasNonDemo);
        if (offlineStarted)
        {
            _store.AppendSystemEvent($"主控主机已在 {offlineEndpoint} 监听，请启用 MQTT 实时通信以转发实况遥测。");
            _store.Bus.Publish(new MultiClientControlLeaseChangedEvent(Rm2027Topics.CustomControl, offlineArbiter.CustomControlOwnerId, true));
        }
        _store.Bus.Publish(new MultiClientTopologyChangedEvent(
            ClientRole.Primary,
            0,
            offlineArbiter.CustomControlOwnerId,
            offlineStarted ? RelayRuntimeState.Listening : RelayRuntimeState.Failed,
            offlineEndpoint,
            offlineError));
    }

    private void RetryPrimaryRelay(MultiClientConfig wantedMulti)
    {
        if (_primaryArbiter is null || SessionIdentity is null)
        {
            return;
        }
        var generation = Volatile.Read(ref _sessionGeneration);
        var started = TryStartPrimaryRelayServer(
            _primaryArbiter,
            SessionIdentity.InstanceId,
            wantedMulti.RelayPort,
            _primaryInitialRobotId,
            generation,
            _activeMqttSource,
            isRetry: true,
            out var endpoint,
            out var error);

        if (started && _activeMqttSource is null)
        {
            _store.AppendSystemEvent($"主控主机已在 {endpoint} 监听，请启用 MQTT 实时通信以转发实况遥测。");
            _store.Bus.Publish(new MultiClientControlLeaseChangedEvent(
                Rm2027Topics.CustomControl,
                _primaryArbiter.CustomControlOwnerId,
                true));
        }

        _store.Bus.Publish(new MultiClientTopologyChangedEvent(
            ClientRole.Primary,
            0,
            _primaryArbiter.CustomControlOwnerId,
            started ? RelayRuntimeState.Listening : RelayRuntimeState.Failed,
            endpoint,
            error));
    }

    private bool TryStartPrimaryRelayServer(
        CommandArbiter arbiter,
        string localInstanceId,
        int port,
        uint initialProtoId,
        long generation,
        Rm2027MqttTelemetrySource? mqttSource,
        bool isRetry,
        out string endpoint,
        out string error)
    {
        LocalRelayServer? relayServer = null;
        relayServer = new LocalRelayServer(
            arbiter,
            port,
            IPAddress.Loopback,
            (replicas, ownerId) => PostIfGenerationActive(generation, () =>
            {
                var boundPort = relayServer?.BoundPort ?? port;
                _store.Bus.Publish(new MultiClientTopologyChangedEvent(
                    ClientRole.Primary,
                    replicas,
                    ownerId,
                    RelayRuntimeState.Listening,
                    $"127.0.0.1:{boundPort}"));
                if (mqttSource is not null)
                {
                    _store.Bus.Publish(new MultiClientControlLeaseChangedEvent(
                        Rm2027Topics.CustomControl,
                        ownerId,
                        string.Equals(ownerId, localInstanceId, StringComparison.Ordinal)));
                }
            }),
            initialActiveRobot: initialProtoId);

        if (mqttSource is not null)
        {
            mqttSource.RawFrameObserved += relayServer.BroadcastDownlink;
        }
        _relayServer = relayServer;

        var started = TryStartRelayServer(relayServer, port, isRetry, out error);
        endpoint = $"127.0.0.1:{(started ? relayServer.BoundPort : port)}";
        if (!started)
        {
            if (mqttSource is not null)
            {
                mqttSource.RawFrameObserved -= relayServer.BroadcastDownlink;
            }
            relayServer.Dispose();
            _relayServer = null;
        }
        return started;
    }

    private void SwitchToStandalone(
        MqttConnectionConfig wantedMqtt,
        ClientSessionIdentity session,
        TeamSide initialSide,
        int initialId,
        bool staticDemo,
        bool forceReloadDemo)
    {
        _store.Bus.Publish(new MultiClientTopologyChangedEvent(ClientRole.Standalone, 0, session.InstanceId));

        if (wantedMqtt.Enabled)
        {
            _store.LoadSnapshot(LiveScenario.CreateInitialState(initialSide, initialId));

            var mqttSource = new Rm2027MqttTelemetrySource(
                _store,
                _dispatcher,
                MqttTransportOptions.FromSettings(wantedMqtt));
            Telemetry = mqttSource;
            _commands.SetTransport(mqttSource);
            mqttSource.Start();
            return;
        }

        EnsureDemoTelemetry(staticDemo, forceReloadSnapshot: forceReloadDemo);
    }

    private void EnsureDemoTelemetry(bool staticDemo, bool forceReloadSnapshot)
    {
        _commands.SetTransport(null);
        if (forceReloadSnapshot || Telemetry is not DemoTelemetrySource)
        {
            RetireResource(Telemetry, blocking: false);
            _store.LoadSnapshot(DemoScenario.CreateInitialState());
            Telemetry = new DemoTelemetrySource(_store);
        }
        if (!staticDemo && !Telemetry.IsRunning)
        {
            Telemetry.Start();
        }
    }

    private void StopRelayAndMqtt(bool blocking)
    {
        if (_activeMqttSource is not null && _relayServer is not null)
        {
            _activeMqttSource.RawFrameObserved -= _relayServer.BroadcastDownlink;
        }
        _activeMqttSource = null;
        _primaryArbiter = null;
        _lastRelayError = string.Empty;

        if (_relayServer is not null)
        {
            var server = _relayServer;
            _relayServer = null;
            RetireResource(server, blocking);
        }
    }

    private void SyncCoordinationTransport(MultiClientConfig cfg, bool isRetry = false)
    {
        StopCoordinationTransport(blocking: false);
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
                _lastCoordinationError = string.Empty;
            }
            catch (Exception ex)
            {
                StopCoordinationTransport(blocking: false);
                if (!isRetry || !string.Equals(ex.Message, _lastCoordinationError, StringComparison.Ordinal))
                {
                    _lastCoordinationError = ex.Message;
                    _store.AppendSystemEvent($"跨车协同传输启动失败：{ex.Message}");
                    _onFeedback($"跨车协同启动失败：{ex.Message}");
                }
            }
        }
        else
        {
            _lastCoordinationError = string.Empty;
        }
    }

    private void StopCoordinationTransport(bool blocking)
    {
        if (CoordinationTransport is null)
        {
            return;
        }
        var transport = CoordinationTransport;
        CoordinationTransport = null;
        RetireResource(transport, blocking);
    }

    private static void RetireResource(object? resource, bool blocking)
    {
        if (resource is null)
        {
            return;
        }
        if (!blocking && resource is IAsyncDisposable asyncDisposable)
        {
            var task = asyncDisposable.DisposeAsync();
            if (!task.IsCompletedSuccessfully)
            {
                _ = ObserveAsyncDisposeAsync(task);
            }
            return;
        }
        if (resource is ITelemetrySource telemetry)
        {
            telemetry.Stop();
        }
        else if (resource is ICoordinationTransport coordination)
        {
            coordination.Stop();
        }
        else if (resource is LocalRelayServer relay)
        {
            relay.Stop();
        }
        (resource as IDisposable)?.Dispose();
    }

    private static async Task ObserveAsyncDisposeAsync(ValueTask disposeTask)
    {
        try
        {
            await disposeTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"[RuntimeSessionHost] Async resource disposal failed: {ex.Message}");
        }
    }

    private bool TryStartRelayServer(LocalRelayServer server, int port, bool isRetry, out string error)
    {
        try
        {
            server.Start();
            _lastRelayError = string.Empty;
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            if (!isRetry || !string.Equals(error, _lastRelayError, StringComparison.Ordinal))
            {
                _lastRelayError = error;
                _store.AppendSystemEvent($"多端中继服务监听 127.0.0.1:{port} 失败：{ex.Message}");
                _onFeedback($"多端中继端口 {port} 启动失败：{ex.Message}");
            }
            return false;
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
