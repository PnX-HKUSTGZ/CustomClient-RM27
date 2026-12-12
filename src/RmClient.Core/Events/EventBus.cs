using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace RmClient.Core.Events;

/// <summary>
/// Marker interface for all single-purpose domain events.
/// </summary>
public interface IDomainEvent
{
}

/// <summary>
/// Thread-safe, strongly-typed publish/subscribe bus for independent domain events.
/// </summary>
public interface IEventBus
{
    IDisposable Subscribe<TEvent>(Action<TEvent> handler) where TEvent : IDomainEvent;

    void Publish<TEvent>(TEvent domainEvent) where TEvent : IDomainEvent;
}

/// <summary>
/// Default synchronous in-process event bus.
/// Each event type maintains an isolated subscriber list, and handler exceptions are
/// caught and routed to an error logger so one failing subscriber never blocks others.
/// </summary>
public sealed class EventBus : IEventBus
{
    private readonly object _gate = new();
    private readonly Dictionary<Type, SubscriberEntry[]> _subscribers = new();
    private readonly Action<Type, Exception> _onHandlerError;

    public EventBus(Action<Type, Exception>? onHandlerError = null)
    {
        _onHandlerError = onHandlerError ?? DefaultErrorLogger;
    }

    public IDisposable Subscribe<TEvent>(Action<TEvent> handler) where TEvent : IDomainEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        var eventType = typeof(TEvent);
        var entry = new SubscriberEntry(handler);
        lock (_gate)
        {
            if (_subscribers.TryGetValue(eventType, out var current))
            {
                var next = new SubscriberEntry[current.Length + 1];
                Array.Copy(current, next, current.Length);
                next[^1] = entry;
                _subscribers[eventType] = next;
            }
            else
            {
                _subscribers[eventType] = new[] { entry };
            }
        }

        return new Subscription(() => Unsubscribe(eventType, entry));
    }

    public void Publish<TEvent>(TEvent domainEvent) where TEvent : IDomainEvent
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        SubscriberEntry[]? snapshot;
        var eventType = typeof(TEvent);
        lock (_gate)
        {
            if (!_subscribers.TryGetValue(eventType, out snapshot) || snapshot.Length == 0)
            {
                return;
            }
        }

        foreach (var entry in snapshot)
        {
            if (entry.IsDisposed)
            {
                continue;
            }
            try
            {
                ((Action<TEvent>)entry.Handler).Invoke(domainEvent);
            }
            catch (Exception ex)
            {
                try
                {
                    _onHandlerError(eventType, ex);
                }
                catch
                {
                    // Never allow an error logger exception to block remaining subscribers.
                }
            }
        }
    }

    private static void DefaultErrorLogger(Type eventType, Exception exception)
    {
        Trace.TraceError($"[EventBus] Handler for {eventType.Name} threw {exception.GetType().Name}: {exception.Message}");
    }

    private void Unsubscribe(Type eventType, SubscriberEntry entry)
    {
        entry.IsDisposed = true;
        lock (_gate)
        {
            if (!_subscribers.TryGetValue(eventType, out var current))
            {
                return;
            }
            var idx = Array.IndexOf(current, entry);
            if (idx < 0)
            {
                return;
            }
            if (current.Length == 1)
            {
                _subscribers.Remove(eventType);
                return;
            }
            var next = new SubscriberEntry[current.Length - 1];
            if (idx > 0)
            {
                Array.Copy(current, 0, next, 0, idx);
            }
            if (idx < current.Length - 1)
            {
                Array.Copy(current, idx + 1, next, idx, current.Length - idx - 1);
            }
            _subscribers[eventType] = next;
        }
    }

    private sealed class SubscriberEntry
    {
        public SubscriberEntry(Delegate handler)
        {
            Handler = handler;
        }

        public Delegate Handler { get; }
        public volatile bool IsDisposed;
    }

    private sealed class Subscription : IDisposable
    {
        private Action? _onDispose;

        public Subscription(Action onDispose)
        {
            _onDispose = onDispose;
        }

        public void Dispose()
        {
            var action = System.Threading.Interlocked.Exchange(ref _onDispose, null);
            action?.Invoke();
        }
    }
}

/// <summary>
/// Collects event bus subscriptions and disposes all of them together.
/// </summary>
public sealed class SubscriptionBag : IDisposable
{
    private readonly List<IDisposable> _items = new();

    public void Add(IDisposable subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        _items.Add(subscription);
    }

    public void Subscribe<TEvent>(IEventBus bus, Action<TEvent> handler) where TEvent : IDomainEvent
    {
        ArgumentNullException.ThrowIfNull(bus);
        _items.Add(bus.Subscribe(handler));
    }

    public void Clear()
    {
        if (_items.Count == 0)
        {
            return;
        }
        var snapshot = _items.ToArray();
        _items.Clear();
        foreach (var sub in snapshot)
        {
            sub.Dispose();
        }
    }

    public void Dispose() => Clear();
}
