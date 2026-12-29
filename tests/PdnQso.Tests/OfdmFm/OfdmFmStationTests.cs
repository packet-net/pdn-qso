using Packet.ModemHost;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Modems;
using PdnQso.Link;
using PdnQso.Link.Audio;
using PdnQso.Link.Devices;
using PdnQso.Link.OfdmFm;
using PdnQso.Tests.Time;

namespace PdnQso.Tests.OfdmFm;

/// <summary>
/// The OFDM-FM station's side of <see cref="IPacketModem"/>: datagram addressing, size limits,
/// completion and drop handling, and the mapping onto <see cref="IStation"/>.
/// </summary>
public class OfdmFmStationTests
{
    private static StationOptions Options(string callsign = "M0LTE-7", string? correspondent = null) => new()
    {
        Callsign = callsign,
        Correspondent = correspondent,
    };

    private sealed class FakeModem : IPacketModem
    {
        public sealed record SentCall(
            byte[] Datagram, LinkAddress To, LinkAddress From, byte Protocol, HostTag Tag,
            bool ReportWanted, SendPriority Priority);

        public List<SentCall> Sent { get; } = [];
        public List<HostTag> Cancelled { get; } = [];
        public bool AutoTransmit { get; set; } = true;
        public SendResult? RefuseWith { get; set; }
        public string? Identity { get; private set; }
        public ModemCapabilities Capabilities { get; } = new()
        {
            Adaptive = true,
            ExactTransmitted = true,
            Cancel = true,
            ChannelBusy = true,
            ReceivingBracket = true,
            SenderAddress = true,
            Quality = true,
        };

        public double NowSeconds => 0;

        public event Action<ReceivedEvent>? Received;
        public event Action<ReceivingEvent>? Receiving;
        public event Action<BurstFinishedEvent>? BurstFinished;
        public event Action<TransmittedEvent>? Transmitted;
        public event Action<DroppedEvent>? Dropped;
        public event Action<LinkStateEvent>? LinkState { add { } remove { } }
        public event Action<ChannelBusyEvent>? ChannelBusy { add { } remove { } }
        public event Action<PathReportEvent>? PathReport { add { } remove { } }
        public event Action<BurstNotDecodedEvent>? BurstNotDecoded { add { } remove { } }
        public event Action<CongestionEvent>? Congestion { add { } remove { } }
        public event Action<ChannelOccupancyEvent>? ChannelOccupancyReported { add { } remove { } }

        public IdentityResult SetIdentity(string callsign)
        {
            Identity = callsign;
            return IdentityResult.Accepted;
        }

        public SendResult Send(
            ReadOnlyMemory<byte> datagram, LinkAddress to, LinkAddress from, byte protocol,
            HostTag tag, bool reportWanted, SendPriority priority)
        {
            if (RefuseWith is SendResult refusal)
            {
                return refusal;
            }

            var call = new SentCall(datagram.ToArray(), to, from, protocol, tag, reportWanted, priority);
            Sent.Add(call);
            if (AutoTransmit)
            {
                Complete(call);
            }

            return SendResult.Accepted;
        }

        public void Complete(SentCall call, double rateBps = 600) =>
            Transmitted?.Invoke(new TransmittedEvent(
                call.Tag, call.To, 1, 9, rateBps, 0.25, 0, 0, 0));

        public void Drop(HostTag tag, DropReason reason) =>
            Dropped?.Invoke(new DroppedEvent(tag, reason));

        public void EmitReceived(
            byte[] datagram, LinkAddress? from = null, byte protocol = 0, double? quality = null) =>
            Received?.Invoke(new ReceivedEvent(
                datagram, from, protocol, Addressing.ToThisStation, null, quality));

        public void EmitReceiving(LinkAddress from) =>
            Receiving?.Invoke(new ReceivingEvent(from, 0));

        public void EmitBurstFinished(LinkAddress from) =>
            BurstFinished?.Invoke(new BurstFinishedEvent(from, true));

        public int Cancel(HostTag tag)
        {
            Cancelled.Add(tag);
            return 1;
        }

        public int Cancel(LinkAddress address) => 0;

        public IReadOnlyList<LinkStateEvent> Snapshot() => [];
    }

