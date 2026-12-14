using System;
using System.Threading;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Tactical;
using RmClient.Core.State;

namespace RmClient.Transport.Protocol.Custom;

/// <summary>
/// Demultiplexes RM2027 CustomByteBlock (0x0310) packets into PNX-Bin v1 private telemetry,
/// reserved "PV" side-channel frames, or official custom graphic rendering payloads.
/// Enforces hot/cold separation: scalar telemetry updates TerminalStore while aim overlay frames
/// dispatch directly on IEventBus without touching MatchState.
/// </summary>
public sealed class CustomByteBlockDemuxer : IDisposable
{
    private readonly TerminalStore _store;
    private readonly Func<double> _timestampClockSeconds;
    private readonly Func<double> _sequenceClockSeconds;
    private readonly IDisposable _byteBlockSubscription;
    private readonly IDisposable _resetSubscription;
    private readonly IDisposable _activeRobotSubscription;

    private const double SequenceResetTimeoutSeconds = 1.5;

    private bool _hasSequence;
    private byte _lastSequence;
    private double _lastAcceptedAt;
    private long _receivedFrames;
    private long _droppedFrames;
    private int _disposed;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public bool PrivateProtocolEnabled { get; set; } = true;
    public long DecodeErrors { get; private set; }

    public CustomByteBlockDemuxer(TerminalStore store, Func<double>? clockSeconds = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _timestampClockSeconds = clockSeconds ?? _store.NowUnixSeconds;
        _sequenceClockSeconds = clockSeconds ?? (() => Environment.TickCount64 / 1000.0);
        _byteBlockSubscription = _store.Bus.Subscribe<CustomByteBlockReceivedEvent>(OnCustomByteBlock);
        _resetSubscription = _store.Bus.Subscribe<DemoStateResetEvent>(_ => ResetCounters());
        _activeRobotSubscription = _store.Bus.Subscribe<ActiveRobotChangedEvent>(_ => ResetCounters());
    }

    public void ResetCounters()
    {
        _hasSequence = false;
        _lastSequence = 0;
        _lastAcceptedAt = 0;
        _receivedFrames = 0;
        _droppedFrames = 0;
        DecodeErrors = 0;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _byteBlockSubscription.Dispose();
        _resetSubscription.Dispose();
        _activeRobotSubscription.Dispose();
    }

    private void OnCustomByteBlock(CustomByteBlockReceivedEvent e)
    {
        if (IsDisposed || e.Data is null || e.Data.Length == 0)
        {
            return;
        }

        var span = e.Data.AsSpan();
        if (PrivateProtocolEnabled && PnxBinCodec.HasDownlinkMagic(span))
        {
            HandlePrivateFrame(span);
            return;
        }

        if (PnxBinCodec.HasSideChannelMagic(span))
        {
            _store.Bus.Publish(new CustomSideChannelReceivedEvent(e.Data));
            return;
        }

        _store.Bus.Publish(new CustomGraphicPayloadReceivedEvent(e.Data));
    }

    private void HandlePrivateFrame(ReadOnlySpan<byte> frame)
    {
        var timestampNow = _timestampClockSeconds();
        var sequenceNow = _sequenceClockSeconds();
        if (!PnxBinCodec.TryDecodeDownlink(frame, out var packet, out _, timestampNow))
        {
            DecodeErrors++;
            return;
        }

        if (_hasSequence && sequenceNow - _lastAcceptedAt < SequenceResetTimeoutSeconds)
        {
            var delta = unchecked((byte)(packet.Sequence - _lastSequence));
            if (delta == 0 || delta >= 128)
            {
                // Ignore duplicate or out-of-order stale frames within active sequence window.
                return;
            }
            if (delta > 1)
            {
                _droppedFrames += delta - 1;
            }
        }

        _hasSequence = true;
        _lastSequence = packet.Sequence;
        _lastAcceptedAt = sequenceNow;
        _receivedFrames++;

        // Hot path: emit visual overlay frame straight to bus without touching MatchState.
        if (packet.Aim is not null)
        {
            _store.Bus.Publish(new AimOverlayFrameReceivedEvent(packet.Aim));
        }
        else if (packet.AimMpc is not null)
        {
            var derivedState = packet.AimMpc.TrackerState switch
            {
                2 or 4 or 5 => (byte)2,
                1 or 3 or 6 => (byte)1,
                _ => (byte)0,
            };
            _store.Bus.Publish(new AimOverlayFrameReceivedEvent(new AimOverlayFrame(
                AimState: derivedState,
                TargetId: 0,
                BoxCxNorm: packet.AimMpc.PredXNorm,
                BoxCyNorm: packet.AimMpc.PredYNorm,
                BoxWNorm: 0,
                BoxHNorm: 0,
                DistanceCm: 0,
                Sequence: packet.Sequence,
                ReceivedUnixSeconds: timestampNow,
                Mpc: packet.AimMpc)));
        }

        // Cold path: update scalar private vehicle telemetry only when scalar sections are present.
        if ((packet.Flags & (PnxBinCodec.FlagCommon | PnxBinCodec.FlagVehicleSpecific)) != 0)
        {
            var prev = _store.State.VehicleCustom;
            var hasVehicleSpecific = (packet.Flags & PnxBinCodec.FlagVehicleSpecific) != 0;
            var effectiveSchemaId = !hasVehicleSpecific && packet.SchemaId == PnxBinCodec.SchemaCommon && prev.HasData
                ? prev.SchemaId
                : packet.SchemaId;
            var sameSchema = prev.HasData && prev.SchemaId == effectiveSchemaId;

            var nextState = new VehicleCustomState(
                HasData: true,
                SchemaId: effectiveSchemaId,
                LastSequence: packet.Sequence,
                ReceivedFrames: _receivedFrames,
                DroppedFrames: _droppedFrames,
                LastUpdatedUnixSeconds: timestampNow,
                Common: packet.Common ?? (sameSchema ? prev.Common : null),
                Heavy: effectiveSchemaId == PnxBinCodec.SchemaHeavy ? (packet.Heavy ?? (sameSchema ? prev.Heavy : null)) : null,
                Infantry: effectiveSchemaId == PnxBinCodec.SchemaInfantry ? (packet.Infantry ?? (sameSchema ? prev.Infantry : null)) : null,
                Sentry: effectiveSchemaId == PnxBinCodec.SchemaSentry ? (packet.Sentry ?? (sameSchema ? prev.Sentry : null)) : null,
                Dart: effectiveSchemaId == PnxBinCodec.SchemaDart ? (packet.Dart ?? (sameSchema ? prev.Dart : null)) : null);

            _store.UpdateVehicleCustomState(nextState);
        }
    }
}
