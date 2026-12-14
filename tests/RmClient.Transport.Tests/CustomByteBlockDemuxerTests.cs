using System;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Tactical;
using RmClient.Core.State;
using RmClient.Transport.Protocol.Custom;
using Xunit;

namespace RmClient.Transport.Tests;

public sealed class CustomByteBlockDemuxerTests
{
    [Fact]
    public void DemuxerRoutesPxPvAndGraphicStreamsCorrectly()
    {
        var now = 100.0;
        var store = new TerminalStore();
        using var demuxer = new CustomByteBlockDemuxer(store, () => now);

        VehicleCustomStateUpdatedEvent? stateEvent = null;
        AimOverlayFrameReceivedEvent? aimEvent = null;
        CustomSideChannelReceivedEvent? sideEvent = null;
        CustomGraphicPayloadReceivedEvent? graphicEvent = null;

        using var s1 = store.Bus.Subscribe<VehicleCustomStateUpdatedEvent>(e => stateEvent = e);
        using var s2 = store.Bus.Subscribe<AimOverlayFrameReceivedEvent>(e => aimEvent = e);
        using var s3 = store.Bus.Subscribe<CustomSideChannelReceivedEvent>(e => sideEvent = e);
        using var s4 = store.Bus.Subscribe<CustomGraphicPayloadReceivedEvent>(e => graphicEvent = e);

        // 1. "PX" private frame
        var common = new CommonVehicleExtension(24100, 92, 2, 1800, -450, 0x03u);
        var aim = new AimOverlayFrame(2, 3, 4800, 5100, 20, 30, 500, 1, 0.0);
        var inf = new InfantryCustomTelemetry(380, 91, 20, 48);
        Assert.True(PnxBinCodec.TryEncodeDownlink(PnxBinCodec.SchemaInfantry, 1, common, aim, null, inf, null, null, out var pxFrame, out _));

        store.Bus.Publish(new CustomByteBlockReceivedEvent(pxFrame));
        Assert.NotNull(stateEvent);
        Assert.NotNull(aimEvent);
        Assert.Null(sideEvent);
        Assert.Null(graphicEvent);
        Assert.True(store.State.VehicleCustom.HasData);
        Assert.Equal(common, store.State.VehicleCustom.Common);
        Assert.Equal(inf, store.State.VehicleCustom.Infantry);
        Assert.Equal(100.0, store.State.VehicleCustom.LastUpdatedUnixSeconds);

        // 2. "PV" side channel bypasses TerminalStore
        var pvPayload = new byte[] { (byte)'P', (byte)'V', 0x01, 0x02, 0x03 };
        store.Bus.Publish(new CustomByteBlockReceivedEvent(pvPayload));
        Assert.NotNull(sideEvent);
        Assert.Equal(pvPayload, sideEvent!.Payload);
        Assert.Null(graphicEvent);

        // 3. Non-private graphic frame
        var gfxPayload = new byte[] { 0xA5, 0x01, 0x02, 0x03 };
        store.Bus.Publish(new CustomByteBlockReceivedEvent(gfxPayload));
        Assert.NotNull(graphicEvent);
        Assert.Equal(gfxPayload, graphicEvent!.Payload);

        // 4. When PrivateProtocolEnabled = false, "PX" routes to graphic renderer instead
        graphicEvent = null;
        demuxer.PrivateProtocolEnabled = false;
        store.Bus.Publish(new CustomByteBlockReceivedEvent(pxFrame));
        Assert.NotNull(graphicEvent);
    }

