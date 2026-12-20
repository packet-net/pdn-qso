using System.Buffers.Binary;
using System.Text;
using Packet.ModemHost;

namespace PdnQso.Link.Mhi;

/// <summary>
/// Framing and message codec for the version 2 serial profile of the Modem Host Interface (MHI).
/// </summary>
/// <remarks>
/// The wire protocol is COBS framed with a CRC-16/X.25 over a 9-byte header, payload and the
/// CRC itself. This class is the byte-level half only: frames, addresses and the fixed fields
/// of the session messages. The session state machine lives in <see cref="MhiModem"/>.
/// </remarks>
public static class MhiWire
{
    /// <summary>The wire protocol version this client speaks.</summary>
    public const byte Version = 2;

    /// <summary>Length of the fixed message header.</summary>
    public const int HeaderSize = 9;

    /// <summary>Largest decoded frame accepted by the modem profile.</summary>
    public const int MaxDecodedFrame = 640;

    /// <summary>Largest datagram the version 2 serial MHI profile carries.</summary>
    public const int MaxDatagram = 512;

    /// <summary>Host feature bit: metadata requests are available.</summary>
    public const uint FeatureMetadata = 1u << 0;

    /// <summary>Host feature bit: management and configuration requests are available.</summary>
    public const uint FeatureManagementConfig = 1u << 1;

    /// <summary>Host feature bit: device profile extensions are available.</summary>
    public const uint FeatureProfileExtensions = 1u << 2;

    /// <summary>Feature bits this host offers in HELLO.</summary>
    public const uint HostFeatures = FeatureMetadata | FeatureManagementConfig | FeatureProfileExtensions;

    /// <summary>Message type: HELLO.</summary>
    public const byte MsgHello = 0x01;

    /// <summary>Message type: HELLO_ACK.</summary>
    public const byte MsgHelloAck = 0x02;

    /// <summary>Message type: ACK.</summary>
    public const byte MsgAck = 0x03;

    /// <summary>Message type: PING.</summary>
    public const byte MsgPing = 0x04;

    /// <summary>Message type: PONG.</summary>
    public const byte MsgPong = 0x05;

    /// <summary>Message type: ERROR (optional; this firmware never emits it).</summary>
    public const byte MsgError = 0x06;

    /// <summary>Message type: META_GET.</summary>
    public const byte MsgMetaGet = 0x10;

    /// <summary>Message type: META_LIST.</summary>
    public const byte MsgMetaList = 0x11;

    /// <summary>Message type: SET_IDENTITY.</summary>
    public const byte MsgSetIdentity = 0x20;

    /// <summary>Message type: IDENTITY_RESPONSE.</summary>
    public const byte MsgIdentityResponse = 0x21;

    /// <summary>Message type: SEND.</summary>
    public const byte MsgSend = 0x22;

    /// <summary>Message type: SEND_RESPONSE.</summary>
    public const byte MsgSendResponse = 0x23;

    /// <summary>Message type: CANCEL_TAG.</summary>
    public const byte MsgCancelTag = 0x24;

    /// <summary>Message type: CANCEL_RESPONSE.</summary>
    public const byte MsgCancelResponse = 0x25;

    /// <summary>Message type: CANCEL_ADDRESS.</summary>
    public const byte MsgCancelAddress = 0x26;

    /// <summary>Message type: SNAPSHOT.</summary>
    public const byte MsgSnapshot = 0x28;

    /// <summary>Message type: SNAPSHOT_RESPONSE.</summary>
    public const byte MsgSnapshotResponse = 0x29;

    /// <summary>Message type: CLOSE.</summary>
    public const byte MsgClose = 0x2A;

    /// <summary>Message type: SET_CONFIG.</summary>
    public const byte MsgSetConfig = 0x2C;

    /// <summary>Message type: CONFIG_RESPONSE.</summary>
    public const byte MsgConfigResponse = 0x2D;

    /// <summary>Event: TRANSMITTED.</summary>
    public const byte MsgTransmitted = 0x80;

    /// <summary>Event: DROPPED.</summary>
    public const byte MsgDropped = 0x81;

    /// <summary>Event: RECEIVED.</summary>
    public const byte MsgReceived = 0x82;

    /// <summary>Event: LINK_STATE.</summary>
    public const byte MsgLinkState = 0x83;

    /// <summary>Event: CHANNEL_BUSY.</summary>
    public const byte MsgChannelBusy = 0x84;

    /// <summary>Event: CONGESTION.</summary>
    public const byte MsgCongestion = 0x85;

    /// <summary>Event: OCCUPANCY.</summary>
    public const byte MsgOccupancy = 0x86;

    /// <summary>Event: CLOSED.</summary>
    public const byte MsgClosed = 0x87;

