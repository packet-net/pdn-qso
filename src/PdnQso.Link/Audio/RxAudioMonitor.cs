using M0LTE.Radio.Audio;

namespace PdnQso.Link.Audio;

/// <summary>
/// Plays received audio to a local playback output without blocking the station's receive thread:
/// incoming blocks are copied into a short ring buffer and a writer thread feeds the output in
/// device-sized chunks. The ring drops its oldest audio if the output falls behind, and a mute
/// flushes it while the station is transmitting.
/// </summary>
public sealed class RxAudioMonitor : IDisposable
{
    private readonly IAudioOutput _output;
    private readonly Action<Exception>? _faulted;
    private readonly object _gate = new();
    private readonly float[] _ring;
    private readonly int _chunk;
    private readonly Thread _thread;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _head;
    private int _count;
    private float _gain = 1f;
    private bool _muted;
    private volatile bool _stopping;
    private bool _disposed;

    /// <param name="output">The local playback output, owned from here and disposed with this monitor.</param>
    /// <param name="sampleRate">The receiver audio's sample rate.</param>
    /// <param name="faulted">Called once, off the UI thread, if the playback output fails.</param>
    public RxAudioMonitor(IAudioOutput output, int sampleRate, Action<Exception>? faulted = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 8000);
        _output = output;
        _faulted = faulted;
        _ring = new float[Math.Max(1, sampleRate / 5)];
        _chunk = Math.Max(1, sampleRate / 50);
        _thread = new Thread(Run) { IsBackground = true, Name = "rx-monitor" };
        _thread.Start();
    }

    /// <summary>Completes once the writer thread has exited and the output has been closed.</summary>
    public Task Closed => _closed.Task;

    /// <summary>The software gain in dB, never above 0.</summary>
    public double VolumeDb
    {
        set => Volatile.Write(ref _gain, (float)Math.Pow(10, Math.Clamp(value, -60, 0) / 20.0));
    }

    /// <summary>Drops what is queued and ignores writes while muted, as during a transmission.</summary>
    public void SetMuted(bool muted)
    {
        lock (_gate)
        {
            if (_muted == muted)
            {
                return;
            }

            _muted = muted;
            if (muted)
            {
                _head = 0;
                _count = 0;
            }

            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>Copies a block of received audio into the queue. Never blocks on the output.</summary>
    public void Write(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return;
        }

        lock (_gate)
        {
            if (_stopping || _muted)
            {
                return;
            }

            if (samples.Length >= _ring.Length)
            {
                samples = samples[^_ring.Length..];
                _head = 0;
                _count = 0;
            }
            else
            {
                int overflow = _count + samples.Length - _ring.Length;
                if (overflow > 0)
                {
                    _head = (_head + overflow) % _ring.Length;
                    _count -= overflow;
                }
            }

            int tail = (_head + _count) % _ring.Length;
            int first = Math.Min(samples.Length, _ring.Length - tail);
            samples[..first].CopyTo(_ring.AsSpan(tail));
            if (first < samples.Length)
            {
                samples[first..].CopyTo(_ring.AsSpan(0, samples.Length - first));
            }

            _count += samples.Length;
            Monitor.PulseAll(_gate);
        }
    }

    /// <inheritdoc />
    /// <remarks>Signals the writer thread and waits briefly for it to leave any write and close
    /// the output itself; closing an ALSA PCM concurrently with a write is undefined. A write
    /// that is still blocked after the bound keeps ownership of the output, which is closed when
    /// it returns (see <see cref="Closed"/>).</remarks>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stopping = true;
            Monitor.PulseAll(_gate);
        }

        _thread.Join(TimeSpan.FromMilliseconds(200));
    }

    private void DisposeOutput()
    {
        try
        {
            (_output as IDisposable)?.Dispose();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
        }
    }

    private void Run()
    {
        try
        {
            var chunk = new float[_chunk];
            while (true)
            {
                lock (_gate)
                {
                    while (!_stopping && (_muted || _count < _chunk))
                    {
                        Monitor.Wait(_gate, 100);
                    }

                    if (_stopping)
                    {
                        return;
                    }

                    if (_muted)
                    {
                        continue;
                    }

                    int first = Math.Min(_chunk, Math.Min(_count, _ring.Length - _head));
                    Array.Copy(_ring, _head, chunk, 0, first);
                    if (first < _chunk)
                    {
                        Array.Copy(_ring, 0, chunk, first, _chunk - first);
                    }

                    _head = (_head + _chunk) % _ring.Length;
                    _count -= _chunk;
                }

                float gain = Volatile.Read(ref _gain);
                if (gain != 1f)
                {
                    for (int i = 0; i < chunk.Length; i++)
                    {
                        chunk[i] *= gain;
                    }
                }

                _output.Write(chunk);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            bool report;
            lock (_gate)
            {
                report = !_stopping && !_disposed;
                if (report)
                {
                    _stopping = true;
                }
            }

            if (report)
            {
                try
                {
                    _faulted?.Invoke(ex);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    // A fault reporter's own failure must not kill the process from this thread.
                }
            }
        }
        finally
        {
            try
            {
                DisposeOutput();
            }
            finally
            {
                _closed.TrySetResult();
            }
        }
    }
}