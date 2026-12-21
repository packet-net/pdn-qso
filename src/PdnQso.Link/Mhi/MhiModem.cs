using System.Buffers.Binary;
using System.IO.Ports;
using System.Text;
using Packet.ModemHost;

namespace PdnQso.Link.Mhi;

/// <summary>
/// A modem speaking the version 2 serial Modem Host Interface (MHI) profile, seen through Packet.ModemHost.
/// </summary>
/// <remarks>
/// <para>
/// The wire profile is currently implemented by the NinoTNC native host firmware: COBS framed
/// messages with a CRC-16/X.25 and a stop-and-wait reliable request/response session. This
/// class turns it into the same <see cref="IPacketModem"/> contract that packet.net's other
/// MHI modems use, so a host does not need to know it is talking to a serial port.
/// </para>
/// <para>
/// Public calls are serialised by the driver. Events are raised on the serial reader thread,
/// outside the lock the public calls use, and never after <see cref="IModemLifetime.Closed"/>.
/// The wire tag is 32 bits; a wider <see cref="HostTag"/> is kept for the lifetime of the
/// datagram and matched back to its event by the low 32 bits.
/// </para>
/// </remarks>
public sealed class MhiModem : IPacketModem, IModemLifetime, IDisposable
{
    private readonly Stream _stream;
    private readonly IDisposable? _owner;
    private readonly TimeProvider _time;
    private readonly Thread _reader;
    private readonly object _writeLock = new();
    private readonly object _stateLock = new();
    private readonly object _requestLock = new();
    private readonly object _eventLock = new();
    private readonly ManualResetEventSlim _helloSeen = new(false);
    private readonly List<Outstanding> _outstanding = [];
    private readonly TimeSpan _helloTimeout;
    private ITimer? _heartbeat;
    private long _lastWriteTimestamp;
    private long _lastReceiveTimestamp;
    private int _leaseMs;
    private uint _nextWireTag;
    private ModemCapabilities _capabilities = ModemCapabilities.PlainModem;
    private uint _protocolFeatures;
    private uint _clockHz = 57_604;
    private int _ackTimeoutMs = 400;
    private int _maxDatagram = MhiWire.MaxDatagram;
    private ushort _nextHostSeq = 1;
    private ushort _expectedModemSeq = 1;
    private ushort _lastAckedModemSeq;
    private RequestState? _pendingRequest;
    private string? _identity;
    private string _modemName = "MHI modem";
    private string _modeName = "MHI modem";
    private string _firmwareVersion = "";
    private int _bitRateBps = 1_200;
    private volatile bool _closed;
    private volatile bool _disposed;
    private volatile bool _busy;
    private long _nextTag;
    private uint _pingToken;
    private long _nowSecondsBits;

    private MhiModem(
        Stream stream, IDisposable? owner, TimeProvider time, string clientName, TimeSpan helloTimeout)
    {
        _stream = stream;
        _owner = owner;
        _time = time;
        _helloTimeout = helloTimeout;
        _lastWriteTimestamp = time.GetTimestamp();
        _reader = new Thread(ReadLoop)
        {
            IsBackground = true,
            Name = "MHI modem reader",
        };
    }

    /// <summary>Opens a serial port and starts an MHI session.</summary>
    /// <param name="portName">The serial device, e.g. <c>/dev/ttyACM0</c>.</param>
    /// <param name="baud">Serial rate, 57600 unless the firmware profile says otherwise.</param>
    /// <param name="timeProvider">Clock for the lease heartbeat.</param>
    /// <param name="cancellationToken">Cancels the open before the port is touched.</param>
    public static Task<MhiModem> OpenAsync(
        string portName, int baud = 57_600, TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(baud);
        cancellationToken.ThrowIfCancellationRequested();

        var port = new SerialPort(portName, baud, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            ReadTimeout = SerialPort.InfiniteTimeout,
            WriteTimeout = 2_000,
        };
        port.Open();
        try
        {
            return Task.FromResult(Connect(port.BaseStream, port, timeProvider));
        }
        catch
        {
            port.Dispose();
            throw;
        }
    }

