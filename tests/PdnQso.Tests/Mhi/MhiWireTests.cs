using System.Buffers.Binary;
using System.Text;
using Packet.ModemHost;
using PdnQso.Link.Mhi;

namespace PdnQso.Tests.Host;

/// <summary>
/// The byte-level half of the MHI wire format: framing, CRC, COBS, addresses
/// and the request payloads. Pinned against known values where the format defines them.
/// </summary>
public class MhiWireTests
{
    [Theory]
    [InlineData(0x04, "78563412", 0, 0, "0003010401010101020407785634126AD700")]
    [InlineData(0x03, "", 0, 65535, "000301030103FFFF010103424600")]
    [InlineData(0x2a, "", 1, 0, "0004012A01010101010103ECF300")]
    public void Matches_Mhi_Conformance_Vectors(
        byte type, string payload, ushort seq, ushort ack, string encoded)
    {
        MhiWire.EncodeFrame(type, Convert.FromHexString(payload), seq, ack)
            .Should().Equal(Convert.FromHexString(encoded));
    }

    [Fact]
    public void Crc16X25_Matches_The_Standard_Check_Value_And_Uses_Little_Endian_On_The_Wire()
    {
        MhiWire.Crc16X25("123456789"u8).Should().Be(0x906E);

        byte[] frame = MhiWire.EncodeFrame(MhiWire.MsgPing, [1, 2, 3, 4]);
        frame[0].Should().Be(0);
        frame[^1].Should().Be(0);
        byte[] cobs = frame[1..^1];
        byte[] decoded = MhiWire.CobsDecode(cobs);
        MhiWire.TryDecodeFrame(decoded, out WireMessage message).Should().BeTrue();
        message.Type.Should().Be(MhiWire.MsgPing);
        message.Payload.Should().Equal(1, 2, 3, 4);
    }

    [Fact]
    public void Cobs_Encoding_Matches_The_Worked_Examples_And_Round_Trips()
    {
        MhiWire.CobsEncode([0x00]).Should().Equal(0x01, 0x01);
        MhiWire.CobsEncode([0x11, 0x22, 0x00, 0x33]).Should().Equal(0x03, 0x11, 0x22, 0x02, 0x33);
        MhiWire.CobsDecode([0x03, 0x11, 0x22, 0x02, 0x33]).Should().Equal(0x11, 0x22, 0x00, 0x33);

        byte[] data = new byte[700];
        new Random(7).NextBytes(data);
        data[0] = 0;
        data[^1] = 0;
        data[254] = 0;
        byte[] encoded = MhiWire.CobsEncode(data);
        encoded.Should().NotContain((byte)0);
        MhiWire.CobsDecode(encoded).Should().Equal(data);
    }

    [Fact]
    public void A_Corrupted_Or_Wrong_Version_Frame_Is_Rejected()
    {
        byte[] frame = MhiWire.EncodeFrame(MhiWire.MsgHello, [1, 2, 3]);
        byte[] decoded = MhiWire.CobsDecode(frame[1..^1]);
        decoded[^1] ^= 0x01;
        MhiWire.TryDecodeFrame(decoded, out _).Should().BeFalse();

        byte[] wrongVersion = MhiWire.CobsDecode(frame[1..^1]);
        wrongVersion[0] = 2;
        ushort crc = MhiWire.Crc16X25(wrongVersion.AsSpan(0, wrongVersion.Length - 2));
        BinaryPrimitives.WriteUInt16LittleEndian(wrongVersion.AsSpan(wrongVersion.Length - 2), crc);
        MhiWire.TryDecodeFrame(wrongVersion, out _).Should().BeFalse();
    }

    [Fact]
    public void Hello_Carries_The_Wire_Version_And_The_Host_Feature_Mask()
    {
        byte[] payload = MhiWire.EncodeHello("pdn-qso");

        MhiWire.EncodeFrame(MhiWire.MsgHello, payload).Should().Equal(
            Convert.FromHexString("0003010101010101021006010180020701010B0770646E2D71736FD95900"));
        payload[0].Should().Be(1);
        payload[1].Should().Be(1);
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
            MhiWire.WriteAddress(bytes, address);
            return [.. bytes];
        }

        Encode(LinkAddress.Everyone).Should().Equal(0xFF);
        Encode(LinkAddress.FromKey(0x12345678)).Should().Equal(0xFE, 0x78, 0x56, 0x34, 0x12);
        Encode(LinkAddress.FromAscii("QSO")).Should().Equal(3, (byte)'Q', (byte)'S', (byte)'O');
    }

    [Fact]
    public void Send_Encodes_Tag_Flags_Protocol_Addresses_And_Counted_Datagram()
    {
        byte[] payload = MhiWire.EncodeSend(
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
