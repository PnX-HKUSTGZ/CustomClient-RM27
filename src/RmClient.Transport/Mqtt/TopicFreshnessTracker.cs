using System;
using System.Collections.Generic;
using RmClient.Transport.Protocol.Rm2027;

namespace RmClient.Transport.Mqtt;

public readonly record struct TopicStalenessChange(string Topic, bool IsStale);

/// <summary>
/// Tracks per-topic reception timestamps so stale periodic telemetry can be flagged without hiding live data.
/// </summary>
public sealed class TopicFreshnessTracker
{
    private readonly Dictionary<string, double> _lastReceivedAt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _staleStates = new(StringComparer.Ordinal);
    private readonly Func<double> _clockSeconds;
    private readonly object _gate = new();
    private double _connectedSinceSeconds;
    private bool _hasConnectedBaseline;

    public TopicFreshnessTracker(Func<double>? clockSeconds = null)
    {
        _clockSeconds = clockSeconds ?? (() => Environment.TickCount64 / 1000.0);
    }

    public void MarkConnected()
    {
        lock (_gate)
        {
            _connectedSinceSeconds = _clockSeconds();
            _hasConnectedBaseline = true;
            _lastReceivedAt.Clear();
            _staleStates.Clear();
        }
    }

    public bool RecordReceived(string topic, double ageSeconds = 0.0)
    {
        double clampedAge;
        if (double.IsPositiveInfinity(ageSeconds))
        {
            clampedAge = double.PositiveInfinity;
        }
        else if (!double.IsFinite(ageSeconds) || ageSeconds < 0.0)
        {
            clampedAge = 0.0;
        }
        else
        {
            clampedAge = ageSeconds;
        }
        var isStale = Rm2027Topics.TryGetMetadata(topic, out var meta)
            && meta.StaleTimeoutSeconds > 0
            && (double.IsPositiveInfinity(clampedAge) || clampedAge > meta.StaleTimeoutSeconds);
        lock (_gate)
        {
            _lastReceivedAt[topic] = double.IsPositiveInfinity(clampedAge)
                ? double.NegativeInfinity
                : _clockSeconds() - clampedAge;
            _staleStates[topic] = isStale;
        }
        return isStale;
    }

    public bool IsTopicStale(string topic)
    {
        lock (_gate)
        {
            return _staleStates.TryGetValue(topic, out var stale) && stale;
        }
    }

    public List<TopicStalenessChange> Evaluate()
    {
        var changes = new List<TopicStalenessChange>();
        lock (_gate)
        {
            if (!_hasConnectedBaseline)
            {
                return changes;
            }

            var now = _clockSeconds();
            foreach (var pair in Rm2027Topics.MetadataByTopic)
            {
                var meta = pair.Value;
                if (meta.Direction != TopicDirection.Downlink || meta.StaleTimeoutSeconds <= 0.0)
                {
                    continue;
                }

                // Track staleness once received, or after initial grace window for mandatory core heartbeat topics.
                var hasSeen = _lastReceivedAt.TryGetValue(meta.Topic, out var lastSeen);
                var shouldBeStale = hasSeen
                    ? (now - lastSeen) > meta.StaleTimeoutSeconds
                    : meta.IsCoreHeartbeat && (now - _connectedSinceSeconds) > meta.StaleTimeoutSeconds * 2.0;

                if (!_staleStates.TryGetValue(meta.Topic, out var wasStale) || wasStale != shouldBeStale)
                {
                    if (shouldBeStale || wasStale)
                    {
                        _staleStates[meta.Topic] = shouldBeStale;
                        changes.Add(new TopicStalenessChange(meta.Topic, shouldBeStale));
                    }
                }
            }
        }
        return changes;
    }

    public List<string> Reset()
    {
        lock (_gate)
        {
            var previouslyStale = new List<string>();
            foreach (var pair in _staleStates)
            {
                if (pair.Value)
                {
                    previouslyStale.Add(pair.Key);
                }
            }
            _hasConnectedBaseline = false;
            _lastReceivedAt.Clear();
            _staleStates.Clear();
            return previouslyStale;
        }
    }
}
