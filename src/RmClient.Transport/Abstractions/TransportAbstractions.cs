using System;
using System.Threading;
using System.Threading.Tasks;

namespace RmClient.Transport.Abstractions;

/// <summary>
/// Transport boundary for match telemetry sources (local demo, MQTT/RM2027, replay).
/// </summary>
public interface ITelemetrySource
{
    bool IsRunning { get; }
    bool IsPaused { get; }

    void Start();
    void Stop();
    void SetPaused(bool paused);
    void Tick(double deltaSeconds);
}

/// <summary>
/// Marshals callbacks from background transport threads onto the UI/main thread.
/// </summary>
public interface IMainThreadDispatcher
{
    void Post(Action action);
}

/// <summary>
/// Inline dispatcher for deterministic unit tests and single-threaded hosts.
/// </summary>
public sealed class ImmediateDispatcher : IMainThreadDispatcher
{
    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        action();
    }
}

internal static class TransportShutdown
{
    public static async Task<bool> WaitWithTimeoutAsync(Task task, TimeSpan timeout)
    {
        using var delayCts = new CancellationTokenSource();
        var delayTask = Task.Delay(timeout, delayCts.Token);
        var completed = await Task.WhenAny(task, delayTask).ConfigureAwait(false);
        if (ReferenceEquals(completed, task))
        {
            delayCts.Cancel();
            ObserveFault(task);
            return true;
        }
        return false;
    }

    public static async Task AwaitAndDisposeCtsAsync(
        Task shutdownTask,
        CancellationTokenSource? cts,
        TimeSpan timeout)
    {
        if (await WaitWithTimeoutAsync(shutdownTask, timeout).ConfigureAwait(false))
        {
            cts?.Dispose();
        }
        else if (cts is not null)
        {
            _ = shutdownTask.ContinueWith(
                static (t, state) =>
                {
                    ObserveFault(t);
                    ((CancellationTokenSource)state!).Dispose();
                },
                cts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        else
        {
            _ = shutdownTask.ContinueWith(
                static t => ObserveFault(t),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private static void ObserveFault(Task task)
    {
        if (task.IsFaulted)
        {
            _ = task.Exception;
        }
    }
}