    /// <summary>Connects over an already open duplex byte stream.</summary>
    /// <param name="stream">The stream.</param>
    /// <param name="owner">An optional object disposed with the modem, such as the serial port.</param>
    /// <param name="timeProvider">Clock for the lease heartbeat.</param>
    /// <param name="clientName">Name sent in HELLO.</param>
    /// <param name="helloTimeout">How long to wait for HELLO_ACK.</param>
    public static MhiModem Connect(
        Stream stream, IDisposable? owner = null, TimeProvider? timeProvider = null,
        string clientName = "pdn-qso", TimeSpan? helloTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var modem = new MhiModem(
            stream, owner, timeProvider ?? TimeProvider.System, clientName,
            helloTimeout ?? TimeSpan.FromSeconds(3));
        modem._reader.Start();
        try
        {
            byte[] hello = MhiWire.EncodeHello(clientName);
            modem.WriteFrame(MhiWire.MsgHello, hello);
            if (!modem._helloSeen.Wait(modem._helloTimeout))
            {
                throw new TimeoutException("no HELLO_ACK from the MHI modem");
            }

            lock (modem._stateLock)
            {
                if (modem._closed)
                {
                    throw new InvalidOperationException("the MHI link closed during handshake");
                }
            }

            modem.QueryModeMetadataBestEffort();
            modem.StartHeartbeat();
            return modem;
        }
        catch
        {
            modem.Dispose();
            throw;
        }
    }

    /// <summary>What the modem said it can do in HELLO_ACK.</summary>
    public ModemCapabilities Capabilities => _capabilities;

    /// <inheritdoc />
    public double NowSeconds => BitConverter.Int64BitsToDouble(Interlocked.Read(ref _nowSecondsBits));

    /// <inheritdoc />
    public bool IsClosed
    {
        get
        {
            lock (_stateLock)
            {
                return _closed;
            }
        }
    }

    /// <summary>The modem name reported in HELLO_ACK.</summary>
    public string ModemName => _modemName;

    /// <summary>The mode description reported by metadata, or a fixed fallback.</summary>
    public string ModeName => _modeName;

    /// <summary>The bit rate reported by metadata, or 1200 when metadata was unavailable.</summary>
    public int BitRateBps => _bitRateBps;

    /// <summary>Firmware version string reported in HELLO_ACK.</summary>
    public string FirmwareVersion => _firmwareVersion;

    /// <summary>Largest datagram the modem will accept.</summary>
    public int MaxDatagramBytes => _maxDatagram;

    /// <summary>Negotiated protocol feature bits.</summary>
    public uint ProtocolFeatures => _protocolFeatures;

    /// <inheritdoc />
    public event Action<ReceivedEvent>? Received;

    /// <inheritdoc />
    public event Action<ReceivingEvent>? Receiving
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public event Action<BurstFinishedEvent>? BurstFinished
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public event Action<TransmittedEvent>? Transmitted;

    /// <inheritdoc />
    public event Action<DroppedEvent>? Dropped;

    /// <inheritdoc />
    public event Action<LinkStateEvent>? LinkState;

    /// <inheritdoc />
    public event Action<ChannelBusyEvent>? ChannelBusy;

    /// <inheritdoc />
    public event Action<PathReportEvent>? PathReport
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public event Action<BurstNotDecodedEvent>? BurstNotDecoded
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public event Action<CongestionEvent>? Congestion;

    /// <inheritdoc />
    public event Action<ChannelOccupancyEvent>? ChannelOccupancyReported;

    /// <inheritdoc />
    public event Action? Closed;

    /// <inheritdoc />
    public IdentityResult SetIdentity(string callsign)
    {
        ArgumentNullException.ThrowIfNull(callsign);
        if (!IsValidIdentity(callsign))
        {
            return IdentityResult.Invalid;
        }

        lock (_stateLock)
        {
            if (_closed)
            {
                throw new InvalidOperationException("modem closed");
            }

            if (_identity is not null)
            {
                return _identity == callsign ? IdentityResult.Accepted : IdentityResult.Different;
            }
        }

        byte[] response = Request(
            MhiWire.MsgSetIdentity, MhiWire.EncodeSetIdentity(callsign),
            MhiWire.MsgIdentityResponse);
        var reader = new WireReader(response);
        _ = reader.U16(); // corr_seq
        byte result = reader.U8();
        reader.RequireEnd();
        if (result == 0)
        {
            lock (_stateLock)
            {
                _identity = callsign;
            }

            return IdentityResult.Accepted;
        }

        return result == 1 ? IdentityResult.Invalid : IdentityResult.Different;
    }