    /// <summary>Computes CRC-16/X.25 (reflected 0x8408, initial 0xffff, final complement).</summary>
    public static ushort Crc16X25(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0x8408) : (ushort)(crc >> 1);
            }
        }

        return (ushort)~crc;
    }

    /// <summary>Encodes bytes with COBS; the result contains no zero bytes.</summary>
    public static byte[] CobsEncode(ReadOnlySpan<byte> data)
    {
        var output = new List<byte>(data.Length + data.Length / 254 + 2);
        int pos = 0;
        while (true)
        {
            int limit = Math.Min(pos + 254, data.Length);
            int zero = -1;
            for (int i = pos; i < limit; i++)
            {
                if (data[i] == 0)
                {
                    zero = i;
                    break;
                }
            }

            if (zero < 0)
            {
                int block = limit - pos;
                output.Add((byte)(block + 1));
                for (int i = pos; i < limit; i++)
                {
                    output.Add(data[i]);
                }

                pos = limit;
                if (pos >= data.Length)
                {
                    break;
                }
            }
            else
            {
                int block = zero - pos;
                output.Add((byte)(block + 1));
                for (int i = pos; i < zero; i++)
                {
                    output.Add(data[i]);
                }

                pos = zero + 1;
                if (pos == data.Length)
                {
                    output.Add(1);
                    break;
                }
            }
        }

        return [.. output];
    }

    /// <summary>Decodes a COBS stream without its zero delimiters.</summary>
    /// <exception cref="FormatException">The stream is empty, contains zero or overruns.</exception>
    public static byte[] CobsDecode(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0)
        {
            throw new FormatException("empty COBS input");
        }

        var output = new List<byte>(data.Length);
        int pos = 0;
        while (pos < data.Length)
        {
            byte code = data[pos++];
            if (code == 0)
            {
                throw new FormatException("zero byte inside COBS stream");
            }

            int end = pos + code - 1;
            if (end > data.Length)
            {
                throw new FormatException("COBS block overruns input");
            }

            for (int i = pos; i < end; i++)
            {
                output.Add(data[i]);
            }

            pos = end;
            if (code < 0xFF && pos < data.Length)
            {
                output.Add(0);
            }
        }

        return [.. output];
    }

    /// <summary>Builds a complete framed message: 0x00 + COBS(body) + 0x00.</summary>
    public static byte[] EncodeFrame(
        byte messageType, ReadOnlySpan<byte> payload = default, ushort seq = 0,
        ushort ack = 0, byte flags = 0)
    {
        byte[] body = new byte[HeaderSize + payload.Length + 2];
        body[0] = Version;
        body[1] = messageType;
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(2, 2), seq);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4, 2), ack);
        body[6] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(7, 2), (ushort)payload.Length);
        payload.CopyTo(body.AsSpan(HeaderSize));
        ushort crc = Crc16X25(body.AsSpan(0, HeaderSize + payload.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(HeaderSize + payload.Length, 2), crc);
        byte[] encoded = CobsEncode(body);
        byte[] frame = new byte[encoded.Length + 2];
        frame[0] = 0;
        encoded.CopyTo(frame, 1);
        frame[^1] = 0;
        return frame;
    }

    /// <summary>Decodes a COBS-decoded body into a wire message.</summary>
    public static bool TryDecodeFrame(ReadOnlySpan<byte> body, out WireMessage message)
    {
        message = default;
        if (body.Length < HeaderSize + 2 || body.Length > MaxDecodedFrame)
        {
            return false;
        }

        if (body[0] != Version)
        {
            return false;
        }

        ushort length = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(7, 2));
        if (body.Length != HeaderSize + length + 2)
        {
            return false;
        }

        ushort got = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(HeaderSize + length, 2));
        if (got != Crc16X25(body[..(HeaderSize + length)]))
        {
            return false;
        }

        message = new WireMessage(
            body[1],
            BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(2, 2)),
            BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(4, 2)),
            body[6],
            body.Slice(HeaderSize, length).ToArray());
        return true;
    }

    /// <summary>Builds the version 2 HELLO payload.</summary>
    public static byte[] EncodeHello(string clientName, ushort hostMaxFrame = MaxDecodedFrame, uint hostFeatures = HostFeatures)
    {
        byte[] name = Encoding.UTF8.GetBytes(clientName);
        if (name.Length > 31)
        {
            throw new ArgumentException("client name must be at most 31 bytes", nameof(clientName));
        }

        var payload = new List<byte>(9 + name.Length);
        payload.Add(Version);
        payload.Add(Version);
        payload.Add((byte)(hostMaxFrame & 0xFF));
        payload.Add((byte)(hostMaxFrame >> 8));
        AddU32(payload, hostFeatures);
        payload.Add((byte)name.Length);
        payload.AddRange(name);
        return [.. payload];
    }

    /// <summary>Encodes one link address in the wire address form.</summary>
    public static void WriteAddress(List<byte> output, LinkAddress address)
    {
        if (address.IsEveryone)
        {
            output.Add(0xFF);
            return;
        }

        if (address.IsKeyOnly)
        {
            output.Add(0xFE);
            AddU32(output, address.Key);
            return;
        }

        ReadOnlySpan<byte> bytes = address.Bytes;
        if (bytes.Length is < 1 or > 32)
        {
            throw new ArgumentException("a link address is 1 to 32 bytes", nameof(address));
        }

        output.Add((byte)bytes.Length);
        for (int i = 0; i < bytes.Length; i++)
        {
            output.Add(bytes[i]);
        }
    }

    /// <summary>Builds the SET_IDENTITY request payload.</summary>
    public static byte[] EncodeSetIdentity(string callsign)
    {
        byte[] ascii = Encoding.ASCII.GetBytes(callsign);
        if (ascii.Length is < 1 or > 16)
        {
            throw new ArgumentException("identity must be 1 to 16 characters", nameof(callsign));
        }

        byte[] payload = new byte[1 + ascii.Length];
        payload[0] = (byte)ascii.Length;
        ascii.CopyTo(payload, 1);
        return payload;
    }

    /// <summary>Builds a SEND request payload.</summary>
    public static byte[] EncodeSend(
        ReadOnlyMemory<byte> datagram, LinkAddress to, LinkAddress from, uint tag,
        byte protocol = 0, bool expedited = false, bool reportWanted = false)
    {
        if (datagram.Length is < 1 or > ushort.MaxValue)
        {
            throw new ArgumentException("a datagram is 1 to 65535 bytes", nameof(datagram));
        }

        if (from.IsEmpty || from.IsEveryone)
        {
            throw new ArgumentException("a from address must not be empty or Everyone", nameof(from));
        }

        var payload = new List<byte>(datagram.Length + 32);
        AddU32(payload, tag);
        payload.Add((byte)((expedited ? 0x01 : 0) | (reportWanted ? 0x02 : 0)));
        payload.Add(protocol);
        WriteAddress(payload, to);
        WriteAddress(payload, from);
        payload.Add((byte)(datagram.Length & 0xFF));
        payload.Add((byte)(datagram.Length >> 8));
        for (int i = 0; i < datagram.Length; i++)
        {
            payload.Add(datagram.Span[i]);
        }

        return [.. payload];
    }

    /// <summary>Builds the META_GET payload for selected keys.</summary>
    public static byte[] EncodeMetaGet(params ushort[] keys)
    {
        byte[] payload = new byte[2 + keys.Length * 2];
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(0, 2), (ushort)keys.Length);
        for (int i = 0; i < keys.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2 + i * 2, 2), keys[i]);
        }

        return payload;
    }

    /// <summary>Reads a little-endian u32 from a reader position.</summary>
    internal static void AddU32(List<byte> output, uint value)
    {
        output.Add((byte)(value & 0xFF));
        output.Add((byte)((value >> 8) & 0xFF));
        output.Add((byte)((value >> 16) & 0xFF));
        output.Add((byte)((value >> 24) & 0xFF));
    }
}

