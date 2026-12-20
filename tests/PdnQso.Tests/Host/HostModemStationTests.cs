using Packet.ModemHost;
using Packet.SoundModem.Modems;
using PdnQso.Link;
using PdnQso.Link.Host;
using PdnQso.Tests.Time;

namespace PdnQso.Tests.Host;

/// <summary>
/// A station over the Packet.ModemHost contract, independent of the wire client: frames go
/// out as protocol 0 datagrams, received datagrams come back as raw frames, the channel gate
/// holds sends while busy, and a drop or close faults a waiting send.
/// </summary>
public class HostModemStationTests
{
    private static StationOptions Options(string callsign = "M0LTE-7") => new()
    {
        Callsign = callsign,
        BusyPollInterval = TimeSpan.FromMilliseconds(20),
        BusyWaitTimeout = TimeSpan.FromSeconds(30),
    };

    private sealed class FakeModem : IPacketModem
    {
        public sealed record SentCall(
            byte[] Datagram, LinkAddress To, LinkAddress From, byte Protocol, HostTag Tag,
            bool ReportWanted, SendPriority Priority);

        public List<SentCall> Sent { get; } = [];
        public bool AutoTransmit { get; init; } = true;
        public bool FailSendWithQueueFull { get; set; }
        public ModemCapabilities Capabilities { get; } = new()
        {
            ExactTransmitted = true,
            Cancel = true,
            ChannelBusy = true,
            Congestion = true,
            Occupancy = true,
            ExpeditedFirstSlot = true,
        };
        public double NowSeconds => 0;
        public event Action<ReceivedEvent>? Received;
        public event Action<ReceivingEvent>? Receiving { add { } remove { } }
        public event Action<BurstFinishedEvent>? BurstFinished { add { } remove { } }
        public event Action<TransmittedEvent>? Transmitted;
        public event Action<DroppedEvent>? Dropped;
        public event Action<LinkStateEvent>? LinkState { add { } remove { } }
        public event Action<ChannelBusyEvent>? ChannelBusy;
        public event Action<PathReportEvent>? PathReport { add { } remove { } }
        public event Action<BurstNotDecodedEvent>? BurstNotDecoded { add { } remove { } }
        public event Action<CongestionEvent>? Congestion { add { } remove { } }
        public event Action<ChannelOccupancyEvent>? ChannelOccupancyReported { add { } remove { } }

        public IdentityResult SetIdentity(string callsign) => IdentityResult.Accepted;

        public SendResult Send(
            ReadOnlyMemory<byte> datagram, LinkAddress to, LinkAddress from, byte protocol,
            HostTag tag, bool reportWanted, SendPriority priority)
        {
            if (FailSendWithQueueFull)
            {
                return SendResult.QueueFull;
            }

            var call = new SentCall(datagram.ToArray(), to, from, protocol, tag, reportWanted, priority);
            Sent.Add(call);
            if (AutoTransmit)
            {
                Complete(call);
            }

            return SendResult.Accepted;
        }

        public void Complete(SentCall call) =>
            Transmitted?.Invoke(new TransmittedEvent(
                call.Tag, call.To, 1, 9, 600, 0.25, 0, 0, 0));

        public void CompleteLast() => Complete(Sent[^1]);

        public void Drop(HostTag tag, DropReason reason) =>
            Dropped?.Invoke(new DroppedEvent(tag, reason));

        public void SetBusy(bool busy) => ChannelBusy?.Invoke(new ChannelBusyEvent(busy));

        public void EmitReceived(byte[] datagram, byte protocol = 0, double? quality = null) =>
            Received?.Invoke(new ReceivedEvent(
                datagram, null, protocol, Addressing.Unknown, null, quality));

        public int Cancel(HostTag tag) => 0;

        public int Cancel(LinkAddress address) => 0;

        public IReadOnlyList<LinkStateEvent> Snapshot() => [];
    }

    private static async Task<(HostModemStation Station, FakeModem Modem)> MakeAsync(
        FakeModem? modem = null, TimeProvider? time = null, bool canTransmit = true)
    {
        var fake = modem ?? new FakeModem();
        var station = new HostModemStation(
            Options(), fake, "qpsk600", "nino:/dev/ttyACM0", canTransmit, timeProvider: time,
            maxFrameBytes: 512, bitRateBps: 600);
        station.Start();
        await Task.CompletedTask;
        return (station, fake);
    }

