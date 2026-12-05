using System;
using Godot;
using RmClient.Core.Commands;
using RmClient.Core.Events.Tactical;
using RmClient.Core.State;
using RmClient.Transport.MultiClient;

namespace RmClient.App.Bootstrap;

public partial class AppRelayVerify : Node
{
    private enum Step { FirstMarker, FirstAck, Disconnect, Reconnect, SecondAck, Done }

    private static readonly NormalizedPoint FirstMarker = new(0.25f, 0.5f);
    private static readonly NormalizedPoint SecondMarker = new(0.75f, 0.5f);
    private readonly AppRoot _root;
    private Step _step;
    private ulong _deadline;
    private long _framesAfterDisconnect;
    private IDisposable? _markerSubscription;

    public AppRelayVerify(AppRoot root)
    {
        _root = root;
        ProcessMode = ProcessModeEnum.Always;
    }

    public override void _Ready()
    {
        _deadline = Time.GetTicksMsec() + 45_000;
        _markerSubscription = _root.Bus.Subscribe<MapMarkerSubmittedEvent>(OnMarkerAccepted);
    }

    public override void _ExitTree() => _markerSubscription?.Dispose();

    public override void _Process(double delta)
    {
        if (_step == Step.Done) return;
        if (_root.Telemetry is not ReplicaTelemetrySource replica || Time.GetTicksMsec() >= _deadline)
        {
            GD.PushError($"[RelayVerify] FAIL at {_step}");
            Finish(1);
            return;
        }

        var state = _root.Store.State;
        switch (_step)
        {
            case Step.FirstMarker when replica.IsConnected && state.IsConnected && state.RemainingSeconds > 0:
                SendMarker(FirstMarker, Step.FirstAck);
                break;
            case Step.Disconnect when !replica.IsConnected && !state.IsConnected:
                _framesAfterDisconnect = replica.FramesReceived;
                _step = Step.Reconnect;
                GD.Print("[RelayVerify] DISCONNECTED");
                break;
            case Step.Reconnect when replica.IsConnected && state.IsConnected && replica.FramesReceived > _framesAfterDisconnect:
                SendMarker(SecondMarker, Step.SecondAck);
                break;
        }
    }

    private void SendMarker(NormalizedPoint position, Step waitingForAck)
    {
        _step = waitingForAck;
        if (!_root.Commands.SubmitMapMarker(position, MapMarkerKind.Attack, TerminalCommands.TeamReceiver))
        {
            GD.PushError($"[RelayVerify] FAIL marker could not be submitted at {waitingForAck}");
            Finish(1);
        }
    }

    private void OnMarkerAccepted(MapMarkerSubmittedEvent marker)
    {
        if (_step == Step.FirstAck && marker.Position == FirstMarker)
        {
            _step = Step.Disconnect;
            GD.Print("[RelayVerify] FIRST_ACK");
        }
        else if (_step == Step.SecondAck && marker.Position == SecondMarker)
        {
            GD.Print("[RelayVerify] PASS");
            Finish(0);
        }
    }

    private void Finish(int code)
    {
        _step = Step.Done;
        GetTree().Quit(code);
    }
}
