using System;
using System.Collections.Generic;
using Godot;
using RmClient.Core.Events;
using RmClient.Core.Events.Commands;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Events.Tactical;
using RmClient.Core.Settings;
using RmClient.Core.State;

namespace RmClient.App.Audio;

public enum EventSoundKind
{
    PositiveChime,
    WarningAlert,
    CountdownTick,
    CommandClick,
}

/// <summary>
/// Lightweight procedural event sound player backed by AudioStreamGenerator (zero external audio assets).
/// No-ops cleanly in headless mode.
/// </summary>
public sealed partial class EventSoundPlayer : Node
{
    private const float SampleRate = 22050f;
    private const float BufferLengthSeconds = 0.25f;
    private const float BasePeakAmplitude = 0.18f;

    private readonly List<IDisposable> _subscriptions = new();
    private readonly Dictionary<EventSoundKind, ulong> _lastPlayedMsec = new();
    private readonly Dictionary<(TeamSide Side, int RobotId), int> _lastRobotHealth = new();

    private TerminalStore? _store;
    private UserSettingsService? _settings;
    private AudioStreamPlayer? _player;
    private AudioStreamGenerator? _generator;
    private bool _isHeadless;
    private bool _usesSfxBus;
    private bool _wasConnected;
    private bool _wasOverheating;
    private int _lastRuneStatus;
    private int _lastCountdownSecond = -1;

    public override void _Ready()
    {
        _isHeadless = DisplayServer.GetName() == "headless";
        if (_isHeadless)
        {
            return;
        }

        _usesSfxBus = AudioServer.GetBusIndex("SFX") >= 0;
        _generator = new AudioStreamGenerator
        {
            MixRate = SampleRate,
            BufferLength = BufferLengthSeconds,
        };
        _player = new AudioStreamPlayer
        {
            Name = "ProceduralCuePlayer",
            Stream = _generator,
            Bus = _usesSfxBus ? "SFX" : "Master",
        };
        AddChild(_player);
    }

    public override void _ExitTree()
    {
        Unbind();
    }

