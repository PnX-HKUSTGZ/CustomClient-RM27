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
    private bool _releasePending;
    private byte _uplinkSeq;
    private bool _disposed;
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

    public void OnInputEvent(InputEvent @event, bool combatInputAllowed)
    {
        if (_disposed || !combatInputAllowed || !_commands.IsLiveTransport)
        {
            return;
        }

        switch (@event)
        {
            case InputEventMouseMotion motion:
                _pendingMouseDx += motion.Relative.X;
                _pendingMouseDy += motion.Relative.Y;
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
        if (_disposed || string.IsNullOrWhiteSpace(e.Channel))
        {
            return;
        }

        if (_peripheralQueue.Count >= MaxPendingPeripheralFrames)
        {
            _peripheralQueue.Dequeue();
        }

        if (e.Value is byte[] rawBytes)
        {
            if (rawBytes.Length <= PnxBinCodec.UplinkMaxPayloadBytes)
            {
                _peripheralQueue.Enqueue((PnxBinCodec.SchemaCommon, rawBytes));
            }
            return;
        }

        // Pack standardized numeric / boolean peripheral channel values into compact little-endian payload.
        var payload = new byte[12];
        var hash = (ushort)(StringComparer.Ordinal.GetHashCode(e.Channel) & 0xFFFF);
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
            _releasePending |= _heldInputSent;
        }
        if (!isLive)
        {
            _heldInputSent = false;
            _releasePending = false;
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

        if (_releasePending)
        {
            SendKeyboardMouse(0, 0, 0, false, false, 0, false);
        }
        else if (!IsSuppressed)
        {
            FlushKeyboardMouse();
        }
        FlushPeripheralQueue();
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
        var mouseX = (int)MathF.Round(_pendingMouseDx);
        var mouseY = (int)MathF.Round(_pendingMouseDy);
        var mouseZ = _pendingWheelZ;
        _pendingMouseDx = 0f;
        _pendingMouseDy = 0f;
        _pendingWheelZ = 0;

        var keyMask = _sampleKeyboard();
        if (!_heldInputSent && mouseX == 0 && mouseY == 0 && mouseZ == 0
            && !_leftDown && !_rightDown && !_midDown && keyMask == 0)
        {
            return;
        }

        SendKeyboardMouse(mouseX, mouseY, mouseZ, _leftDown, _rightDown, keyMask, _midDown);
    }

    private void SendKeyboardMouse(int x, int y, int z, bool left, bool right, uint keys, bool middle)
    {
        if (_commands.SendKeyboardMouse(x, y, z, left, right, keys, middle, reportFeedback: false))
        {
            _heldInputSent = left || right || middle || keys != 0;
            _releasePending = false;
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

        while (_peripheralQueue.Count > 0)
        {
            var (schemaId, payload) = _peripheralQueue.Dequeue();
            if (PnxBinCodec.TryEncodeUplink(schemaId, _uplinkSeq, payload, out var frame, out _))
            {
                _uplinkSeq = unchecked((byte)(_uplinkSeq + 1));
                if (_commands.SendCustomControl(frame, reportFeedback: false))
                {
                    PeripheralFramesSent++;
                }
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
