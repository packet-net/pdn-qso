using Packet.ModemHost;
using Packet.SoundModem.Modems;
using PdnQso.Link.Devices;
using PdnQso.Link.Logging;

namespace PdnQso.Link.Mhi;

/// <summary>
/// A station whose modem speaks the Modem Host Interface (MHI) through Packet.ModemHost.
/// </summary>
/// <remarks>
/// The station owns the transmit queue and the channel gate exactly as the audio and Tait
/// stations do, but its modem side is <see cref="IPacketModem"/>: whole AX.25 frames go out as
/// protocol 0 datagrams and received datagrams return as raw frames. There is no local
/// <see cref="IModem"/>, so <see cref="Modem"/> is null and Perf uses
/// <see cref="EstimateAirTime"/>.
/// </remarks>
public sealed class MhiStation : IStation, IAirTimeSource, IStationFrameLimit
{
    private readonly StationOptions _options;
    private readonly IPacketModem _modem;
    private readonly string _deviceName;
    private readonly string _mode;
    private readonly FrameLogWriter? _frameLog;
    private readonly TimeProvider _time;
    private readonly int _maxFrameBytes;
    private readonly int _bitRateBps;
    private readonly SemaphoreSlim _transmit = new(1, 1);
    private readonly object _waitingLock = new();
    private readonly Dictionary<long, TaskCompletionSource<TransmittedEvent>> _waiting = [];
    private long _nextTag;
    private volatile bool _transmitting;
    private volatile bool _busy;
    private bool _started;
    private bool _disposed;