    [Fact]
    public void SequenceWrapAroundDropStatsAndHotColdSeparationWork()
    {
        var store = new TerminalStore();
        using var demuxer = new CustomByteBlockDemuxer(store, () => 42.0);

        var stateUpdates = 0;
        var aimFrames = 0;
        using var s1 = store.Bus.Subscribe<VehicleCustomStateUpdatedEvent>(_ => stateUpdates++);
        using var s2 = store.Bus.Subscribe<AimOverlayFrameReceivedEvent>(_ => aimFrames++);

        var common = new CommonVehicleExtension(22500, 80, 1, 0, 0, 0);
        Assert.True(PnxBinCodec.TryEncodeDownlink(PnxBinCodec.SchemaCommon, 254, common, null, null, null, null, null, out var f254, out _));
        store.Bus.Publish(new CustomByteBlockReceivedEvent(f254));
        Assert.Equal(1, stateUpdates);
        Assert.Equal(0, store.State.VehicleCustom.DroppedFrames);

        // Duplicate 254 and out-of-order 253 are ignored
        store.Bus.Publish(new CustomByteBlockReceivedEvent(f254));
        Assert.True(PnxBinCodec.TryEncodeDownlink(PnxBinCodec.SchemaCommon, 253, common, null, null, null, null, null, out var f253, out _));
        store.Bus.Publish(new CustomByteBlockReceivedEvent(f253));
        Assert.Equal(1, stateUpdates);
        Assert.Equal(1, store.State.VehicleCustom.ReceivedFrames);

        // Jump 254 -> 1 across 255->0 wrap: missed seq 255 and 0 => 2 dropped frames
        Assert.True(PnxBinCodec.TryEncodeDownlink(PnxBinCodec.SchemaCommon, 1, common, null, null, null, null, null, out var f1, out _));
        store.Bus.Publish(new CustomByteBlockReceivedEvent(f1));
        Assert.Equal(2, stateUpdates);
        Assert.Equal(2, store.State.VehicleCustom.ReceivedFrames);
        Assert.Equal(2, store.State.VehicleCustom.DroppedFrames);
        Assert.Equal(1, store.State.VehicleCustom.LastSequence);

        // Aim-only frame (no scalar flags) triggers AimOverlayFrameReceivedEvent without changing MatchState.VehicleCustom or credits/robot
        var customSnapshot = store.State.VehicleCustom;
        var creditsBefore = store.State.Credits;
        var aimOnly = new AimOverlayFrame(2, 7, 5200, 4900, 16, 20, 610, 2, 0.0);
        Assert.True(PnxBinCodec.TryEncodeDownlink(PnxBinCodec.SchemaCommon, 2, null, aimOnly, null, null, null, null, out var fAim, out _));
        store.Bus.Publish(new CustomByteBlockReceivedEvent(fAim));

        Assert.Equal(1, aimFrames);
        Assert.Equal(2, stateUpdates);
        Assert.Same(customSnapshot, store.State.VehicleCustom);
        Assert.Equal(creditsBefore, store.State.Credits);
    }

    [Fact]
    public void DemuxerAcceptsSequenceResetAfterTimeoutGap()
    {
        var now = 100.0;
        var store = new TerminalStore();
        using var demuxer = new CustomByteBlockDemuxer(store, () => now);
        var common = new CommonVehicleExtension(24000, 90, 1, 0, 0, 0);

        Assert.True(PnxBinCodec.TryEncodeDownlink(PnxBinCodec.SchemaCommon, 50, common, null, null, null, null, null, out var f50, out _));
        store.Bus.Publish(new CustomByteBlockReceivedEvent(f50));
        Assert.Equal(1, store.State.VehicleCustom.ReceivedFrames);

        // MCU reboot resets seq to 0 after 2.0s gap: must accept instead of blacking out 128 frames.
        now = 102.0;
        Assert.True(PnxBinCodec.TryEncodeDownlink(PnxBinCodec.SchemaCommon, 0, common, null, null, null, null, null, out var f0, out _));
        store.Bus.Publish(new CustomByteBlockReceivedEvent(f0));
        Assert.Equal(2, store.State.VehicleCustom.ReceivedFrames);
        Assert.Equal(0, store.State.VehicleCustom.LastSequence);
    }

    [Fact]
    public void DefaultClock_MatchesTerminalStoreUnixSecondsDomain()
    {
        var store = new TerminalStore();
        using var demux = new CustomByteBlockDemuxer(store);
        var common = new CommonVehicleExtension(24100, 92, 2, 1800, -450, 0x03u);
        Assert.True(PnxBinCodec.TryEncodeDownlink(PnxBinCodec.SchemaCommon, 1, common, null, null, null, null, null, out var pxFrame, out _));
        store.Bus.Publish(new CustomByteBlockReceivedEvent(pxFrame));
        Assert.True(store.State.VehicleCustom.HasData);
        Assert.InRange(store.NowUnixSeconds() - store.State.VehicleCustom.LastUpdatedUnixSeconds, 0.0, 2.0);
    }

    [Fact]
    public void DemuxerResetsSequenceCountersOnActiveRobotChanged()
    {
        var now = 100.0;
        var store = new TerminalStore();
        using var demux = new CustomByteBlockDemuxer(store, () => now);
        var common = new CommonVehicleExtension(24000, 90, 1, 0, 0, 0);

        Assert.True(PnxBinCodec.TryEncodeDownlink(PnxBinCodec.SchemaCommon, 50, common, null, null, null, null, null, out var f50, out _));
        store.Bus.Publish(new CustomByteBlockReceivedEvent(f50));
        Assert.Equal(1, store.State.VehicleCustom.ReceivedFrames);

        // Switching robots immediately resets sequence tracking without 1.5s blackout.
        Assert.True(store.SelectRobot(1, TeamSide.Red));
        Assert.True(PnxBinCodec.TryEncodeDownlink(PnxBinCodec.SchemaCommon, 10, common, null, null, null, null, null, out var f10, out _));
        store.Bus.Publish(new CustomByteBlockReceivedEvent(f10));
        Assert.Equal(1, store.State.VehicleCustom.ReceivedFrames);
        Assert.Equal(10, store.State.VehicleCustom.LastSequence);
    }
}
