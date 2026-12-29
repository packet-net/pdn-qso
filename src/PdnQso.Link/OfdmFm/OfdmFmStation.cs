using System.Collections.Concurrent;
using System.Threading.Channels;
using M0LTE.OfdmFm;
using Packet.ModemHost;
using Packet.SoundModem.CarrierSense;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Modems;
using Packet.SoundModem.Modems.OfdmFmStation;
using PdnQso.Link.Audio;
using PdnQso.Link.Devices;
using PdnQso.Link.Logging;

namespace PdnQso.Link.OfdmFm;

/// <summary>
/// A station running the adaptive OFDM-FM modem built into pdn-soundmodem.
/// </summary>
/// <remarks>
/// <para>
/// OFDM-FM is a station of its own rather than an <see cref="IModem"/>: the modem owns channel
/// access, frame addressing, rate adaptation and identification, and talks to its host through
/// <see cref="IPacketModem"/>. This station is the host side: it feeds received audio into the
/// <see cref="SoundModemChannel"/> the OFDM-FM host lives on, sends whole AX.25 frames as
/// protocol 0 datagrams, and maps the host's events onto <see cref="IStation"/>.
/// </para>
/// <para>
/// <b>Addresses.</b> A datagram to <see cref="LinkAddress.Everyone"/> goes at the first-contact
/// (slowest) format and is not rate adapted. The station therefore addresses frames to a real
/// peer as soon as it knows one: the configured correspondent, or the source of the first pdn-qso
/// frame heard from another station. Until then it sends to everyone, which is what lets two
/// unconfigured stations discover one another.
/// </para>
/// <para>
/// <b>Size.</b> The modem never splits a datagram, and at the first-contact format a datagram of
/// up to <see cref="MaxAx25FrameBytes"/> bytes always fits: the limit is the worst case, a
/// datagram to an unlocated unicast address that has to carry the address key in its header.
/// The station advertises that floor so chat lines, file blocks and Perf payloads can be capped
/// before a send the modem would refuse.
/// </para>
/// </remarks>
public sealed class OfdmFmStation :
    IStation, IAirTimeSource, IStationFrameLimit, ICarrierSenseFeature, IReceiveAudioFeature
{
    /// <summary>The mode name pdn-soundmodem gives this station.</summary>
    public const string ModeName = OfdmFmFramePort.ModeName;

    /// <summary>The fixed DSP rate of the adaptive OFDM-FM modem.</summary>
    public const int SampleRate = 48_000;

    /// <summary>
    /// The largest whole AX.25 frame that always fits one first-contact burst, including a
    /// unicast datagram to an address the modem has not located yet (the worst case, because
    /// that burst carries the destination key). The modem can carry more at faster formats or to
    /// everyone, but this floor needs no link-state query.
    /// </summary>
    public static int MaxAx25FrameBytes { get; } =
        PayloadCodec.Capacity(StandardFormats.FirstContact, StandardFormats.MaxSymbols)
        - 2 - PayloadCodec.AddressBlockSize(1, forKey: true);

    /// <summary>The largest link-protocol payload that fits <see cref="MaxAx25FrameBytes"/>.</summary>
    public static int MaxLinkPayloadBytes =>
        MaxAx25FrameBytes - LinkFrame.HeaderLength - LinkFrame.InfoHeaderLength;

    /// <summary>The default occupied-bandwidth cap in kHz: 11 kHz suits a 12.5 kHz FM channel.</summary>
    public const double DefaultOccupiedBandwidthKhz = 11;

    /// <summary>The smallest whole kHz cap the modem accepts, for an integer setting.</summary>
    public static int MinimumWholeBandwidthKhz => (int)Math.Ceiling(MinimumOccupiedBandwidthKhz);

    /// <summary>What the operator is told when an OFDM-FM station starts.</summary>
    public const string Guidance =
        "ofdm-fm: the modem owns channel access; TXDELAY, persistence and slot time do not apply. "
        + "Keep the squelch open with receiver hiss around -24 dBFS rms; the modem identifies in band "
        + "and the Ident settings do not apply.";

    /// <summary>The narrowest occupied-bandwidth cap the modem accepts, in kHz.</summary>
    public static double MinimumOccupiedBandwidthKhz => M0LTE.OfdmFm.Station.MinimumOccupiedBandwidthKhz;

    private const int ReceiveQueueLimit = 1024;
    private const int LogQueueLimit = 256;

    private StationOptions _options = null!;
    private IAudioDevice _device = null!;
    private IPacketModem _modem = null!;
    private SoundModemChannel _channel = null!;
    private IDisposable? _ownedModem;
    private FrameLogWriter? _frameLog;
    private TimeProvider _time = TimeProvider.System;
    private Action<string>? _log;
    private FmShapeBusyDetector? _audioCarrier;
    private RadioCarrier? _radioCarrier;
    private CarrierSenseSettings _carrierSenseSettings = new();
    private OfdmFmDiagnostics? _diagnostics;
    private OfdmFmStationHost? _traceHost;
    private Action<TraceEvent>? _traceHandler;
    private readonly SemaphoreSlim _transmit = new(1, 1);
    private readonly object _sendGate = new();
    private readonly object _waitingLock = new();
    private readonly Dictionary<long, TaskCompletionSource<TransmittedEvent>> _waiting = [];
    private readonly Channel<(byte[] Frame, FrameQuality Quality)> _received =
        System.Threading.Channels.Channel.CreateBounded<(byte[], FrameQuality)>(
            new BoundedChannelOptions(ReceiveQueueLimit)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait,
            });
    private readonly Channel<string> _logs =
        System.Threading.Channels.Channel.CreateBounded<string>(
            new BoundedChannelOptions(LogQueueLimit)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.DropOldest,
            });
    private readonly CancellationTokenSource _transmitterStop = new();
    private LinkAddress _ownAddress;
    private string? _configuredPeer;
    private string? _learnedPeer;
    private long _nextTag;
    private double _lastRateBitsPerSecond =
        StandardFormats.Rate(StandardFormats.FirstContact) * 1000.0;
    private int _brackets;
    private int _modemBusy;
    private int _receiveDroppedNoticed;
    private int _sendsInFlight;
    private int _sendsDrainTarget;
    private bool _deferredSendCleanup;
    private bool _sendResourcesDisposed;
    private int _deliveryHandlerThread;
    private readonly ConcurrentDictionary<int, int> _transmitHandlers = new();
    private int _logHandlerThread;
    private TaskCompletionSource? _sendsDrained;
    private volatile Exception? _transmitterFault;
    private Task _delivery = Task.CompletedTask;
    private Task _transmitter = Task.CompletedTask;
    private Task _logPump = Task.CompletedTask;
    private bool _deviceCanTransmit;
    private bool _started;
    private volatile bool _rolledBack;
    private volatile bool _disposed;

    /// <summary>Builds a station over a device and the real pdn-soundmodem OFDM-FM host.</summary>
    /// <param name="options">Callsign, optional configured correspondent and frame-log metadata.</param>
    /// <param name="device">The radio audio and PTT. The station owns it and disposes it, even if
    /// construction fails.</param>
    /// <param name="occupiedBandwidthKhz">The ITU occupied-bandwidth cap in kHz, or null for no
    /// cap.</param>
    /// <param name="stateDirectory">Where the identification note is kept, or null for none.</param>
    /// <param name="frameLog">Where to record every frame heard and sent; null for no log.</param>
    /// <param name="timeProvider">Clock for the host's timers; the system clock when omitted.</param>
    /// <param name="log">Where the host's notices and diagnostics go.</param>
    /// <param name="carrierSense">Where carrier sense comes from: audio FM squelch shape by
    /// default, or a Tait radio's CCDI control port.</param>
    public OfdmFmStation(
        StationOptions options,
        IAudioDevice device,
        double? occupiedBandwidthKhz = DefaultOccupiedBandwidthKhz,
        string? stateDirectory = null,
        FrameLogWriter? frameLog = null,
        TimeProvider? timeProvider = null,
        Action<string>? log = null,
        CarrierSenseSettings? carrierSense = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(device);
        OfdmFmStationHost? host = null;
        RadioCarrier? radioCarrier = null;
        try
        {
            options = Normalise(options);
            ValidateDevice(device);
            ValidateOccupiedBandwidth(occupiedBandwidthKhz);

            TimeProvider time = timeProvider ?? TimeProvider.System;
            string identity = BaseCallsign(options.Callsign);
            var audioCarrier = new FmShapeBusyDetector(SampleRate);
            if (carrierSense?.Kind == CarrierSenseKind.TaitCcdi
                && !string.IsNullOrWhiteSpace(carrierSense.TaitPort))
            {
                radioCarrier = RadioCarrier.Open(carrierSense, QueueLog, audioCarrier, time);
            }

            IChannelBusySource busySource = CarrierSourceFor(radioCarrier, audioCarrier);
            var channel = new SoundModemChannel(
                SampleRate, time, channelBusySource: busySource, audioFallback: false);
            var diagnostics = new OfdmFmDiagnostics(
                line => QueueLog("ofdm-fm: " + line), time);

            IdentificationNote? note = null;
            if (!string.IsNullOrWhiteSpace(stateDirectory))
            {
                string path = Path.Combine(
                    stateDirectory, "ofdm-fm", IdentificationNote.FileName(identity, device.Name));
                note = new IdentificationNote(path, time, line => QueueLog("ofdm-fm: " + line));
            }

            host = new OfdmFmStationHost(channel, new Random(), new OfdmFmStationHostOptions
            {
                TimeProvider = time,
                // In-band identification only: pdn-qso never keys unsolicited audible Morse.
                MorseIdentificationInterval = TimeSpan.Zero,
                LastIdentification = note?.Read(),
                OccupiedBandwidthKhz = occupiedBandwidthKhz,
            });
            host.Notice += line => QueueLog("ofdm-fm: " + line);
            host.Trace += diagnostics.Trace;
            host.TraceLevel = TraceLevel.Detail;
            if (note is not null)
            {
                IdentificationNote identNote = note;
                host.IdentificationStarted += when => _ = Task.Run(() => identNote.Write(when));
            }

            IdentityResult identityResult = host.SetIdentity(identity);
            if (identityResult != IdentityResult.Accepted)
            {
                throw new InvalidOperationException(
                    $"the OFDM-FM station refused the callsign \"{identity}\"");
            }

            _audioCarrier = audioCarrier;
            _radioCarrier = radioCarrier;
            _carrierSenseSettings = carrierSense ?? new CarrierSenseSettings();
            _diagnostics = diagnostics;
            _traceHost = host;
            _traceHandler = diagnostics.Trace;
            Initialise(
                options, device, host, channel, host, host.AddOwnAddress, frameLog, time, log);
        }
        catch
        {
            try
            {
                host?.Dispose();
            }
            finally
            {
                try
                {
                    radioCarrier?.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
                finally
                {
                    device.Dispose();
                }
            }

            throw;
        }
    }

    /// <summary>
    /// Test seam: builds the station over a packet modem supplied by the caller, so the station
    /// logic can be driven without a sound card or the OFDM-FM codec.
    /// </summary>
    internal OfdmFmStation(
        StationOptions options,
        IAudioDevice device,
        IPacketModem modem,
        SoundModemChannel channel,
        IDisposable? ownedModem = null,
        FrameLogWriter? frameLog = null,
        TimeProvider? timeProvider = null,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(modem);
        ArgumentNullException.ThrowIfNull(channel);
        try
        {
            options = Normalise(options);
            ValidateDevice(device);
            if (channel.SampleRate != SampleRate)
            {
                throw new ArgumentException(
                    $"ofdm-fm runs at {SampleRate} Hz and the channel at {channel.SampleRate} Hz",
                    nameof(channel));
            }

            IdentityResult identityResult = modem.SetIdentity(BaseCallsign(options.Callsign));
            if (identityResult != IdentityResult.Accepted)
            {
                throw new InvalidOperationException(
                    $"the modem refused the callsign \"{BaseCallsign(options.Callsign)}\"");
            }

            TimeProvider time = timeProvider ?? TimeProvider.System;
            _audioCarrier = new FmShapeBusyDetector(SampleRate);
            _carrierSenseSettings = new CarrierSenseSettings();
            _diagnostics = new OfdmFmDiagnostics(
                line => QueueLog("ofdm-fm: " + line), time);
            Initialise(
                options, device, modem, channel, ownedModem, addOwnAddress: null, frameLog,
                time, log);
        }
        catch
        {
            try
            {
                ownedModem?.Dispose();
            }
            finally
            {
                device.Dispose();
            }

            throw;
        }
    }

    /// <summary>Whether <paramref name="mode"/> names the adaptive OFDM-FM station.</summary>
    public static bool IsMode(string? mode) =>
        string.Equals(mode?.Trim(), ModeName, StringComparison.OrdinalIgnoreCase);

    /// <summary>The carrier source the channel is built with: the radio's own busy verdict
    /// only, so OFDM-FM never mistakes the audio fallback for a radio indication; the audio
    /// detector otherwise.</summary>
    internal static IChannelBusySource CarrierSourceFor(RadioCarrier? radio, IChannelBusySource audio) =>
        radio is { Opened: true } ? radio.RadioOnly : audio;

    /// <inheritdoc />
    public string Callsign { get; private set; } = "";

    /// <inheritdoc />
    public string Mode => ModeName;

    /// <inheritdoc />
    public string DeviceName => _device.Name;

    /// <inheritdoc />
    public bool CanTransmit =>
        _deviceCanTransmit && _transmitterFault is null && !_rolledBack;

    /// <inheritdoc />
    public bool Busy
    {
        get
        {
            if (_device.Ptt)
            {
                return false;
            }

            bool? carrier = _radioCarrier is { Opened: true } ? _radioCarrier.Busy : _audioCarrier?.Busy;
            return carrier == true
                || Volatile.Read(ref _modemBusy) != 0
                || Volatile.Read(ref _brackets) > 0;
        }
    }

    /// <inheritdoc />
    public CarrierSenseStatus CarrierSense
    {
        get
        {
            BusyReading? audioReading = _audioCarrier?.BusyReading;
            const string AudioDescription = "FM squelch shape from the receiver audio";
            if (_radioCarrier is { Opened: true } radio)
            {
                if (radio.RadioBusy is not null)
                {
                    BusyReading? reading = radio.BusyReading;
                    return new CarrierSenseStatus(
                        CarrierSenseSource.Radio, radio.Description, radio.LastRssiDbm,
                        reading?.LevelDb, reading?.ThresholdDb, radio.LinkDown, radio.Problem);
                }

                return new CarrierSenseStatus(
                    CarrierSenseSource.Audio,
                    AudioDescription,
                    radio.LastRssiDbm,
                    audioReading?.LevelDb,
                    audioReading?.ThresholdDb,
                    radio.LinkDown,
                    radio.Problem ?? $"{radio.Port}: waiting for the radio's first carrier report; using audio");
            }

            string? problem = null;
            if (_carrierSenseSettings.Kind == CarrierSenseKind.TaitCcdi)
            {
                problem = _radioCarrier is { } failed
                    ? $"{failed.Description} unavailable ({failed.Error}); using audio"
                    : "Tait CCDI selected but no control port is set; using audio";
            }

            return new CarrierSenseStatus(
                CarrierSenseSource.Audio,
                AudioDescription,
                DetectorLevelDb: audioReading?.LevelDb,
                DetectorThresholdDb: audioReading?.ThresholdDb,
                LinkDown: _radioCarrier is { } down && down.LinkDown,
                Problem: problem);
        }
    }

    /// <inheritdoc />
    public int ReceiveAudioRate => _device.SampleRate;

    /// <inheritdoc />
    public event Action<ReadOnlyMemory<float>>? ReceiveAudio;

    /// <inheritdoc />
    public event Action<bool>? TransmittingChanged;

    /// <inheritdoc />
    public bool Transmitting => _device.Ptt;

    /// <inheritdoc />
    public IPowerControl Power => _device.Power;

    /// <inheritdoc />
    public IModem? Modem => null;

    /// <summary>The largest whole AX.25 frame the station will accept for one burst.</summary>
    public int MaxFrameBytes => MaxAx25FrameBytes;

    /// <inheritdoc />
    public event Action<LinkFrame, FrameQuality>? FrameReceived;

    /// <inheritdoc />
    public event Action<byte[], FrameQuality>? RawFrameReceived;

    /// <inheritdoc />
    public event Action<LinkFrame?, byte[]>? FrameTransmitted;

    /// <inheritdoc />
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_rolledBack)
        {
            throw new InvalidOperationException(
                "the OFDM-FM station failed to start and cannot be restarted; dispose it and build another");
        }

        if (_started)
        {
            return;
        }

        _device.SamplesReceived += OnSamples;
        _device.PttChanged += OnDevicePttChanged;
        _delivery = DeliveryLoopAsync();
        try
        {
            if (_deviceCanTransmit)
            {
                if (_device is not IChannelAudioDevice channelDevice)
                {
                    throw new InvalidOperationException(
                        $"device '{_device.Name}' cannot host the OFDM-FM transmitter loop");
                }

                _transmitter = RunTransmitterLoopAsync(channelDevice);
            }

            _device.Start();
            _started = true;
        }
        catch
        {
            RollBackStart(new InvalidOperationException(
                "the OFDM-FM station failed to start and cannot transmit; dispose it and build another"));
            _device.SamplesReceived -= OnSamples;
            _device.PttChanged -= OnDevicePttChanged;
            _transmitterStop.Cancel();
            _received.Writer.TryComplete();
            _logs.Writer.TryComplete();
            WaitFinished(_transmitter);
            WaitFinished(_delivery);
            WaitFinished(_logPump);
            throw;
        }
    }

    /// <inheritdoc />
    public LinkFrame Frame(LinkFrameType type, byte session, ReadOnlySpan<byte> payload = default) =>
        new(Callsign, type, session, payload, _options.Destination);

    /// <inheritdoc />
    public Task SendAsync(LinkFrame frame, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return SendRawAsync(frame.Encode(), cancellationToken);
    }

    /// <inheritdoc />
    public async Task SendRawAsync(
        ReadOnlyMemory<byte> ax25Frame, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_rolledBack)
        {
            throw new InvalidOperationException(
                "the OFDM-FM station failed to start and cannot transmit; dispose it and build another");
        }

        if (!_deviceCanTransmit)
        {
            throw new InvalidOperationException(
                $"'{DeviceName}' is locked to receive only - this station cannot transmit");
        }

        if (_transmitterFault is { } fault)
        {
            throw new InvalidOperationException(
                $"the OFDM-FM transmitter has stopped: {fault.Message}", fault);
        }

        if (ax25Frame.Length == 0)
        {
            throw new ArgumentException("an empty frame is not a frame", nameof(ax25Frame));
        }

        if (ax25Frame.Length > MaxAx25FrameBytes)
        {
            throw new ArgumentException(
                $"the frame is {ax25Frame.Length} bytes and {Mode} carries at most {MaxAx25FrameBytes}",
                nameof(ax25Frame));
        }

        lock (_sendGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _sendsInFlight++;
        }

        try
        {
            byte[]? transmitted = null;
            await _transmit.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                long tagValue;
                TaskCompletionSource<TransmittedEvent> completion;
                lock (_sendGate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (_rolledBack)
                    {
                        throw new InvalidOperationException(
                            "the OFDM-FM station failed to start and cannot transmit; dispose it and build another");
                    }

                    if (_transmitterFault is { } raceFault)
                    {
                        throw new InvalidOperationException(
                            $"the OFDM-FM transmitter has stopped: {raceFault.Message}", raceFault);
                    }

                    tagValue = Interlocked.Increment(ref _nextTag);
                    if (tagValue == 0)
                    {
                        tagValue = Interlocked.Increment(ref _nextTag);
                    }

                    completion = new TaskCompletionSource<TransmittedEvent>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    lock (_waitingLock)
                    {
                        _waiting[tagValue] = completion;
                    }
                }

                var tag = new HostTag(tagValue);
                string? peer = _configuredPeer ?? Volatile.Read(ref _learnedPeer);
                LinkAddress to = peer is null ? LinkAddress.Everyone : LinkAddress.FromAscii(peer);
                SendResult result;
                try
                {
                    result = _modem.Send(
                        ax25Frame, to, _ownAddress, LinkProtocol.Ax25Frame, tag,
                        reportWanted: false, priority: SendPriority.Ordinary);
                }
                catch
                {
                    RemoveWaiting(tagValue);
                    throw;
                }

                if (result != SendResult.Accepted)
                {
                    RemoveWaiting(tagValue);
                    throw result switch
                    {
                        SendResult.TooLarge => new ArgumentException(
                            $"the frame is {ax25Frame.Length} bytes and {Mode} carries at most {MaxAx25FrameBytes}",
                            nameof(ax25Frame)),
                        SendResult.QueueFull => new InvalidOperationException("the modem transmit queue is full"),
                        SendResult.NoIdentity => new InvalidOperationException("the modem has no identity set"),
                        _ => new InvalidOperationException($"the modem refused the frame: {result}"),
                    };
                }

                try
                {
                    await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (RemoveWaiting(tagValue))
                    {
                        CancelTag(tagValue);
                    }

                    throw;
                }
                catch
                {
                    if (RemoveWaiting(tagValue))
                    {
                        CancelTag(tagValue);
                    }

                    throw;
                }

                byte[] sent = ax25Frame.ToArray();
                _frameLog?.RecordTransmitted(_options.SubChannel, sent, Mode, null, _options.RfHz);
                transmitted = sent;
            }
            finally
            {
                _transmit.Release();
            }

            if (transmitted is not null)
            {
                _ = LinkFrame.TryDecode(transmitted, out LinkFrame? link);
                int threadId = Environment.CurrentManagedThreadId;
                _transmitHandlers.AddOrUpdate(threadId, 1, (_, depth) => depth + 1);
                try
                {
                    FrameTransmitted?.Invoke(link, transmitted);
                }
                finally
                {
                    if (_transmitHandlers.AddOrUpdate(threadId, 0, (_, depth) => depth - 1) <= 0)
                    {
                        _transmitHandlers.TryRemove(threadId, out _);
                    }
                }
            }
        }
        finally
        {
            TaskCompletionSource? drained = null;
            bool deferredCleanup = false;
            lock (_sendGate)
            {
                --_sendsInFlight;
                if (_sendsDrained is not null && _sendsInFlight <= _sendsDrainTarget)
                {
                    drained = _sendsDrained;
                    _sendsDrained = null;
                }

                if (_sendsInFlight == 0 && _deferredSendCleanup && !_sendResourcesDisposed)
                {
                    _deferredSendCleanup = false;
                    _sendResourcesDisposed = true;
                    deferredCleanup = true;
                }
            }

            drained?.TrySetResult();
            if (deferredCleanup)
            {
                await DisposeSendResourcesAsync().ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Estimated from the last rate the modem reported, or the first-contact rate before the
    /// first burst. The real rate is chosen per burst, so a Perf run on OFDM-FM is an estimate
    /// rather than the exact sample-count division a fixed-mode modem gives.
    /// </remarks>
    public TimeSpan EstimateAirTime(int ax25FrameBytes)
    {
        double rate;
        lock (_waitingLock)
        {
            rate = _lastRateBitsPerSecond;
        }

        if (!(rate > 0))
        {
            rate = StandardFormats.Rate(StandardFormats.FirstContact) * 1000.0;
        }

        double seconds = ax25FrameBytes * 8.0 / rate + 0.14;
        return TimeSpan.FromSeconds(Math.Max(0.05, seconds));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        bool onDeliveryThread =
            Environment.CurrentManagedThreadId == Volatile.Read(ref _deliveryHandlerThread);
        bool onTransmitThread =
            _transmitHandlers.TryGetValue(Environment.CurrentManagedThreadId, out int transmitDepth)
            && transmitDepth > 0;
        bool onLogThread =
            Environment.CurrentManagedThreadId == Volatile.Read(ref _logHandlerThread);

        lock (_sendGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _device.SamplesReceived -= OnSamples;
        _device.PttChanged -= OnDevicePttChanged;
        _diagnostics?.Stop();
        await _transmitterStop.CancelAsync().ConfigureAwait(false);
        await StopTransmitterAsync().ConfigureAwait(false);

        FailPendingSends(new ObjectDisposedException(nameof(OfdmFmStation)));
        Task drained;
        bool sendsQuiescent;
        int drainTarget = onTransmitThread ? 1 : 0;
        lock (_sendGate)
        {
            _sendsDrainTarget = drainTarget;
            sendsQuiescent = _sendsInFlight <= drainTarget;
            drained = sendsQuiescent
                ? Task.CompletedTask
                : (_sendsDrained ??= new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        if (!drained.IsCompleted)
        {
            try
            {
                await drained.WaitAsync(TimeSpan.FromSeconds(2), _time).ConfigureAwait(false);
                sendsQuiescent = true;
            }
            catch (TimeoutException)
            {
                sendsQuiescent = false;
                QueueLog("ofdm-fm: a send did not finish within 2 s while stopping");
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                sendsQuiescent = false;
                QueueLog($"ofdm-fm: waiting for sends failed - {e.Message}");
            }
        }

        if (_traceHost is not null && _traceHandler is not null)
        {
            _traceHost.Trace -= _traceHandler;
            _traceHost = null;
            _traceHandler = null;
        }

        try
        {
            if (_ownedModem is not null)
            {
                try
                {
                    await Task.Run(_ownedModem.Dispose).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    QueueLog($"ofdm-fm: modem dispose failed - {e.Message}");
                }
            }

            FailPendingSends(new ObjectDisposedException(nameof(OfdmFmStation)));
            _modem.Received -= OnModemReceived;
            _modem.Transmitted -= OnModemTransmitted;
            _modem.Dropped -= OnModemDropped;
            _modem.Receiving -= OnModemReceiving;
            _modem.BurstFinished -= OnModemBurstFinished;
            _modem.ChannelBusy -= OnModemChannelBusy;
            _modem.LinkState -= OnModemLinkState;
            _channel.PttFailed -= OnPttFailed;
            _channel.TransmitRejected -= OnTransmitRejected;

            if (_radioCarrier is not null)
            {
                try
                {
                    await _radioCarrier.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    QueueLog($"carrier sense: dispose failed - {e.Message}");
                }
            }

            _received.Writer.TryComplete();
            await WaitDeliveryAsync(onDeliveryThread).ConfigureAwait(false);
            _logs.Writer.TryComplete();
            await WaitLogAsync(onLogThread).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                _device.Dispose();
            }
            finally
            {
                bool cleanupNow = false;
                lock (_sendGate)
                {
                    bool quiescent = sendsQuiescent || _sendsInFlight == 0;
                    if (quiescent)
                    {
                        if (!_sendResourcesDisposed)
                        {
                            _sendResourcesDisposed = true;
                            cleanupNow = true;
                        }
                    }
                    else
                    {
                        _deferredSendCleanup = true;
                    }
                }

                try
                {
                    if (cleanupNow)
                    {
                        await DisposeSendResourcesAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    _transmitterStop.Dispose();
                }
            }
        }
    }

    private async ValueTask DisposeSendResourcesAsync()
    {
        try
        {
            if (_frameLog is not null)
            {
                await _frameLog.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            QueueLog($"ofdm-fm: frame log dispose failed - {e.Message}");
        }
        finally
        {
            _transmit.Dispose();
        }
    }

    /// <summary>Throws when an OFDM-FM occupied-bandwidth cap is not one the modem accepts.</summary>
    public static void ValidateOccupiedBandwidth(double? khz)
    {
        if (khz is { } cap && (!double.IsFinite(cap) || cap < MinimumOccupiedBandwidthKhz))
        {
            throw new ArgumentOutOfRangeException(
                nameof(khz),
                $"OFDM-FM occupied bandwidth must be at least {MinimumOccupiedBandwidthKhz:0.0} kHz");
        }
    }

    private void Initialise(
        StationOptions options,
        IAudioDevice device,
        IPacketModem modem,
        SoundModemChannel channel,
        IDisposable? ownedModem,
        Action<LinkAddress>? addOwnAddress,
        FrameLogWriter? frameLog,
        TimeProvider time,
        Action<string>? log)
    {
        _options = options;
        _device = device;
        _modem = modem;
        _channel = channel;
        _ownedModem = ownedModem;
        _frameLog = frameLog;
        _time = time;
        _log = log;
        Callsign = options.Callsign;
        _deviceCanTransmit = device.CanTransmit;
        _ownAddress = LinkAddress.FromAscii(Callsign);
        _configuredPeer = options.Correspondent;
        if (!_deviceCanTransmit)
        {
            _channel.ReceiveOnlyReason = $"'{device.Name}' is receive only";
        }

        addOwnAddress?.Invoke(_ownAddress);
        _modem.Received += OnModemReceived;
        _modem.Transmitted += OnModemTransmitted;
        _modem.Dropped += OnModemDropped;
        _modem.Receiving += OnModemReceiving;
        _modem.BurstFinished += OnModemBurstFinished;
        _modem.ChannelBusy += OnModemChannelBusy;
        _modem.LinkState += OnModemLinkState;
        _channel.PttFailed += OnPttFailed;
        _channel.TransmitRejected += OnTransmitRejected;
        _logPump = LogLoopAsync();
    }

    private static StationOptions Normalise(StationOptions options)
    {
        var link = new LinkFrame(options.Callsign, LinkFrameType.Hello, 0);
        string? correspondent = null;
        if (!string.IsNullOrWhiteSpace(options.Correspondent))
        {
            var addressed = new LinkFrame(
                link.Source, LinkFrameType.Hello, 0, destination: options.Correspondent);
            correspondent = addressed.Destination;
            _ = LinkAddress.FromAscii(correspondent);
        }

        return options with { Callsign = link.Source, Correspondent = correspondent };
    }

    private static void ValidateDevice(IAudioDevice device)
    {
        if (device.SampleRate != SampleRate)
        {
            throw new ArgumentException(
                $"ofdm-fm runs at {SampleRate} Hz and device '{device.Name}' at "
                + $"{device.SampleRate} Hz - nothing would decode",
                nameof(device));
        }

        if (device.CanTransmit && device is not IChannelAudioDevice)
        {
            throw new ArgumentException(
                $"device '{device.Name}' cannot host the OFDM-FM transmitter loop",
                nameof(device));
        }
    }

    private static string BaseCallsign(string callsign)
    {
        int dash = callsign.IndexOf('-', StringComparison.Ordinal);
        return dash > 0 ? callsign[..dash] : callsign;
    }

    private async Task RunTransmitterLoopAsync(IChannelAudioDevice channelDevice)
    {
        try
        {
            await channelDevice.RunTransmitterAsync(_channel, _transmitterStop.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_transmitterStop.IsCancellationRequested)
        {
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            HandleTransmitterFault(e);
            QueueLog($"ofdm-fm: transmitter stopped - {e.Message}");
        }
    }

    private void RollBackStart(Exception reason)
    {
        List<(long Tag, TaskCompletionSource<TransmittedEvent> Completion)> pending = [];
        lock (_sendGate)
        {
            _rolledBack = true;
            lock (_waitingLock)
            {
                foreach ((long tag, TaskCompletionSource<TransmittedEvent> completion) in _waiting)
                {
                    pending.Add((tag, completion));
                }

                _waiting.Clear();
            }
        }

        foreach ((long tag, TaskCompletionSource<TransmittedEvent> completion) in pending)
        {
            CancelTag(tag);
            completion.TrySetException(reason);
        }
    }

    private void HandleTransmitterFault(Exception fault)
    {
        List<(long Tag, TaskCompletionSource<TransmittedEvent> Completion)> pending = [];
        lock (_sendGate)
        {
            _transmitterFault = fault;
            lock (_waitingLock)
            {
                foreach ((long tag, TaskCompletionSource<TransmittedEvent> completion) in _waiting)
                {
                    pending.Add((tag, completion));
                }

                _waiting.Clear();
            }
        }

        foreach ((long tag, TaskCompletionSource<TransmittedEvent> completion) in pending)
        {
            CancelTag(tag);
            completion.TrySetException(new InvalidOperationException(
                $"the OFDM-FM transmitter has stopped: {fault.Message}", fault));
        }
    }

    private void WaitFinished(Task task)
    {
        try
        {
            task.WaitAsync(TimeSpan.FromSeconds(2), _time).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _ = e;
        }
    }

    private async Task StopTransmitterAsync()
    {
        try
        {
            await _transmitter.WaitAsync(TimeSpan.FromSeconds(2), _time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            QueueLog("ofdm-fm: transmitter did not stop within 2 s; closing the device");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            QueueLog($"ofdm-fm: transmitter stopped - {e.Message}");
        }
    }

    private async Task WaitDeliveryAsync(bool onDeliveryThread)
    {
        if (onDeliveryThread)
        {
            return;
        }

        try
        {
            await _delivery.WaitAsync(TimeSpan.FromSeconds(2), _time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            QueueLog("ofdm-fm: receive delivery did not stop within 2 s");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            QueueLog($"ofdm-fm: receive delivery stopped - {e.Message}");
        }
    }

    private async Task WaitLogAsync(bool onLogThread)
    {
        if (onLogThread)
        {
            return;
        }

        try
        {
            await _logPump.WaitAsync(TimeSpan.FromSeconds(2), _time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A blocked log writer must not hold up teardown.
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _ = e;
        }
    }

    private void OnDevicePttChanged(bool keyed)
    {
        Action<bool>? handlers = TransmittingChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (Delegate subscriber in handlers.GetInvocationList())
        {
            try
            {
                ((Action<bool>)subscriber)(keyed);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                _ = e;
            }
        }
    }

    private void OnSamples(float[] samples)
    {
        if (_disposed)
        {
            return;
        }

        _audioCarrier?.Process(samples);
        if (!_device.Ptt)
        {
            Action<ReadOnlyMemory<float>>? monitor = ReceiveAudio;
            if (monitor is not null)
            {
                try
                {
                    monitor(new ReadOnlyMemory<float>(samples));
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    _ = e;
                }
            }
        }

        _channel.ProcessReceive(samples);
    }

    private void OnModemReceived(ReceivedEvent e)
    {
        if (_disposed || e.Protocol != LinkProtocol.Ax25Frame)
        {
            return;
        }

        byte[] frame = e.Datagram.ToArray();
        // The host's quality figure is not an SNR on the band-tracker scale; leave SnrDb null as
        // pdn-soundmodem's own frame port and pdn-win do.
        var quality = new FrameQuality(ModeName, frame.Length, CorrectedBytes: null, CrcValid: true);
        if (!_received.Writer.TryWrite((frame, quality))
            && Interlocked.Exchange(ref _receiveDroppedNoticed, 1) == 0)
        {
            QueueLog("ofdm-fm: receive queue is full - a frame was dropped");
        }
    }

    private void OnModemTransmitted(TransmittedEvent e)
    {
        CompleteWaiting(e.Tag.Value, completion =>
        {
            if (e.RateBitsPerSecond > 0)
            {
                _lastRateBitsPerSecond = e.RateBitsPerSecond;
            }

            completion.TrySetResult(e);
        });
    }

    private void OnModemDropped(DroppedEvent e)
    {
        CompleteWaiting(e.Tag.Value, completion =>
            completion.TrySetException(new InvalidOperationException(
                $"the modem dropped the frame: {e.Reason}")));
    }

    private void CompleteWaiting(
        long tag, Action<TaskCompletionSource<TransmittedEvent>> complete)
    {
        TaskCompletionSource<TransmittedEvent>? completion;
        lock (_waitingLock)
        {
            if (!_waiting.Remove(tag, out completion))
            {
                return;
            }

            complete(completion);
        }
    }

    private bool RemoveWaiting(long tag)
    {
        lock (_waitingLock)
        {
            return _waiting.Remove(tag);
        }
    }

    private void CancelTag(long tag)
    {
        try
        {
            _modem.Cancel(new HostTag(tag));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            QueueLog($"ofdm-fm: cancelling a datagram failed - {e.Message}");
        }
    }

    private void FailPendingSends(Exception reason)
    {
        List<(long Tag, TaskCompletionSource<TransmittedEvent> Completion)> pending = [];
        lock (_waitingLock)
        {
            foreach ((long tag, TaskCompletionSource<TransmittedEvent> completion) in _waiting)
            {
                pending.Add((tag, completion));
            }

            _waiting.Clear();
        }

        foreach ((long tag, TaskCompletionSource<TransmittedEvent> completion) in pending)
        {
            CancelTag(tag);
            completion.TrySetException(reason);
        }
    }

    private void OnModemReceiving(ReceivingEvent e) => Interlocked.Increment(ref _brackets);

    private void OnModemBurstFinished(BurstFinishedEvent e)
    {
        if (Interlocked.Decrement(ref _brackets) < 0)
        {
            Interlocked.Exchange(ref _brackets, 0);
        }
    }

    private void OnModemChannelBusy(ChannelBusyEvent e) =>
        Volatile.Write(ref _modemBusy, e.Busy ? 1 : 0);

    private void OnModemLinkState(LinkStateEvent e)
    {
        if (_disposed)
        {
            return;
        }

        if (e.RateBitsPerSecond is double rate && rate > 0)
        {
            lock (_waitingLock)
            {
                _lastRateBitsPerSecond = rate;
            }
        }

        _diagnostics?.LinkState(e);
    }

    private void OnPttFailed(Exception failure) =>
        QueueLog($"ofdm-fm: PTT failed - {failure.Message}");

    private void OnTransmitRejected(int subChannel, byte[] frame, Exception failure) =>
        QueueLog($"ofdm-fm: frame not sent - {failure.Message}");

    private void QueueLog(string line)
    {
        _logs.Writer.TryWrite(line);
    }

    private async Task LogLoopAsync()
    {
        try
        {
            await foreach (string line in _logs.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                Action<string>? log = _log;
                if (log is null)
                {
                    continue;
                }

                Volatile.Write(ref _logHandlerThread, Environment.CurrentManagedThreadId);
                try
                {
                    log(line);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    _ = e;
                }
                finally
                {
                    Volatile.Write(ref _logHandlerThread, 0);
                }
            }
        }
        catch (Exception)
        {
            // The channel was completed or the station is being torn down.
        }
    }

    private void DispatchRawFrame(byte[] frame, FrameQuality quality)
    {
        Action<byte[], FrameQuality>? handlers = RawFrameReceived;
        if (handlers is null)
        {
            return;
        }

        foreach (Delegate subscriber in handlers.GetInvocationList())
        {
            try
            {
                ((Action<byte[], FrameQuality>)subscriber)(frame, quality);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                QueueLog($"ofdm-fm: raw frame handler failed - {e.Message}");
            }
        }
    }

    private void DispatchFrame(LinkFrame frame, FrameQuality quality)
    {
        Action<LinkFrame, FrameQuality>? handlers = FrameReceived;
        if (handlers is null)
        {
            return;
        }

        foreach (Delegate subscriber in handlers.GetInvocationList())
        {
            try
            {
                ((Action<LinkFrame, FrameQuality>)subscriber)(frame, quality);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                QueueLog($"ofdm-fm: frame handler failed - {e.Message}");
            }
        }
    }

    private async Task DeliveryLoopAsync()
    {
        try
        {
            await foreach ((byte[] frame, FrameQuality quality) in _received.Reader.ReadAllAsync()
                               .ConfigureAwait(false))
            {
                if (_disposed)
                {
                    return;
                }

                bool ours = LinkFrame.TryDecode(frame, out LinkFrame? link);
                if (ours && link is not null
                    && !string.Equals(link.Source, Callsign, StringComparison.Ordinal)
                    && _configuredPeer is null)
                {
                    _ = Interlocked.CompareExchange(ref _learnedPeer, link.Source, null);
                }

                try
                {
                    _frameLog?.Record(_options.SubChannel, frame, quality, null, _options.RfHz);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    QueueLog($"ofdm-fm: frame log failed - {e.Message}");
                }

                Volatile.Write(ref _deliveryHandlerThread, Environment.CurrentManagedThreadId);
                try
                {
                    DispatchRawFrame(frame, quality);
                    if (ours && link is not null && !_disposed)
                    {
                        DispatchFrame(link, quality);
                    }
                }
                finally
                {
                    Volatile.Write(ref _deliveryHandlerThread, 0);
                }
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            QueueLog($"ofdm-fm: receive delivery stopped - {e.Message}");
        }
    }
}
