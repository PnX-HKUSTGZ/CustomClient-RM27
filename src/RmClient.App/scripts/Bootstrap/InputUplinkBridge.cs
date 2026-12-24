using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Godot;
using RmClient.Core.Commands;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Settings;
using RmClient.Core.State;
using RmClient.Transport.Protocol.Custom;

namespace RmClient.App.Bootstrap;

/// <summary>
/// Fixed-rate uplink bridge for combat keyboard/mouse input and normalized peripheral streams.
/// Suppresses combat inputs automatically while editing HUD layout, viewing modal panels,
/// unfocused, or running in non-live demo mode.
/// </summary>
public sealed class InputUplinkBridge : IDisposable
{
    private const int MaxPendingPeripheralFrames = 8;
    private const int ReleaseBurstFrames = 3;

    private readonly TerminalCommands _commands;
    private readonly UserSettingsService _settings;
    private readonly Queue<(byte SchemaId, byte[] Payload)> _peripheralQueue = new();

    private double _accumulatedSeconds;
    private float _pendingMouseDx;
    private float _pendingMouseDy;
    private int _pendingWheelZ;
    private bool _leftDown;
    private bool _rightDown;
    private bool _midDown;
    private bool _heldInputSent;
    private int _releaseFramesRemaining;
    private byte _uplinkSeq;
    private bool _disposed;
    private bool _lastSummaryLeft;
    private bool _lastSummaryRight;
    private bool _lastSummaryMid;
    private uint _lastSummaryKeys;
    private bool _hasLastSummary;
    private readonly Func<uint> _sampleKeyboard;

    public InputUplinkBridge(TerminalCommands commands, UserSettingsService settings)
        : this(commands, settings, SampleKeyboardBitmask)
    {
    }

    internal InputUplinkBridge(TerminalCommands commands, UserSettingsService settings, Func<uint> sampleKeyboard)
    {
        _commands = commands ?? throw new ArgumentNullException(nameof(commands));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _sampleKeyboard = sampleKeyboard ?? throw new ArgumentNullException(nameof(sampleKeyboard));
    }

    public bool IsSuppressed { get; private set; }
    public long KeyboardFramesSent { get; private set; }
    public long PeripheralFramesSent { get; private set; }
    public float ActiveTriggerRatio { get; private set; }
    public float ActiveControlRatio { get; private set; }
    public string ActiveKeySummary { get; private set; } = "—";

    public static float ComputeSensitivityScale(float sensitivity) =>
        float.IsFinite(sensitivity)
            ? Math.Clamp(sensitivity, UserSettingsData.MinSensitivity, UserSettingsData.MaxSensitivity) / 50f
            : 36f / 50f;

    private bool AllowKeyboardMouseUplink =>
        !string.Equals(_settings.Current.ControlSource, UserSettingsData.ControlSourcePeripheralOnly, StringComparison.Ordinal);

    private bool AllowPeripheralUplink =>
        !string.Equals(_settings.Current.ControlSource, UserSettingsData.ControlSourceKeyboardMouseOnly, StringComparison.Ordinal);

    public void OnInputEvent(InputEvent @event, bool combatInputAllowed)
    {
        if (_disposed || !combatInputAllowed || !_commands.IsLiveTransport || !AllowKeyboardMouseUplink)
        {
            return;
        }

        switch (@event)
        {
            case InputEventMouseMotion motion:
                var scale = ComputeSensitivityScale(_settings.Current.Sensitivity);
                if (float.IsFinite(motion.Relative.X))
                {
                    _pendingMouseDx += motion.Relative.X * scale;
                }
                if (float.IsFinite(motion.Relative.Y))
                {
                    _pendingMouseDy += motion.Relative.Y * scale;
                }
                break;

            case InputEventMouseButton button:
                if (button.ButtonIndex == MouseButton.Left)
                {
                    _leftDown = button.Pressed;
                }
                else if (button.ButtonIndex == MouseButton.Right)
                {
                    _rightDown = button.Pressed;
                }
                else if (button.ButtonIndex == MouseButton.Middle)
                {
                    _midDown = button.Pressed;
                }
                else if (button.Pressed && button.ButtonIndex == MouseButton.WheelUp)
                {
                    _pendingWheelZ += 1;
                }
                else if (button.Pressed && button.ButtonIndex == MouseButton.WheelDown)
                {
                    _pendingWheelZ -= 1;
                }
                break;
        }
    }