    private sealed class FakeDevice : IChannelAudioDevice
    {
        public FakeDevice(bool canTransmit = true)
        {
            CanTransmit = canTransmit;
        }

        public string Name => "fake:0";
        public int SampleRate => OfdmFmStation.SampleRate;
        public bool CanTransmit { get; }
        public bool Ptt { get; set; }
        public IPowerControl Power => NoPowerControl.Instance;
        public bool Started { get; private set; }
        public bool Disposed { get; private set; }
        public bool TransmitterRan { get; private set; }

        public event Action<float[]>? SamplesReceived { add { } remove { } }
        public event Action<bool>? PttChanged { add { } remove { } }

        public void Start() => Started = true;

        public Task TransmitAsync(
            ReadOnlyMemory<float> samples, CancellationToken cancellationToken = default) =>
            CanTransmit
                ? Task.CompletedTask
                : throw new InvalidOperationException("receive only");

        public Task RunTransmitterAsync(
            SoundModemChannel channel, CancellationToken cancellationToken = default)
        {
            TransmitterRan = true;
            return Task.CompletedTask;
        }

        public void Dispose() => Disposed = true;
    }

    private static (OfdmFmStation Station, FakeModem Modem, FakeDevice Device) Make(
        StationOptions? options = null, bool canTransmit = true, FakeModem? modem = null)
    {
        FakeModem fake = modem ?? new FakeModem();
        var device = new FakeDevice(canTransmit);
        var time = new VirtualClock();
        var channel = new SoundModemChannel(OfdmFmStation.SampleRate, time, randomSeed: 1);
        var station = new OfdmFmStation(
            options ?? Options(), device, fake, channel, timeProvider: time);
        station.Start();
        return (station, fake, device);
    }

    [Fact]
    public async Task A_first_frame_goes_to_everyone_and_a_heard_frame_teaches_the_unicast_peer()
    {
        (OfdmFmStation station, FakeModem modem, _) = Make();
        await using var owned = station;
        var heard = new List<(LinkFrame Frame, FrameQuality Quality)>();
        var raw = new List<byte[]>();
        station.FrameReceived += (frame, quality) => heard.Add((frame, quality));
        station.RawFrameReceived += (frame, _) => raw.Add(frame);

        LinkFrame first = station.Frame(LinkFrameType.Hello, 1);
        await station.SendAsync(first);

        modem.Sent.Should().ContainSingle();
        FakeModem.SentCall call = modem.Sent[0];
        call.To.Should().Be(LinkAddress.Everyone, "the peer has not been heard yet");
        call.From.Should().Be(LinkAddress.FromAscii("M0LTE-7"));
        call.Protocol.Should().Be(LinkProtocol.Ax25Frame);
        call.Datagram.Should().Equal(first.Encode());

        byte[] fromPeer = new LinkFrame("G0OLD-1", LinkFrameType.Hello, 2).Encode();
        modem.EmitReceived(fromPeer, LinkAddress.FromAscii("G0OLD-1"), quality: 12.5);
        await VirtualTime.WaitForAsync(() => heard.Count == 1);

        raw.Should().ContainSingle().Which.Should().Equal(fromPeer);
        heard.Should().ContainSingle();
        heard[0].Frame.Source.Should().Be("G0OLD-1");
        heard[0].Quality.Mode.Should().Be(OfdmFmStation.ModeName);
        heard[0].Quality.SnrDb.Should().Be(12.5);

        await station.SendAsync(station.Frame(LinkFrameType.Hello, 3));
        modem.Sent.Should().HaveCount(2);
        modem.Sent[1].To.Should().Be(
            LinkAddress.FromAscii("G0OLD-1"), "now the datagram can be rate adapted unicast");
    }

    [Fact]
    public async Task A_configured_correspondent_is_addressed_from_the_first_frame()
    {
        (OfdmFmStation station, FakeModem modem, _) = Make(Options(correspondent: "G0OLD-3"));
        await using var owned = station;

        await station.SendAsync(station.Frame(LinkFrameType.Chat, 1, "hi"u8));

        modem.Sent.Should().ContainSingle();
        modem.Sent[0].To.Should().Be(LinkAddress.FromAscii("G0OLD-3"));
    }

