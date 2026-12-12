using System;
using System.Threading;
using RmClient.Core.Events.Tactical;
using RmClient.Core.Settings;
using RmClient.Core.State;
using RmClient.Transport.Protocol.Rm2027;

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
    private int _disposed;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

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
        ? "地图宏协同已就绪"
        : "地图宏协同未启动";

    public void Start()
    {
        if (IsDisposed || IsActive)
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
        _lastPublishedClock = 0;
        IsActive = false;
    }

    public void PublishMacro(TacticalMacroSignal signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        if (IsDisposed || !IsActive || _outboundSender is null)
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        Stop();
    }

    private void OnRemoteMapMarker(RemoteMapMarkerReceivedEvent e)
    {
        if (IsDisposed || !IsActive || e.AsciiCode == 0 || e.Mode is not (0 or 4))
        {
            return;
        }
        if (!TacticalMacroKinds.TryFromAscii(e.AsciiCode, out var kind) || kind == TacticalMacroKind.None)
        {
            return;
        }

        var localEnemyId = Rm2027Ids.TryParseProtocolRobotId(e.EnemyId, out _, out var parsedId)
            ? parsedId
            : Math.Max(0, e.EnemyId);

        var now = _store.NowUnixSeconds();
        var recent = _store.State.TeamCoordination.RecentMacros;
        for (var i = recent.Count - 1; i >= 0; i--)
        {
            var existing = recent[i];
            if (existing.Kind == kind
                && existing.EnemyId == localEnemyId
                && Math.Abs(existing.Position.X - e.Position.X) <= 0.02f
                && Math.Abs(existing.Position.Y - e.Position.Y) <= 0.02f
                && existing.ExpiresAtUnixSeconds - now > DefaultMacroTtlSeconds - 2.0)
            {
                return;
            }
        }

        var nextClock = _store.State.TeamCoordination.LogicalClock + 1;
        var label = TacticalMacroKinds.ToDisplayLabel(kind);
        var note = localEnemyId > 0 ? $"队友{label} #{localEnemyId}" : $"队友{label}";
        var signal = new TacticalMacroSignal(
            Kind: kind,
            SenderRobotId: 0,
            EnemyId: localEnemyId,
            Position: e.Position,
            LogicalClock: nextClock,
            ExpiresAtUnixSeconds: now + DefaultMacroTtlSeconds,
            Note: note);

        _store.ApplyTacticalMacro(signal, now);
        _store.Bus.Publish(new TacticalMacroReceivedEvent(signal));
    }
}
