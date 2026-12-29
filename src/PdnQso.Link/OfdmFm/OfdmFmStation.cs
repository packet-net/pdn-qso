using System.Threading.Channels;
using Packet.ModemHost;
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
/// up to <see cref="MaxAx25FrameBytes"/> bytes always fits. That is the frame ceiling this
/// station advertises, so chat lines, file blocks and Perf payloads can be capped before a send
/// the modem would refuse.
/// </para>
/// </remarks>
public sealed class OfdmFmStation : IStation, IAirTimeSource, IStationFrameLimit
{
    /// <summary>The mode name pdn-soundmodem gives this station.</summary>
    public const string ModeName = OfdmFmFramePort.ModeName;

    /// <summary>The fixed DSP rate of the adaptive OFDM-FM modem.</summary>
    public const int SampleRate = 48_000;

    /// <summary>
    /// The largest whole AX.25 frame that always fits one first-contact burst. The modem can
    /// carry more at faster formats, but this is the floor that needs no link-state query.
    /// </summary>
    public const int MaxAx25FrameBytes = 342;

    /// <summary>The largest link-protocol payload that fits <see cref="MaxAx25FrameBytes"/>.</summary>
    public const int MaxLinkPayloadBytes =
        MaxAx25FrameBytes - LinkFrame.HeaderLength - LinkFrame.InfoHeaderLength;

    /// <summary>The default occupied-bandwidth cap in kHz: 11 kHz suits a 12.5 kHz FM channel.</summary>
    public const double DefaultOccupiedBandwidthKhz = 11;

    /// <summary>What the operator is told when an OFDM-FM station starts.</summary>
    public const string Guidance =
        "ofdm-fm: the modem owns channel access; TXDELAY, persistence and slot time do not apply. "
        + "Keep the squelch open with receiver hiss around -24 dBFS rms; the modem identifies in band "
        + "and the Ident settings do not apply.";

    /// <summary>The narrowest occupied-bandwidth cap the modem accepts, in kHz.</summary>
    public static double MinimumOccupiedBandwidthKhz => M0LTE.OfdmFm.Station.MinimumOccupiedBandwidthKhz;

    private const int ReceiveQueueLimit = 1024;