    [Fact]
    public async Task A_Link_Frame_Goes_Out_As_Protocol_Zero_With_Ax25_Addresses_And_Is_Shown_After_Completion()
    {
        (HostModemStation station, FakeModem modem) = await MakeAsync();
        await using var owned = station;
        LinkFrame? shown = null;
        station.FrameTransmitted += (frame, _) => shown = frame;
        LinkFrame sentFrame = station.Frame(LinkFrameType.Chat, 7, "hello"u8);

        await station.SendAsync(sentFrame);

        modem.Sent.Should().ContainSingle();
        FakeModem.SentCall call = modem.Sent[0];
        call.Protocol.Should().Be(LinkProtocol.Ax25Frame);
        call.Datagram.Should().Equal(sentFrame.Encode());
        call.To.Should().Be(LinkAddress.FromAscii("QSO"));
        call.From.Should().Be(LinkAddress.FromAscii("M0LTE-7"));
        call.Priority.Should().Be(SendPriority.Ordinary);
        call.ReportWanted.Should().BeFalse();
        shown.Should().NotBeNull();
    }

    [Fact]
    public async Task A_Received_Datagram_Is_Logged_And_Raises_Raw_And_Decoded_Frame_Events()
    {
        (HostModemStation station, FakeModem modem) = await MakeAsync();
        await using var owned = station;
        byte[] raw = new LinkFrame("G0OLD-1", LinkFrameType.Chat, 3, "59"u8).Encode();
        var rawHeard = new List<(byte[] Frame, FrameQuality Quality)>();
        var decoded = new List<(LinkFrame Frame, FrameQuality Quality)>();
        station.RawFrameReceived += (frame, quality) => rawHeard.Add((frame, quality));
        station.FrameReceived += (frame, quality) => decoded.Add((frame, quality));

        modem.EmitReceived(raw, 0, 12.5);

        rawHeard.Should().ContainSingle();
        rawHeard[0].Frame.Should().Equal(raw);
        rawHeard[0].Quality.Mode.Should().Be("qpsk600");
        rawHeard[0].Quality.SnrDb.Should().Be(12.5);
        decoded.Should().ContainSingle();
        decoded[0].Frame.Source.Should().Be("G0OLD-1");
        decoded[0].Frame.Payload.ToArray().Should().Equal("59"u8.ToArray());
    }

    [Fact]
    public async Task A_Busy_Channel_Holds_The_Send_Until_The_Modem_Reports_Clear()
    {
        var clock = new VirtualClock();
        (HostModemStation station, FakeModem modem) = await MakeAsync(time: clock);
        await using var owned = station;
        modem.SetBusy(true);

        Task send = station.SendAsync(station.Frame(LinkFrameType.Chat, 1, "wait"u8));
        await VirtualTime.UntilAsync(clock, () => clock.Elapsed >= TimeSpan.FromSeconds(2), "two seconds of carrier");
        modem.Sent.Should().BeEmpty();

        modem.SetBusy(false);
        await VirtualTime.RunAsync(clock, send);
        modem.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task A_Dropped_Or_Closed_Transmission_Faults_The_Send()
    {
        var modem = new FakeModem { AutoTransmit = false };
        (HostModemStation station, FakeModem fake) = await MakeAsync(modem);
        await using var owned = station;

        Task send = station.SendAsync(station.Frame(LinkFrameType.Chat, 1, "lost"u8));
        fake.Drop(modem.Sent[0].Tag, DropReason.LinkClosed);

        await FluentActions.Awaiting(() => send).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*LinkClosed*");
    }

    [Fact]
    public async Task A_Refused_Send_Is_Reported_Without_Hanging_Or_Leaving_A_Waiter()
    {
        var modem = new FakeModem { FailSendWithQueueFull = true };
        (HostModemStation station, _) = await MakeAsync(modem);
        await using var owned = station;

        Func<Task> act = () => station.SendAsync(station.Frame(LinkFrameType.Chat, 1, "full"u8));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*queue is full*");
        modem.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Monitor_Only_Locks_The_Transmitter_Out()
    {
        var modem = new FakeModem();
        (HostModemStation station, _) = await MakeAsync(modem, canTransmit: false);
        await using var owned = station;

        Func<Task> act = () => station.SendAsync(station.Frame(LinkFrameType.Chat, 1, "no"u8));

        await act.Should().ThrowAsync<InvalidOperationException>();
        modem.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task There_Is_No_Soundmodem_Underneath_And_Air_Time_Uses_The_Bit_Rate()
    {
        (HostModemStation station, _) = await MakeAsync();
        await using var owned = station;

        station.Modem.Should().BeNull();
        station.Power.CanSet.Should().BeFalse();
        station.Mode.Should().Be("qpsk600");
        station.DeviceName.Should().Be("nino:/dev/ttyACM0");
        station.EstimateAirTime(100).Should().BeGreaterThan(TimeSpan.FromSeconds(1));
    }
}
