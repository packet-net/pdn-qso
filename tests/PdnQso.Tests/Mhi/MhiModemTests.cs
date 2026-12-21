using System.Buffers.Binary;
using System.Text;
using System.Threading.Channels;
using Packet.ModemHost;
using PdnQso.Link.Mhi;

namespace PdnQso.Tests.Host;

/// <summary>
/// The MHI driver over an in-memory wire peer that speaks the firmware side
/// of the version 2 protocol: handshake, metadata, identity, a send with its outcome, an
/// inbound datagram and the link-closed lifetime sequence.
/// </summary>
public class MhiModemTests
{
    private sealed class LinkedStream : Stream
    {
        private readonly Channel<byte[]> _inbox = Channel.CreateUnbounded<byte[]>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        private byte[]? _current;
        private int _offset;
        private bool _disposed;
        public LinkedStream? Peer { get; set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            if (count == 0)
            {
                return 0;
            }

            while (_current is null || _offset >= _current.Length)
            {
                if (_disposed)
                {
                    return 0;
                }

                try
                {
                    _current = _inbox.Reader.ReadAsync().AsTask().GetAwaiter().GetResult();
                    _offset = 0;
                }
                catch (ChannelClosedException)
                {
                    return 0;
                }
            }

            int take = Math.Min(count, _current.Length - _offset);
            Array.Copy(_current, _offset, buffer, offset, take);
            _offset += take;
            return take;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            if (_disposed || Peer is null || Peer._disposed)
            {
                throw new IOException("pipe closed");
            }

            if (!Peer._inbox.Writer.TryWrite(buffer.AsSpan(offset, count).ToArray()))
            {
                throw new IOException("pipe closed");
            }
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                _inbox.Writer.TryComplete();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class FakeFirmwarePeer : IDisposable
    {
        private readonly LinkedStream _client;
        private readonly LinkedStream _server;
        private readonly Thread _thread;
        private readonly object _writeLock = new();
        private readonly ManualResetEventSlim _stopped = new(false);
        private ushort _modemSeq = 1;
        private uint _lastTag;
        private LinkAddress _lastTo = LinkAddress.Everyone;

        public FakeFirmwarePeer()
        {
            _client = new LinkedStream();
            _server = new LinkedStream();
            _client.Peer = _server;
            _server.Peer = _client;
            _thread = new Thread(Run) { IsBackground = true, Name = "fake MHI peer" };
            _thread.Start();
        }

        public Stream ClientStream => _client;

        public volatile bool HoldTransmit;
        public volatile bool CloseAfterTransmit;
        public volatile bool IgnorePing;
        public ushort LeaseMs { get; init; } = 5000;
        public uint LastWireTag => _lastTag;
        public uint LastCancelledWireTag { get; private set; }
        public int PingCount { get; private set; }

        public string? Identity { get; private set; }

        public byte[]? LastDatagram { get; private set; }

        public byte LastProtocol { get; private set; }

        public void SendReceived(byte[] datagram, byte protocol = 0)
        {
            var payload = new List<byte> { 0x00, protocol, 0x03 };
            payload.Add((byte)(datagram.Length & 0xFF));
            payload.Add((byte)(datagram.Length >> 8));
            payload.AddRange(datagram);
            SendReliable(MhiWire.MsgReceived, [.. payload]);
        }

        public void SendBusy(bool busy) => SendReliable(MhiWire.MsgChannelBusy, [(byte)(busy ? 1 : 0)]);

        public void SendClose() => SendReliable(MhiWire.MsgClosed, []);

        private void SendReliable(byte type, byte[] payload)
        {
            lock (_writeLock)
            {
                ushort seq = _modemSeq;
                _modemSeq = (ushort)(_modemSeq == 0xFFFF ? 1 : _modemSeq + 1);
                _server.Write(MhiWire.EncodeFrame(type, payload, seq));
            }
        }

        private void SendUnsequenced(byte type, byte[] payload, ushort ack = 0)
        {
            lock (_writeLock)
            {
                _server.Write(MhiWire.EncodeFrame(type, payload, ack: ack));
            }
        }

        private void Run()
        {
            try
            {
                byte[] buffer = new byte[512];
                var chunk = new List<byte>();
                while (true)
                {
                    int read = _server.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                    {
                        break;
                    }

                    for (int i = 0; i < read; i++)
                    {
                        if (buffer[i] == 0)
                        {
                            if (chunk.Count > 0)
                            {
                                HandleFrame([.. chunk]);
                                chunk.Clear();
                            }
                        }
                        else
                        {
                            chunk.Add(buffer[i]);
                        }
                    }
                }
            }
            finally
            {
                _stopped.Set();
            }
        }

        private void HandleFrame(byte[] encoded)
        {
            byte[] decoded = MhiWire.CobsDecode(encoded);
            MhiWire.TryDecodeFrame(decoded, out WireMessage msg).Should().BeTrue();
            switch (msg.Type)
            {
                case MhiWire.MsgHello:
                    SendUnsequenced(MhiWire.MsgHelloAck, HelloAck());
                    break;
                case MhiWire.MsgAck:
                case MhiWire.MsgPong:
                    break;
                case MhiWire.MsgPing:
                    PingCount++;
                    if (IgnorePing)
                    {
                        break;
                    }

                    byte[] pong = new byte[12];
                    msg.Payload.CopyTo(pong, 0);
                    BinaryPrimitives.WriteUInt64LittleEndian(pong.AsSpan(4), 123_456);
                    SendUnsequenced(MhiWire.MsgPong, pong);
                    break;
                case MhiWire.MsgSetIdentity:
                    HandleIdentity(msg);
                    break;
                case MhiWire.MsgSend:
                    HandleSend(msg);
                    break;
                case MhiWire.MsgMetaGet:
                    HandleMetaGet(msg);
                    break;
                case MhiWire.MsgCancelTag:
                    LastCancelledWireTag = BinaryPrimitives.ReadUInt32LittleEndian(msg.Payload);
                    goto case MhiWire.MsgCancelAddress;
                case MhiWire.MsgCancelAddress:
                    SendReliable(MhiWire.MsgCancelResponse, Response(msg.Seq, [0, 0]));
                    break;
                case MhiWire.MsgSnapshot:
                    SendReliable(MhiWire.MsgSnapshotResponse, Response(msg.Seq, [0]));
                    break;
            }
        }

        private byte[] HelloAck()
        {
            byte[] name = "N9600A native modem"u8.ToArray();
            byte[] version = "0.4.0"u8.ToArray();
            var payload = new List<byte>();
            payload.Add(2);
            AddU16(payload, 640);
            AddU16(payload, 512);
            AddU32(payload, 57_604);
            AddU32(payload, 0x070E);
            AddU32(payload, 0x07);
            AddU16(payload, LeaseMs);
            AddU32(payload, 400);
            payload.Add((byte)name.Length);
            payload.AddRange(name);
            payload.Add((byte)version.Length);
            payload.AddRange(version);
            return [.. payload];
        }

        private static byte[] Response(ushort seq, byte[] extra)
        {
            byte[] payload = new byte[2 + extra.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(payload, seq);
            extra.CopyTo(payload, 2);
            return payload;
        }

        private static void AddU16(List<byte> output, int value)
        {
            output.Add((byte)(value & 0xFF));
            output.Add((byte)((value >> 8) & 0xFF));
        }

        private static void AddU32(List<byte> output, uint value)
        {
            output.Add((byte)(value & 0xFF));
            output.Add((byte)((value >> 8) & 0xFF));
            output.Add((byte)((value >> 16) & 0xFF));
            output.Add((byte)((value >> 24) & 0xFF));
        }

        private void HandleIdentity(WireMessage msg)
        {
            SendUnsequenced(MhiWire.MsgAck, [], ack: msg.Seq);
            byte result;
            int length = msg.Payload[0];
            string callsign = Encoding.ASCII.GetString(msg.Payload, 1, length);
            if (Identity is null)
            {
                Identity = callsign;
                result = 0;
            }
            else
            {
                result = Identity == callsign ? (byte)0 : (byte)2;
            }

            SendReliable(MhiWire.MsgIdentityResponse, Response(msg.Seq, [result]));
        }

        private void HandleMetaGet(WireMessage msg)
        {
            SendUnsequenced(MhiWire.MsgAck, [], ack: msg.Seq);
            byte[] mode = "test mode"u8.ToArray();
            var items = new List<byte>();
            AddU16(items, 2);
            AddU16(items, 0x0100);
            items.Add(6);
            AddU16(items, mode.Length);
            items.AddRange(mode);
            AddU16(items, 0x0103);
            items.Add(3);
            AddU16(items, 4);
            AddU32(items, 600);
            // Response payload is corr_seq, item_count, items.
            byte[] response = new byte[2 + items.Count];
            BinaryPrimitives.WriteUInt16LittleEndian(response, msg.Seq);
            items.CopyTo(response.AsSpan(2));
            SendReliable(MhiWire.MsgMetaList, response);
        }

        private void HandleSend(WireMessage msg)
        {
            SendUnsequenced(MhiWire.MsgAck, [], ack: msg.Seq);
            ReadOnlySpan<byte> p = msg.Payload;
            _lastTag = BinaryPrimitives.ReadUInt32LittleEndian(p);
            LastProtocol = p[5];
            int pos = 6;
            _lastTo = ReadAddress(p, ref pos);
            _ = ReadAddress(p, ref pos);
            int length = BinaryPrimitives.ReadUInt16LittleEndian(p[pos..]);
            pos += 2;
            LastDatagram = p.Slice(pos, length).ToArray();
            byte[] response = new byte[3];
            BinaryPrimitives.WriteUInt16LittleEndian(response, msg.Seq);
            response[2] = 0;
            SendReliable(MhiWire.MsgSendResponse, response);
            if (!HoldTransmit)
            {
                SendTransmitted(_lastTag, _lastTo, LastProtocol);
                if (CloseAfterTransmit)
                {
                    SendClose();
                }
            }
        }

        public void SendTransmittedFor(uint wireTag) => SendTransmitted(wireTag, _lastTo, LastProtocol);

        public void SendTransmittedForLast() => SendTransmitted(_lastTag, _lastTo, LastProtocol);

        private void SendTransmitted(uint tag, LinkAddress to, byte protocol)
        {
            var payload = new List<byte>();
            AddU32(payload, tag);
            MhiWire.WriteAddress(payload, to);
            AddU32(payload, 1);
            AddU16(payload, 9);
            AddU32(payload, 600);
            AddU64(payload, 57_604);
            AddU64(payload, 14_401);
            SendReliable(MhiWire.MsgTransmitted, [.. payload]);
        }

        private static void AddU64(List<byte> output, ulong value)
        {
            for (int i = 0; i < 8; i++)
            {
                output.Add((byte)((value >> (8 * i)) & 0xFF));
            }
        }

        private static LinkAddress ReadAddress(ReadOnlySpan<byte> payload, ref int pos)
        {
            byte tag = payload[pos++];
            if (tag == 0xFF)
            {
                return LinkAddress.Everyone;
            }

            if (tag == 0xFE)
            {
                uint key = BinaryPrimitives.ReadUInt32LittleEndian(payload[pos..]);
                pos += 4;
                return LinkAddress.FromKey(key);
            }

            LinkAddress address = new(payload.Slice(pos, tag));
            pos += tag;
            return address;
        }

        public void Dispose()
        {
            _client.Dispose();
            _server.Dispose();
            _thread.Join(TimeSpan.FromSeconds(2));
            _stopped.Dispose();
        }
    }

    [Fact]
    public async Task Connect_Negotiates_Metadata_And_Identity_And_Sends_With_An_Outcome()
    {
        using var peer = new FakeFirmwarePeer();
        using var modem = MhiModem.Connect(peer.ClientStream, clientName: "pdn-qso");

        modem.Capabilities.ExactTransmitted.Should().BeTrue();
        modem.Capabilities.Cancel.Should().BeTrue();
        modem.Capabilities.ChannelBusy.Should().BeTrue();
        modem.Capabilities.Adaptive.Should().BeFalse();
        modem.ModeName.Should().Be("test mode");
        modem.BitRateBps.Should().Be(600);
        modem.MaxDatagramBytes.Should().Be(512);
        modem.ProtocolFeatures.Should().Be(0x07);

        modem.SetIdentity("M0LTE-7").Should().Be(IdentityResult.Accepted);
        modem.SetIdentity("M0LTE-7").Should().Be(IdentityResult.Accepted);
        modem.SetIdentity("G0OLD").Should().Be(IdentityResult.Different);
        modem.SetIdentity("lower").Should().Be(IdentityResult.Invalid);
        peer.Identity.Should().Be("M0LTE-7");

        var transmitted = new TaskCompletionSource<TransmittedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        modem.Transmitted += evt => transmitted.TrySetResult(evt);
        SendResult result = modem.Send(
            new byte[] { 1, 2, 3 }, LinkAddress.FromAscii("QSO"), LinkAddress.FromAscii("M0LTE-7"),
            0x00, new HostTag(0x12345678), reportWanted: false, SendPriority.Ordinary);

        result.Should().Be(SendResult.Accepted);
        peer.LastDatagram.Should().Equal(1, 2, 3);
        peer.LastProtocol.Should().Be(0);
        TransmittedEvent done = await transmitted.Task;
        done.Tag.Should().Be(new HostTag(0x12345678));
        done.Address.Should().Be(LinkAddress.FromAscii("QSO"));
        done.RateBitsPerSecond.Should().Be(600);
        done.AirtimeSeconds.Should().BeApproximately(0.25, 0.0001);
        done.TimeOutSeconds.Should().BeApproximately(1.0, 0.0001);
    }

    [Fact]
    public async Task Received_Busy_And_Close_Are_Raised_Through_The_Contract()
    {
        using var peer = new FakeFirmwarePeer();
        using var modem = MhiModem.Connect(peer.ClientStream);
        modem.SetIdentity("M0LTE-7").Should().Be(IdentityResult.Accepted);

        var received = new TaskCompletionSource<ReceivedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        modem.Received += evt => received.TrySetResult(evt);
        peer.SendReceived(new byte[] { 9, 8, 7 }, protocol: 0xCC);
        ReceivedEvent rx = await received.Task;
        rx.Datagram.ToArray().Should().Equal(9, 8, 7);
        rx.Protocol.Should().Be(0xCC);
        rx.From.Should().BeNull();
        rx.Addressing.Should().Be(Addressing.Unknown);
        rx.QualityDb.Should().BeNull();

        var busy = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        modem.ChannelBusy += evt => busy.TrySetResult(evt.Busy);
        peer.SendBusy(true);
        (await busy.Task).Should().BeTrue();

        peer.HoldTransmit = true;
        var dropped = new TaskCompletionSource<DroppedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        modem.Dropped += evt => dropped.TrySetResult(evt);
        modem.Closed += () => closed.TrySetResult();
        modem.Send(
            new byte[] { 1 }, LinkAddress.Everyone, LinkAddress.FromAscii("M0LTE-7"),
            0, new HostTag(0x55), false, SendPriority.Ordinary).Should().Be(SendResult.Accepted);
        peer.SendClose();

        DroppedEvent drop = await dropped.Task;
        drop.Tag.Should().Be(new HostTag(0x55));
        drop.Reason.Should().Be(DropReason.LinkClosed);
        await closed.Task;
        modem.IsClosed.Should().BeTrue();
        Action sendAfterClose = () => modem.Send(
            new byte[] { 1 }, LinkAddress.Everyone, LinkAddress.FromAscii("M0LTE-7"),
            0, new HostTag(0x56), false, SendPriority.Ordinary);
        sendAfterClose.Should().Throw<InvalidOperationException>().WithMessage("*closed*");
    }
    [Fact]
    public async Task Immediate_Outcome_And_Close_Leave_No_Second_Outcome()
    {
        using var peer = new FakeFirmwarePeer { CloseAfterTransmit = true };
        using var modem = MhiModem.Connect(peer.ClientStream);
        modem.SetIdentity("M0LTE").Should().Be(IdentityResult.Accepted);
        var completed = new List<HostTag>();
        var drops = new List<DroppedEvent>();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        modem.Transmitted += evt => completed.Add(evt.Tag);
        modem.Dropped += drops.Add;
        modem.Closed += () => closed.TrySetResult();

        var originalTag = new HostTag(long.MaxValue);
        modem.Send(new byte[] { 1 }, LinkAddress.Everyone, LinkAddress.FromAscii("M0LTE"), 0, originalTag, false, SendPriority.Ordinary)
            .Should().Be(SendResult.Accepted);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        completed.Should().Equal(originalTag);
        drops.Should().BeEmpty();
    }

    [Fact]
    public async Task Overlapping_Low_Bits_And_Repeated_Host_Tags_Round_Trip()
    {
        using var peer = new FakeFirmwarePeer { HoldTransmit = true };
        using var modem = MhiModem.Connect(peer.ClientStream);
        modem.SetIdentity("M0LTE").Should().Be(IdentityResult.Accepted);
        LinkAddress from = LinkAddress.FromAscii("M0LTE");
        var first = new HostTag(7);
        var second = new HostTag((1L << 32) + 7);
        var outcomes = new List<HostTag>();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        modem.Transmitted += evt => outcomes.Add(evt.Tag);
        modem.Closed += () => closed.TrySetResult();

        modem.Send(new byte[] { 1 }, LinkAddress.Everyone, from, 0, first, false, SendPriority.Ordinary).Should().Be(SendResult.Accepted);
        uint firstWireTag = peer.LastWireTag;
        modem.Send(new byte[] { 2 }, LinkAddress.Everyone, from, 0, second, false, SendPriority.Ordinary).Should().Be(SendResult.Accepted);
        uint secondWireTag = peer.LastWireTag;
        secondWireTag.Should().NotBe(firstWireTag);
        modem.Send(new byte[] { 3 }, LinkAddress.Everyone, from, 0, second, false, SendPriority.Ordinary).Should().Be(SendResult.Accepted);
        peer.LastWireTag.Should().Be(secondWireTag);
        modem.Cancel(first).Should().Be(0);
        peer.LastCancelledWireTag.Should().Be(firstWireTag);
        modem.Cancel(second).Should().Be(0);
        peer.LastCancelledWireTag.Should().Be(secondWireTag);

        peer.SendTransmittedFor(secondWireTag);
        peer.SendTransmittedFor(secondWireTag);
        peer.SendTransmittedFor(firstWireTag);
        peer.SendClose();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        outcomes.Should().Equal(second, second, first);
    }

    [Fact]
    public async Task Silent_Peer_Closes_With_LinkClosed_Even_Though_Heartbeat_Writes_Succeed()
    {
        using var peer = new FakeFirmwarePeer { HoldTransmit = true, IgnorePing = true, LeaseMs = 2400 };
        using var modem = MhiModem.Connect(peer.ClientStream);
        modem.SetIdentity("M0LTE").Should().Be(IdentityResult.Accepted);
        var drops = new List<DroppedEvent>();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        modem.Dropped += drops.Add;
        modem.Closed += () => closed.TrySetResult();

        var tag = new HostTag(37);
        modem.Send(new byte[] { 1 }, LinkAddress.Everyone, LinkAddress.FromAscii("M0LTE"), 0, tag, false, SendPriority.Ordinary)
            .Should().Be(SendResult.Accepted);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(8));
        drops.Should().Equal(new DroppedEvent(tag, DropReason.LinkClosed));
        peer.PingCount.Should().BeGreaterThan(0);
    }

}