    private StationOptions _options = null!;
    private IAudioDevice _device = null!;
    private IPacketModem _modem = null!;
    private SoundModemChannel _channel = null!;
    private IDisposable? _ownedModem;
    private FrameLogWriter? _frameLog;
    private Action<string>? _log;
    private readonly SemaphoreSlim _transmit = new(1, 1);
    private readonly object _waitingLock = new();
    private readonly Dictionary<long, TaskCompletionSource<TransmittedEvent>> _waiting = [];
    private readonly Channel<(byte[] Frame, FrameQuality Quality)> _received =
        System.Threading.Channels.Channel.CreateBounded<(byte[], FrameQuality)>(
            new BoundedChannelOptions(ReceiveQueueLimit)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait,
            });
    private readonly CancellationTokenSource _transmitterStop = new();
    private LinkAddress _ownAddress;
    private string? _configuredPeer;
    private long _nextTag;
    private long _lastRateBitsPerSecond = (long)M0LTE.OfdmFm.StandardFormats.Rate(M0LTE.OfdmFm.StandardFormats.FirstContact);
    private int _brackets;
    private int _receiveDroppedNoticed;
    private volatile string? _learnedPeer;
    private Task _delivery = Task.CompletedTask;
    private Task _transmitter = Task.CompletedTask;
    private bool _started;
    private bool _disposed;

    /// <summary>Builds a station over a device and the real pdn-soundmodem OFDM-FM host.</summary>
    /// <param name="options">Callsign, optional configured correspondent and frame-log metadata.</param>
    /// <param name="device">The radio audio and PTT. The station owns it and disposes it.</param>
    /// <param name="occupiedBandwidthKhz">The ITU occupied-bandwidth cap in kHz, or null for no
    /// cap.</param>
    /// <param name="stateDirectory">Where the identification note is kept, or null for none.</param>
    /// <param name="frameLog">Where to record every frame heard and sent; null for no log.</param>
    /// <param name="timeProvider">Clock for the host's timers; the system clock when omitted.</param>
    /// <param name="log">Where the host's notices go.</param>
    public OfdmFmStation(
        StationOptions options,
        IAudioDevice device,
        double? occupiedBandwidthKhz = DefaultOccupiedBandwidthKhz,
        string? stateDirectory = null,
        FrameLogWriter? frameLog = null,
        TimeProvider? timeProvider = null,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(device);
        options = Normalise(options);
        ValidateDevice(device);
        ValidateOccupiedBandwidth(occupiedBandwidthKhz);

        TimeProvider time = timeProvider ?? TimeProvider.System;
        string identity = BaseCallsign(options.Callsign);
        var channel = new SoundModemChannel(SampleRate, time, audioFallback: true);
        OfdmFmStationHost? host = null;
        try
        {
            IdentificationNote? note = null;
            if (!string.IsNullOrWhiteSpace(stateDirectory))
            {
                string path = Path.Combine(
                    stateDirectory, "ofdm-fm", IdentificationNote.FileName(identity, device.Name));
                note = new IdentificationNote(
                    path, time, line => log?.Invoke("ofdm-fm: " + line));
            }

            host = new OfdmFmStationHost(channel, new Random(), new OfdmFmStationHostOptions
            {
                TimeProvider = time,
                // In-band identification only: pdn-qso never keys unsolicited audible Morse.
                MorseIdentificationInterval = TimeSpan.Zero,
                LastIdentification = note?.Read(),
                OccupiedBandwidthKhz = occupiedBandwidthKhz,
            });
            host.Notice += line => log?.Invoke("ofdm-fm: " + line);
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

            Initialise(
                options, device, host, channel, host, host.AddOwnAddress, frameLog, log);
        }
        catch
        {
            host?.Dispose();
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

        Initialise(
            options, device, modem, channel, ownedModem, addOwnAddress: null, frameLog, log);
    }

    /// <summary>Whether <paramref name="mode"/> names the adaptive OFDM-FM station.</summary>
    public static bool IsMode(string? mode) =>
        string.Equals(mode?.Trim(), ModeName, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public string Callsign { get; private set; } = "";

    /// <inheritdoc />
    public string Mode => ModeName;

    /// <inheritdoc />
    public string DeviceName => _device.Name;

    /// <inheritdoc />
    public bool CanTransmit { get; private set; }

    /// <inheritdoc />
    public bool Busy => _channel.ChannelBusy || Volatile.Read(ref _brackets) > 0;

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
        if (_started)
        {
            return;
        }

        _started = true;
        _device.SamplesReceived += OnSamples;
        _delivery = DeliveryLoopAsync();
        if (CanTransmit && _device is IChannelAudioDevice channelDevice)
        {
            _transmitter = RunTransmitterLoopAsync(channelDevice);
        }

        _device.Start();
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
        if (!CanTransmit)
        {
            throw new InvalidOperationException(
                $"'{DeviceName}' is locked to receive only - this station cannot transmit");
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

        byte[]? transmitted = null;
        await _transmit.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long tagValue = Interlocked.Increment(ref _nextTag);
            if (tagValue == 0)
            {
                tagValue = Interlocked.Increment(ref _nextTag);
            }

            var tag = new HostTag(tagValue);
            var completion = new TaskCompletionSource<TransmittedEvent>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_waitingLock)
            {
                _waiting[tagValue] = completion;
            }

            string? peer = _configuredPeer ?? _learnedPeer;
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
                RemoveWaiting(tagValue);
                _modem.Cancel(tag);
                throw;
            }
            catch
            {
                RemoveWaiting(tagValue);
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

        _ = LinkFrame.TryDecode(transmitted, out LinkFrame? link);
        FrameTransmitted?.Invoke(link, transmitted);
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
            rate = M0LTE.OfdmFm.StandardFormats.Rate(M0LTE.OfdmFm.StandardFormats.FirstContact);
        }

        double seconds = ax25FrameBytes * 8.0 / rate + 0.14;
        return TimeSpan.FromSeconds(Math.Max(0.05, seconds));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_started)
        {
            _device.SamplesReceived -= OnSamples;
        }

        _modem.Received -= OnModemReceived;
        _modem.Transmitted -= OnModemTransmitted;
        _modem.Dropped -= OnModemDropped;
        _modem.Receiving -= OnModemReceiving;
        _modem.BurstFinished -= OnModemBurstFinished;

        await _transmitterStop.CancelAsync().ConfigureAwait(false);
        try
        {
            await _transmitter.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _log?.Invoke($"ofdm-fm: transmitter stopped - {e.Message}");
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
                    _log?.Invoke($"ofdm-fm: modem dispose failed - {e.Message}");
                }
            }

            _received.Writer.TryComplete();
            try
            {
                await _delivery.ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                _log?.Invoke($"ofdm-fm: receive delivery stopped - {e.Message}");
            }

            lock (_waitingLock)
            {
                foreach (TaskCompletionSource<TransmittedEvent> pending in _waiting.Values)
                {
                    pending.TrySetException(new ObjectDisposedException(nameof(OfdmFmStation)));
                }

                _waiting.Clear();
            }
        }
        finally
        {
            try
            {
                _device.Dispose();
            }
            finally
            {
                try
                {
                    if (_frameLog is not null)
                    {
                        await _frameLog.DisposeAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    _transmitterStop.Dispose();
                    _transmit.Dispose();
                }
            }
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
        Action<string>? log)
    {
        _options = options;
        _device = device;
        _modem = modem;
        _channel = channel;
        _ownedModem = ownedModem;
        _frameLog = frameLog;
        _log = log;
        Callsign = options.Callsign;
        CanTransmit = device.CanTransmit;
        _ownAddress = LinkAddress.FromAscii(Callsign);
        _configuredPeer = options.Correspondent;
        if (!CanTransmit)
        {
            _channel.ReceiveOnlyReason = $"'{device.Name}' is receive only";
        }

        addOwnAddress?.Invoke(_ownAddress);
        _modem.Received += OnModemReceived;
        _modem.Transmitted += OnModemTransmitted;
        _modem.Dropped += OnModemDropped;
        _modem.Receiving += OnModemReceiving;
        _modem.BurstFinished += OnModemBurstFinished;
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
            _log?.Invoke($"ofdm-fm: transmitter stopped - {e.Message}");
        }
    }

    private void OnSamples(float[] samples)
    {
        if (_disposed)
        {
            return;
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
        var quality = new FrameQuality(
            ModeName, frame.Length, CorrectedBytes: null, CrcValid: true, SnrDb: e.QualityDb);
        if (!_received.Writer.TryWrite((frame, quality))
            && Interlocked.Exchange(ref _receiveDroppedNoticed, 1) == 0)
        {
            _log?.Invoke("ofdm-fm: receive queue is full - a frame was dropped");
        }
    }

    private void OnModemTransmitted(TransmittedEvent e)
    {
        CompleteWaiting(e.Tag.Value, completion =>
        {
            if (e.RateBitsPerSecond > 0)
            {
                _lastRateBitsPerSecond = (long)Math.Round(e.RateBitsPerSecond);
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

    private void RemoveWaiting(long tag)
    {
        lock (_waitingLock)
        {
            _waiting.Remove(tag);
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
                    && !string.Equals(link.Source, Callsign, StringComparison.Ordinal))
                {
                    if (_configuredPeer is null)
                    {
                        _learnedPeer = link.Source;
                    }
                }

                _frameLog?.Record(_options.SubChannel, frame, quality, null, _options.RfHz);
                try
                {
                    RawFrameReceived?.Invoke(frame, quality);
                    if (ours && link is not null)
                    {
                        FrameReceived?.Invoke(link, quality);
                    }
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    _log?.Invoke($"ofdm-fm: frame handler failed - {e.Message}");
                }
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _log?.Invoke($"ofdm-fm: receive delivery stopped - {e.Message}");
        }
    }
}