    public void Bind(IEventBus bus, TerminalStore store, UserSettingsService settings)
    {
        Unbind();
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));

        if (DisplayServer.GetName() == "headless")
        {
            _isHeadless = true;
            return;
        }

        _wasConnected = store.State.IsConnected;
        _wasOverheating = false;
        _lastRuneStatus = store.State.Rune.RuneStatus;
        _lastCountdownSecond = -1;
        _lastRobotHealth.Clear();

        _subscriptions.Add(bus.Subscribe<PenaltyReceivedEvent>(_ => Play(EventSoundKind.WarningAlert)));
        _subscriptions.Add(bus.Subscribe<RobotHeatPowerUpdatedEvent>(OnHeatPowerUpdated));
        _subscriptions.Add(bus.Subscribe<ConnectionStatusChangedEvent>(OnConnectionChanged));
        _subscriptions.Add(bus.Subscribe<RobotHealthUpdatedEvent>(OnRobotHealthUpdated));
        _subscriptions.Add(bus.Subscribe<RobotBuffUpdatedEvent>(OnRobotBuffUpdated));
        _subscriptions.Add(bus.Subscribe<RuneStatusUpdatedEvent>(OnRuneStatusUpdated));
        _subscriptions.Add(bus.Subscribe<MatchClockUpdatedEvent>(OnMatchClockUpdated));
        _subscriptions.Add(bus.Subscribe<CommandFeedbackEvent>(OnCommandFeedback));
        _subscriptions.Add(bus.Subscribe<DemoStateResetEvent>(_ => ResetTrackingState()));
    }

    public void Unbind()
    {
        foreach (var sub in _subscriptions)
        {
            sub.Dispose();
        }
        _subscriptions.Clear();
        _lastRobotHealth.Clear();
        _store = null;
        _settings = null;
    }

    public void Play(EventSoundKind kind)
    {
        if (_isHeadless || _player is null || !IsInstanceValid(_player))
        {
            return;
        }

        var gain = ComputeSampleGain();
        if (gain <= 0f)
        {
            return;
        }

        var now = Time.GetTicksMsec();
        var cooldownMs = kind is EventSoundKind.CommandClick or EventSoundKind.CountdownTick ? 120UL : 500UL;
        if (_lastPlayedMsec.TryGetValue(kind, out var prev) && now - prev < cooldownMs)
        {
            return;
        }
        _lastPlayedMsec[kind] = now;

        if (!_player.Playing)
        {
            _player.Play();
        }

        if (_player.GetStreamPlayback() is not AudioStreamGeneratorPlayback playback)
        {
            return;
        }

        var available = playback.GetFramesAvailable();
        if (available <= 0)
        {
            return;
        }

        var frames = SynthesizeCue(kind, gain, available);
        if (frames.Length > 0)
        {
            playback.PushBuffer(frames);
        }
    }

    private void ResetTrackingState()
    {
        _wasOverheating = false;
        _lastCountdownSecond = -1;
        _lastRuneStatus = _store?.State.Rune.RuneStatus ?? 0;
        _lastRobotHealth.Clear();
    }

    private void OnHeatPowerUpdated(RobotHeatPowerUpdatedEvent e)
    {
        if (_store is null)
        {
            return;
        }
        var state = _store.State;
        if (e.Team != state.ActiveTeam || e.RobotId != state.ActiveRobotId || e.HeatLimit <= 0f)
        {
            return;
        }
        var ratio = e.Heat / e.HeatLimit;
        if (ratio >= 0.90f && !_wasOverheating)
        {
            _wasOverheating = true;
            Play(EventSoundKind.WarningAlert);
        }
        else if (ratio < 0.80f)
        {
            _wasOverheating = false;
        }
    }

    private void OnConnectionChanged(ConnectionStatusChangedEvent e)
    {
        if (_wasConnected && !e.Connected)
        {
            Play(EventSoundKind.WarningAlert);
        }
        _wasConnected = e.Connected;
    }

    private void OnRobotHealthUpdated(RobotHealthUpdatedEvent e)
    {
        if (_store is null)
        {
            return;
        }
        var key = (e.Team, e.RobotId);
        var hadPrev = _lastRobotHealth.TryGetValue(key, out var prevHealth);
        _lastRobotHealth[key] = e.Health;

        if (hadPrev && prevHealth > 0 && e.Health == 0 && e.Team != _store.State.ActiveTeam)
        {
            Play(EventSoundKind.PositiveChime);
        }
    }

    private void OnRobotBuffUpdated(RobotBuffUpdatedEvent e)
    {
        if (_store is null)
        {
            return;
        }
        var state = _store.State;
        if (e.Team == state.ActiveTeam && e.RobotId == state.ActiveRobotId && e.BuffLevel > 0)
        {
            Play(EventSoundKind.PositiveChime);
        }
    }

    private void OnRuneStatusUpdated(RuneStatusUpdatedEvent e)
    {
        if (_lastRuneStatus != 3 && e.RuneStatus == 3)
        {
            Play(EventSoundKind.PositiveChime);
        }
        _lastRuneStatus = e.RuneStatus;
    }

    private void OnMatchClockUpdated(MatchClockUpdatedEvent e)
    {
        if (_store is null)
        {
            return;
        }
        var stage = _store.State.CurrentStage;
        if ((stage == 3 || stage == 4) && e.RemainingSeconds is >= 1 and <= 5)
        {
            if (e.RemainingSeconds != _lastCountdownSecond)
            {
                _lastCountdownSecond = e.RemainingSeconds;
                Play(EventSoundKind.CountdownTick);
            }
        }
        else
        {
            _lastCountdownSecond = -1;
        }
    }

    private void OnCommandFeedback(CommandFeedbackEvent e)
    {
        Play(e.Accepted ? EventSoundKind.CommandClick : EventSoundKind.WarningAlert);
    }

    private float ComputeSampleGain()
    {
        if (_settings is null || !_settings.Current.VoiceHintsEnabled)
        {
            return 0f;
        }
        var master = Math.Clamp(_settings.Current.Volume / 100f, 0f, 1f);
        var effect = Math.Clamp(_settings.Current.EffectVolume / 100f, 0f, 1f);
        if (master <= 0.001f || effect <= 0.001f)
        {
            return 0f;
        }
        if (_usesSfxBus)
        {
            return BasePeakAmplitude;
        }
        return AudioServer.BusCount > 0 ? BasePeakAmplitude * effect : BasePeakAmplitude * master * effect;
    }

    private static Vector2[] SynthesizeCue(EventSoundKind kind, float gain, int maxFrames)
    {
        return kind switch
        {
            EventSoundKind.PositiveChime => RenderSegments(
                new[] { (880f, 0.045f, 0.85f), (1320f, 0.065f, 1.0f) },
                gain,
                maxFrames),
            EventSoundKind.WarningAlert => RenderSegments(
                new[] { (260f, 0.060f, 1.0f), (0f, 0.020f, 0f), (210f, 0.075f, 0.95f) },
                gain,
                maxFrames),
            EventSoundKind.CountdownTick => RenderSegments(
                new[] { (1046f, 0.026f, 0.80f) },
                gain,
                maxFrames),
            EventSoundKind.CommandClick => RenderSegments(
                new[] { (660f, 0.020f, 0.65f) },
                gain,
                maxFrames),
            _ => Array.Empty<Vector2>(),
        };
    }

    private static Vector2[] RenderSegments((float FreqHz, float DurationSec, float Weight)[] segments, float gain, int maxFrames)
    {
        var totalFrames = 0;
        foreach (var (_, dur, _) in segments)
        {
            totalFrames += Math.Max(1, (int)(dur * SampleRate));
        }
        totalFrames = Math.Min(totalFrames, maxFrames);
        if (totalFrames <= 0)
        {
            return Array.Empty<Vector2>();
        }

        var buffer = new Vector2[totalFrames];
        var offset = 0;
        foreach (var (freq, dur, weight) in segments)
        {
            var segFrames = Math.Min(Math.Max(1, (int)(dur * SampleRate)), totalFrames - offset);
            if (segFrames <= 0)
            {
                break;
            }
            if (freq <= 0f || weight <= 0f)
            {
                offset += segFrames;
                continue;
            }

            var fadeIn = Math.Min(segFrames / 4, (int)(0.004f * SampleRate));
            var fadeOut = Math.Min(segFrames / 2, (int)(0.008f * SampleRate));
            var phaseStep = 2f * MathF.PI * freq / SampleRate;
            var phase = 0f;
            var amp = gain * weight;

            for (var i = 0; i < segFrames; i++)
            {
                var env = 1f;
                if (fadeIn > 0 && i < fadeIn)
                {
                    env = (float)i / fadeIn;
                }
                else if (fadeOut > 0 && i >= segFrames - fadeOut)
                {
                    env = (float)(segFrames - i) / fadeOut;
                }
                var sample = MathF.Sin(phase) * amp * env;
                buffer[offset + i] = new Vector2(sample, sample);
                phase += phaseStep;
            }
            offset += segFrames;
        }
        return buffer;
    }
}
