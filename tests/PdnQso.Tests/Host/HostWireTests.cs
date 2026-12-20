using System.Buffers.Binary;
using System.Text;
using Packet.ModemHost;
using PdnQso.Link.Host;

namespace PdnQso.Tests.Host;

/// <summary>
/// The byte-level half of the host-interface wire format: framing, CRC, COBS, addresses
/// and the request payloads. Pinned against known values where the format defines them.
/// </summary>
public class HostWireTests
{
    [Fact]
    public void Crc16X25_Matches_The_Standard_Check_Value_And_Uses_Little_Endian_On_The_Wire()
    {
        HostWire.Crc16X25("123456789"u8).Should().Be(0x906E);

        byte[] frame = HostWire.EncodeFrame(HostWire.MsgPing, [1, 2, 3, 4]);
        frame[0].Should().Be(0);
        frame[^1].Should().Be(0);
        byte[] cobs = frame[1..^1];
        byte[] decoded = HostWire.CobsDecode(cobs);
        HostWire.TryDecodeFrame(decoded, out WireMessage message).Should().BeTrue();
        message.Type.Should().Be(HostWire.MsgPing);
        message.Payload.Should().Equal(1, 2, 3, 4);
    }

    [Fact]
    public void Cobs_Encoding_Matches_The_Worked_Examples_And_Round_Trips()
    {
        HostWire.CobsEncode([0x00]).Should().Equal(0x01, 0x01);
        HostWire.CobsEncode([0x11, 0x22, 0x00, 0x33]).Should().Equal(0x03, 0x11, 0x22, 0x02, 0x33);
        HostWire.CobsDecode([0x03, 0x11, 0x22, 0x02, 0x33]).Should().Equal(0x11, 0x22, 0x00, 0x33);

        byte[] data = new byte[700];
        new Random(7).NextBytes(data);
        data[0] = 0;
        data[^1] = 0;
        data[254] = 0;
        byte[] encoded = HostWire.CobsEncode(data);
        encoded.Should().NotContain((byte)0);
        HostWire.CobsDecode(encoded).Should().Equal(data);
    }

    [Fact]
    public void A_Corrupted_Or_Wrong_Version_Frame_Is_Rejected()
    {
        byte[] frame = HostWire.EncodeFrame(HostWire.MsgHello, [1, 2, 3]);
        byte[] decoded = HostWire.CobsDecode(frame[1..^1]);
        decoded[^1] ^= 0x01;
        HostWire.TryDecodeFrame(decoded, out _).Should().BeFalse();

        byte[] wrongVersion = HostWire.CobsDecode(frame[1..^1]);
        wrongVersion[0] = 1;
        ushort crc = HostWire.Crc16X25(wrongVersion.AsSpan(0, wrongVersion.Length - 2));
        BinaryPrimitives.WriteUInt16LittleEndian(wrongVersion.AsSpan(wrongVersion.Length - 2), crc);
        HostWire.TryDecodeFrame(wrongVersion, out _).Should().BeFalse();
    }

    [Fact]
    public void Hello_Carries_Version_Two_And_The_Host_Feature_Mask()
    {
        byte[] payload = HostWire.EncodeHello("pdn-qso");

        payload[0].Should().Be(2);
        payload[1].Should().Be(2);
        BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(2, 2)).Should().Be(640);
        BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(4, 4)).Should().Be(0x07);
        payload[8].Should().Be(7);
        Encoding.ASCII.GetString(payload.AsSpan(9)).Should().Be("pdn-qso");
    }

    [Fact]
    public void Addresses_Are_Encoded_As_Everyone_Key_Only_Or_Length_Prefixed()
    {
        static byte[] Encode(LinkAddress address)
        {
            var bytes = new List<byte>();
            HostWire.WriteAddress(bytes, address);
            return [.. bytes];
        }

        Encode(LinkAddress.Everyone).Should().Equal(0xFF);
        Encode(LinkAddress.FromKey(0x12345678)).Should().Equal(0xFE, 0x78, 0x56, 0x34, 0x12);
        Encode(LinkAddress.FromAscii("QSO")).Should().Equal(3, (byte)'Q', (byte)'S', (byte)'O');
    }

    [Fact]
    public void Send_Encodes_Tag_Flags_Protocol_Addresses_And_Counted_Datagram()
    {
        byte[] payload = HostWire.EncodeSend(
            "hello"u8.ToArray(), LinkAddress.FromAscii("QSO"), LinkAddress.FromAscii("M0LTE-7"),
            0x01020304, protocol: 0xCC, expedited: true, reportWanted: true);

        BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(0, 4)).Should().Be(0x01020304);
        payload[4].Should().Be(0x03);
        payload[5].Should().Be(0xCC);
        payload[6].Should().Be(3);
        payload[7..10].Should().Equal((byte)'Q', (byte)'S', (byte)'O');
        payload[11..18].Should().Equal((byte)'M', (byte)'0', (byte)'L', (byte)'T', (byte)'E', (byte)'-', (byte)'7');
        BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(18, 2)).Should().Be(5);
        Encoding.ASCII.GetString(payload.AsSpan(20)).Should().Be("hello");
    }
}
