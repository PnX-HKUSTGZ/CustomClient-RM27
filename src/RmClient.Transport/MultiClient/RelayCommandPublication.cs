using System;
using System.Threading.Tasks;
using RmClient.Core.Commands;

namespace RmClient.Transport.MultiClient;

internal interface IRelayCommandPublisher
{
    ICommandTransport CreateCommandTransport(RelayCommandPublication publication);
}

/// <summary>
/// Carries the relay command's identity and deadline through to the actual MQTT publish attempt.
/// </summary>
internal sealed class RelayCommandPublication(string correlationId, long deadlineTickMs)
{
    private readonly TaskCompletionSource<CommandDispatchResult> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string CorrelationId { get; } = correlationId;
    public bool IsExpired => Environment.TickCount64 >= deadlineTickMs;
    public Task<CommandDispatchResult> Completion => _completion.Task;

    public void Complete(bool accepted, string message) =>
        _completion.TrySetResult(new CommandDispatchResult(accepted, message));
}
