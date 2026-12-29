using Packet.Radio;
using Packet.Radio.Tait;
using Packet.SoundModem.CarrierSense;
using PdnQso.Config;
using PdnQso.Link;
using PdnQso.Link.Audio;
using PdnQso.Link.Devices;
using PdnQso.Tests.Time;

namespace PdnQso.Tests;

/// <summary>
/// The carrier-sense setting, its one-field dialog spelling, and the radio carrier's fallback
/// to audio when the Tait control port is missing or refuses its first request.
/// </summary>
public class CarrierSenseTests
{
    [Theory]
    [InlineData("audio", CarrierSenseKind.Audio, null, 28800, 0)]
    [InlineData("", CarrierSenseKind.Audio, null, 28800, 0)]
    [InlineData("tait", CarrierSenseKind.TaitCcdi, null, 28800, 0)]
    [InlineData("tait:/dev/ttyUSB0", CarrierSenseKind.TaitCcdi, "/dev/ttyUSB0", 28800, 0)]
    [InlineData("tait:/dev/ttyUSB0,19200", CarrierSenseKind.TaitCcdi, "/dev/ttyUSB0", 19200, 0)]
    [InlineData("tait:/dev/ttyUSB0,28800,-75", CarrierSenseKind.TaitCcdi, "/dev/ttyUSB0", 28800, -75)]
    public void The_Carrier_Sense_Spec_Parses_Its_Forms(
        string text, CarrierSenseKind kind, string? port, int baud, int rssi)
    {
        CarrierSenseSpec.TryParse(text, out CarrierSenseSettings settings, out string? error)
            .Should().BeTrue(error);
        settings.Kind.Should().Be(kind);
        settings.TaitPort.Should().Be(port);
        settings.TaitBaud.Should().Be(baud);
        settings.TaitBusyAboveDbm.Should().Be(rssi);

        string formatted = CarrierSenseSpec.Format(settings);
        CarrierSenseSpec.TryParse(formatted, out CarrierSenseSettings again, out _).Should().BeTrue();
        again.Should().Be(settings);
    }

