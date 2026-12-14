using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using RmClient.Core.Events;
using RmClient.Core.Events.Runtime;
using RmClient.Transport.Abstractions;

namespace RmClient.Transport.Peripherals;

public sealed record PeripheralDescriptor(string Title, string Kind, IReadOnlyList<string> Channels);

/// <summary>
/// Peripheral adaptation boundary for custom controllers (e.g. robotic arms),
/// extra buttons, and vehicle-specific inputs. Reserved interface; concrete drivers
/// keep serial/HID/UDP framing inside their implementations.
/// </summary>
public interface IPeripheralSource
{
    string PeripheralId { get; }
    bool IsConnected { get; }

    event Action<bool>? ConnectionChanged;
    event Action<string, object?>? InputReceived;
    event Action<string>? FaultOccurred;

    PeripheralDescriptor Describe();
    bool Start();
    void Stop();
    bool Send(string channel, object? value);
}

/// <summary>
/// Registry and lifecycle manager for IPeripheralSource adapters.
/// Marshals peripheral callbacks onto the main thread and publishes domain events on IEventBus.
/// </summary>
public sealed class PeripheralHub : IDisposable
{
    private readonly IEventBus _bus;
    private readonly IMainThreadDispatcher _dispatcher;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private int _disposed;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public PeripheralHub(IEventBus bus, IMainThreadDispatcher? dispatcher = null)
    {
        _bus = bus ?? throw new ArgumentNullException(nameof(bus));
        _dispatcher = dispatcher ?? new ImmediateDispatcher();
    }

    public bool Register(IPeripheralSource source)
    {
        if (IsDisposed || source is null || string.IsNullOrWhiteSpace(source.PeripheralId))
        {
            return false;
        }
        var id = source.PeripheralId;

        Entry? entry = null;
        Action<bool> onConnection = connected =>
            _dispatcher.Post(() =>
            {
                if (!IsDisposed && entry is not null && (!Volatile.Read(ref entry.Unregistered) || !connected))
                    _bus.Publish(new PeripheralConnectionChangedEvent(id, connected));
            });
        Action<string, object?> onInput = (channel, value) =>
            _dispatcher.Post(() =>
            {
                if (!IsDisposed && entry is not null && !Volatile.Read(ref entry.Unregistered))
                    _bus.Publish(new PeripheralInputReceivedEvent(id, channel, value));
            });
        Action<string> onFault = message =>
            _dispatcher.Post(() =>
            {
                if (!IsDisposed && entry is not null && !Volatile.Read(ref entry.Unregistered))
                    _bus.Publish(new PeripheralFaultEvent(id, message));
            });

        entry = new Entry(source, onConnection, onInput, onFault);

        lock (_gate)
        {
            if (IsDisposed || _entries.ContainsKey(id))
            {
                return false;
            }
            _entries[id] = entry;
        }

        try
        {
            source.ConnectionChanged += onConnection;
            source.InputReceived += onInput;
            source.FaultOccurred += onFault;
        }
        catch
        {
            Volatile.Write(ref entry.Unregistered, true);
            lock (_gate)
            {
                if (_entries.TryGetValue(id, out var current) && ReferenceEquals(current, entry))
                {
                    _entries.Remove(id);
                }
            }
            SafeDetach(entry);
            throw;
        }

        var stillRegistered = false;
        lock (_gate)
        {
            stillRegistered = !IsDisposed
                && _entries.TryGetValue(id, out var current)
                && ReferenceEquals(current, entry);
        }

        if (!stillRegistered)
        {
            Volatile.Write(ref entry.Unregistered, true);
            SafeDetach(entry);
            return false;
        }

        return true;
    }

    public void Unregister(string peripheralId)
    {
        if (string.IsNullOrWhiteSpace(peripheralId))
        {
            return;
        }

        Entry? entry;
        lock (_gate)
        {
            if (!_entries.Remove(peripheralId, out entry))
            {
                return;
            }
        }
        DetachAndStop(entry);
    }

    public IPeripheralSource? GetSource(string peripheralId)
    {
        if (string.IsNullOrWhiteSpace(peripheralId))
        {
            return null;
        }
        lock (_gate)
        {
            return _entries.TryGetValue(peripheralId, out var entry) ? entry.Source : null;
        }
    }

    public IReadOnlyCollection<string> GetIds()
    {
        lock (_gate)
        {
            return _entries.Keys.ToArray();
        }
    }

    public void StartAll()
    {
        if (IsDisposed)
        {
            return;
        }

        Entry[] snapshot;
        lock (_gate)
        {
            snapshot = _entries.Values.ToArray();
        }

        foreach (var entry in snapshot)
        {
            if (Volatile.Read(ref entry.Unregistered))
            {
                continue;
            }
            try
            {
                if (!entry.Source.Start())
                {
                    _dispatcher.Post(() =>
                    {
                        if (!IsDisposed && !Volatile.Read(ref entry.Unregistered))
                            _bus.Publish(new PeripheralFaultEvent(entry.Source.PeripheralId, "外设启动失败"));
                    });
                }
            }
            catch (Exception ex)
            {
                _dispatcher.Post(() =>
                {
                    if (!IsDisposed && !Volatile.Read(ref entry.Unregistered))
                        _bus.Publish(new PeripheralFaultEvent(entry.Source.PeripheralId, $"外设启动异常: {ex.Message}"));
                });
            }
        }
    }

    public void StopAll()
    {
        Entry[] snapshot;
        lock (_gate)
        {
            snapshot = _entries.Values.ToArray();
        }

        List<Exception>? errors = null;
        foreach (var entry in snapshot)
        {
            try
            {
                entry.Source.Stop();
            }
            catch (Exception ex)
            {
                (errors ??= new List<Exception>()).Add(ex);
            }
        }
        if (errors is not null)
        {
            throw new AggregateException("One or more peripherals failed to stop.", errors);
        }
    }

    public bool Send(string peripheralId, string channel, object? value)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(peripheralId))
        {
            return false;
        }

        Entry? entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(peripheralId, out entry) || entry is null || Volatile.Read(ref entry.Unregistered))
            {
                return false;
            }
        }

        return entry.Source.Send(channel, value);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Entry[] snapshot;
        lock (_gate)
        {
            snapshot = _entries.Values.ToArray();
            _entries.Clear();
        }

        List<Exception>? errors = null;
        foreach (var entry in snapshot)
        {
            try
            {
                DetachAndStop(entry);
            }
            catch (Exception ex)
            {
                (errors ??= new List<Exception>()).Add(ex);
            }
        }

        if (errors is not null)
        {
            throw new AggregateException("One or more peripherals failed during dispose.", errors);
        }
    }

    private static void DetachAndStop(Entry entry)
    {
        try
        {
            entry.Source.Stop();
        }
        finally
        {
            Volatile.Write(ref entry.Unregistered, true);
            SafeDetach(entry);
        }
    }

    private static void SafeDetach(Entry entry)
    {
        try { entry.Source.ConnectionChanged -= entry.OnConnection; } catch { }
        try { entry.Source.InputReceived -= entry.OnInput; } catch { }
        try { entry.Source.FaultOccurred -= entry.OnFault; } catch { }
    }

    private sealed record Entry(
        IPeripheralSource Source,
        Action<bool> OnConnection,
        Action<string, object?> OnInput,
        Action<string> OnFault)
    {
        public bool Unregistered;
    }
}
