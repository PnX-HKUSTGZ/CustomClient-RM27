using System;
using System.Collections.Generic;
using RmClient.Core.Events;
using RmClient.Core.Events.Runtime;
using RmClient.Transport.Peripherals;
using Xunit;

namespace RmClient.Transport.Tests;

public sealed class PeripheralHubTests
{
    private sealed class FakePeripheral : IPeripheralSource
    {
        public string PeripheralId { get; }
        public bool IsConnected { get; private set; }
        public bool ShouldStart { get; set; } = true;
        public List<(string Channel, object? Value)> Sent { get; } = new();

        public event Action<bool>? ConnectionChanged;
        public event Action<string, object?>? InputReceived;
        public event Action<string>? FaultOccurred;

        public FakePeripheral(string id) => PeripheralId = id;

        public PeripheralDescriptor Describe() => new("Test Arm", "arm", new[] { "arm.joints" });

        public bool Start()
        {
            if (!ShouldStart)
            {
                return false;
            }
            IsConnected = true;
            ConnectionChanged?.Invoke(true);
            return true;
        }

        public void Stop()
        {
            if (IsConnected)
            {
                IsConnected = false;
                ConnectionChanged?.Invoke(false);
            }
        }

        public bool Send(string channel, object? value)
        {
            Sent.Add((channel, value));
            return true;
        }

        public void EmitInput(string channel, object? value) => InputReceived?.Invoke(channel, value);

        public void EmitFault(string message) => FaultOccurred?.Invoke(message);
    }

    [Fact]
    public void HubRoutesLifecycleInputsAndFaultsAsIndependentEvents()
    {
        var bus = new EventBus();
        using var hub = new PeripheralHub(bus);

        var connections = new List<PeripheralConnectionChangedEvent>();
        var inputs = new List<PeripheralInputReceivedEvent>();
        var faults = new List<PeripheralFaultEvent>();

        using var s1 = bus.Subscribe<PeripheralConnectionChangedEvent>(connections.Add);
        using var s2 = bus.Subscribe<PeripheralInputReceivedEvent>(inputs.Add);
        using var s3 = bus.Subscribe<PeripheralFaultEvent>(faults.Add);

        var arm = new FakePeripheral("arm_controller");
        Assert.True(hub.Register(arm));
        Assert.False(hub.Register(new FakePeripheral("arm_controller")));
        Assert.False(hub.Register(new FakePeripheral("")));

        hub.StartAll();
        Assert.Single(connections);
        Assert.True(connections[0].Connected);

        arm.EmitInput("arm.joints", new[] { 0.1f, 0.2f });
        Assert.Single(inputs);
        Assert.Equal("arm.joints", inputs[0].Channel);

        arm.EmitFault("checksum mismatch");
        Assert.Single(faults);
        Assert.Equal("checksum mismatch", faults[0].Message);

        Assert.True(hub.Send("arm_controller", "led.mode", 1));
        Assert.Single(arm.Sent);

        hub.Unregister("arm_controller");
        Assert.Equal(2, connections.Count);
        Assert.False(connections[1].Connected);

        // Events after unregister are no longer forwarded.
        arm.EmitInput("arm.joints", 0);
        Assert.Single(inputs);
    }

    private sealed class InstrumentedPeripheral : IPeripheralSource
    {
        public string PeripheralId { get; init; } = "dev1";
        public bool IsConnected => true;
        public Action? OnSubscribe;
        public bool ThrowOnStop;
        public int StopCalls;
        private Action<bool>? _changed;

        public int SubscriptionCount =>
            (_changed?.GetInvocationList().Length ?? 0)
            + (InputReceived?.GetInvocationList().Length ?? 0)
            + (FaultOccurred?.GetInvocationList().Length ?? 0);

        public event Action<bool>? ConnectionChanged
        {
            add { OnSubscribe?.Invoke(); _changed += value; }
            remove { _changed -= value; }
        }
        public event Action<string, object?>? InputReceived;
        public event Action<string>? FaultOccurred;

        public PeripheralDescriptor Describe() => new("device", "test", Array.Empty<string>());
        public bool Start() => true;
        public void Stop()
        {
            StopCalls++;
            if (ThrowOnStop)
            {
                throw new InvalidOperationException("stop failed");
            }
        }
        public bool Send(string channel, object? value) => true;
    }

    [Fact]
    public async System.Threading.Tasks.Task ConcurrentUnregisterDuringRegister_LeavesNoLingeringSubscriptions()
    {
        using var hub = new PeripheralHub(new EventBus());
        using var entered = new System.Threading.ManualResetEventSlim();
        using var resume = new System.Threading.ManualResetEventSlim();
        var dev = new InstrumentedPeripheral
        {
            OnSubscribe = () =>
            {
                entered.Set();
                resume.Wait(3000);
            },
        };

        var regTask = System.Threading.Tasks.Task.Run(() => hub.Register(dev));
        Assert.True(entered.Wait(2000));
        hub.Unregister(dev.PeripheralId);
        resume.Set();
        Assert.False(await regTask);

        Assert.Null(hub.GetSource(dev.PeripheralId));
        Assert.Equal(0, dev.SubscriptionCount);

        // Registering a fresh device with the same ID succeeds cleanly.
        var replacement = new InstrumentedPeripheral { PeripheralId = dev.PeripheralId };
        Assert.True(hub.Register(replacement));
        Assert.Same(replacement, hub.GetSource(dev.PeripheralId));
    }

    [Fact]
    public void DisposeContinuesStoppingAndDetachingRemainingSources_WhenFirstThrows()
    {
        var hub = new PeripheralHub(new EventBus());
        var first = new InstrumentedPeripheral { PeripheralId = "dev1", ThrowOnStop = true };
        var second = new InstrumentedPeripheral { PeripheralId = "dev2" };
        Assert.True(hub.Register(first));
        Assert.True(hub.Register(second));

        var ex = Assert.Throws<AggregateException>(() => hub.Dispose());
        Assert.Single(ex.InnerExceptions);
        Assert.Equal(1, first.StopCalls);
        Assert.Equal(1, second.StopCalls);
        Assert.Equal(0, first.SubscriptionCount);
        Assert.Equal(0, second.SubscriptionCount);
    }

    private sealed class QueuedDispatcher : RmClient.Transport.Abstractions.IMainThreadDispatcher
    {
        private readonly System.Collections.Generic.Queue<Action> _queue = new();
        public void Post(Action action) => _queue.Enqueue(action);
        public void Drain()
        {
            while (_queue.Count > 0) _queue.Dequeue()();
        }
    }

    [Fact]
    public void UnregisterDeliversDisconnectEventUnderAsyncDispatcher()
    {
        var bus = new EventBus();
        var dispatcher = new QueuedDispatcher();
        var events = new System.Collections.Generic.List<bool>();
        using var sub = bus.Subscribe<PeripheralConnectionChangedEvent>(e => events.Add(e.Connected));

        using var hub = new PeripheralHub(bus, dispatcher);
        var dev = new FakePeripheral("async-dev");
        Assert.True(hub.Register(dev));
        hub.StartAll();
        dispatcher.Drain();
        Assert.Equal(new[] { true }, events);

        hub.Unregister("async-dev");
        dispatcher.Drain();
        Assert.Equal(new[] { true, false }, events);
    }
}