    /// <inheritdoc />
    public SendResult Send(
        ReadOnlyMemory<byte> datagram, LinkAddress to, LinkAddress from, byte protocol,
        HostTag tag, bool reportWanted, SendPriority priority)
    {
        if (datagram.Length is < 1 or > ushort.MaxValue)
        {
            throw new ArgumentException("a datagram is 1 to 65535 bytes", nameof(datagram));
        }

        if (to.IsEmpty)
        {
            throw new ArgumentException("a to address is required", nameof(to));
        }

        if (from.IsEmpty || from.IsEveryone)
        {
            throw new ArgumentException("a from address must not be empty or Everyone", nameof(from));
        }

        lock (_stateLock)
        {
            if (_closed)
            {
                throw new InvalidOperationException("modem closed");
            }

            if (_identity is null)
            {
                return SendResult.NoIdentity;
            }
        }

        if (datagram.Length > _maxDatagram)
        {
            return SendResult.TooLarge;
        }

        lock (_requestLock)
        {
            Outstanding send;
            lock (_stateLock)
            {
                Outstanding existing = _outstanding.Find(entry => entry.Tag == tag);
                uint wireTag = existing.WireTag;
                if (wireTag == 0)
                {
                    do
                    {
                        wireTag = ++_nextWireTag;
                    }
                    while (wireTag == 0 || _outstanding.Exists(entry => entry.WireTag == wireTag));
                }

                send = new Outstanding(tag, wireTag);
            }

            byte[] payload = MhiWire.EncodeSend(
                datagram, to, from, send.WireTag, protocol,
                priority == SendPriority.Expedited, reportWanted);
            byte[] response = Request(MhiWire.MsgSend, payload, MhiWire.MsgSendResponse, send);
            var reader = new WireReader(response);
            _ = reader.U16();
            byte result = reader.U8();
            reader.RequireEnd();
            return result switch
            {
                0 => SendResult.Accepted,
                1 => SendResult.TooLarge,
                2 => SendResult.QueueFull,
                3 => SendResult.NoIdentity,
                _ => throw new InvalidOperationException($"unknown SEND result {result}"),
            };
        }
    }

    /// <inheritdoc />
    public int Cancel(HostTag tag)
    {
        if (!Capabilities.Cancel)
        {
            return 0;
        }

        lock (_requestLock)
        {
            uint wireTag;
            lock (_stateLock)
            {
                if (_closed)
                {
                    throw new InvalidOperationException("modem closed");
                }

                wireTag = _outstanding.Find(entry => entry.Tag == tag).WireTag;
            }

            if (wireTag == 0)
            {
                return 0;
            }

            byte[] request = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(request, wireTag);
            return ParseCount(Request(MhiWire.MsgCancelTag, request, MhiWire.MsgCancelResponse));
        }
    }

    /// <inheritdoc />
    public int Cancel(LinkAddress address)
    {
        if (!Capabilities.Cancel)
        {
            return 0;
        }

        var request = new List<byte>(33);
        MhiWire.WriteAddress(request, address);
        return ParseCount(Request(
            MhiWire.MsgCancelAddress, [.. request], MhiWire.MsgCancelResponse));
    }

    /// <inheritdoc />
    public IReadOnlyList<LinkStateEvent> Snapshot()
    {
        byte[] response = Request(MhiWire.MsgSnapshot, [], MhiWire.MsgSnapshotResponse);
        var reader = new WireReader(response);
        _ = reader.U16(); // corr_seq
        int count = reader.U8();
        var entries = new List<LinkStateEvent>(count);
        for (int i = 0; i < count; i++)
        {
            entries.Add(ParseLinkState(ref reader));
        }

        reader.RequireEnd();
        return entries;
    }

    /// <summary>Takes the next stream tag for a datagram this host is about to send.</summary>
    public HostTag NextTag()
    {
        long value = Interlocked.Increment(ref _nextTag) & 0xFFFFFFFFL;
        if (value == 0)
        {
            value = Interlocked.Increment(ref _nextTag) & 0xFFFFFFFFL;
        }

        return new HostTag(value);
    }

    /// <summary>Closes the session locally and releases the transport.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CloseCore();
        try
        {
            _stream.Dispose();
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        _owner?.Dispose();
        if (Thread.CurrentThread != _reader)
        {
            _reader.Join(TimeSpan.FromSeconds(2));
        }

        _helloSeen.Dispose();
        _heartbeat?.Dispose();
    }