/// <summary>One decoded wire message without its CRC and COBS framing.</summary>
/// <param name="Type">Message type.</param>
/// <param name="Seq">Sender reliable sequence, or 0.</param>
/// <param name="Ack">Acknowledged sequence for MSG_ACK.</param>
/// <param name="Flags">Header flags.</param>
/// <param name="Payload">Message payload bytes.</param>
public readonly record struct WireMessage(
    byte Type, ushort Seq, ushort Ack, byte Flags, byte[] Payload);

/// <summary>Reads little-endian fields and link addresses from a wire payload.</summary>
internal ref struct WireReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _pos;

    public WireReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _pos = 0;
    }

    public int Remaining => _data.Length - _pos;

    public byte U8()
    {
        if (_pos >= _data.Length)
        {
            throw new FormatException("wire payload too short");
        }

        return _data[_pos++];
    }

    public ushort U16()
    {
        ReadOnlySpan<byte> span = Take(2);
        return BinaryPrimitives.ReadUInt16LittleEndian(span);
    }

    public uint U32()
    {
        ReadOnlySpan<byte> span = Take(4);
        return BinaryPrimitives.ReadUInt32LittleEndian(span);
    }

    public ulong U64()
    {
        ReadOnlySpan<byte> span = Take(8);
        return BinaryPrimitives.ReadUInt64LittleEndian(span);
    }

    public short I16()
    {
        ReadOnlySpan<byte> span = Take(2);
        return BinaryPrimitives.ReadInt16LittleEndian(span);
    }

    public ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || _pos + count > _data.Length)
        {
            throw new FormatException("wire payload too short");
        }

        ReadOnlySpan<byte> span = _data.Slice(_pos, count);
        _pos += count;
        return span;
    }

    public void RequireEnd()
    {
        if (_pos != _data.Length)
        {
            throw new FormatException("wire payload has trailing bytes");
        }
    }

    public LinkAddress Address()
    {
        byte tag = U8();
        if (tag == 0xFF)
        {
            return LinkAddress.Everyone;
        }

        if (tag == 0xFE)
        {
            return LinkAddress.FromKey(U32());
        }

        if (tag is >= 1 and <= 32)
        {
            return new LinkAddress(Take(tag));
        }

        throw new FormatException($"invalid address tag 0x{tag:X2}");
    }
}