    [Fact]
    public async Task A_frame_above_the_first_contact_limit_is_refused_before_the_modem_sees_it()
    {
        (OfdmFmStation station, FakeModem modem, _) = Make();
        await using var owned = station;

        Func<Task> send = () => station.SendRawAsync(new byte[OfdmFmStation.MaxAx25FrameBytes + 1]);

        await send.Should().ThrowAsync<ArgumentException>().WithMessage("*342*");
        modem.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_cancelled_send_cancels_the_queued_datagram_and_leaves_no_waiter()
    {
        var modem = new FakeModem { AutoTransmit = false };
        var device = new FakeDevice();
        var time = new VirtualClock();
        var station = new OfdmFmStation(
            Options(), device, modem,
            new SoundModemChannel(OfdmFmStation.SampleRate, time, randomSeed: 1), timeProvider: time);
        station.Start();
        await using var owned = station;

        using var stop = new CancellationTokenSource();
        Task send = station.SendAsync(station.Frame(LinkFrameType.Chat, 1, "later"u8), stop.Token);
        modem.Sent.Should().ContainSingle();

        await stop.CancelAsync();
        await FluentActions.Awaiting(() => send).Should().ThrowAsync<OperationCanceledException>();
        modem.Cancelled.Should().ContainSingle().Which.Should().Be(modem.Sent[0].Tag);

        modem.AutoTransmit = true;
        await station.SendAsync(station.Frame(LinkFrameType.Hello, 2));
        modem.Sent.Should().HaveCount(2, "the cancelled send left nothing behind to block the next");
    }

    [Fact]
    public async Task A_dropped_frame_faults_the_send_with_its_reason()
    {
        var modem = new FakeModem { AutoTransmit = false };
        var device = new FakeDevice();
        var time = new VirtualClock();
        var station = new OfdmFmStation(
            Options(), device, modem,
            new SoundModemChannel(OfdmFmStation.SampleRate, time, randomSeed: 1), timeProvider: time);
        station.Start();
        await using var owned = station;

        Task send = station.SendAsync(station.Frame(LinkFrameType.Chat, 1, "lost"u8));
        modem.Drop(modem.Sent[0].Tag, DropReason.NoLongerFits);

        await FluentActions.Awaiting(() => send).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*NoLongerFits*");
    }

    [Fact]
    public async Task A_refused_send_is_reported_and_leaves_no_waiter()
    {
        var modem = new FakeModem { RefuseWith = SendResult.QueueFull };
        (OfdmFmStation station, _, _) = Make(modem: modem);
        await using var owned = station;

        Func<Task> send = () => station.SendAsync(station.Frame(LinkFrameType.Chat, 1, "full"u8));

        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("*queue is full*");
        modem.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_receive_only_device_refuses_to_transmit_and_does_not_start_a_transmitter()
    {
        (OfdmFmStation station, FakeModem modem, FakeDevice device) = Make(canTransmit: false);
        await using var owned = station;

        station.CanTransmit.Should().BeFalse();
        device.TransmitterRan.Should().BeFalse();
        device.Started.Should().BeTrue();
        Func<Task> send = () => station.SendAsync(station.Frame(LinkFrameType.Hello, 1));

        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("*receive only*");
        modem.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task The_bracket_events_and_the_transmitter_lamp_reach_the_station()
    {
        (OfdmFmStation station, FakeModem modem, FakeDevice device) = Make();
        await using var owned = station;

        modem.EmitReceiving(LinkAddress.FromAscii("G0OLD-1"));
        station.Busy.Should().BeTrue("a burst is being decoded");
        modem.EmitBurstFinished(LinkAddress.FromAscii("G0OLD-1"));
        station.Busy.Should().BeFalse();

        device.Ptt = true;
        station.Transmitting.Should().BeTrue();
    }

    [Fact]
    public async Task Station_properties_report_ofdm_fm_without_an_imodem_underneath()
    {
        (OfdmFmStation station, FakeModem modem, _) = Make();
        await using var owned = station;

        station.Mode.Should().Be(OfdmFmStation.ModeName);
        station.Modem.Should().BeNull();
        station.MaxFrameBytes.Should().Be(OfdmFmStation.MaxAx25FrameBytes);
        station.EstimateAirTime(100).Should().BeGreaterThan(TimeSpan.FromSeconds(1));
        modem.Identity.Should().Be("M0LTE", "the licence identity carries no SSID");
    }
}