    public void EnqueuePeripheralInput(PeripheralInputReceivedEvent e)
    {
        if (_disposed || IsSuppressed || !_commands.IsLiveTransport || !AllowPeripheralUplink || string.IsNullOrWhiteSpace(e.Channel))
        {
            return;
        }

        if (e.Value is byte[] rawBytes)
        {
            if (rawBytes.Length <= PnxBinCodec.UplinkMaxPayloadBytes)
            {
                if (_peripheralQueue.Count >= MaxPendingPeripheralFrames)
                {
                    _peripheralQueue.Dequeue();
                }
                _peripheralQueue.Enqueue((PnxBinCodec.SchemaCommon, rawBytes));
            }
            return;
        }

        if (_peripheralQueue.Count >= MaxPendingPeripheralFrames)
        {
            _peripheralQueue.Dequeue();
        }

        // Pack standardized numeric / boolean peripheral channel values into compact little-endian payload.
        var payload = new byte[12];
        var hash = ComputeStableChannelHash16(e.Channel);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(0, 2), hash);
        var numeric = e.Value switch
        {
            bool b => b ? 1f : 0f,
            int i => i,
            long l => l,
            float f => f,
            double d => (float)d,
            _ => 0f,
        };
        BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(2, 4), float.IsFinite(numeric) ? numeric : 0f);
        _peripheralQueue.Enqueue((PnxBinCodec.SchemaCommon, payload));
    }

    public void Tick(double deltaSeconds, bool combatInputAllowed)
    {
        if (_disposed || !double.IsFinite(deltaSeconds) || deltaSeconds <= 0.0)
        {
            return;
        }

        var isLive = _commands.IsLiveTransport;
        IsSuppressed = !combatInputAllowed || !isLive;
        if (IsSuppressed)
        {
            ClearPendingMouseAndButtons();
            _peripheralQueue.Clear();
            if (_heldInputSent && _releaseFramesRemaining == 0)
            {
                _releaseFramesRemaining = ReleaseBurstFrames;
            }
        }
        if (!isLive)
        {
            _heldInputSent = false;
            _releaseFramesRemaining = 0;
        }

        var hz = Math.Clamp(_settings.Current.InputUplinkHz, UserSettingsData.MinInputUplinkHz, UserSettingsData.MaxInputUplinkHz);
        var interval = 1.0 / hz;
        _accumulatedSeconds += deltaSeconds;
        if (_accumulatedSeconds < interval)
        {
            return;
        }

        // Cap catch-up to one frame per tick to avoid burst storms after focus recovery.
        _accumulatedSeconds %= interval;

        if (IsSuppressed)
        {
            if (_releaseFramesRemaining > 0)
            {
                SendReleaseFrame();
            }
        }
        else
        {
            if (AllowKeyboardMouseUplink)
            {
                FlushKeyboardMouse();
            }
            else
            {
                ClearPendingMouseAndButtons();
                if (_heldInputSent && _releaseFramesRemaining == 0)
                {
                    _releaseFramesRemaining = ReleaseBurstFrames;
                }
                if (_releaseFramesRemaining > 0)
                {
                    SendReleaseFrame();
                }
            }

            if (AllowPeripheralUplink)
            {
                FlushPeripheralQueue();
            }
            else
            {
                _peripheralQueue.Clear();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ClearPendingMouseAndButtons();
        _peripheralQueue.Clear();
    }

    private void FlushKeyboardMouse()
    {
        var mouseX = (int)MathF.Truncate(_pendingMouseDx);
        var mouseY = (int)MathF.Truncate(_pendingMouseDy);
        var mouseZ = _pendingWheelZ;
        _pendingMouseDx -= mouseX;
        _pendingMouseDy -= mouseY;
        _pendingWheelZ = 0;

        var keyMask = _sampleKeyboard();
        UpdateInputSnapshot(_leftDown, _rightDown, _midDown, keyMask, mouseX, mouseY);
        if (!_heldInputSent && mouseX == 0 && mouseY == 0 && mouseZ == 0
            && !_leftDown && !_rightDown && !_midDown && keyMask == 0)
        {
            return;
        }

        SendKeyboardMouse(mouseX, mouseY, mouseZ, _leftDown, _rightDown, keyMask, _midDown);
    }

    private static readonly (uint Mask, string Name)[] KeyLabelEntries =
    {
        (1u << 0, "W"),
        (1u << 1, "S"),
        (1u << 2, "A"),
        (1u << 3, "D"),
        (1u << 4, "Shift"),
        (1u << 5, "Ctrl"),
        (1u << 6, "Q"),
        (1u << 7, "E"),
        (1u << 8, "R"),
        (1u << 9, "F"),
        (1u << 10, "G"),
        (1u << 11, "Z"),
        (1u << 12, "X"),
        (1u << 13, "C"),
        (1u << 14, "V"),
        (1u << 15, "B"),
    };

    private static ushort ComputeStableChannelHash16(string channel)
    {
        uint hash = 2166136261u;
        foreach (var ch in channel)
        {
            hash ^= ch;
            hash *= 16777619u;
        }
        return (ushort)((hash ^ (hash >> 16)) & 0xFFFFu);
    }

    private void UpdateInputSnapshot(bool left, bool right, bool middle, uint keyMask, int dx, int dy)
    {
        var triggerCount = (left ? 1f : 0f) + (right ? 1f : 0f) + (middle ? 0.5f : 0f);
        ActiveTriggerRatio = Math.Clamp(triggerCount / 2f, 0f, 1f);
        var keyActivity = keyMask != 0 ? 0.7f : 0f;
        var mouseActivity = (dx != 0 || dy != 0) ? 0.3f : 0f;
        ActiveControlRatio = Math.Clamp(keyActivity + mouseActivity, 0f, 1f);

        if (_hasLastSummary
            && _lastSummaryLeft == left
            && _lastSummaryRight == right
            && _lastSummaryMid == middle
            && _lastSummaryKeys == keyMask)
        {
            return;
        }

        _hasLastSummary = true;
        _lastSummaryLeft = left;
        _lastSummaryRight = right;
        _lastSummaryMid = middle;
        _lastSummaryKeys = keyMask;

        var parts = new List<string>(4);
        if (left) parts.Add("LMB");
        if (right) parts.Add("RMB");
        if (middle) parts.Add("MMB");
        foreach (var (mask, name) in KeyLabelEntries)
        {
            if ((keyMask & mask) != 0)
            {
                parts.Add(name);
                if (parts.Count >= 4)
                {
                    break;
                }
            }
        }
        ActiveKeySummary = parts.Count > 0 ? string.Join("+", parts) : "—";
    }

    private void SendReleaseFrame()
    {
        if (_commands.SendKeyboardMouse(0, 0, 0, false, false, 0, false, reportFeedback: false))
        {
            _releaseFramesRemaining = Math.Max(0, _releaseFramesRemaining - 1);
            if (_releaseFramesRemaining == 0)
            {
                _heldInputSent = false;
            }
            KeyboardFramesSent++;
        }
    }

    private void SendKeyboardMouse(int x, int y, int z, bool left, bool right, uint keys, bool middle)
    {
        if (_commands.SendKeyboardMouse(x, y, z, left, right, keys, middle, reportFeedback: false))
        {
            var hasActiveInput = x != 0 || y != 0 || z != 0 || left || right || middle || keys != 0;
            _heldInputSent = hasActiveInput;
            if (!hasActiveInput)
            {
                _pendingMouseDx = 0f;
                _pendingMouseDy = 0f;
            }
            _releaseFramesRemaining = 0;
            KeyboardFramesSent++;
        }
    }

    private void FlushPeripheralQueue()
    {
        if (!_commands.IsLiveTransport)
        {
            _peripheralQueue.Clear();
            return;
        }

        if (_peripheralQueue.Count > 0)
        {
            var (schemaId, payload) = _peripheralQueue.Dequeue();
            if (PnxBinCodec.TryEncodeUplink(schemaId, _uplinkSeq, payload, out var frame, out _)
                && _commands.SendCustomControl(frame, reportFeedback: false))
            {
                _uplinkSeq = unchecked((byte)(_uplinkSeq + 1));
                PeripheralFramesSent++;
            }
        }
    }

    private void ClearPendingMouseAndButtons()
    {
        _pendingMouseDx = 0f;
        _pendingMouseDy = 0f;
        _pendingWheelZ = 0;
        _leftDown = false;
        _rightDown = false;
        _midDown = false;
        ActiveTriggerRatio = 0f;
        ActiveControlRatio = 0f;
        ActiveKeySummary = "—";
        _hasLastSummary = false;
    }

    private static uint SampleKeyboardBitmask()
    {
        if (DisplayServer.GetName() == "headless")
        {
            return 0u;
        }

        uint mask = 0;
        if (Input.IsPhysicalKeyPressed(Key.W)) mask |= 1u << 0;
        if (Input.IsPhysicalKeyPressed(Key.S)) mask |= 1u << 1;
        if (Input.IsPhysicalKeyPressed(Key.A)) mask |= 1u << 2;
        if (Input.IsPhysicalKeyPressed(Key.D)) mask |= 1u << 3;
        if (Input.IsPhysicalKeyPressed(Key.Shift)) mask |= 1u << 4;
        if (Input.IsPhysicalKeyPressed(Key.Ctrl)) mask |= 1u << 5;
        if (Input.IsPhysicalKeyPressed(Key.Q)) mask |= 1u << 6;
        if (Input.IsPhysicalKeyPressed(Key.E)) mask |= 1u << 7;
        if (Input.IsPhysicalKeyPressed(Key.R)) mask |= 1u << 8;
        if (Input.IsPhysicalKeyPressed(Key.F)) mask |= 1u << 9;
        if (Input.IsPhysicalKeyPressed(Key.G)) mask |= 1u << 10;
        if (Input.IsPhysicalKeyPressed(Key.Z)) mask |= 1u << 11;
        if (Input.IsPhysicalKeyPressed(Key.X)) mask |= 1u << 12;
        if (Input.IsPhysicalKeyPressed(Key.C)) mask |= 1u << 13;
        if (Input.IsPhysicalKeyPressed(Key.V)) mask |= 1u << 14;
        if (Input.IsPhysicalKeyPressed(Key.B)) mask |= 1u << 15;
        return mask;
    }
}