    private static bool IsValidIdentity(string callsign) =>
        callsign.Length is >= 1 and <= 16
        && callsign.All(c => c is (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '/' or '-');

    private static ushort NextSequence(ushort seq)
    {
        seq++;
        return seq == 0 ? (ushort)1 : seq;
    }

    private int ParseCount(byte[] response)
    {
        var reader = new WireReader(response);
        _ = reader.U16();
        ushort count = reader.U16();
        reader.RequireEnd();
        return count;
    }

    private byte[] Request(byte messageType, byte[] payload, byte responseType, Outstanding? send = null)
    {
        lock (_requestLock)
        {
            ushort seq;
            var state = new RequestState { ResponseType = responseType, Send = send };
            lock (_stateLock)
            {
                if (_closed)
                {
                    state.Dispose();
                    throw new InvalidOperationException("modem closed");
                }

                seq = _nextHostSeq;
                _nextHostSeq = NextSequence(seq);
                state.Seq = seq;
                _pendingRequest = state;
            }

            byte[] frame = MhiWire.EncodeFrame(messageType, payload, seq);
            try
            {
                WriteRaw(frame);
                DateTimeOffset deadline = _time.GetUtcNow() + TimeSpan.FromSeconds(3);
                TimeSpan ackWait = TimeSpan.FromMilliseconds(Math.Max(50, _ackTimeoutMs));
                while (!state.Responded.IsSet)
                {
                    if (state.Failed)
                    {
                        throw new InvalidOperationException("modem closed");
                    }

                    TimeSpan remaining = deadline - _time.GetUtcNow();
                    if (remaining <= TimeSpan.Zero)
                    {
                        throw new TimeoutException(
                            $"no response to wire message 0x{messageType:X2} from the MHI modem");
                    }

                    TimeSpan wait = remaining < ackWait ? remaining : ackWait;
                    int signalled = WaitHandle.WaitAny(
                        [state.Responded.WaitHandle, state.Acked.WaitHandle], wait);
                    if (signalled == 0 || state.Responded.IsSet)
                    {
                        break;
                    }

                    if (signalled == 1)
                    {
                        if (!state.Responded.Wait(remaining))
                        {
                            if (state.Failed)
                            {
                                throw new InvalidOperationException("modem closed");
                            }

                            throw new TimeoutException(
                                $"no response to wire message 0x{messageType:X2} from the MHI modem");
                        }

                        break;
                    }

                    if (state.Failed)
                    {
                        throw new InvalidOperationException("modem closed");
                    }

                    WriteRaw(frame);
                }

                if (state.Failed)
                {
                    throw new InvalidOperationException("modem closed");
                }

                byte[] response = state.Response
                    ?? throw new InvalidOperationException("modem returned no response payload");
                if (response.Length < 2
                    || BinaryPrimitives.ReadUInt16LittleEndian(response) != seq)
                {
                    throw new InvalidOperationException(
                        $"response to 0x{messageType:X2} did not carry the request sequence");
                }

                return response;
            }
            catch (TimeoutException) when (send.HasValue)
            {
                // Admission is indeterminate. End this adapter session rather than
                // let a late response or outcome be attributed to later work.
                CloseCore();
                throw;
            }
            finally
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_pendingRequest, state))
                    {
                        _pendingRequest = null;
                    }
                }

