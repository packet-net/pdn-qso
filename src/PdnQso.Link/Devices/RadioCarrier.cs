using Packet.Radio;
using Packet.Radio.Tait;
using Packet.Radio.Tait.Ccdi;
using Packet.SoundModem.CarrierSense;

namespace PdnQso.Link.Devices;

/// <summary>The Tait calls <see cref="RadioCarrier"/> needs, behind a seam a test can script.</summary>
internal interface IRadioCarrierDevice : IAsyncDisposable
{
    RadioCapabilities Capabilities { get; }

    bool? ChannelBusy { get; }

    TaitProtocolMode Mode { get; }

    TaitConnectionState ConnectionState { get; }

    event EventHandler<CarrierSenseChange>? CarrierSenseChanged;

    event EventHandler<CcdiProgressMessage>? ProgressReceived;

    ValueTask<float> ReadRssiDbmAsync(CancellationToken cancellationToken = default);

    Task SetProgressMessagesAsync(bool enable, CancellationToken cancellationToken = default);
}

/// <summary>A <see cref="TaitCcdiRadio"/> as <see cref="IRadioCarrierDevice"/>.</summary>
internal sealed class TaitRadioCarrierDevice(TaitCcdiRadio radio) : IRadioCarrierDevice
{
    public RadioCapabilities Capabilities => radio.Capabilities;

    public bool? ChannelBusy => radio.ChannelBusy;

    public TaitProtocolMode Mode => radio.Mode;

    public TaitConnectionState ConnectionState => radio.ConnectionState;

    public event EventHandler<CarrierSenseChange>? CarrierSenseChanged
    {
        add => radio.CarrierSenseChanged += value;
        remove => radio.CarrierSenseChanged -= value;
    }

    public event EventHandler<CcdiProgressMessage>? ProgressReceived
    {
        add => radio.ProgressReceived += value;
        remove => radio.ProgressReceived -= value;
    }

    public ValueTask<float> ReadRssiDbmAsync(CancellationToken cancellationToken = default) =>
        radio.ReadRssiDbmAsync(cancellationToken);

    public Task SetProgressMessagesAsync(bool enable, CancellationToken cancellationToken = default) =>
        radio.SetProgressMessagesAsync(enable, cancellationToken);

    public ValueTask DisposeAsync() => radio.DisposeAsync();
}

/// <summary>How often <see cref="RadioCarrier"/> polls and checks its radio; testable timing.</summary>
internal sealed record RadioCarrierTiming
{
    public static readonly RadioCarrierTiming Default = new();

