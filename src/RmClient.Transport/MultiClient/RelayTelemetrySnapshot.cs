using System;
using System.Collections.Generic;
using Google.Protobuf;
using RmClient.Transport.Protocol.Rm2027;
using RmClientDown;

namespace RmClient.Transport.MultiClient;

internal sealed class RelayTelemetrySnapshot
{
    public readonly record struct Sample(string Topic, byte[] Payload, long ReceivedAt);
    private sealed record Entry(IMessage? Merged, byte[]? Raw, long ReceivedAt);

    private readonly Dictionary<(string Topic, uint Unit), Entry> _entries = new();
    private uint _activeRobot;

    public void Observe(string topic, byte[] payload, long receivedAt)
    {
        try
        {
            switch (topic)
            {
                case Rm2027Topics.GameStatus:
                    Merge(topic, Parse<GameStatus>(payload, GameStatus.Parser), receivedAt);
                    break;
                case Rm2027Topics.GlobalLogisticsStatus:
                    Merge(topic, Parse<GlobalLogisticsStatus>(payload, GlobalLogisticsStatus.Parser), receivedAt);
                    break;
                case Rm2027Topics.GlobalUnitStatus:
                    ObserveUnitStatus(Parse<GlobalUnitStatus>(payload, GlobalUnitStatus.Parser), receivedAt);
                    break;
                case Rm2027Topics.RobotStaticStatus:
                    var status = Parse<RobotStaticStatus>(payload, RobotStaticStatus.Parser);
                    if (status.HasRobotId && IsRobotId(status.RobotId) && status.RobotId != _activeRobot)
                    {
                        if (_activeRobot != 0)
                        {
                            _entries.Remove((Rm2027Topics.RobotStaticStatus, 0));
                            _entries.Remove((Rm2027Topics.RobotDynamicStatus, 0));
                            _entries.Remove((Rm2027Topics.RobotModuleStatus, 0));
                            _entries.Remove((Rm2027Topics.RobotRespawnStatus, 0));
                            _entries.Remove((Rm2027Topics.RobotPosition, 0));
                            _entries.Remove((Rm2027Topics.GlobalUnitStatus, 0));
                        }
                        _activeRobot = status.RobotId;
                    }
                    Merge(topic, status, receivedAt);
                    break;
                case Rm2027Topics.RobotDynamicStatus:
                    Merge(topic, Parse<RobotDynamicStatus>(payload, RobotDynamicStatus.Parser), receivedAt);
                    break;
                case Rm2027Topics.RobotModuleStatus:
                    Merge(topic, Parse<RobotModuleStatus>(payload, RobotModuleStatus.Parser), receivedAt);
                    break;
                case Rm2027Topics.RobotRespawnStatus:
                    Merge(topic, Parse<RobotRespawnStatus>(payload, RobotRespawnStatus.Parser), receivedAt);
                    break;
                case Rm2027Topics.RobotPosition:
                    ObservePosition(Parse(payload, RobotPosition.Parser), receivedAt);
                    break;
                default:
                    _entries[(topic, 0)] = new(null, (byte[])payload.Clone(), receivedAt);
                    break;
            }
        }
        catch (InvalidProtocolBufferException)
        {
            // A malformed update must not replace the last valid state.
        }
    }

    public List<Sample> Capture()
    {
        var samples = new List<Sample>(_entries.Count);
        foreach (var (key, entry) in _entries)
            samples.Add(new Sample(key.Topic, entry.Raw ?? entry.Merged!.ToByteArray(), entry.ReceivedAt));
        samples.Sort((a, b) => Priority(a.Topic).CompareTo(Priority(b.Topic)));
        return samples;
    }

    private static int Priority(string topic) => topic switch
    {
        Rm2027Topics.GameStatus => 0,
        Rm2027Topics.RobotStaticStatus => 1,
        Rm2027Topics.GlobalUnitStatus => 2,
        Rm2027Topics.RobotDynamicStatus => 3,
        _ => 4,
    };

    private static T Parse<T>(byte[] payload, MessageParser<T> parser) where T : class, IMessage<T> =>
        parser.WithDiscardUnknownFields(true).ParseFrom(payload);

    private static bool IsRobotId(uint value) => value is >= 1 and <= 99 or >= 101 and <= 199;

    private void Merge<T>(string topic, T update, long receivedAt, uint unit = 0) where T : class, IMessage<T>
    {
        var key = (topic, unit);
        if (_entries.TryGetValue(key, out var entry) && entry.Merged is T current)
        {
            current.MergeFrom(update);
            update = current;
        }
        _entries[key] = new(update, null, receivedAt);
    }

    private void ObservePosition(RobotPosition update, long receivedAt)
    {
        var unit = IsRobotId(update.RobotId) ? update.RobotId : _activeRobot;
        if (unit != 0) update.RobotId = unit;
        const string topic = Rm2027Topics.RobotPosition;
        if ((update.HasX || update.HasY) && _entries.TryGetValue((topic, unit), out var previous)
            && previous.Merged is RobotPosition current)
        {
            // The live mapper interprets X/Y as a pair, defaulting a missing axis to zero.
            current.ClearX();
            current.ClearY();
        }
        Merge(topic, update, receivedAt, unit);
    }

    private void ObserveUnitStatus(GlobalUnitStatus update, long receivedAt)
    {
        var key = (Rm2027Topics.GlobalUnitStatus, 0u);
        if (!_entries.TryGetValue(key, out var entry) || entry.Merged is not GlobalUnitStatus current)
            current = new GlobalUnitStatus();

        // These repeated fields are indexed slots, not protobuf append-only lists.
        for (int i = 0; i < Math.Min(8, update.RobotHealth.Count); i++)
        {
            if (i == current.RobotHealth.Count) current.RobotHealth.Add(update.RobotHealth[i]);
            else current.RobotHealth[i] = update.RobotHealth[i];
        }
        for (int i = 0; i < Math.Min(4, update.RobotBullets.Count); i++)
        {
            if (i == current.RobotBullets.Count) current.RobotBullets.Add(update.RobotBullets[i]);
            else if (update.RobotBullets[i] >= 0) current.RobotBullets[i] = update.RobotBullets[i];
        }
        update.RobotHealth.Clear();
        update.RobotBullets.Clear();
        current.MergeFrom(update);
        _entries[key] = new(current, null, receivedAt);
    }
}