                state.Dispose();
            }
        }
    }

    private void StartHeartbeat()
    {
        _heartbeat?.Dispose();
        _heartbeat = _time.CreateTimer(
            _ => HeartbeatTick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    private void HeartbeatTick()
    {
        bool due;
        lock (_stateLock)
        {
            if (_closed)
            {
                return;
            }
        }

        TimeSpan receiveSilence = _time.GetElapsedTime(Interlocked.Read(ref _lastReceiveTimestamp));
        if (_leaseMs > 0 && receiveSilence >= TimeSpan.FromMilliseconds(_leaseMs))
        {
            CloseCore();
            return;
        }

        lock (_writeLock)
        {
            due = !_closed && (receiveSilence >= TimeSpan.FromSeconds(1)
                || _time.GetElapsedTime(_lastWriteTimestamp) >= TimeSpan.FromSeconds(1));
        }

        if (!due)
        {
            return;
        }

        _pingToken++;
        if (_pingToken == 0)
        {
            _pingToken = 1;
        }

        byte[] payload = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, _pingToken);
        try
        {
            WriteFrame(MhiWire.MsgPing, payload);
        }
        catch (IOException)
        {
            CloseCore();
        }
        catch (InvalidOperationException)
        {
            // The link closed between the check and the write.
        }
    }

    private void QueryModeMetadataBestEffort()
    {
        if ((_protocolFeatures & MhiWire.FeatureMetadata) == 0)
        {
            return;
        }

        try
        {
            byte[] response = Request(
                MhiWire.MsgMetaGet,
                MhiWire.EncodeMetaGet(0x0100, 0x0103),
                MhiWire.MsgMetaList);
            var reader = new WireReader(response);
            _ = reader.U16(); // corr_seq
            int count = reader.U16();
            for (int i = 0; i < count; i++)
            {
                ushort key = reader.U16();
                byte type = reader.U8();
                ushort length = reader.U16();
                ReadOnlySpan<byte> value = reader.Take(length);
                if (key == 0x0100 && type == 6)
                {
                    _modeName = Encoding.UTF8.GetString(value);
                }
                else if (key == 0x0103 && type == 3 && value.Length == 4)
                {
                    _bitRateBps = (int)BinaryPrimitives.ReadUInt32LittleEndian(value);
                }
            }

            reader.RequireEnd();
        }
        catch (Exception e) when (e is TimeoutException or FormatException or InvalidOperationException or IOException)
        {
            // Metadata is optional; the MHI session still works with the fallback names.
        }
    }

    private void WriteFrame(byte messageType, ReadOnlySpan<byte> payload, ushort seq = 0, ushort ack = 0)
    {
        WriteRaw(MhiWire.EncodeFrame(messageType, payload, seq, ack));
    }

    private void WriteRaw(byte[] frame)
    {
        Exception? failure = null;
        lock (_writeLock)
        {
            if (_closed || _disposed)
            {
                throw new InvalidOperationException("modem closed");
            }

            try
            {
                _stream.Write(frame, 0, frame.Length);
                _lastWriteTimestamp = _time.GetTimestamp();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
            {
                failure = e;
            }
        }

        if (failure is not null)
        {
            CloseCore();
            throw new IOException("the MHI connection could not be written", failure);
        }
    }

    private void ReadLoop()
    {
        byte[] buffer = new byte[1024];
        var chunk = new List<byte>(MhiWire.MaxDecodedFrame + 16);
        bool overflow = false;
        try
        {
            while (true)
            {
                if (IsClosed)
                {
                    break;
                }

                int read = _stream.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    break;
                }

                for (int i = 0; i < read; i++)
                {
                    byte b = buffer[i];
                    if (b == 0)
                    {
                        if (chunk.Count > 0)
                        {
                            if (!overflow)
                            {
                                try
                                {
                                    byte[] decoded = MhiWire.CobsDecode([.. chunk]);
                                    if (MhiWire.TryDecodeFrame(decoded, out WireMessage message))
                                    {
                                        Dispatch(message);
                                    }
                                }
                                catch (FormatException)
                                {
                                }
                                catch (InvalidOperationException)
                                {
                                }
                            }

                            chunk.Clear();
                            overflow = false;
                        }
                    }
                    else if (chunk.Count < MhiWire.MaxDecodedFrame + 8)
                    {
                        chunk.Add(b);
                    }
                    else
                    {
                        overflow = true;
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
        finally
        {
            CloseCore();
        }
    }

    private void Dispatch(WireMessage message)
    {
        if (IsClosed)
        {
            return;
        }

        if (message.Type is MhiWire.MsgHello)
        {
            return;
        }

        if (message.Type == MhiWire.MsgHelloAck)
        {
            if (!_helloSeen.IsSet)
            {
                HandleHelloAck(message.Payload);
            }

            return;
        }

        if (!_helloSeen.IsSet)
        {
            return;
        }

        if (message.Type == MhiWire.MsgAck)
        {
            lock (_stateLock)
            {
                if (_pendingRequest is { } pending && message.Ack == pending.Seq)
                {
                    MarkPeerSeen();
                    pending.Acked.Set();
                }
            }

            return;
        }

        if (message.Type == MhiWire.MsgPong)
        {
            HandlePong(message.Payload);
            return;
        }

        if (message.Type == MhiWire.MsgError)
        {
            return;
        }

        if (message.Seq == 0)
        {
            return;
        }

        bool accepted = false;
        bool duplicate = false;
        lock (_stateLock)
        {
            if (message.Seq == _expectedModemSeq)
            {
                _lastAckedModemSeq = message.Seq;
                _expectedModemSeq = NextSequence(message.Seq);
                accepted = true;
            }
            else if (message.Seq == _lastAckedModemSeq)
            {
                duplicate = true;
            }
        }

        if (accepted || duplicate)
        {
            MarkPeerSeen();
            WriteFrame(MhiWire.MsgAck, [], ack: message.Seq);
        }

        if (!accepted)
        {
            return;
        }

        switch (message.Type)
        {
            case MhiWire.MsgIdentityResponse:
            case MhiWire.MsgSendResponse:
            case MhiWire.MsgCancelResponse:
            case MhiWire.MsgSnapshotResponse:
            case MhiWire.MsgConfigResponse:
            case MhiWire.MsgMetaList:
                CompleteRequest(message.Type, message.Payload);
                break;
            case MhiWire.MsgTransmitted:
                HandleTransmitted(message.Payload);
                break;
            case MhiWire.MsgDropped:
                HandleDropped(message.Payload);
                break;
            case MhiWire.MsgReceived:
                HandleReceived(message.Payload);
                break;
            case MhiWire.MsgLinkState:
                HandleLinkState(message.Payload);
                break;
            case MhiWire.MsgChannelBusy:
                HandleChannelBusy(message.Payload);
                break;
            case MhiWire.MsgCongestion:
                HandleCongestion(message.Payload);
                break;
            case MhiWire.MsgOccupancy:
                HandleOccupancy(message.Payload);
                break;
            case MhiWire.MsgClosed:
                if (message.Payload.Length != 0)
                {
                    break;
                }

                CloseCore();
                break;
        }
    }

    private void HandleHelloAck(byte[] payload)
    {
        var reader = new WireReader(payload);
        byte selected = reader.U8();
        if (selected != MhiWire.Version)
        {
            throw new FormatException($"unsupported selected protocol version {selected}");
        }

        _ = reader.U16(); // modem_max_frame
        ushort maxDatagram = reader.U16();
        uint clockHz = reader.U32();
        uint capabilityBits = reader.U32();
        uint features = reader.U32();
        ushort leaseMs = reader.U16();
        uint ackTimeout = reader.U32();
        byte nameLength = reader.U8();
        string modemName = Encoding.UTF8.GetString(reader.Take(nameLength));
        byte versionLength = reader.U8();
        string firmwareVersion = Encoding.UTF8.GetString(reader.Take(versionLength));
        reader.RequireEnd();

        _maxDatagram = maxDatagram is > 0 and <= MhiWire.MaxDatagram
            ? maxDatagram
            : MhiWire.MaxDatagram;
        _clockHz = clockHz == 0 ? 57_604u : clockHz;
        _capabilities = MapCapabilities(capabilityBits);
        _protocolFeatures = features;
        _ackTimeoutMs = (int)Math.Clamp(ackTimeout, 50u, 10_000u);
        _modemName = modemName;
        _firmwareVersion = firmwareVersion;
        _leaseMs = leaseMs;
        MarkPeerSeen();
        _helloSeen.Set();
    }

    private static ModemCapabilities MapCapabilities(uint bits) => new()
    {
        Adaptive = (bits & (1u << 0)) != 0,
        ExactTransmitted = (bits & (1u << 1)) != 0,
        Cancel = (bits & (1u << 2)) != 0,
        ChannelBusy = (bits & (1u << 3)) != 0,
        ReceivingBracket = (bits & (1u << 4)) != 0,
        ReplyWait = (bits & (1u << 5)) != 0,
        PathReport = (bits & (1u << 6)) != 0,
        BurstNotDecoded = (bits & (1u << 7)) != 0,
        Congestion = (bits & (1u << 8)) != 0,
        Occupancy = (bits & (1u << 9)) != 0,
        ExpeditedFirstSlot = (bits & (1u << 10)) != 0,
        SenderAddress = (bits & (1u << 11)) != 0,
        Quality = (bits & (1u << 12)) != 0,
    };

    private void HandlePong(byte[] payload)
    {
        var reader = new WireReader(payload);
        _ = reader.U32();
        ulong tick = reader.U64();
        reader.RequireEnd();
        MarkPeerSeen();
        if (_clockHz != 0)
        {
            Interlocked.Exchange(ref _nowSecondsBits, BitConverter.DoubleToInt64Bits(tick / (double)_clockHz));
        }
    }

    private void MarkPeerSeen() => Interlocked.Exchange(ref _lastReceiveTimestamp, _time.GetTimestamp());

    private void CompleteRequest(byte type, byte[] payload)
    {
        if (payload.Length < 2)
        {
            return;
        }

        ushort corr = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        lock (_stateLock)
        {
            if (!_closed && _pendingRequest is { } pending && pending.Seq == corr
                && pending.ResponseType == type && pending.Response is null)
            {
                if (pending.Send is { } send && payload.Length == 3 && payload[2] == 0)
                {
                    _outstanding.Add(send);
                }

                pending.Response = payload;
                pending.Responded.Set();
            }
        }
    }

    private void HandleTransmitted(byte[] payload)
    {
        var reader = new WireReader(payload);
        uint wireTag = reader.U32();
        LinkAddress to = reader.Address();
        uint burst = reader.U32();
        ushort formatRaw = reader.U16();
        uint rateBps = reader.U32();
        ulong timeTicks = reader.U64();
        ulong airtimeTicks = reader.U64();
        if (reader.Remaining == 8)
        {
            _ = reader.U32();
            _ = reader.U32();
        }

        reader.RequireEnd();
        double time = _clockHz == 0 ? 0 : timeTicks / (double)_clockHz;
        double airtime = _clockHz == 0 ? 0 : airtimeTicks / (double)_clockHz;
        int? format = formatRaw == 0xFFFF ? null : formatRaw;
        lock (_eventLock)
        {
            if (!_closed && TakeOutstanding(wireTag) is { } tag)
            {
                Transmitted?.Invoke(new TransmittedEvent(
                    tag, to, (int)Math.Min(burst, int.MaxValue), format, rateBps,
                    airtime, time, 0, 0));
            }
        }
    }

    private void HandleDropped(byte[] payload)
    {
        var reader = new WireReader(payload);
        uint wireTag = reader.U32();
        byte reason = reader.U8();
        reader.RequireEnd();
        DropReason drop = reason switch
        {
            0 => DropReason.Cancelled,
            1 => DropReason.Expired,
            2 => DropReason.NoLongerFits,
            3 => DropReason.LinkClosed,
            _ => DropReason.Cancelled,
        };
        lock (_eventLock)
        {
            if (!_closed && TakeOutstanding(wireTag) is { } tag)
            {
                Dropped?.Invoke(new DroppedEvent(tag, drop));
            }
        }
    }

    private HostTag? TakeOutstanding(uint wireTag)
    {
        lock (_stateLock)
        {
            for (int i = 0; i < _outstanding.Count; i++)
            {
                if (_outstanding[i].WireTag == wireTag)
                {
                    HostTag tag = _outstanding[i].Tag;
                    _outstanding.RemoveAt(i);
                    return tag;
                }
            }
        }

        return null;
    }

    private void HandleReceived(byte[] payload)
    {
        var reader = new WireReader(payload);
        byte flags = reader.U8();
        byte protocol = reader.U8();
        byte addressing = reader.U8();
        LinkAddress? from = (flags & 0x01) != 0 ? reader.Address() : null;
        LinkAddress? to = (flags & 0x02) != 0 ? reader.Address() : null;
        double? quality = (flags & 0x04) != 0 ? reader.I16() / 100.0 : null;
        ushort length = reader.U16();
        byte[] datagram = reader.Take(length).ToArray();
        reader.RequireEnd();
        Addressing addrMode = addressing switch
        {
            0 => Addressing.ToThisStation,
            1 => Addressing.ToEveryone,
            2 => Addressing.ForAddressNotYetLocated,
            _ => Addressing.Unknown,
        };
        var evt = new ReceivedEvent(datagram, from, protocol, addrMode, to, quality);
        lock (_eventLock)
        {
            if (_closed)
            {
                return;
            }

            Received?.Invoke(evt);
        }
    }

    private void HandleLinkState(byte[] payload)
    {
        var reader = new WireReader(payload);
        LinkStateEvent evt = ParseLinkState(ref reader);
        reader.RequireEnd();
        lock (_eventLock)
        {
            if (_closed)
            {
                return;
            }

            LinkState?.Invoke(evt);
        }
    }

    private void HandleChannelBusy(byte[] payload)
    {
        var reader = new WireReader(payload);
        byte busy = reader.U8();
        reader.RequireEnd();
        if (busy is not (0 or 1))
        {
            throw new FormatException("CHANNEL_BUSY value is not 0 or 1");
        }

        _busy = busy == 1;
        var evt = new ChannelBusyEvent(_busy);
        lock (_eventLock)
        {
            if (_closed)
            {
                return;
            }

            ChannelBusy?.Invoke(evt);
        }
    }

    private void HandleCongestion(byte[] payload)
    {
        var reader = new WireReader(payload);
        LinkAddress address = reader.Address();
        byte writable = reader.U8();
        reader.RequireEnd();
        if (writable is not (0 or 1))
        {
            throw new FormatException("CONGESTION writable is not 0 or 1");
        }

        var evt = new CongestionEvent(address, writable == 1);
        lock (_eventLock)
        {
            if (_closed)
            {
                return;
            }

            Congestion?.Invoke(evt);
        }
    }

    private void HandleOccupancy(byte[] payload)
    {
        var reader = new WireReader(payload);
        ulong ticks = reader.U64();
        ChannelOccupancyShare minute = ReadShare(ref reader);
        ChannelOccupancyShare ten = ReadShare(ref reader);
        reader.RequireEnd();
        double time = _clockHz == 0 ? 0 : ticks / (double)_clockHz;
        var evt = new ChannelOccupancyEvent(time, minute, ten);
        lock (_eventLock)
        {
            if (_closed)
            {
                return;
            }

            ChannelOccupancyReported?.Invoke(evt);
        }
    }

    private static ChannelOccupancyShare ReadShare(ref WireReader reader)
    {
        uint busy = reader.U32();
        uint own = reader.U32();
        uint others = reader.U32();
        uint unreadable = reader.U32();
        if (busy > 1_000_000 || own > 1_000_000 || others > 1_000_000 || unreadable > 1_000_000)
        {
            throw new FormatException("occupancy value exceeds 1000000 ppm");
        }

        return new ChannelOccupancyShare(
            busy / 1_000_000.0, own / 1_000_000.0, others / 1_000_000.0, unreadable / 1_000_000.0);
    }

    private static LinkStateEvent ParseLinkState(ref WireReader reader)
    {
        LinkAddress address = reader.Address();
        byte flags = reader.U8();
        bool located = (flags & 0x01) != 0;
        bool hasFormat = (flags & 0x02) != 0;
        bool hasRate = (flags & 0x04) != 0;
        bool hasRecommended = (flags & 0x08) != 0;
        bool gone = (flags & 0x10) != 0;
        bool hasReplyWaits = (flags & 0x20) != 0;
        bool hasPathState = (flags & 0x40) != 0;
        int? format = hasFormat ? reader.U16() : null;
        double? rate = hasRate ? reader.U32() : null;
        double? recommended = hasRecommended ? reader.U32() : null;
        byte knowledgeRaw = reader.U8();
        LinkKnowledge knowledge = knowledgeRaw switch
        {
            0 => LinkKnowledge.FirstContact,
            1 => LinkKnowledge.OwnEstimate,
            2 => LinkKnowledge.Report,
            _ => LinkKnowledge.Configured,
        };
        double age = reader.U32() / 1000.0;
        int datagramRoom = reader.U16();
        int burstRoom = reader.U16();
        double? replyTypical = null;
        double? replyUpper = null;
        if (hasReplyWaits)
        {
            replyTypical = reader.U32() / 1000.0;
            replyUpper = reader.U32() / 1000.0;
        }

        LinkPathState? pathState = null;
        if (hasPathState)
        {
            pathState = reader.U8() switch
            {
                0 => LinkPathState.Up,
                1 => LinkPathState.BeingQueried,
                2 => LinkPathState.Gone,
                _ => null,
            };
        }

        return new LinkStateEvent(
            address, located, format, rate, recommended, datagramRoom, knowledge, age, gone,
            burstRoom, replyTypical, replyUpper, pathState);
    }

    private void CloseCore()
    {
        lock (_eventLock)
        {
            List<Outstanding> drops;
            lock (_stateLock)
            {
                if (_closed)
                {
                    return;
                }

                _closed = true;
                drops = [.. _outstanding];
                _outstanding.Clear();
                if (_pendingRequest is { Response: null } pending)
                {
                    pending.Failed = true;
                    pending.Acked.Set();
                    pending.Responded.Set();
                }
            }

            _helloSeen.Set();
            _heartbeat?.Dispose();
            _heartbeat = null;
            foreach (Outstanding entry in drops)
            {
                Dropped?.Invoke(new DroppedEvent(entry.Tag, DropReason.LinkClosed));
            }

            Closed?.Invoke();
        }
    }

    private readonly record struct Outstanding(HostTag Tag, uint WireTag);

    private sealed class RequestState : IDisposable
    {
        public ushort Seq { get; set; }

        public byte ResponseType { get; init; }

        public Outstanding? Send { get; init; }

        public ManualResetEventSlim Acked { get; } = new(false);

        public ManualResetEventSlim Responded { get; } = new(false);

        public byte[]? Response { get; set; }

        public volatile bool Failed;

        public void Dispose()
        {
            Acked.Dispose();
            Responded.Dispose();
        }
    }
}
