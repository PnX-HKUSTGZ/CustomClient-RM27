using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;

namespace RmClient.Transport.MultiClient;

/// <summary>
/// Per-connection outbox. Control frames have reserved capacity and priority over replaceable traffic.
/// </summary>
internal sealed class RelayOutboundQueue
{
    private readonly object _gate = new();
    private readonly Queue<(byte[] Frame, Func<bool>? TryBeginSend)> _control = new();
    private readonly Queue<byte[]> _stream = new();
    private readonly Channel<bool> _ready = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropWrite,
    });
    private readonly int _controlCapacity;
    private readonly int _streamCapacity;
    private bool _completed;

    public RelayOutboundQueue(int controlCapacity, int streamCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(controlCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(streamCapacity);
        _controlCapacity = controlCapacity;
        _streamCapacity = streamCapacity;
    }

    public bool IsCompleted
    {
        get
        {
            lock (_gate)
            {
                return _completed;
            }
        }
    }

    public bool TryWriteControl(byte[] frame, Func<bool>? tryBeginSend = null)
    {
        lock (_gate)
        {
            if (_completed || _control.Count == _controlCapacity)
            {
                return false;
            }

            _control.Enqueue((frame, tryBeginSend));
            _ready.Writer.TryWrite(true);
            return true;
        }
    }

    public bool TryWriteStream(byte[] frame)
    {
        lock (_gate)
        {
            if (_completed)
            {
                return false;
            }

            if (_stream.Count == _streamCapacity)
            {
                _stream.Dequeue();
            }
            _stream.Enqueue(frame);
            _ready.Writer.TryWrite(true);
            return true;
        }
    }

    public bool TryWriteBestEffort(byte[] frame)
    {
        lock (_gate)
        {
            if (_completed || _stream.Count >= _streamCapacity)
            {
                return false;
            }

            _stream.Enqueue(frame);
            _ready.Writer.TryWrite(true);
            return true;
        }
    }

    public async IAsyncEnumerable<byte[]> ReadAllAsync([EnumeratorCancellation] CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            byte[]? frame;
            Func<bool>? tryBeginSend = null;
            lock (_gate)
            {
                if (_control.TryDequeue(out var control))
                {
                    (frame, tryBeginSend) = control;
                }
                else
                {
                    _stream.TryDequeue(out frame);
                }
            }

            if (frame is not null)
            {
                if (tryBeginSend?.Invoke() != false)
                {
                    yield return frame;
                }
            }
            else if (await _ready.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                _ready.Reader.TryRead(out _);
            }
            else
            {
                yield break;
            }
        }
    }

    public void Complete()
    {
        lock (_gate)
        {
            _completed = true;
            _ready.Writer.TryComplete();
        }
    }
}