    [Theory]
    [InlineData("tait:/dev/ttyUSB0,abc")]
    [InlineData("tait:/dev/ttyUSB0,28800,xx")]
    [InlineData("tait:/dev/ttyUSB0,28800,-75,extra")]
    [InlineData("bogus")]
    public void A_Malformed_Carrier_Sense_Spec_Is_Refused_With_A_Reason(string text)
    {
        CarrierSenseSpec.TryParse(text, out _, out string? error).Should().BeFalse();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Carrier_Sense_Settings_Normalise_Port_Baud_And_Threshold()
    {
        new CarrierSenseSettings { TaitPort = "  /dev/ttyUSB1 " }.TaitPort.Should().Be("/dev/ttyUSB1");
        new CarrierSenseSettings { TaitPort = "   " }.TaitPort.Should().BeNull();
        new CarrierSenseSettings { TaitBaud = 50 }.TaitBaud.Should().Be(1200);
        new CarrierSenseSettings { TaitBaud = 0 }.TaitBaud.Should().Be(28800);
        new CarrierSenseSettings { TaitBaud = 400000 }.TaitBaud.Should().Be(115200);
        new CarrierSenseSettings { TaitBusyAboveDbm = 5 }.TaitBusyAboveDbm.Should().Be(0);
        new CarrierSenseSettings { TaitBusyAboveDbm = -80 }.TaitBusyAboveDbm.Should().Be(-80);
    }

    [Fact]
    public void Carrier_Sense_And_Rx_Monitor_Volume_Round_Trip_Through_The_Config()
    {
        string path = Path.Combine(Path.GetTempPath(), $"pdn-qso-cs-{Guid.NewGuid():N}.json");
        try
        {
            QsoConfig written = new()
            {
                Callsign = "M0LTE-7",
                CarrierSense = new CarrierSenseSettings
                {
                    Kind = CarrierSenseKind.TaitCcdi,
                    TaitPort = "/dev/ttyUSB0",
                    TaitBusyAboveDbm = -75,
                },
                RxMonitorDb = -6,
            };
            written.Save(path);

            QsoConfig? read = QsoConfig.Load(path);

            read.Should().Be(written);
            (new QsoConfig { RxMonitorDb = 6 }).RxMonitorDb.Should().Be(0);
            (new QsoConfig { RxMonitorDb = -80 }).RxMonitorDb.Should().Be(-40);
            (new QsoConfig { RxMonitorDb = double.NaN }).RxMonitorDb.Should().Be(-12);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task A_Missing_Tait_Port_Falls_Back_To_Audio_With_A_Reason()
    {
        var audio = new FakeBusy(false);
        var notices = new List<string>();
        string missing = Path.Combine(
            Path.GetTempPath(), "pdnqso-missing-tait-" + Guid.NewGuid().ToString("N"));
        await using RadioCarrier carrier = RadioCarrier.Open(
            new CarrierSenseSettings { Kind = CarrierSenseKind.TaitCcdi, TaitPort = missing },
            notices.Add, audio, new VirtualClock());

        carrier.Opened.Should().BeFalse();
        carrier.Error.Should().NotBeNullOrWhiteSpace();
        carrier.Busy.Should().BeFalse("the audio detector still answers");
        notices.Should().Contain(n => n.Contains("carrier sense:", StringComparison.Ordinal)
                                       && n.Contains(missing, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Before_The_Radio_Reports_The_Audio_Detector_Decides_Then_The_Radio_Takes_Over()
    {
        var clock = new VirtualClock();
        var audio = new FakeBusy(true);
        var radio = new FakeRadio();
        var notices = new List<string>();
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            new CarrierSenseSettings
            {
                Kind = CarrierSenseKind.TaitCcdi,
                TaitPort = "COM9",
                TaitBaud = 28800,
            },
            notices.Add, audio, _ => radio, FastTiming(), clock);

        await VirtualTime.WaitForAsync(() => radio.ProgressCalls > 0);
        carrier.RadioBusy.Should().BeNull("the radio has not reported a carrier state yet");
        carrier.Busy.Should().BeTrue("the audio detector is still deciding");
        carrier.Problem.Should().BeNull();

        radio.SetBusy(false);
        await VirtualTime.WaitForAsync(() => carrier.RadioBusy == false);
        carrier.Busy.Should().BeFalse("the radio's clear overrules the audio detector");
    }

    [Fact]
    public async Task A_Radio_Whose_Progress_Is_Refused_Falls_Open_And_Recovers_On_A_Later_Retry()
    {
        var clock = new VirtualClock();
        var audio = new FakeBusy(true);
        var radio = new FakeRadio();
        bool refuse = true;
        var notices = new List<string>();
        radio.OnSetProgress = _ => refuse
            ? Task.FromException(new TimeoutException("no prompt"))
            : Task.CompletedTask;
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            new CarrierSenseSettings
            {
                Kind = CarrierSenseKind.TaitCcdi,
                TaitPort = "COM9",
                TaitBaud = 28800,
            },
            notices.Add, audio, _ => radio, FastTiming(), clock);

        await VirtualTime.WaitForAsync(
            () => carrier.Problem?.Contains("would not enable carrier-detect reports", StringComparison.Ordinal) == true);
        carrier.RadioBusy.Should().BeNull();
        carrier.Busy.Should().BeTrue("audio carries on while the radio has no opinion");
        carrier.LinkDown.Should().BeTrue();
        notices.Should().Contain(n => n.Contains("PROGRESS messages", StringComparison.Ordinal));

        radio.SetBusy(false);
        refuse = false;
        await VirtualTime.SettleAsync(
            clock,
            () => carrier.Problem is null && carrier.RadioBusy == false,
            budget: TimeSpan.FromSeconds(30));
        carrier.Busy.Should().BeFalse();
        radio.ProgressCalls.Should().BeGreaterThan(1, "a refused enable is retried, not permanent");
    }

    [Fact]
    public async Task A_Faulted_Radio_Link_Falls_Back_To_Audio_And_Recovers_When_Healthy()
    {
        var clock = new VirtualClock();
        var audio = new FakeBusy(true);
        var radio = new FakeRadio();
        radio.SetBusy(false);
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            new CarrierSenseSettings
            {
                Kind = CarrierSenseKind.TaitCcdi,
                TaitPort = "COM9",
                TaitBaud = 28800,
            },
            _ => { }, audio, _ => radio, FastTiming(), clock);

        await VirtualTime.WaitForAsync(() => carrier.RadioBusy == false);
        radio.ConnectionState = TaitConnectionState.Faulted;
        await VirtualTime.SettleAsync(
            clock,
            () => carrier.Problem?.Contains("faulted", StringComparison.Ordinal) == true,
            budget: TimeSpan.FromSeconds(30));
        carrier.RadioBusy.Should().BeNull();
        carrier.Busy.Should().BeTrue("a faulted link falls open to audio");
        carrier.LinkDown.Should().BeTrue();

        radio.ConnectionState = TaitConnectionState.Healthy;
        await VirtualTime.SettleAsync(
            clock,
            () => carrier.Problem is null && carrier.RadioBusy == false,
            budget: TimeSpan.FromSeconds(30));
        carrier.LinkDown.Should().BeFalse();
    }

    [Fact]
    public async Task A_Standard_Station_Also_Falls_Back_When_The_Tait_Port_Is_Missing()
    {
        string missing = Path.Combine(
            Path.GetTempPath(), "pdnqso-missing-tait-st-" + Guid.NewGuid().ToString("N"));
        using AudioLink link = AudioLink.Create("bpsk300");
        var notices = new List<string>();
        await using var station = new Station(
            new StationOptions { Callsign = "M0LTE-7" },
            link.DeviceA,
            link.ModemA,
            OpenBusyGate.Instance,
            carrierSense: new CarrierSenseSettings
            {
                Kind = CarrierSenseKind.TaitCcdi,
                TaitPort = missing,
            },
            log: notices.Add);

        station.CarrierSense.Source.Should().Be(CarrierSenseSource.Audio);
        station.CarrierSense.Problem.Should().Contain(missing);
        notices.Should().Contain(n => n.Contains("carrier sense:", StringComparison.Ordinal));
    }

    private static RadioCarrierTiming FastTiming() => new()
    {
        RssiThresholdPoll = TimeSpan.FromMilliseconds(10),
        RssiDisplayPoll = TimeSpan.FromMilliseconds(10),
        ProgressRecheck = TimeSpan.FromMilliseconds(80),
        ProbeRetry = TimeSpan.FromMilliseconds(20),
        FaultPoll = TimeSpan.FromMilliseconds(10),
    };

    private sealed class FakeBusy(bool busy) : IChannelBusySource, IBusyReadingSource
    {
        public bool? Busy { get; set; } = busy;

        public BusyReading? BusyReading => Busy is null ? null : new BusyReading(-50, -45);
    }

    private sealed class FakeRadio : IRadioCarrierDevice
    {
        private bool? _busy;
        private int _progressCalls;
        private int _rssiCalls;

        public RadioCapabilities Capabilities { get; set; } =
            RadioCapabilities.CarrierSense | RadioCapabilities.RssiRead;

        public bool? ChannelBusy => _busy;

        public TaitProtocolMode Mode { get; set; } = TaitProtocolMode.Command;

        public TaitConnectionState ConnectionState { get; set; } = TaitConnectionState.Healthy;

        public int ProgressCalls => Volatile.Read(ref _progressCalls);

        public int RssiCalls => Volatile.Read(ref _rssiCalls);

        public Func<CancellationToken, Task>? OnSetProgress { get; set; }

        public Func<CancellationToken, ValueTask<float>>? OnRssi { get; set; }

        public event EventHandler<CarrierSenseChange>? CarrierSenseChanged;

        public void SetBusy(bool? busy)
        {
            _busy = busy;
            CarrierSenseChanged?.Invoke(this, new CarrierSenseChange(busy == true, DateTimeOffset.UtcNow));
        }

        public Task SetProgressMessagesAsync(bool enable, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _progressCalls);
            return OnSetProgress?.Invoke(cancellationToken) ?? Task.CompletedTask;
        }

        public ValueTask<float> ReadRssiDbmAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _rssiCalls);
            return OnRssi?.Invoke(cancellationToken) ?? ValueTask.FromResult(-90f);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
