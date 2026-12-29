using M0LTE.Radio.Audio;
using Packet.SoundModem.Channel;
using PdnQso.Link.Devices;

namespace PdnQso.Link.Audio;

/// <summary>
/// The one <see cref="IAudioDevice"/> every real radio is built from: a capture thread pulling
/// blocks off an <see cref="IAudioInput"/>, a transmit path that keys an
/// <see cref="IPttControl"/> around an <see cref="IAudioOutput"/>, and whatever power control
/// the device came with.
/// </summary>
/// <remarks>
/// <para>
/// ALSA, Flex, UberSDR and the pipe pair differ only in which three of those they hand over,
/// so they share this rather than each growing their own thread and their own PTT bug. The
/// factory (<see cref="DeviceFactory"/>) is what knows how to open each one.
/// </para>
/// <para>
/// <b>The received block is reused.</b> <see cref="SamplesReceived"/> is raised with the same
/// array every time, on the capture thread, and the handler must have finished with it before
/// it returns - which is exactly what <see cref="Station"/> does, since it hands the samples
/// straight to the modem. A handler that wants to keep the samples has to copy them. This is
/// the per-sample path, and the house rule for those is no steady-state allocation.
/// </para>
/// <para>
/// <b>Transmit runs off the caller's thread.</b> Writing a burst to a sound card takes as long
/// as the burst lasts, so the write, the drain and the two PTT edges happen on the thread pool
/// and the returned task completes when the audio has actually left. The PTT is dropped in a
/// <c>finally</c>: an exception on the way out must never leave a transmitter keyed.
/// </para>
/// </remarks>
public sealed class PumpedAudioDevice : IChannelAudioDevice
{
    private readonly IAudioInput _input;
    private readonly IAudioOutput? _output;
    private readonly IPttControl? _ptt;
    private readonly IAsyncDisposable? _owned;
    private readonly float[] _block;
    private readonly float _inputGain;
    private readonly float _outputGain;
    private readonly Action<Exception>? _faulted;
    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _keyed = new(1, 1);
    private readonly object _modeGate = new();
    private readonly object _pttGate = new();
    private readonly object _pttEventGate = new();
    private readonly Queue<bool> _pttEvents = new();
    private readonly TimeSpan _stopTimeout;
    private float[] _transmitScratch = [];
    private Thread? _pttPublisher;
    private bool _pttPublishStop;
    private bool _resourcesReleased;
    private bool _disposePending;
    private Thread? _pump;
    private CancellationTokenSource? _channelStop;
    private Task? _channelLoop;
    private TaskCompletionSource? _channelFinished;
    private TaskCompletionSource? _singleDrained;
    private int _singleInFlight;
    private bool _singleTransmitting;
    private bool _channelHosted;
    private volatile bool _ptton;
    private bool _disposed;

    /// <summary>Builds a device over the three seams pdn-soundmodem's own devices expose.</summary>
    /// <param name="name">What to call it in the UI - the device string it came from.</param>
    /// <param name="input">Capture, already at the modem's rate (wrap it in a
    /// <see cref="DecimatingAudioInput"/> if the hardware is faster).</param>
    /// <param name="output">Playback at the same rate, or null for a receive-only device.</param>
    /// <param name="ptt">The PTT line; null where the transport keys itself or has no PTT.</param>
    /// <param name="power">The transmit power control, or <see cref="NoPowerControl.Instance"/>.</param>
    /// <param name="blockSamples">Samples per <see cref="SamplesReceived"/> block.</param>
    /// <param name="inputGain">Linear gain applied to captured audio.</param>
    /// <param name="outputGain">Linear gain applied to transmitted audio.</param>
    /// <param name="faulted">Called when the capture thread dies, so the UI can say why the
    /// station has gone deaf instead of simply going quiet.</param>
    /// <param name="owned">Something else this device is responsible for closing - the Flex
    /// runtime, which owns a radio session and disposes asynchronously.</param>
    /// <param name="stopTimeout">How long disposal waits for an active transmitter loop or
    /// burst before leaving it to finish its cleanup; null uses two seconds.</param>
    /// <exception cref="ArgumentException">Capture and playback disagree about the rate.</exception>
    public PumpedAudioDevice(
        string name,
        IAudioInput input,
        IAudioOutput? output,
        IPttControl? ptt,
        IPowerControl power,
        int blockSamples = 1024,
        float inputGain = 1.0f,
        float outputGain = 1.0f,
        Action<Exception>? faulted = null,
        IAsyncDisposable? owned = null,
        TimeSpan? stopTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(power);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockSamples);

        if (output is not null && output.SampleRate != input.SampleRate)
        {
            throw new ArgumentException(
                $"'{name}' captures at {input.SampleRate} Hz and plays at {output.SampleRate} Hz "
                + "- one of the two would run at the wrong speed",
                nameof(output));
        }

