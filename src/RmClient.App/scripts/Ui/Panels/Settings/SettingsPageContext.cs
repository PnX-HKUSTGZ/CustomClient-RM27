using System;
using Godot;
using RmClient.Core.Commands;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Settings;
using RmClient.Core.State;

namespace RmClient.App.Ui.Panels.Settings;

/// <summary>
/// Communication contract between SettingsPanel shell and individual settings pages.
/// </summary>
public sealed class SettingsPageContext
{
    public required Func<TerminalStore?> GetStore { get; init; }
    public required Func<UserSettingsService?> GetSettings { get; init; }
    public required Func<Func<TerminalCommands, bool>, bool> RunCommand { get; init; }
    public required Action ScheduleSave { get; init; }
    public required Func<bool, int> FlushSave { get; init; }
    public required Action<string, bool> SetFeedback { get; init; }
    public required Action<string> NavigateToPage { get; init; }
    public required Action RequestClearCustomUi { get; init; }
    public required Action RequestLayoutEdit { get; init; }
    public required Action<string, Action<string>, Action?> BeginKeyCapture { get; init; }
    public required Action CancelKeyCapture { get; init; }
    public required Func<string, bool> IsCapturingTarget { get; init; }
    public required Func<string> GetLocalInstanceId { get; init; }
    public required Func<int> GetConnectedReplicas { get; init; }
    public required Func<string> GetCustomControlOwnerId { get; init; }
    public required Func<RelayRuntimeState> GetRelayState { get; init; }
    public required Func<string> GetRelayListenEndpoint { get; init; }
    public required Func<string> GetRelayError { get; init; }
    public Func<ClientRole?>? GetEffectiveRole { get; init; }
    public Func<string, float, float, float, Vector2>? ClampHudOffset { get; init; }
}
