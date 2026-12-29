using System.Collections.Concurrent;
using M0LTE.OfdmFm;
using M0LTE.Radio.Audio;
using Packet.ModemHost;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Modems;
using Packet.SoundModem.Modems.OfdmFmStation;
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
        public IdentityResult IdentityOutcome { get; set; } = IdentityResult.Accepted;
        public double ReportedRateBps { get; set; } = 600;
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
        public event Action<LinkStateEvent>? LinkState;
        public event Action<ChannelBusyEvent>? ChannelBusy;
        public event Action<PathReportEvent>? PathReport { add { } remove { } }
        public event Action<BurstNotDecodedEvent>? BurstNotDecoded { add { } remove { } }
        public event Action<CongestionEvent>? Congestion { add { } remove { } }
        public event Action<ChannelOccupancyEvent>? ChannelOccupancyReported { add { } remove { } }

        public IdentityResult SetIdentity(string callsign)
        {
            if (IdentityOutcome != IdentityResult.Accepted)
            {
                return IdentityOutcome;
            }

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

        public void Complete(SentCall call, double? rateBps = null) =>
            Transmitted?.Invoke(new TransmittedEvent(
                call.Tag, call.To, 1, 9, rateBps ?? ReportedRateBps, 0.25, 0, 0, 0));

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

        public void EmitChannelBusy(bool busy) =>
            ChannelBusy?.Invoke(new ChannelBusyEvent(busy));

        public void EmitLinkState(LinkStateEvent state) => LinkState?.Invoke(state);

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
        public bool StartThrows { get; init; }
        public Func<CancellationToken, Task>? Transmitter { get; init; }

        private Action<bool>? _pttChanged;

        public event Action<float[]>? SamplesReceived { add { } remove { } }

        public event Action<bool>? PttChanged
        {
            add => _pttChanged += value;
            remove => _pttChanged -= value;
        }

        public void SetPtt(bool keyed)
        {
            Ptt = keyed;
            _pttChanged?.Invoke(keyed);
        }

        public void Start()
        {
            if (StartThrows)
            {
                throw new IOException("start failed");
            }

            Started = true;
        }

        public Task TransmitAsync(
            ReadOnlyMemory<float> samples, CancellationToken cancellationToken = default) =>
            CanTransmit
                ? Task.CompletedTask
                : throw new InvalidOperationException("receive only");

        public Task RunTransmitterAsync(
            SoundModemChannel channel, CancellationToken cancellationToken = default)
        {
            TransmitterRan = true;
            return Transmitter?.Invoke(cancellationToken) ?? Task.CompletedTask;
        }

        public void Dispose() => Disposed = true;
    }

    private static (OfdmFmStation Station, FakeModem Modem, FakeDevice Device) Make(
        StationOptions? options = null, bool canTransmit = true, FakeModem? modem = null,
        FakeDevice? device = null)
    {
        FakeModem fake = modem ?? new FakeModem();
        FakeDevice radio = device ?? new FakeDevice(canTransmit);
        var time = new VirtualClock();
        var channel = new SoundModemChannel(OfdmFmStation.SampleRate, time, randomSeed: 1);
        var station = new OfdmFmStation(
            options ?? Options(), radio, fake, channel, timeProvider: time);
        station.Start();
        return (station, fake, radio);
    }

    [Fact]
    public async Task A_first_frame_goes_to_everyone_and_a_heard_frame_teaches_the_unicast_peer()
    {
        (OfdmFmStation station, FakeModem modem, _) = Make();
        await using var owned = station;
        var heard = new ConcurrentQueue<(LinkFrame Frame, FrameQuality Quality)>();
        var raw = new ConcurrentQueue<byte[]>();
        station.FrameReceived += (frame, quality) => heard.Enqueue((frame, quality));
        station.RawFrameReceived += (frame, _) => raw.Enqueue(frame);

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
        await VirtualTime.WaitForAsync(() => !heard.IsEmpty);

        raw.Should().ContainSingle().Which.Should().Equal(fromPeer);
        heard.Should().ContainSingle();
        heard.TryDequeue(out (LinkFrame Frame, FrameQuality Quality) firstHeard).Should().BeTrue();
        firstHeard.Frame.Source.Should().Be("G0OLD-1");
        firstHeard.Quality.Mode.Should().Be(OfdmFmStation.ModeName);
        firstHeard.Quality.SnrDb.Should().BeNull(
            "the OFDM-FM host's quality figure is not an SNR on the band-tracker scale");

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
    public async Task The_advertised_ceiling_is_331_bytes_and_one_more_is_refused_before_the_modem_sees_it()
    {
        OfdmFmStation.MaxAx25FrameBytes.Should().Be(331);
        OfdmFmStation.MaxLinkPayloadBytes.Should().Be(313);
        (OfdmFmStation station, FakeModem modem, _) = Make();
        await using var owned = station;

        await station.SendRawAsync(new byte[331]);
        modem.Sent.Should().ContainSingle();

        Func<Task> send = () => station.SendRawAsync(new byte[332]);
        await send.Should().ThrowAsync<ArgumentException>().WithMessage("*331*");
        modem.Sent.Should().ContainSingle();
    }

    [Fact]
    public void The_real_ofdm_fm_host_accepts_the_advertised_ceiling_and_refuses_one_more()
    {
        var channel = new SoundModemChannel(OfdmFmStation.SampleRate, new VirtualClock(), randomSeed: 1);
        using var host = new OfdmFmStationHost(channel, new Random(1), new OfdmFmStationHostOptions
        {
            RunJobsInline = true,
            MorseIdentificationInterval = TimeSpan.Zero,
        });
        host.SetIdentity("M0LTE");
        LinkAddress from = LinkAddress.FromAscii("M0LTE-7");
        LinkAddress to = LinkAddress.FromAscii("G0OLD-1");

        host.Send(
            new byte[OfdmFmStation.MaxAx25FrameBytes], to, from, LinkProtocol.Ax25Frame,
            new HostTag(1)).Should().Be(SendResult.Accepted);
        host.Send(
            new byte[OfdmFmStation.MaxAx25FrameBytes + 1], to, from, LinkProtocol.Ax25Frame,
            new HostTag(2)).Should().Be(SendResult.TooLarge);
    }

    [Fact]
    public async Task The_first_peer_heard_stays_the_unicast_destination_when_another_calls()
    {
        (OfdmFmStation station, FakeModem modem, _) = Make();
        await using var owned = station;
        var heard = new ConcurrentQueue<string>();
        station.FrameReceived += (frame, _) => heard.Enqueue(frame.Source);

        modem.EmitReceived(
            new LinkFrame("G0OLD-1", LinkFrameType.Hello, 2).Encode(),
            LinkAddress.FromAscii("G0OLD-1"));
        modem.EmitReceived(
            new LinkFrame("G1ABC-2", LinkFrameType.Hello, 3).Encode(),
            LinkAddress.FromAscii("G1ABC-2"));
        await VirtualTime.WaitForAsync(() => heard.Count == 2);

        await station.SendAsync(station.Frame(LinkFrameType.Hello, 4));

        modem.Sent.Should().ContainSingle();
        modem.Sent[0].To.Should().Be(LinkAddress.FromAscii("G0OLD-1"));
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
    public async Task Busy_tracks_others_and_not_our_own_transmission()
    {
        (OfdmFmStation station, FakeModem modem, FakeDevice device) = Make();
        await using var owned = station;

        modem.EmitChannelBusy(true);
        station.Busy.Should().BeTrue("the modem reports somebody else on the channel");
        modem.EmitChannelBusy(false);
        station.Busy.Should().BeFalse();

        modem.EmitReceiving(LinkAddress.FromAscii("G0OLD-1"));
        station.Busy.Should().BeTrue("a burst is being decoded");
        device.Ptt = true;
        station.Busy.Should().BeFalse("our own keyup is not somebody else using the channel");
        device.Ptt = false;
        station.Busy.Should().BeTrue();
        modem.EmitBurstFinished(LinkAddress.FromAscii("G0OLD-1"));
        station.Busy.Should().BeFalse();

        device.Ptt = true;
        station.Transmitting.Should().BeTrue();
    }

    [Fact]
    public async Task Station_properties_and_air_time_use_first_contact_bit_rate_then_reported_rate()
    {
        (OfdmFmStation station, FakeModem modem, FakeDevice device) = Make();
        await using var owned = station;

        station.Mode.Should().Be(OfdmFmStation.ModeName);
        station.Modem.Should().BeNull();
        station.MaxFrameBytes.Should().Be(331);
        device.TransmitterRan.Should().BeTrue();
        modem.Identity.Should().Be("M0LTE", "the licence identity carries no SSID");

        double firstContactBps = StandardFormats.Rate(StandardFormats.FirstContact) * 1000.0;
        station.EstimateAirTime(100).TotalSeconds.Should().BeApproximately(
            100 * 8.0 / firstContactBps + 0.14, 0.01);

        modem.ReportedRateBps = 1200;
        await station.SendAsync(station.Frame(LinkFrameType.Hello, 1));
        station.EstimateAirTime(100).TotalSeconds.Should().BeApproximately(
            100 * 8.0 / 1200 + 0.14, 0.01);
    }

    [Fact]
    public async Task Disposing_faults_a_pending_send_and_disposes_the_device()
    {
        var modem = new FakeModem { AutoTransmit = false };
        (OfdmFmStation station, _, FakeDevice device) = Make(modem: modem);
        Task send = station.SendAsync(station.Frame(LinkFrameType.Chat, 1, "waiting"u8));
        modem.Sent.Should().ContainSingle();

        await station.DisposeAsync();

        await FluentActions.Awaiting(() => send).Should().ThrowAsync<ObjectDisposedException>();
        device.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task Disposing_from_inside_a_receive_handler_does_not_self_await_the_delivery_loop()
    {
        (OfdmFmStation station, FakeModem modem, FakeDevice device) = Make();
        var disposed = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        station.FrameReceived += (_, _) => disposed.TrySetResult(station.DisposeAsync().AsTask());
        modem.EmitReceived(
            new LinkFrame("G0OLD-1", LinkFrameType.Hello, 2).Encode(),
            LinkAddress.FromAscii("G0OLD-1"));

        Task dispose = await disposed.Task;
        await dispose;
        device.Disposed.Should().BeTrue();
    }

    [Fact]
    public void A_constructor_failure_disposes_the_device()
    {
        var modem = new FakeModem { IdentityOutcome = IdentityResult.Invalid };
        var device = new FakeDevice();
        var channel = new SoundModemChannel(OfdmFmStation.SampleRate, new VirtualClock(), randomSeed: 1);

        Action build = () => new OfdmFmStation(Options(), device, modem, channel, timeProvider: new VirtualClock());

        build.Should().Throw<InvalidOperationException>().WithMessage("*refused*");
        device.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task A_transmitter_loop_fault_stops_future_sends_and_faults_a_waiting_one()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var device = new FakeDevice { Transmitter = _ => gate.Task };
        var modem = new FakeModem { AutoTransmit = false };
        (OfdmFmStation station, _, _) = Make(modem: modem, device: device);
        await using var owned = station;
        Task send = station.SendAsync(station.Frame(LinkFrameType.Chat, 1, "pending"u8));
        modem.Sent.Should().ContainSingle();

        gate.SetException(new IOException("audio dead"));
        await FluentActions.Awaiting(() => send).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*transmitter has stopped*");
        await VirtualTime.WaitForAsync(() => !station.CanTransmit);
        Func<Task> next = () => station.SendAsync(station.Frame(LinkFrameType.Hello, 2));
        await next.Should().ThrowAsync<InvalidOperationException>().WithMessage("*transmitter has stopped*");
        modem.Cancelled.Should().ContainSingle();
    }

    [Fact]
    public async Task A_fault_fails_a_second_send_waiting_on_the_transmit_lock()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var device = new FakeDevice { Transmitter = _ => gate.Task };
        var modem = new FakeModem { AutoTransmit = false };
        (OfdmFmStation station, _, _) = Make(modem: modem, device: device);
        await using var owned = station;
        Task first = station.SendAsync(station.Frame(LinkFrameType.Chat, 1, "one"u8));
        modem.Sent.Should().ContainSingle();
        Task second = station.SendAsync(station.Frame(LinkFrameType.Chat, 2, "two"u8));

        gate.SetException(new IOException("audio dead"));

        await FluentActions.Awaiting(() => first).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*transmitter has stopped*");
        await FluentActions.Awaiting(() => second).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*transmitter has stopped*");
        modem.Sent.Should().ContainSingle("the second send never reached the dead modem");
    }

    [Fact]
    public async Task Disposing_from_a_handler_after_owned_modem_dispose_yields_still_does_not_deadlock()
    {
        var ownedEntered = new ManualResetEventSlim();
        var releaseOwned = new ManualResetEventSlim();
        var owned = new BlockingDisposable(ownedEntered, releaseOwned);
        var modem = new FakeModem();
        var device = new FakeDevice();
        var time = new VirtualClock();
        var channel = new SoundModemChannel(OfdmFmStation.SampleRate, time, randomSeed: 1);
        var station = new OfdmFmStation(
            Options(), device, modem, channel, owned, timeProvider: time);
        station.Start();
        var disposing = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        station.FrameReceived += (_, _) => disposing.TrySetResult(station.DisposeAsync().AsTask());
        modem.EmitReceived(
            new LinkFrame("G0OLD-1", LinkFrameType.Hello, 2).Encode(),
            LinkAddress.FromAscii("G0OLD-1"));

        Task dispose = await disposing.Task;
        try
        {
            await VirtualTime.WaitForAsync(() => ownedEntered.IsSet);
        }
        finally
        {
            releaseOwned.Set();
        }

        await dispose;
        device.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task A_start_failure_rolls_back_and_leaves_the_station_unusable_until_disposed()
    {
        var transmitterStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transmitterStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var device = new FakeDevice
        {
            StartThrows = true,
            Transmitter = token =>
            {
                transmitterStarted.TrySetResult();
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Cancel()
                {
                    transmitterStopped.TrySetResult();
                    done.TrySetCanceled(token);
                }

                if (token.IsCancellationRequested)
                {
                    Cancel();
                }
                else
                {
                    token.Register(Cancel);
                }

                return done.Task;
            },
        };
        var modem = new FakeModem();
        var station = new OfdmFmStation(
            Options(), device, modem,
            new SoundModemChannel(OfdmFmStation.SampleRate, new VirtualClock(), randomSeed: 1),
            timeProvider: new VirtualClock());

        Action start = station.Start;
        start.Should().Throw<IOException>().WithMessage("start failed");
        transmitterStarted.Task.IsCompleted.Should().BeTrue();
        transmitterStopped.Task.IsCompleted.Should().BeTrue("rollback waited for the transmitter to stop");
        station.CanTransmit.Should().BeFalse();
        Func<Task> send = () => station.SendAsync(station.Frame(LinkFrameType.Hello, 1));
        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("*failed to start*");
        start.Should().Throw<InvalidOperationException>().WithMessage("*cannot be restarted*");

        await station.DisposeAsync();
        device.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task A_start_failure_faults_a_send_that_was_already_registered()
    {
        var device = new FakeDevice { StartThrows = true };
        var modem = new FakeModem { AutoTransmit = false };
        var station = new OfdmFmStation(
            Options(), device, modem,
            new SoundModemChannel(OfdmFmStation.SampleRate, new VirtualClock(), randomSeed: 1),
            timeProvider: new VirtualClock());
        Task send = station.SendAsync(station.Frame(LinkFrameType.Hello, 1));
        modem.Sent.Should().ContainSingle();

        Action start = station.Start;
        start.Should().Throw<IOException>();
        await FluentActions.Awaiting(() => send).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*failed to start*");
        station.CanTransmit.Should().BeFalse();
        await station.DisposeAsync();
        device.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task Concurrent_transmit_handlers_do_not_clear_each_others_self_dispose_marker()
    {
        (OfdmFmStation station, FakeModem modem, FakeDevice device) = Make();
        int handlers = 0;
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseFirst = new ManualResetEventSlim();
        station.FrameTransmitted += (_, _) =>
        {
            if (Interlocked.Increment(ref handlers) == 1)
            {
                firstEntered.TrySetResult();
                releaseFirst.Wait();
                station.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        };

        Task first = Task.Run(() => station.SendAsync(station.Frame(LinkFrameType.Chat, 1, "one"u8)));
        await firstEntered.Task;
        try
        {
            Task second = station.SendAsync(station.Frame(LinkFrameType.Chat, 2, "two"u8));
            await second;
        }
        finally
        {
            releaseFirst.Set();
        }

        await first;
        device.Disposed.Should().BeTrue();
    }

    [Fact]
    public void A_constructor_failure_disposes_an_owned_modem_as_well_as_the_device()
    {
        var modem = new FakeModem { IdentityOutcome = IdentityResult.Invalid };
        var owned = new CountingDisposable();
        var device = new FakeDevice();
        var channel = new SoundModemChannel(OfdmFmStation.SampleRate, new VirtualClock(), randomSeed: 1);

        Action build = () => new OfdmFmStation(
            Options(), device, modem, channel, owned, timeProvider: new VirtualClock());

        build.Should().Throw<InvalidOperationException>();
        owned.Disposed.Should().BeTrue();
        device.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task Link_State_Changes_Reach_The_Station_Log_As_Diagnostics()
    {
        var lines = new ConcurrentQueue<string>();
        var logged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeModem();
        var time = new VirtualClock();
        var station = new OfdmFmStation(
            Options(), new FakeDevice(), fake,
            new SoundModemChannel(OfdmFmStation.SampleRate, time, randomSeed: 1),
            timeProvider: time,
            log: line =>
            {
                lines.Enqueue(line);
                if (line.Contains("G0OLD-1", StringComparison.Ordinal))
                {
                    logged.TrySetResult();
                }
            });
        await using var owned = station;

        fake.EmitLinkState(new LinkStateEvent(
            LinkAddress.FromAscii("G0OLD-1"), Located: true, Format: 1,
            RateBitsPerSecond: 12_000, RecommendedRateBitsPerSecond: 6000,
            DatagramRoom: 200, LinkKnowledge.Report, AgeSeconds: 5, Gone: false,
            BurstRoom: 0, ReplyWaitTypicalSeconds: null, ReplyWaitUpperSeconds: null,
            PathState: LinkPathState.Up));
        await logged.Task;

        lines.Should().Contain(l => l.Contains("ofdm-fm: G0OLD-1 12.0 kbit/s out", StringComparison.Ordinal)
                                    && l.Contains("path up", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_Missing_Tait_Carrier_Port_Falls_Back_To_Audio_With_A_Reason()
    {
        string missing = Path.Combine(
            Path.GetTempPath(), "pdnqso-missing-tait-fm-" + Guid.NewGuid().ToString("N"));
        var logged = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var station = new OfdmFmStation(
            Options(),
            new FakeDevice(),
            stateDirectory: null,
            timeProvider: new VirtualClock(),
            log: line => logged.TrySetResult(line),
            carrierSense: new CarrierSenseSettings
            {
                Kind = CarrierSenseKind.TaitCcdi,
                TaitPort = missing,
            });
        await using var owned = station;

        station.CarrierSense.Source.Should().Be(CarrierSenseSource.Audio);
        station.CarrierSense.Problem.Should().Contain("Tait CCDI").And.Contain(missing);
        station.CarrierSense.LinkDown.Should().BeTrue();
        string line = await logged.Task;
        line.Should().Contain("cannot open").And.Contain(missing);
    }

    [Fact]
    public async Task Ptt_Edges_Are_Announced_And_Unsubscribed_On_Dispose()
    {
        var device = new FakeDevice();
        var station = new OfdmFmStation(
            Options(), device, new FakeModem(),
            new SoundModemChannel(OfdmFmStation.SampleRate, new VirtualClock(), randomSeed: 1),
            timeProvider: new VirtualClock());
        station.Start();
        var edges = new List<bool>();
        station.TransmittingChanged += edges.Add;

        device.SetPtt(true);
        device.SetPtt(false);
        edges.Should().Equal([true, false]);

        await station.DisposeAsync();
        device.SetPtt(true);
        edges.Should().Equal([true, false], "a disposed station no longer listens to PTT edges");
    }

    [Fact]
    public async Task A_Start_Failure_Unsubscribes_From_Ptt_Edges_And_Disposes()
    {
        var device = new FakeDevice { StartThrows = true };
        var station = new OfdmFmStation(
            Options(), device, new FakeModem(),
            new SoundModemChannel(OfdmFmStation.SampleRate, new VirtualClock(), randomSeed: 1),
            timeProvider: new VirtualClock());
        await using var owned = station;
        var edges = new List<bool>();
        station.TransmittingChanged += edges.Add;

        Action start = station.Start;
        start.Should().Throw<IOException>();

        device.SetPtt(true);
        edges.Should().BeEmpty();

        await station.DisposeAsync();
        device.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task A_throwing_first_subscriber_does_not_stop_the_second_or_the_loop()
    {
        (OfdmFmStation station, FakeModem modem, _) = Make();
        await using var owned = station;
        var rawSeen = new ConcurrentQueue<byte[]>();
        var decodedSeen = new ConcurrentQueue<string>();
        station.RawFrameReceived += (_, _) => throw new InvalidOperationException("bad monitor");
        station.RawFrameReceived += (frame, _) => rawSeen.Enqueue(frame);
        station.FrameReceived += (_, _) => throw new InvalidOperationException("bad chat");
        station.FrameReceived += (frame, _) => decodedSeen.Enqueue(frame.Source);

        byte[] first = new LinkFrame("G0OLD-1", LinkFrameType.Hello, 2).Encode();
        byte[] second = new LinkFrame("G1ABC-2", LinkFrameType.Hello, 3).Encode();
        modem.EmitReceived(first, LinkAddress.FromAscii("G0OLD-1"));
        modem.EmitReceived(second, LinkAddress.FromAscii("G1ABC-2"));
        await VirtualTime.WaitForAsync(() => decodedSeen.Count == 2);

        rawSeen.Should().HaveCount(2);
        decodedSeen.Should().Contain(["G0OLD-1", "G1ABC-2"]);
    }

    [Fact]
    public async Task A_ptt_failure_is_surfaced_through_the_station_log()
    {
        var logged = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new DiscardOutput();
        var ptt = new ThrowingKeyPtt();
        using var device = new PumpedAudioDevice(
            "test", new SilenceInput(), output, ptt, NoPowerControl.Instance, blockSamples: 4);
        var time = new VirtualClock();
        var channel = new SoundModemChannel(OfdmFmStation.SampleRate, time, randomSeed: 1);
        var station = new OfdmFmStation(
            Options(), device, new FakeModem(), channel, timeProvider: time,
            log: line => logged.TrySetResult(line));
        station.Start();
        await using var owned = station;

        Task sent = channel.EnqueueTransmit(_ => [1f]);
        string line = await logged.Task;
        line.Should().Contain("PTT failed").And.Contain("key dead");
        await FluentActions.Awaiting(() => sent).Should().ThrowAsync<IOException>();
    }

    private sealed class BlockingDisposable(
        ManualResetEventSlim entered, ManualResetEventSlim release) : IDisposable
    {
        public void Dispose()
        {
            entered.Set();
            release.Wait();
        }
    }

    private sealed class CountingDisposable : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    private sealed class SilenceInput : IAudioInput
    {
        public int SampleRate => OfdmFmStation.SampleRate;

        public int Read(Span<float> destination)
        {
            destination.Clear();
            return destination.Length;
        }
    }

    private sealed class DiscardOutput : IAudioOutput
    {
        public int SampleRate => OfdmFmStation.SampleRate;
        public void Write(ReadOnlySpan<float> samples)
        {
        }

        public void Drain()
        {
        }
    }

    private sealed class ThrowingKeyPtt : IPttControl
    {
        public void Key() => throw new IOException("key dead");
        public void Unkey()
        {
        }
    }
}
