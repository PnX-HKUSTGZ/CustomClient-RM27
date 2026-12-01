using System;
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
    private readonly Func<double> _clockSeconds;
    private readonly IDisposable _byteBlockSubscription;
    private readonly IDisposable _resetSubscription;

    private bool _hasSequence;
    private byte _lastSequence;
    private long _receivedFrames;
    private long _droppedFrames;
    private bool _disposed;

    public bool PrivateProtocolEnabled { get; set; } = true;
    public long DecodeErrors { get; private set; }

    public CustomByteBlockDemuxer(TerminalStore store, Func<double>? clockSeconds = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _clockSeconds = clockSeconds ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        _byteBlockSubscription = _store.Bus.Subscribe<CustomByteBlockReceivedEvent>(OnCustomByteBlock);
        _resetSubscription = _store.Bus.Subscribe<DemoStateResetEvent>(_ => ResetCounters());
    }

    public void ResetCounters()
    {
        _hasSequence = false;
        _lastSequence = 0;
        _receivedFrames = 0;
        _droppedFrames = 0;
        DecodeErrors = 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _byteBlockSubscription.Dispose();
        _resetSubscription.Dispose();
    }

    private void OnCustomByteBlock(CustomByteBlockReceivedEvent e)
    {
        if (_disposed || e.Data is null || e.Data.Length == 0)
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
        var now = _clockSeconds();
        if (!PnxBinCodec.TryDecodeDownlink(frame, out var packet, out _, now))
        {
            DecodeErrors++;
            return;
        }

        if (_hasSequence)
        {
            var delta = unchecked((byte)(packet.Sequence - _lastSequence));
            if (delta == 0 || delta >= 128)
            {
                // Ignore duplicate or out-of-order stale frames.
                return;
            }
            if (delta > 1)
            {
                _droppedFrames += delta - 1;
            }
        }

        _hasSequence = true;
        _lastSequence = packet.Sequence;
        _receivedFrames++;

        // Hot path: emit visual overlay frame straight to bus without touching MatchState.
        if (packet.Aim is not null)
        {
            _store.Bus.Publish(new AimOverlayFrameReceivedEvent(packet.Aim));
        }

        // Cold path: update scalar private vehicle telemetry only when scalar sections are present.
        if ((packet.Flags & (PnxBinCodec.FlagCommon | PnxBinCodec.FlagVehicleSpecific)) != 0)
        {
            var prev = _store.State.VehicleCustom;
            var sameSchema = prev.HasData && prev.SchemaId == packet.SchemaId;

            var nextState = new VehicleCustomState(
                HasData: true,
                SchemaId: packet.SchemaId,
                LastSequence: packet.Sequence,
                ReceivedFrames: _receivedFrames,
                DroppedFrames: _droppedFrames,
                LastUpdatedUnixSeconds: now,
                Common: packet.Common ?? (prev.HasData ? prev.Common : null),
                Hero: packet.SchemaId == PnxBinCodec.SchemaHero ? (packet.Hero ?? (sameSchema ? prev.Hero : null)) : null,
                Infantry: packet.SchemaId == PnxBinCodec.SchemaInfantry ? (packet.Infantry ?? (sameSchema ? prev.Infantry : null)) : null,
                Sentry: packet.SchemaId == PnxBinCodec.SchemaSentry ? (packet.Sentry ?? (sameSchema ? prev.Sentry : null)) : null,
                Engineer: packet.SchemaId == PnxBinCodec.SchemaEngineer ? (packet.Engineer ?? (sameSchema ? prev.Engineer : null)) : null,
                Dart: packet.SchemaId == PnxBinCodec.SchemaDart ? (packet.Dart ?? (sameSchema ? prev.Dart : null)) : null);

            _store.UpdateVehicleCustomState(nextState);
        }
    }
}
