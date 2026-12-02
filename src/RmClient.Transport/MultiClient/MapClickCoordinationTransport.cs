using System;
using RmClient.Core.Events.Tactical;
using RmClient.Core.Settings;
using RmClient.Core.State;

namespace RmClient.Transport.MultiClient;

/// <summary>
/// Competition-compliant cross-vehicle coordination transport riding on RM2027 MapClickCmd/MapClickInfo
/// ASCII tactical macro codes ('F'/'E'/'B'/'H'). Never opens any network listener or port.
/// </summary>
public sealed class MapClickCoordinationTransport : ICoordinationTransport
{
    public const double DefaultMacroTtlSeconds = 10.0;

    private readonly TerminalStore _store;
    private readonly Action<TacticalMacroSignal>? _outboundSender;
    private IDisposable? _remoteSub;
    private long _lastPublishedClock;
    private bool _disposed;

    public MapClickCoordinationTransport(
        TerminalStore store,
        Action<TacticalMacroSignal>? outboundSender = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _outboundSender = outboundSender;
    }

    public TeamSyncMode Mode => TeamSyncMode.MapClickMacro;
    public bool IsActive { get; private set; }
    public string StatusText => IsActive
        ? "地图宏协同已就绪（合规 · 零额外端口）"
        : "地图宏协同未启动";

    public void Start()
    {
        if (_disposed || IsActive)
        {
            return;
        }
        _remoteSub = _store.Bus.Subscribe<RemoteMapMarkerReceivedEvent>(OnRemoteMapMarker);
        IsActive = true;
    }

    public void Stop()
    {
        _remoteSub?.Dispose();
        _remoteSub = null;
        IsActive = false;
    }

    public void PublishMacro(TacticalMacroSignal signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        if (_disposed || !IsActive || _outboundSender is null)
        {
            return;
        }
        if (signal.LogicalClock > 0 && signal.LogicalClock <= _lastPublishedClock)
        {
            return;
        }
        if (signal.LogicalClock > 0)
        {
            _lastPublishedClock = signal.LogicalClock;
        }
        _outboundSender(signal);
    }

    public void PublishLocalAim(PeerAimSummary summary)
    {
        // MapClickMacro mode only uses official MapClick tactical macros and never sends side-channel aim packets.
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

    private void OnRemoteMapMarker(RemoteMapMarkerReceivedEvent e)
    {
        if (_disposed || !IsActive || e.AsciiCode == 0)
        {
            return;
        }
        if (!TacticalMacroKinds.TryFromAscii(e.AsciiCode, out var kind) || kind == TacticalMacroKind.None)
        {
            return;
        }

        var now = _store.NowUnixSeconds();
        var nextClock = _store.State.TeamCoordination.LogicalClock + 1;
        var label = TacticalMacroKinds.ToDisplayLabel(kind);
        var note = e.EnemyId > 0 ? $"队友{label} #{e.EnemyId}" : $"队友{label}";
        var signal = new TacticalMacroSignal(
            Kind: kind,
            SenderRobotId: 0,
            EnemyId: Math.Max(0, e.EnemyId),
            Position: e.Position,
            LogicalClock: nextClock,
            ExpiresAtUnixSeconds: now + DefaultMacroTtlSeconds,
            Note: note);

        _store.ApplyTacticalMacro(signal, now);
        _store.Bus.Publish(new TacticalMacroReceivedEvent(signal));
    }
}
