using System;
using Godot;
using RmClient.Transport.Abstractions;

namespace RmClient.App.Bootstrap;

/// <summary>
/// Marshals callbacks onto Godot's main scene-tree thread via CallDeferred.
/// </summary>
public sealed class GodotMainThreadDispatcher : IMainThreadDispatcher
{
    private volatile bool _shuttingDown;

    public bool IsShuttingDown => _shuttingDown;

    public void BeginShutdown()
    {
        _shuttingDown = true;
    }

    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (_shuttingDown)
        {
            return;
        }
        Callable.From(() =>
        {
            if (_shuttingDown)
            {
                return;
            }
            action();
        }).CallDeferred();
    }
}
