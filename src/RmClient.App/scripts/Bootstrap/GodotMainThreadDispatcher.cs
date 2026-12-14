using System;
using System.Collections.Concurrent;
using System.Threading;
using Godot;
using RmClient.Transport.Abstractions;

namespace RmClient.App.Bootstrap;

/// <summary>
/// Marshals callbacks onto Godot's main scene-tree thread via a single coalesced CallDeferred drain.
/// </summary>
public sealed class GodotMainThreadDispatcher : IMainThreadDispatcher
{
    private const int MaxActionsPerDrain = 256;

    private readonly ConcurrentQueue<Action> _pending = new();
    private readonly Callable _drainCallable;
    private int _drainScheduled;
    private volatile bool _shuttingDown;

    public GodotMainThreadDispatcher()
    {
        _drainCallable = Callable.From(Drain);
    }

    public bool IsShuttingDown => _shuttingDown;

    public void BeginShutdown()
    {
        _shuttingDown = true;
        while (_pending.TryDequeue(out _))
        {
        }
    }

    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (_shuttingDown)
        {
            return;
        }
        _pending.Enqueue(action);
        if (Interlocked.Exchange(ref _drainScheduled, 1) == 0)
        {
            _drainCallable.CallDeferred();
        }
    }

    private void Drain()
    {
        Interlocked.Exchange(ref _drainScheduled, 0);
        try
        {
            var budget = Math.Clamp(_pending.Count, 1, MaxActionsPerDrain);
            var processed = 0;
            while (!_shuttingDown && processed < budget && _pending.TryDequeue(out var action))
            {
                processed++;
                action();
            }
        }
        finally
        {
            if (!_shuttingDown && !_pending.IsEmpty && Interlocked.Exchange(ref _drainScheduled, 1) == 0)
            {
                _drainCallable.CallDeferred();
            }
        }
    }
}