        Name = name;
        _input = input;
        _output = output;
        _ptt = ptt;
        Power = power;
        _block = new float[blockSamples];
        _inputGain = inputGain;
        _outputGain = outputGain;
        _faulted = faulted;
        _owned = owned;
        _stopTimeout = stopTimeout ?? TimeSpan.FromSeconds(2);
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public int SampleRate => _input.SampleRate;

    /// <inheritdoc />
    public bool CanTransmit => _output is not null;

    /// <inheritdoc />
    public bool Ptt => _ptton;

    /// <inheritdoc />
    public IPowerControl Power { get; }

    /// <inheritdoc />
    public event Action<float[]>? SamplesReceived;

    /// <inheritdoc />
    public event Action<bool>? PttChanged;

    /// <summary>How many blocks have been delivered - a liveness counter for the UI.</summary>
    public long BlocksCaptured { get; private set; }

    /// <summary>
    /// How much air has been delivered, in samples at <see cref="SampleRate"/> - the device's
    /// own elapsed time. A real-time test bounds its waits with this, there being no other
    /// clock it is allowed to read: "the frame did not arrive within this much pumped air" is
    /// a statement about the link that stays true or false however busy the machine was.
    /// </summary>
    public long SamplesCaptured => BlocksCaptured * _block.Length;

    /// <summary>
    /// The capture seam this device pumps. Exposed so that a caller who built the device over
    /// a paced input - the pipe pair - can still read that input's own counters; the wrapper
    /// would otherwise be the only thing that could say how the audio got on.
    /// </summary>
    public IAudioInput Input => _input;

