using System.Linq;
using RmClient.Transport.Mqtt;
using RmClient.Transport.Protocol.Rm2027;
using Xunit;

namespace RmClient.Transport.Tests;

public sealed class TopicFreshnessTrackerTests
{
    [Fact]
    public void TracksPeriodicTimeoutsAndNeverFlagsTriggeredTopics()
    {
        var now = 100.0;
        var tracker = new TopicFreshnessTracker(() => now);
        tracker.MarkConnected();

        tracker.RecordReceived(Rm2027Topics.GameStatus);
        tracker.RecordReceived(Rm2027Topics.Event);
        Assert.Empty(tracker.Evaluate());

        // GameStatus runs at 5Hz (stale timeout = 3.0s). Advance 3.5s without packets.
        now += 3.5;
        var changes = tracker.Evaluate();
        Assert.Contains(changes, c => c.Topic == Rm2027Topics.GameStatus && c.IsStale);
        Assert.DoesNotContain(changes, c => c.Topic == Rm2027Topics.Event);
        Assert.True(tracker.IsTopicStale(Rm2027Topics.GameStatus));
        Assert.False(tracker.IsTopicStale(Rm2027Topics.Event));

        // Receiving a fresh packet clears stale flag.
        tracker.RecordReceived(Rm2027Topics.GameStatus);
        Assert.False(tracker.IsTopicStale(Rm2027Topics.GameStatus));

        // Reset clears baseline and reports previously stale topics.
        now += 10.0;
        var stale = tracker.Evaluate();
        Assert.Contains(stale, c => c.Topic == Rm2027Topics.GameStatus && c.IsStale);
        var cleared = tracker.Reset();
        Assert.Contains(Rm2027Topics.GameStatus, cleared);
        Assert.False(tracker.IsTopicStale(Rm2027Topics.GameStatus));
    }

    [Fact]
    public void NeverFlagsUnseenOptionalTopicsButFlagsUnseenCoreHeartbeats()
    {
        var now = 100.0;
        var tracker = new TopicFreshnessTracker(() => now);
        tracker.MarkConnected();

        // Advance past 2x 1Hz grace window without receiving any packets.
        now += 8.0;
        var changes = tracker.Evaluate();

        // Core heartbeat topics should be flagged stale.
        Assert.Contains(changes, c => c.Topic == Rm2027Topics.GameStatus && c.IsStale);
        Assert.Contains(changes, c => c.Topic == Rm2027Topics.GlobalUnitStatus && c.IsStale);
        Assert.Contains(changes, c => c.Topic == Rm2027Topics.RobotDynamicStatus && c.IsStale);
        Assert.Contains(changes, c => c.Topic == Rm2027Topics.RobotStaticStatus && c.IsStale);

        // Optional/robot-specific sync & on-demand topics that were never sent must not trigger false stale alerts.
        Assert.DoesNotContain(changes, c => c.Topic == Rm2027Topics.CustomByteBlock);
        Assert.DoesNotContain(changes, c => c.Topic == Rm2027Topics.TechCoreMotionStateSync);
        Assert.DoesNotContain(changes, c => c.Topic == Rm2027Topics.RobotInjuryStat);
    }

    [Fact]
    public void ConditionalTopicsStayFreshAfterStopping()
    {
        var now = 200.0;
        var tracker = new TopicFreshnessTracker(() => now);
        tracker.MarkConnected();

        tracker.RecordReceived(Rm2027Topics.RobotInjuryStat);
        tracker.RecordReceived(Rm2027Topics.TechCoreMotionStateSync);
        tracker.RecordReceived(Rm2027Topics.GlobalSpecialMechanism);
        tracker.RecordReceived(Rm2027Topics.RobotRespawnStatus);
        tracker.RecordReceived(Rm2027Topics.RobotPerformanceSelectionSync);
        Assert.Empty(tracker.Evaluate());

        now += 10.0;
        var changes = tracker.Evaluate();
        Assert.DoesNotContain(changes, c => c.Topic == Rm2027Topics.RobotInjuryStat);
        Assert.DoesNotContain(changes, c => c.Topic == Rm2027Topics.TechCoreMotionStateSync);
        Assert.DoesNotContain(changes, c => c.Topic == Rm2027Topics.GlobalSpecialMechanism);
        Assert.DoesNotContain(changes, c => c.Topic == Rm2027Topics.RobotRespawnStatus);
        Assert.DoesNotContain(changes, c => c.Topic == Rm2027Topics.RobotPerformanceSelectionSync);
        Assert.False(tracker.IsTopicStale(Rm2027Topics.RobotInjuryStat));
        Assert.False(tracker.IsTopicStale(Rm2027Topics.TechCoreMotionStateSync));
        Assert.False(tracker.IsTopicStale(Rm2027Topics.GlobalSpecialMechanism));
        Assert.False(tracker.IsTopicStale(Rm2027Topics.RobotRespawnStatus));
        Assert.False(tracker.IsTopicStale(Rm2027Topics.RobotPerformanceSelectionSync));
    }
}