    /// <summary>Builds a station over an already connected MHI modem.</summary>
    /// <param name="options">Callsign and channel patience.</param>
    /// <param name="modem">The modem; the station owns it and disposes it.</param>
    /// <param name="mode">The over-air mode, e.g. <c>qpsk600</c>.</param>
    /// <param name="deviceName">Where the modem is, for the status bar and log.</param>
    /// <param name="canTransmit">False to lock the transmitter out.</param>
    /// <param name="frameLog">Where to record every frame; null for no log.</param>
    /// <param name="timeProvider">Clock for the busy wait.</param>
    /// <param name="maxFrameBytes">Largest AX.25 frame the modem carries.</param>
    /// <param name="bitRateBps">The modem's bit rate, for the Perf air-time estimate.</param>
    public MhiStation(
        StationOptions options, IPacketModem modem, string mode, string deviceName, bool canTransmit = true,
        FrameLogWriter? frameLog = null, TimeProvider? timeProvider = null,
        int maxFrameBytes = MhiWire.MaxDatagram, int bitRateBps = 1_200)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(modem);
        ArgumentException.ThrowIfNullOrWhiteSpace(mode);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFrameBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bitRateBps);
        _options = options;
        _modem = modem;
        _mode = mode;
        _deviceName = deviceName;
        CanTransmit = canTransmit;
        _frameLog = frameLog;
        _time = timeProvider ?? TimeProvider.System;
        _maxFrameBytes = maxFrameBytes;
        _bitRateBps = bitRateBps;
        Callsign = new LinkFrame(options.Callsign, LinkFrameType.Hello, 0).Source;
    }

    /// <summary>Opens a serial MHI modem and builds a station over it.</summary>
    /// <param name="options">Callsign and channel patience.</param>
    /// <param name="mode">The over-air mode the firmware image runs, e.g. <c>qpsk600</c>.</param>
    /// <param name="settings">Serial port and rate.</param>
    /// <param name="canTransmit">False to lock the transmitter out.</param>
    /// <param name="frameLog">Where to record every frame; null for no log.</param>
    /// <param name="timeProvider">Clock for the station's waits; the system clock when omitted.</param>
    /// <param name="cancellationToken">Cancels the open before the port is touched.</param>
    public static async Task<MhiStation> OpenAsync(
        StationOptions options, string mode, MhiSettings settings, bool canTransmit = true,
        FrameLogWriter? frameLog = null, TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(mode);
        ArgumentNullException.ThrowIfNull(settings);
        MhiModem modem = await MhiModem
            .OpenAsync(
                settings.PortName, settings.BaudRate, timeProvider, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            string identityCall = new LinkFrame(
                options.Callsign, LinkFrameType.Hello, 0).Source;
            IdentityResult identity = modem.SetIdentity(identityCall);
            if (identity != IdentityResult.Accepted)
            {
                throw new InvalidOperationException(
                    identity == IdentityResult.Different
                        ? $"the modem at {settings.PortName} is already set to another callsign; "
                          + "use that callsign or reset the board"
                        : $"'{identityCall}' is not a valid MHI identity");
            }

            return new MhiStation(
                options, modem, mode, $"mhi:{settings.PortName}", canTransmit, frameLog,
                timeProvider, maxFrameBytes: modem.MaxDatagramBytes, bitRateBps: modem.BitRateBps);
        }
        catch
        {
            modem.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public string Callsign { get; }

    /// <inheritdoc />
    public string Mode => _mode;

    /// <inheritdoc />
    public string DeviceName => _deviceName;

    /// <inheritdoc />
    public bool CanTransmit { get; }

    /// <inheritdoc />
    public bool Busy => _busy;

    /// <inheritdoc />
    public bool Transmitting => _transmitting;

    /// <inheritdoc />
    public IPowerControl Power => NoPowerControl.Instance;

    /// <inheritdoc />
    public IModem? Modem => null;

    /// <summary>The largest frame this station can send.</summary>
    public int MaxFrameBytes => _maxFrameBytes;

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
        _modem.Received += OnReceived;
        _modem.Transmitted += OnTransmitted;
        _modem.Dropped += OnDropped;
        _modem.ChannelBusy += OnChannelBusy;
        if (_modem is IModemLifetime lifetime)
        {
            lifetime.Closed += OnClosed;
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
    public async Task SendRawAsync(ReadOnlyMemory<byte> ax25Frame, CancellationToken cancellationToken = default)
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

        if (ax25Frame.Length > _maxFrameBytes)
        {
            throw new ArgumentException(
                $"the frame is {ax25Frame.Length} bytes and {Mode} carries at most {_maxFrameBytes}",
                nameof(ax25Frame));
        }

        byte[]? transmitted = null;
        await _transmit.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WaitForClearChannelAsync(cancellationToken).ConfigureAwait(false);

            (LinkAddress to, LinkAddress from) = AddressesFrom(ax25Frame.Span);
            long tagValue = Interlocked.Increment(ref _nextTag) & 0xFFFFFFFFL;
            if (tagValue == 0)
            {
                tagValue = Interlocked.Increment(ref _nextTag) & 0xFFFFFFFFL;
            }

            var tag = new HostTag(tagValue);
            var completion = new TaskCompletionSource<TransmittedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_waitingLock)
            {
                _waiting[tag.Value] = completion;
            }

            _transmitting = true;
            SendResult result;
            try
            {
                result = _modem.Send(
                    ax25Frame, to, from, LinkProtocol.Ax25Frame, tag,
                    reportWanted: false, priority: SendPriority.Ordinary);
            }
            catch
            {
                lock (_waitingLock)
                {
                    _waiting.Remove(tag.Value);
                }

                _transmitting = false;
                throw;
            }

            if (result != SendResult.Accepted)
            {
                lock (_waitingLock)
                {
                    _waiting.Remove(tag.Value);
                }

                _transmitting = false;
                throw result switch
                {
                    SendResult.TooLarge => new ArgumentException(
                        $"the frame is {ax25Frame.Length} bytes and {Mode} carries at most {_maxFrameBytes}",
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
            catch
            {
                lock (_waitingLock)
                {
                    _waiting.Remove(tag.Value);
                }

                throw;
            }
            finally
            {
                _transmitting = false;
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
    public TimeSpan EstimateAirTime(int ax25FrameBytes)
    {
        double seconds = (ax25FrameBytes + 16) * 8.0 / _bitRateBps + 0.05;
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
            _modem.Received -= OnReceived;
            _modem.Transmitted -= OnTransmitted;
            _modem.Dropped -= OnDropped;
            _modem.ChannelBusy -= OnChannelBusy;
            if (_modem is IModemLifetime lifetime)
            {
                lifetime.Closed -= OnClosed;
            }
        }

        lock (_waitingLock)
        {
            foreach (TaskCompletionSource<TransmittedEvent> pending in _waiting.Values)
            {
                pending.TrySetCanceled();
            }

            _waiting.Clear();
        }

        if (_modem is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        }
        else if (_modem is IDisposable disposable)
        {
            disposable.Dispose();
        }

        _transmit.Dispose();
        if (_frameLog is not null)
        {
            await _frameLog.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task WaitForClearChannelAsync(CancellationToken cancellationToken)
    {
        if (!_busy)
        {
            return;
        }

        DateTimeOffset deadline = _time.GetUtcNow() + _options.BusyWaitTimeout;
        while (_busy)
        {
            if (_time.GetUtcNow() >= deadline)
            {
                throw new TimeoutException(
                    $"the channel was still busy after {_options.BusyWaitTimeout.TotalSeconds:0.#} s "
                    + "- this frame was not sent");
            }

            await Task.Delay(_options.BusyPollInterval, _time, cancellationToken).ConfigureAwait(false);
        }
    }

    private (LinkAddress To, LinkAddress From) AddressesFrom(ReadOnlySpan<byte> ax25Frame)
    {
        LinkAddress from = LinkAddress.FromAscii(Callsign);
        if (ax25Frame.Length >= 14
            && TryReadAddress(ax25Frame[..7], out string destination)
            && TryReadAddress(ax25Frame.Slice(7, 7), out string source))
        {
            return (LinkAddress.FromAscii(destination), LinkAddress.FromAscii(source));
        }

        return (LinkAddress.Everyone, from);
    }

    private static bool TryReadAddress(ReadOnlySpan<byte> field, out string address)
    {
        Span<char> chars = stackalloc char[6];
        for (int i = 0; i < 6; i++)
        {
            char c = (char)((field[i] >> 1) & 0x7F);
            if (c != ' ' && !(c is (>= 'A' and <= 'Z') or (>= '0' and <= '9')))
            {
                address = "";
                return false;
            }

            chars[i] = c == ' ' ? '\0' : c;
        }

        int length = 0;
        while (length < 6 && chars[length] != '\0')
        {
            length++;
        }

        if (length == 0)
        {
            address = "";
            return false;
        }

        int ssid = (field[6] >> 1) & 0x0F;
        address = ssid == 0
            ? new string(chars[..length])
            : $"{new string(chars[..length])}-{ssid}";
        return true;
    }

    private void OnTransmitted(TransmittedEvent evt)
    {
        TaskCompletionSource<TransmittedEvent>? waiter;
        lock (_waitingLock)
        {
            if (!_waiting.Remove(evt.Tag.Value, out waiter))
            {
                return;
            }
        }

        waiter.TrySetResult(evt);
    }

    private void OnDropped(DroppedEvent evt)
    {
        TaskCompletionSource<TransmittedEvent>? waiter;
        lock (_waitingLock)
        {
            if (!_waiting.Remove(evt.Tag.Value, out waiter))
            {
                return;
            }
        }

        waiter.TrySetException(new InvalidOperationException($"transmission dropped: {evt.Reason}"));
    }

    private void OnClosed()
    {
        lock (_waitingLock)
        {
            foreach (TaskCompletionSource<TransmittedEvent> pending in _waiting.Values)
            {
                pending.TrySetException(new InvalidOperationException("transmission dropped: LinkClosed"));
            }

            _waiting.Clear();
        }
    }

    private void OnChannelBusy(ChannelBusyEvent evt)
    {
        _busy = evt.Busy;
    }

    private void OnReceived(ReceivedEvent evt)
    {
        if (_disposed)
        {
            return;
        }

        byte[] frame = evt.Datagram.ToArray();
        var quality = new FrameQuality(
            Mode, frame.Length, CorrectedBytes: null, CrcValid: null, SnrDb: evt.QualityDb);
        _frameLog?.Record(_options.SubChannel, frame, quality, null, _options.RfHz);
        RawFrameReceived?.Invoke(frame, quality);
        if (LinkFrame.TryDecode(frame, out LinkFrame? link))
        {
            FrameReceived?.Invoke(link, quality);
        }
    }
}
