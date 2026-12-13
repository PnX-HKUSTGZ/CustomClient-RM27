using System;
using System.Globalization;
using Godot;
using RmClient.Core.Commands;
using RmClient.Core.State;
using RmClient.Transport.Mqtt;

namespace RmClient.App.Bootstrap;

/// <summary>
/// Opt-in live end-to-end verification runner activated only by `--live-verify[=seconds]`.
/// Verifies real MQTT telemetry, real uplink dispatch through TerminalCommands, and live HEVC video decode when enabled.
/// </summary>
public partial class AppLiveVerify : Node
{
    private const int MinMqttMessages = 5;

    private readonly AppRoot _root;
    private readonly double _timeoutSeconds;
    private readonly bool _expectVideo;

    private double _elapsed;
    private int _uplinksAccepted;
    private bool _done;

    public AppLiveVerify(AppRoot root, double timeoutSeconds, bool expectVideo)
    {
        Name = "AppLiveVerify";
        ProcessMode = ProcessModeEnum.Always;
        _root = root;
        _timeoutSeconds = Math.Max(3.0, timeoutSeconds);
        _expectVideo = expectVideo;
    }

    public override void _Process(double delta)
    {
        if (_done)
        {
            return;
        }

        _elapsed += delta;

        var mqtt = _root.Telemetry as Rm2027MqttTelemetrySource;
        var mqttConnected = mqtt is not null && mqtt.IsConnected;
        var mqttRx = mqtt?.MessagesReceived ?? 0;
        var mqttDecodeErrors = mqtt?.DecodeErrors ?? 0;
        var mqttPublishErrors = mqtt?.PublishErrors ?? 0;

        if (mqttConnected && _uplinksAccepted == 0)
        {
            if (_root.Commands.SubmitMapMarker(
                    new NormalizedPoint(0.45f, 0.55f),
                    MapMarkerKind.Attack,
                    TerminalCommands.TeamReceiver))
            {
                _uplinksAccepted++;
                GD.Print("[LiveVerify] Uplink MapClick accepted=True");
            }
        }
        else if (mqttConnected && _uplinksAccepted == 1 && _elapsed >= 0.3)
        {
            if (_root.Commands.PurchaseAmmo(10, 17))
            {
                _uplinksAccepted++;
                GD.Print("[LiveVerify] Uplink PurchaseAmmo accepted=True");
            }
        }
        else if (mqttConnected && _uplinksAccepted == 2 && _elapsed >= 0.6)
        {
            if (_root.Commands.TriggerRune())
            {
                _uplinksAccepted++;
                GD.Print("[LiveVerify] Uplink TriggerRune accepted=True");
            }
        }

        var mqttTx = mqtt?.MessagesSent ?? 0;
        var staleCount = _root.Store.State.CountStaleTopics();
        var state = _root.Store.State;
        var videoStatus = _root.VideoStream.CurrentStatus;
        var videoPresented = videoStatus.SubmittedFrames > 0
                             && !string.IsNullOrEmpty(videoStatus.Mode)
                             && !videoStatus.Mode.EndsWith("_pending", StringComparison.Ordinal);
        var videoOk = !_expectVideo || (videoStatus.Live && videoStatus.Width > 0 && videoStatus.Height > 0 && videoPresented);
        var mqttOk = mqttConnected
                     && mqttRx >= MinMqttMessages
                     && mqttDecodeErrors == 0
                     && mqttPublishErrors == 0
                     && state.Credits > 0
                     && _uplinksAccepted == 3
                     && mqttTx >= 3
                     && staleCount == 0;

        if (mqttOk && videoOk)
        {
            _done = true;
            PrintSnapshot("PASS", mqtt, videoStatus, staleCount);
            _root.GetTree().Quit(0);
            return;
        }

        if (_elapsed >= _timeoutSeconds)
        {
            _done = true;
            PrintSnapshot("FAIL", mqtt, videoStatus, staleCount);
            GD.PushError($"[LiveVerify FAIL] Timed out after {_timeoutSeconds:F1}s (mqttOk={mqttOk}, videoOk={videoOk})");
            _root.GetTree().Quit(1);
        }
    }

    private void PrintSnapshot(string tag, Rm2027MqttTelemetrySource? mqtt, Video.VideoLinkStatus video, int staleCount)
    {
        var state = _root.Store.State;
        GD.Print(string.Format(
            CultureInfo.InvariantCulture,
            "[LiveVerify] {0} elapsed={1:F2}s mqtt_connected={2} mqtt_rx={3} mqtt_tx={4} mqtt_decode_err={5} mqtt_pub_err={6} stale={7} stage={8} clock={9} credits={10} expect_video={11} video_live={12} video_res={13}x{14} video_decoder={15} video_mode={16} video_packets={17} video_submitted={18} video_err={19}",
            tag,
            _elapsed,
            mqtt?.IsConnected ?? false,
            mqtt?.MessagesReceived ?? 0,
            mqtt?.MessagesSent ?? 0,
            mqtt?.DecodeErrors ?? 0,
            mqtt?.PublishErrors ?? 0,
            staleCount,
            state.CurrentStage,
            state.RemainingSeconds,
            state.Credits,
            _expectVideo,
            video.Live,
            video.Width,
            video.Height,
            video.Decoder,
            video.Mode,
            video.Packets,
            video.SubmittedFrames,
            video.Error));
    }

    public static bool TryParseArgs(out double timeoutSeconds)
    {
        timeoutSeconds = 15.0;
        var enabled = false;
        foreach (var arg in OS.GetCmdlineUserArgs())
        {
            if (arg == "--live-verify")
            {
                enabled = true;
            }
            else if (arg.StartsWith("--live-verify=", StringComparison.Ordinal))
            {
                enabled = true;
                if (double.TryParse(
                        arg["--live-verify=".Length..],
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out var parsed)
                    && double.IsFinite(parsed)
                    && parsed > 0.0)
                {
                    timeoutSeconds = parsed;
                }
            }
        }
        return enabled;
    }
}