    /// <summary>RSSI poll for an RSSI threshold: fast enough to catch a short burst.</summary>
    public TimeSpan RssiThresholdPoll { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>RSSI poll for the display only (DCD-only mode).</summary>
    public TimeSpan RssiDisplayPoll { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>How often PROGRESS is turned on again while the link is healthy. A radio power
    /// cycle forgets it, and no fault is reported for a cycle short enough to miss the watchdog.</summary>
    public TimeSpan ProgressRecheck { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Delay before retrying a failed PROGRESS enable.</summary>
    public TimeSpan ProbeRetry { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How often a faulted link's state is checked while the driver's watchdog heals it.</summary>
    public TimeSpan FaultPoll { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>How long a busy report is believed with no change from the radio.</summary>
    public TimeSpan BusyBound { get; init; } = TimeSpan.FromSeconds(60);
}

/// <summary>
/// A Tait TM8100/TM8200 radio's own carrier sense, opened on its CCDI control port: DCD events
/// and RSSI from the radio rather than an inference from the receiver's audio. Fails open on
/// every failure: a port that will not open, a radio whose PROGRESS messages are refused or lost,
/// a faulted link, or a control port taken out of command mode leaves <see cref="RadioBusy"/> null
/// and the station on the audio detector. A DCD report is believed only while the link has been
/// continuously healthy: enabling PROGRESS, a driver fault or recovery, or a failed transaction
/// (timeout) clears the old value until the radio's next report, while the routine PROGRESS
/// re-assert keeps a fresh verdict. An RSSI threshold's clear is also trusted from a freshly read
/// RSSI below it.
/// </summary>
internal sealed class RadioCarrier : IChannelBusySource, IBusyReadingSource, IAsyncDisposable
{
    private const string ErrorPrefix = "carrier sense: ";

    private readonly IRadioCarrierDevice? _radio;
    private readonly IChannelBusySource? _audio;
    private readonly IBusyReadingSource? _audioReading;
    private readonly Action<string> _notice;
    private readonly TimeProvider _time;
    private readonly RadioCarrierTiming _timing;
    private readonly double? _rssiBusyAboveDbm;
    private readonly CancellationTokenSource? _stopping;
    private readonly Task _loop = Task.CompletedTask;
    private readonly Lock _gate = new();
    private bool _disposed;
    private bool _faulted;
    private bool _progressAttempted;
    private bool _progressOn;
    private string? _progressError;
    private bool _progressNoticeSent;
    private bool _rssiKnown;
    private double _rssiDbm;
    private int _rssiFailures;
    private string? _rssiError;
    private bool _rssiNoticeSent;
    private bool _dcdFresh;
    private bool _acceptDcd;
    private bool _restartPending;
    private long _restartGeneration;
    private TaitProtocolMode _notifiedMode;
    private string? _trouble;
    private DateTimeOffset _lastDcdChange;

    private RadioCarrier(
        CarrierSenseSettings settings,
        Action<string> notice,
        IChannelBusySource? audio,
        Func<CarrierSenseSettings, IRadioCarrierDevice> open,
        RadioCarrierTiming timing,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(notice);
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(timing);
        ArgumentNullException.ThrowIfNull(time);
        _notice = notice;
        _audio = audio;
        _audioReading = audio as IBusyReadingSource;
        _timing = timing;
        _time = time;
        Port = settings.TaitPort ?? string.Empty;
        Baud = settings.TaitBaud;
        _rssiBusyAboveDbm = settings.TaitBusyAboveDbm == 0 ? null : settings.TaitBusyAboveDbm;
        RadioOnly = new RadioOnlySource(this);
        try
        {
            _radio = open(settings);
        }
        catch (Exception e)
        {
            Error = e.Message;
            Description = $"Tait CCDI on {Port} at {Baud} baud";
            Notify($"{ErrorPrefix}cannot open {Port}: {e.Message}. Running without radio carrier sense.");
            return;
        }

        if (!_radio.Capabilities.HasFlag(RadioCapabilities.RssiRead) && _rssiBusyAboveDbm is not null)
        {
            _rssiBusyAboveDbm = null;
            Notify($"{ErrorPrefix}this radio does not report RSSI; using DCD alone.");
        }

        Description = $"Tait CCDI on {Port} at {Baud} baud, "
            + (_rssiBusyAboveDbm is double above ? $"DCD plus RSSI above {above:0} dBm" : "DCD only");

        _stopping = new CancellationTokenSource();
        _lastDcdChange = time.GetUtcNow();
        _notifiedMode = _radio.Mode;
        _radio.CarrierSenseChanged += OnCarrierSenseChanged;
        _radio.ProgressReceived += OnProgressReceived;
        CancellationToken token = _stopping.Token;
        _loop = Task.Run(() => RunAsync(token));
    }

    /// <summary>Opens the radio in <paramref name="settings"/>, or a carrier that reports why it
    /// could not and answers no opinion.</summary>
    /// <param name="settings">Which port and threshold to use.</param>
    /// <param name="notice">Where a warning for the console goes.</param>
    /// <param name="audio">The station's audio detector, used whenever the radio has no opinion.</param>
    /// <param name="time">Clock for the timing (test seam).</param>
    public static RadioCarrier Open(
        CarrierSenseSettings settings,
        Action<string> notice,
        IChannelBusySource? audio = null,
        TimeProvider? time = null) =>
        new(settings, notice, audio,
            s => new TaitRadioCarrierDevice(TaitCcdiRadio.Open(s.TaitPort!, s.TaitBaud, DriverOptions())),
            RadioCarrierTiming.Default, time ?? TimeProvider.System);

    /// <summary>The Tait driver's health checks: short enough that a radio which stopped answering
    /// is faulted and a radio which came back is healed within seconds, while normal polling keeps
    /// the link busy and the watchdog quiet.</summary>
    internal static TaitCcdiRadioOptions DriverOptions() => new()
    {
        KeepAliveInterval = TimeSpan.FromSeconds(3),
        FaultAfterConsecutivePingFailures = 2,
    };

    internal static RadioCarrier OpenForTest(
        CarrierSenseSettings settings,
        Action<string> notice,
        IChannelBusySource? audio,
        Func<CarrierSenseSettings, IRadioCarrierDevice> open,
        RadioCarrierTiming? timing = null,
        TimeProvider? time = null) =>
        new(settings, notice, audio, open, timing ?? RadioCarrierTiming.Default, time ?? TimeProvider.System);

    public string Port { get; }

    public int Baud { get; }

    public double? BusyAboveDbm => _rssiBusyAboveDbm;

    public string Description { get; }

    /// <summary>Null when the port opened; otherwise why it did not.</summary>
    public string? Error { get; }

    public bool Opened => _radio is not null;

    /// <summary>The radio as a carrier indication for OFDM-FM, without the audio fallback: the
    /// radio's own verdict, or null when it has no fresh opinion (then the station's own
    /// receiver-audio detector decides).</summary>
    public IChannelBusySource RadioOnly { get; }

    /// <summary>The radio's own answer, or null when it has none: no report yet, PROGRESS refused or
    /// lost, the link faulted or taken out of command mode, an RSSI threshold unknown, or a busy
    /// held past its bound.</summary>
    public bool? RadioBusy
    {
        get
        {
            IRadioCarrierDevice? radio = _radio;
            if (radio is null || _disposed || radio.Mode != TaitProtocolMode.Command)
            {
                return null;
            }

            bool? dcd;
            bool rssiKnown;
            double rssiDbm;
            bool dcdFresh;
            DateTimeOffset changed;
            lock (_gate)
            {
                if (_disposed || _faulted || !_progressOn || _progressError is not null || _trouble is not null)
                {
                    return null;
                }

                dcd = radio.ChannelBusy;
                rssiKnown = _rssiKnown;
                rssiDbm = _rssiDbm;
                dcdFresh = _dcdFresh;
                changed = _lastDcdChange;
            }

            if (!dcdFresh)
            {
                dcd = null;
            }

            if (dcd == true && _time.GetUtcNow() - changed > _timing.BusyBound)
            {
                // A latched busy is not overruled by a clear RSSI meter: the radio itself has not
                // said clear, so the audio detector decides until it does.
                return null;
            }

            bool? above = _rssiBusyAboveDbm is double limit && rssiKnown ? rssiDbm > limit : null;
            if (dcd == true || above == true)
            {
                return true;
            }

            // A fresh threshold reading below its limit is a clear from the radio's own meter; it
            // does not need a DCD report that DCD is separately known clear.
            if (above == false)
            {
                return false;
            }

            return dcd;
        }
    }

    /// <summary>The radio's own reading for the tooltip, never the audio fallback's.</summary>
    public BusyReading? RadioReading
    {
        get
        {
            lock (_gate)
            {
                return _disposed || _rssiBusyAboveDbm is not double above || !_rssiKnown
                    ? null
                    : new BusyReading(_rssiDbm, above);
            }
        }
    }

    /// <inheritdoc />
    public bool? Busy => RadioBusy ?? _audio?.Busy;

    /// <inheritdoc />
    public BusyReading? BusyReading => RadioBusy is not null ? RadioReading : _audioReading?.BusyReading;

    public double? LastRssiDbm
    {
        get
        {
            if (_disposed)
            {
                return null;
            }

            lock (_gate)
            {
                return _rssiKnown ? _rssiDbm : null;
            }
        }
    }

    public bool LinkDown
    {
        get
        {
            if (Error is not null)
            {
                return true;
            }

            if (_radio is null || _disposed)
            {
                return false;
            }

            lock (_gate)
            {
                return _faulted || _progressError is not null || _trouble is not null;
            }
        }
    }

    public string? Problem
    {
        get
        {
            if (Error is { } error)
            {
                return $"cannot open {Port}: {error}";
            }

            IRadioCarrierDevice? radio = _radio;
            if (radio is null || _disposed)
            {
                return null;
            }

            bool inCommandMode = radio.Mode == TaitProtocolMode.Command;
            lock (_gate)
            {
                if (_disposed)
                {
                    return null;
                }

                if (_faulted)
                {
                    return $"{Port}: the radio's control link is faulted";
                }

                if (!inCommandMode)
                {
                    return $"{Port}: the control port is not in command mode";
                }

                if (_progressError is { } progress)
                {
                    return $"{Port}: the radio would not enable carrier-detect reports ({progress})";
                }

                if (!_progressOn)
                {
                    return _progressAttempted ? $"{Port}: waiting for carrier-detect reports" : null;
                }

                if (_rssiError is { } rssi)
                {
                    return $"{Port}: RSSI reads failing ({rssi})";
                }

                if (_trouble is { } trouble)
                {
                    return $"{Port}: {trouble}";
                }

                if (_dcdFresh
                    && radio.ChannelBusy == true
                    && _time.GetUtcNow() - _lastDcdChange > _timing.BusyBound)
                {
                    return $"{Port}: the radio has reported busy for over {(int)(_timing.BusyBound.TotalMilliseconds / 1000)} s; using audio until it changes";
                }

                return null;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        if (_stopping is not null)
        {
            await _stopping.CancelAsync().ConfigureAwait(false);
        }

        if (_radio is not null)
        {
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The loop is stopping; a fault here must not stop the radio from being closed.
            }

            try
            {
                _radio.CarrierSenseChanged -= OnCarrierSenseChanged;
                _radio.ProgressReceived -= OnProgressReceived;
            }
            catch (Exception)
            {
            }

            try
            {
                await _radio.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Disposal is best effort; the station is going away.
            }
        }

        _stopping?.Dispose();
    }

    private void OnCarrierSenseChanged(object? sender, CarrierSenseChange change)
    {
        lock (_gate)
        {
            if (!_acceptDcd)
            {
                return;
            }

            _lastDcdChange = _time.GetUtcNow();
            _dcdFresh = true;
        }
    }

    private void OnProgressReceived(object? sender, CcdiProgressMessage message)
    {
        if (message.Type != CcdiProgressType.RadioRestarted)
        {
            return;
        }

        // The radio restarted, so its PROGRESS session is gone and the driver's DCD value is
        // from before the reset until the radio reports again.
        lock (_gate)
        {
            _dcdFresh = false;
            _acceptDcd = false;
            _progressOn = false;
            _progressError = null;
            _trouble = null;
            _rssiKnown = false;
            _rssiError = null;
            _restartPending = true;
            _restartGeneration++;
        }
    }

    private void Notify(string line)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
        }

        try
        {
            _notice(line);
        }
        catch (Exception)
        {
            // A console subscriber's fault must not stop the carrier monitor.
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        IRadioCarrierDevice radio = _radio!;
        TimeSpan pollInterval = _rssiBusyAboveDbm is not null ? _timing.RssiThresholdPoll : _timing.RssiDisplayPoll;
        DateTimeOffset nextProgress = _time.GetUtcNow();
        DateTimeOffset nextPoll = nextProgress;
        try
        {
            while (!token.IsCancellationRequested)
            {
                SyncMode(radio);

                // While the driver holds the link Faulted, do no I/O at all: its watchdog heals a
                // radio that answers again only after the line has been quiet for its keep-alive
                // interval, and an RSSI poll or ping here would reset that timer and keep it faulted.
                bool faulted = SyncFaultState(radio, out bool healed);
                if (faulted)
                {
                    await DelayAsync(_timing.FaultPoll, token).ConfigureAwait(false);
                    continue;
                }

                DateTimeOffset now = _time.GetUtcNow();
                bool ready;
                lock (_gate)
                {
                    bool restart = _restartPending;
                    _restartPending = false;
                    if (healed || restart)
                    {
                        nextProgress = now;
                    }

                    ready = _progressOn && _progressError is null && _trouble is null;
                }

                if (!ready)
                {
                    if (now < nextProgress)
                    {
                        await DelayAsync(nextProgress - now, token).ConfigureAwait(false);
                        continue;
                    }

                    bool recovered;
                    long generation;
                    lock (_gate)
                    {
                        _dcdFresh = false;
                        _acceptDcd = true;
                        _lastDcdChange = _time.GetUtcNow();
                        generation = _restartGeneration;
                    }

                    try
                    {
                        await radio.SetProgressMessagesAsync(true, token).ConfigureAwait(false);
                        lock (_gate)
                        {
                            if (generation != _restartGeneration)
                            {
                                // A radio restart during the enable was already handled by
                                // OnProgressReceived; the stale continuation must not re-enable DCD.
                                recovered = false;
                                _progressOn = false;
                                _acceptDcd = false;
                                _dcdFresh = false;
                            }
                            else
                            {
                                recovered = _progressNoticeSent;
                                _progressAttempted = true;
                                _progressOn = true;
                                _progressError = null;
                                _trouble = null;
                                _rssiFailures = 0;
                                _rssiError = null;
                                _rssiNoticeSent = false;
                                _progressNoticeSent = false;
                            }
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception e)
                    {
                        bool first;
                        bool stale;
                        lock (_gate)
                        {
                            stale = generation != _restartGeneration;
                            first = false;
                            if (!stale)
                            {
                                _progressAttempted = true;
                                _progressOn = false;
                                _progressError = e.Message;
                                _dcdFresh = false;
                                _acceptDcd = false;
                                first = !_progressNoticeSent;
                                _progressNoticeSent = true;
                            }
                        }

                        if (!stale && first)
                        {
                            Notify($"{ErrorPrefix}the radio would not enable PROGRESS messages ({e.Message}); no DCD.");
                        }

                        nextProgress = stale
                            ? _time.GetUtcNow()
                            : _time.GetUtcNow() + _timing.ProbeRetry;
                        if (stale)
                        {
                            await Task.Yield();
                            continue;
                        }

                        await DelayAsync(_timing.ProbeRetry, token).ConfigureAwait(false);
                        continue;
                    }

                    if (recovered)
                    {
                        Notify($"{ErrorPrefix}{Port}: the radio is answering, PROGRESS messages on");
                    }

                    nextProgress = generation != _restartGeneration
                        ? _time.GetUtcNow()
                        : _time.GetUtcNow() + _timing.ProgressRecheck;
                    nextPoll = _time.GetUtcNow();
                    continue;
                }

                if (now >= nextProgress)
                {
                    long generation;
                    lock (_gate)
                    {
                        generation = _restartGeneration;
                    }

                    try
                    {
                        await radio.SetProgressMessagesAsync(true, token).ConfigureAwait(false);
                        bool stale;
                        lock (_gate)
                        {
                            stale = generation != _restartGeneration;
                            if (!stale)
                            {
                                _progressError = null;
                                _progressNoticeSent = false;
                            }
                        }

                        if (stale)
                        {
                            nextProgress = _time.GetUtcNow();
                            await Task.Yield();
                            continue;
                        }

                        nextProgress = _time.GetUtcNow() + _timing.ProgressRecheck;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception e)
                    {
                        bool first = false;
                        bool stale;
                        lock (_gate)
                        {
                            stale = generation != _restartGeneration;
                            if (!stale)
                            {
                                _progressOn = false;
                                _progressError = e.Message;
                                _rssiKnown = false;
                                _rssiError = null;
                                _dcdFresh = false;
                                _acceptDcd = false;
                                first = !_progressNoticeSent;
                                _progressNoticeSent = true;
                            }
                        }

                        if (stale)
                        {
                            nextProgress = _time.GetUtcNow();
                            await Task.Yield();
                            continue;
                        }

                        if (first)
                        {
                            Notify($"{ErrorPrefix}the radio stopped answering ({e.Message}); using audio until it answers.");
                        }

                        nextProgress = _time.GetUtcNow() + _timing.ProbeRetry;
                        await DelayAsync(_timing.ProbeRetry, token).ConfigureAwait(false);
                        continue;
                    }

                    now = _time.GetUtcNow();
                }

                if (now >= nextPoll)
                {
                    bool recheckProgress = await PollRssiAsync(radio, token).ConfigureAwait(false);
                    nextPoll = _time.GetUtcNow() + pollInterval;
                    if (recheckProgress)
                    {
                        nextProgress = _time.GetUtcNow();
                    }

                    now = _time.GetUtcNow();
                }

                TimeSpan wait = nextPoll - now;
                if (nextProgress - now < wait)
                {
                    wait = nextProgress - now;
                }

                if (wait < TimeSpan.FromMilliseconds(1))
                {
                    wait = TimeSpan.FromMilliseconds(1);
                }

                await DelayAsync(wait, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            lock (_gate)
            {
                _progressOn = false;
                _trouble = "the radio carrier monitor stopped: " + e.Message;
            }
        }
    }

    private bool SyncFaultState(IRadioCarrierDevice radio, out bool recovered)
    {
        bool stateFaulted = radio.ConnectionState == TaitConnectionState.Faulted;
        recovered = false;
        bool enteredFault = false;
        bool leftFault = false;
        bool faulted;
        lock (_gate)
        {
            if (stateFaulted && !_faulted)
            {
                _faulted = true;
                _progressOn = false;
                _progressError = null;
                _trouble = null;
                _progressNoticeSent = true;
                _rssiKnown = false;
                _rssiError = null;
                _rssiFailures = 0;
                _rssiNoticeSent = false;
                _dcdFresh = false;
                _acceptDcd = false;
                enteredFault = true;
            }
            else if (!stateFaulted && _faulted)
            {
                _faulted = false;
                _progressOn = false;
                _progressError = null;
                _trouble = null;
                _rssiKnown = false;
                _rssiError = null;
                _rssiFailures = 0;
                _rssiNoticeSent = false;
                _dcdFresh = false;
                _acceptDcd = false;
                recovered = true;
                leftFault = true;
            }

            faulted = _faulted;
        }

        if (enteredFault)
        {
            Notify($"{ErrorPrefix}{Port}: control link faulted; using audio until it recovers.");
        }
        else if (leftFault)
        {
            Notify($"{ErrorPrefix}{Port}: control link healthy again.");
        }

        return faulted;
    }

    private void SyncMode(IRadioCarrierDevice radio)
    {
        TaitProtocolMode mode = radio.Mode;
        bool changed;
        lock (_gate)
        {
            changed = mode != _notifiedMode;
            if (changed)
            {
                _notifiedMode = mode;
            }
        }

        if (changed)
        {
            Notify(mode == TaitProtocolMode.Command
                ? $"{ErrorPrefix}{Port}: control port is back in command mode."
                : $"{ErrorPrefix}{Port}: control port left command mode; using audio.");
        }
    }

    private async Task<bool> PollRssiAsync(IRadioCarrierDevice radio, CancellationToken token)
    {
        long generation;
        lock (_gate)
        {
            generation = _restartGeneration;
        }

        try
        {
            float dbm = await radio.ReadRssiDbmAsync(token).ConfigureAwait(false);
            lock (_gate)
            {
                if (generation != _restartGeneration)
                {
                    return false;
                }

                bool recheck = _rssiFailures > 0 || _rssiError is not null;
                _rssiDbm = dbm;
                _rssiKnown = true;
                _rssiFailures = 0;
                _rssiError = null;
                _rssiNoticeSent = false;
                return recheck;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            bool first;
            bool outage = IsOutage(e);
            lock (_gate)
            {
                if (generation != _restartGeneration)
                {
                    return false;
                }

                _rssiFailures++;
                _rssiKnown = false;
                _rssiError = e.Message;
                if (outage)
                {
                    _dcdFresh = false;
                }

                first = !_rssiNoticeSent;
                _rssiNoticeSent = true;
            }

            if (first)
            {
                Notify($"{ErrorPrefix}RSSI reads failing ({e.Message}); using audio where the radio has no opinion.");
            }

            return false;
        }
    }

    private sealed class RadioOnlySource(RadioCarrier owner) : IChannelBusySource
    {
        public bool? Busy => owner.RadioBusy;
    }

    private static bool IsOutage(Exception e)
    {
        if (e is TimeoutException or IOException or FormatException)
        {
            return true;
        }

        if (e.InnerException is not null && IsOutage(e.InnerException))
        {
            return true;
        }

        // A radio that is booting can answer with a CCDI error where a query was expected. Only
        // "unsupported command" and "parameter error" are the deterministic replies of a radio
        // that will never support the query; anything else means it did not answer properly.
        return e is TaitCcdiException ccdi
            && ccdi.Error is not { Category: '0', ErrorNumber: 0x01 or 0x03 };
    }

    private async Task DelayAsync(TimeSpan delay, CancellationToken token)
    {
        if (delay <= TimeSpan.Zero)
        {
            await Task.Yield();
            return;
        }

        await Task.Delay(delay, _time, token).ConfigureAwait(false);
    }
}