    /// <inheritdoc />
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_pump is not null)
        {
            return;
        }

        _pump = new Thread(Pump)
        {
            IsBackground = true,
            Name = $"pdn-qso capture {Name}",
        };
        _pump.Start();
    }

    /// <summary>
    /// Runs a <see cref="SoundModemChannel"/>'s transmit loop over this device's output and PTT,
    /// applying the configured output gain and driving the PTT lamp from the channel's key-ups.
    /// The loop is cancelled when this device is disposed, and disposal waits a bounded time for
    /// it before closing the output, so a stalled device cannot hold the transmitter forever.
    /// </summary>
    /// <param name="channel">The channel whose transmitter is being driven.</param>
    /// <param name="cancellationToken">Stops the loop; the channel unkeys as it ends.</param>
    /// <exception cref="InvalidOperationException">The device is receive only, already routing a
    /// single burst or a channel transmitter, or disposed.</exception>
    /// <exception cref="ArgumentException">The channel runs at a different rate from this device.</exception>
    public Task RunTransmitterAsync(
        SoundModemChannel channel, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (_output is not IAudioOutput output)
        {
            throw new InvalidOperationException(
                $"'{Name}' is a receive-only device - this station cannot transmit");
        }

        if (channel.SampleRate != SampleRate)
        {
            throw new ArgumentException(
                $"the channel runs at {channel.SampleRate} Hz and '{Name}' at {SampleRate} Hz",
                nameof(channel));
        }

        CancellationTokenSource linked;
        Task loop;
        TaskCompletionSource finished;
        lock (_modeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_channelHosted)
            {
                throw new InvalidOperationException($"'{Name}' is already running a channel transmitter");
            }

            if (_singleInFlight > 0)
            {
                throw new InvalidOperationException($"'{Name}' is already transmitting a burst");
            }

            _channelHosted = true;
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
            // Cancellation releases the PTT at once even if the loop is blocked in a device
            // write and cannot reach its own unkey; a later EndKeyup is a harmless no-op.
            CancellationTokenRegistration release = linked.Token.Register(ReleasePttQuietly);
            var gained = new GainedAudioOutput(output, _outputGain);
            try
            {
                loop = channel.RunTransmitterAsync(gained, new LampPtt(this), linked.Token);
            }
            catch
            {
                _channelHosted = false;
                release.Dispose();
                linked.Dispose();
                throw;
            }

            finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _channelStop = linked;
            _channelLoop = loop;
            _channelFinished = finished;
            return FinishChannelAsync(loop, linked, release, finished);
        }
    }

    private async Task FinishChannelAsync(
        Task loop, CancellationTokenSource linked, CancellationTokenRegistration release,
        TaskCompletionSource finished)
    {
        try
        {
            await loop.ConfigureAwait(false);
        }
        finally
        {
            try
            {
                release.Dispose();
                linked.Dispose();
            }
            finally
            {
                lock (_modeGate)
                {
                    if (ReferenceEquals(_channelLoop, loop))
                    {
                        _channelHosted = false;
                        _channelLoop = null;
                        _channelStop = null;
                    }

                    if (ReferenceEquals(_channelFinished, finished))
                    {
                        _channelFinished = null;
                    }
                }

                finished.TrySetResult();
                ReleaseResourcesIfReady();
            }
        }
    }

    private void ReleasePttQuietly()
    {
        try
        {
            if (_ptton)
            {
                SetPtt(false);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            ReportFault(e);
        }
    }

    /// <inheritdoc />
    public async Task TransmitAsync(
        ReadOnlyMemory<float> samples, CancellationToken cancellationToken = default)
    {
        if (_output is not IAudioOutput output)
        {
            throw new InvalidOperationException(
                $"'{Name}' is a receive-only device - this station cannot transmit");
        }

        lock (_modeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_channelHosted)
            {
                throw new InvalidOperationException(
                    $"'{Name}' is running a channel transmitter - it cannot also send a single burst");
            }

            _singleInFlight++;
        }

        try
        {
            // One keyup at a time even if two callers race here: two bursts interleaved into one
            // transmission is one unreadable frame instead of two readable ones.
            await _keyed.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                lock (_modeGate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (_channelHosted)
                    {
                        throw new InvalidOperationException(
                            $"'{Name}' is running a channel transmitter - it cannot also send a single burst");
                    }

                    if (_singleTransmitting)
                    {
                        throw new InvalidOperationException($"'{Name}' is already transmitting a burst");
                    }

                    _singleTransmitting = true;
                }

                try
                {
                    await Task.Run(
                        () =>
                        {
                            ReadOnlySpan<float> audio = ApplyTransmitGain(samples.Span);
                            SetPtt(true);
                            try
                            {
                                output.Write(audio);
                                output.Drain();
                            }
                            finally
                            {
                                SetPtt(false);
                            }
                        },
                        cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    lock (_modeGate)
                    {
                        _singleTransmitting = false;
                    }
                }
            }
            finally
            {
                _keyed.Release();
            }
        }
        finally
        {
            TaskCompletionSource? drained = null;
            lock (_modeGate)
            {
                --_singleInFlight;
                if (_singleInFlight == 0)
                {
                    drained = _singleDrained;
                    _singleDrained = null;
                }
            }

            drained?.TrySetResult();
            ReleaseResourcesIfReady();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Task? channelLoop;
        Task? singleDrained = null;
        bool singleQuiescent;
        lock (_modeGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            channelLoop = _channelFinished?.Task ?? _channelLoop;
            singleQuiescent = _singleInFlight == 0;
            if (!singleQuiescent)
            {
                _singleDrained ??= new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                singleDrained = _singleDrained.Task;
            }
        }

        _stopping.Cancel();

        // Release hardware PTT at once, before waiting for a stalled write; resource cleanup
        // still waits so an active output is never closed from underneath its writer.
        try
        {
            if (_ptton)
            {
                SetPtt(false);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            ReportFault(e);
        }

        if (channelLoop is not null)
        {
            try
            {
                if (!channelLoop.Wait(_stopTimeout))
                {
                    ReportFault(new TimeoutException(
                        $"'{Name}' channel transmitter did not stop within {_stopTimeout.TotalSeconds:0.#} s"));
                }
            }
            catch (AggregateException e)
            {
                ReportFault(e.GetBaseException());
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                ReportFault(e);
            }
        }

        if (singleDrained is not null)
        {
            try
            {
                if (!singleDrained.Wait(_stopTimeout))
                {
                    ReportFault(new TimeoutException(
                        $"'{Name}' single transmission did not stop within {_stopTimeout.TotalSeconds:0.#} s"));
                }
            }
            catch (AggregateException e)
            {
                ReportFault(e.GetBaseException());
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                ReportFault(e);
            }
        }

        _pump?.Join(_stopTimeout);

        bool releaseNow;
        lock (_modeGate)
        {
            singleQuiescent = _singleInFlight == 0;
            bool channelQuiescent = _channelLoop is null;
            _disposePending = !(singleQuiescent && channelQuiescent);
            releaseNow = !_disposePending && !_resourcesReleased;
            if (releaseNow)
            {
                _resourcesReleased = true;
            }
        }

        if (releaseNow)
        {
            DisposeResources();
        }
    }

    private void ReleaseResourcesIfReady()
    {
        bool release;
        lock (_modeGate)
        {
            if (!_disposed || _resourcesReleased || !_disposePending)
            {
                return;
            }

            if (_singleInFlight != 0 || _channelLoop is not null)
            {
                return;
            }

            _resourcesReleased = true;
            _disposePending = false;
            release = true;
        }

        if (release)
        {
            DisposeResources();
        }
    }

    private void DisposeResources()
    {
        try
        {
            (_input as IDisposable)?.Dispose();
        }
        finally
        {
            try
            {
                (_output as IDisposable)?.Dispose();
            }
            finally
            {
                try
                {
                    (_ptt as IDisposable)?.Dispose();
                }
                finally
                {
                    try
                    {
                        if (_owned is not null)
                        {
                            _owned.DisposeAsync().AsTask().GetAwaiter().GetResult();
                        }
                    }
                    finally
                    {
                        lock (_pttEventGate)
                        {
                            _pttPublishStop = true;
                            Monitor.PulseAll(_pttEventGate);
                        }

                        _stopping.Dispose();
                        _keyed.Dispose();
                    }
                }
            }
        }
    }

    private ReadOnlySpan<float> ApplyTransmitGain(ReadOnlySpan<float> samples)
    {
        if (_outputGain == 1.0f)
        {
            return samples;
        }

        if (_transmitScratch.Length < samples.Length)
        {
            _transmitScratch = new float[samples.Length];
        }

        Span<float> scaled = _transmitScratch.AsSpan(0, samples.Length);
        for (int i = 0; i < samples.Length; i++)
        {
            scaled[i] = samples[i] * _outputGain;
        }

        return scaled;
    }

    private void Pump()
    {
        int filled = 0;
        try
        {
            while (!_stopping.IsCancellationRequested)
            {
                int got = _input.Read(_block.AsSpan(filled));
                if (got <= 0)
                {
                    // Nothing to be had this instant. A short sleep rather than a spin: a
                    // capture device with nothing in it is normal on a FIFO between bursts.
                    Thread.Sleep(2);
                    continue;
                }

                filled += got;
                if (filled < _block.Length)
                {
                    continue;
                }

                filled = 0;
                if (_inputGain != 1.0f)
                {
                    for (int i = 0; i < _block.Length; i++)
                    {
                        _block[i] *= _inputGain;
                    }
                }

                BlocksCaptured++;
                SamplesReceived?.Invoke(_block);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (!_stopping.IsCancellationRequested)
            {
                // A station that has gone deaf and says nothing looks exactly like a quiet
                // band, which is the worst way for this to fail.
                ReportFault(e);
            }
        }
    }

    /// <summary>Applies the device's transmit gain to a channel's audio output.</summary>
    private sealed class GainedAudioOutput(IAudioOutput inner, float gain) : IAudioOutput
    {
        private float[] _scratch = [];

        public int SampleRate => inner.SampleRate;

        public void Write(ReadOnlySpan<float> samples)
        {
            if (gain == 1.0f)
            {
                inner.Write(samples);
                return;
            }

            if (_scratch.Length < samples.Length)
            {
                _scratch = new float[samples.Length];
            }

            Span<float> scaled = _scratch.AsSpan(0, samples.Length);
            for (int i = 0; i < samples.Length; i++)
            {
                scaled[i] = samples[i] * gain;
            }

            inner.Write(scaled);
        }

        public void Drain() => inner.Drain();
    }

    /// <summary>Drives the device's PTT line and lamp from the channel's key-ups.</summary>
    private sealed class LampPtt(PumpedAudioDevice device) : IPttControl
    {
        public void Key() => device.SetPtt(true);

        public void Unkey() => device.SetPtt(false);
    }

    private void SetPtt(bool value)
    {
        lock (_pttGate)
        {
            if (_ptton == value)
            {
                return;
            }

            if (value)
            {
                _ptt?.Key();
                _ptton = true;
            }
            else
            {
                // Leave _ptton true if the hardware unkey throws, so Dispose tries it again.
                _ptt?.Unkey();
                _ptton = false;
            }

            // Hardware state and notification are ordered under the same lock; the dedicated
            // publisher below delivers them in that order and never blocks this PTT path.
            lock (_pttEventGate)
            {
                _pttEvents.Enqueue(value);
                if (_pttPublisher is null)
                {
                    _pttPublisher = new Thread(PttPublishLoop)
                    {
                        IsBackground = true,
                        Name = $"pdn-qso ptt {Name}",
                    };
                    _pttPublisher.Start();
                }
                else
                {
                    Monitor.Pulse(_pttEventGate);
                }
            }
        }
    }

    private void PttPublishLoop()
    {
        while (true)
        {
            bool value;
            lock (_pttEventGate)
            {
                while (_pttEvents.Count == 0)
                {
                    if (_pttPublishStop)
                    {
                        return;
                    }

                    Monitor.Wait(_pttEventGate);
                }

                value = _pttEvents.Dequeue();
            }

            Action<bool>? handlers = PttChanged;
            if (handlers is null)
            {
                continue;
            }

            foreach (Delegate subscriber in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<bool>)subscriber)(value);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    ReportFault(e);
                }
            }
        }
    }

    private void ReportFault(Exception failure)
    {
        try
        {
            _faulted?.Invoke(failure);
        }
        catch (Exception)
        {
            // A fault reporter that throws must not escape a PTT or capture path.
        }
    }
}
