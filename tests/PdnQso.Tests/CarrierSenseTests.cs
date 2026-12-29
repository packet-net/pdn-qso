using System.Collections.Concurrent;
using Packet.Radio;
using Packet.Radio.Tait;
using Packet.Radio.Tait.Ccdi;
using Packet.SoundModem.CarrierSense;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Modems;
using PdnQso.Config;
using PdnQso.Link;
using PdnQso.Link.Audio;
using PdnQso.Link.Devices;
using PdnQso.Link.OfdmFm;
using PdnQso.Tests.Time;

namespace PdnQso.Tests;

/// <summary>
/// The carrier-sense setting, its one-field dialog spelling, and the radio carrier's fallback
/// to audio when the Tait control port is missing, refuses PROGRESS, faults, or is out of
/// command mode.
/// </summary>
public class CarrierSenseTests
{
    private static readonly DateTimeOffset FixedTime = DateTimeOffset.UnixEpoch;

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
            File.ReadAllText(path).Should().Contain("\"TaitCcdi\"");
            File.ReadAllText(path).Should().NotContain("\"kind\": 1");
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
    public void The_Config_Reads_String_And_Numeric_Carrier_Sense_Enums_And_Null_As_Audio()
    {
        string path = Path.Combine(Path.GetTempPath(), $"pdn-qso-cs-json-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """
                {
                  "callsign": "M0LTE-7",
                  "carrier_sense": {
                    "kind": "TaitCcdi",
                    "tait_port": "  /dev/ttyUSB0  ",
                    "tait_baud": 19200,
                    "tait_busy_above_dbm": -75
                  },
                  "rx_monitor_db": -6
                }
                """);
            QsoConfig? named = QsoConfig.Load(path);
            named.Should().NotBeNull();
            named!.CarrierSense.Kind.Should().Be(CarrierSenseKind.TaitCcdi);
            named.CarrierSense.TaitPort.Should().Be("/dev/ttyUSB0");
            named.CarrierSense.TaitBaud.Should().Be(19200);
            named.CarrierSense.TaitBusyAboveDbm.Should().Be(-75);
            named.RxMonitorDb.Should().Be(-6);

            File.WriteAllText(path, """
                {
                  "callsign": "M0LTE-7",
                  "carrier_sense": { "kind": 1, "tait_baud": 50, "tait_busy_above_dbm": 5 }
                }
                """);
            QsoConfig? numeric = QsoConfig.Load(path);
            numeric!.CarrierSense.Kind.Should().Be(CarrierSenseKind.TaitCcdi);
            numeric.CarrierSense.TaitBaud.Should().Be(1200);
            numeric.CarrierSense.TaitBusyAboveDbm.Should().Be(0);

            File.WriteAllText(path, """
                { "callsign": "M0LTE-7", "carrier_sense": null }
                """);
            QsoConfig? nulled = QsoConfig.Load(path);
            nulled!.CarrierSense.Should().Be(new CarrierSenseSettings());
            nulled.CarrierSense.Kind.Should().Be(CarrierSenseKind.Audio);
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
        carrier.RadioOnly.Busy.Should().BeNull();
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
            Tait(), notices.Add, audio, _ => radio, FastTiming(), clock);

        await Settle(clock, () => radio.ProgressCalls > 0 && carrier.Problem is null);
        carrier.RadioBusy.Should().BeNull("the radio has not reported a carrier state yet");
        carrier.Busy.Should().BeTrue("the audio detector is still deciding");
        carrier.RadioOnly.Busy.Should().BeNull("OFDM-FM is not given an audio guess as radio sense");
        carrier.Problem.Should().BeNull();

        radio.SetBusy(false);
        await Settle(clock, () => carrier.RadioBusy == false);
        carrier.Busy.Should().BeFalse("the radio's clear overrules the audio detector");
        carrier.RadioOnly.Busy.Should().BeFalse("a fresh DCD clear is an OFDM-FM radio verdict");

        radio.SetBusy(true);
        carrier.Busy.Should().BeTrue();
        carrier.RadioOnly.Busy.Should().BeTrue();
    }

    [Fact]
    public async Task A_Radio_Whose_Progress_Is_Refused_Falls_Open_And_Needs_A_Fresh_Report_After_Retry()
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
            Tait(), notices.Add, audio, _ => radio, FastTiming(), clock);

        await Settle(clock,
            () => carrier.Problem?.Contains("would not enable carrier-detect reports", StringComparison.Ordinal) == true);
        carrier.RadioBusy.Should().BeNull();
        carrier.Busy.Should().BeTrue("audio carries on while the radio has no opinion");
        carrier.LinkDown.Should().BeTrue();
        notices.Should().Contain(n => n.Contains("PROGRESS messages", StringComparison.Ordinal));

        radio.SetBusy(false);
        refuse = false;
        await Settle(clock, () => carrier.Problem is null && radio.ProgressCalls > 1);
        carrier.RadioBusy.Should().BeNull("a report from before PROGRESS was enabled is stale");
        carrier.Busy.Should().BeTrue("the audio detector decides until a fresh report");

        radio.SetBusy(false);
        await Settle(clock, () => carrier.RadioBusy == false);
        carrier.Busy.Should().BeFalse();
        radio.ProgressCalls.Should().BeGreaterThan(1, "a refused enable is retried, not permanent");
    }

    [Fact]
    public async Task A_Faulted_Link_Falls_Open_Pauses_Rssi_Polling_And_Recovers_When_Healthy()
    {
        var clock = new VirtualClock();
        var audio = new FakeBusy(true);
        var radio = new FakeRadio();
        var notices = new List<string>();
        var timing = FastTiming() with
        {
            RssiDisplayPoll = TimeSpan.FromMilliseconds(10),
            ProgressRecheck = TimeSpan.FromSeconds(30),
        };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait(), notices.Add, audio, _ => radio, timing, clock);

        await Settle(clock, () => radio.ProgressCalls > 0 && carrier.Problem is null);
        radio.SetBusy(false);
        await Settle(clock, () => carrier.RadioBusy == false);
        int progressBefore = radio.ProgressCalls;
        radio.ConnectionState = TaitConnectionState.Faulted;
        await Settle(clock,
            () => carrier.Problem?.Contains("faulted", StringComparison.Ordinal) == true);
        carrier.RadioBusy.Should().BeNull();
        carrier.RadioOnly.Busy.Should().BeNull();
        carrier.Busy.Should().BeTrue("a faulted link falls open to audio");
        carrier.LinkDown.Should().BeTrue();
        notices.Should().Contain(n => n.Contains("control link faulted", StringComparison.Ordinal));

        int rssiAtFault = radio.RssiCalls;
        bool advanced = await VirtualTime.SettleAsync(
            clock, () => false, budget: TimeSpan.FromMilliseconds(100));
        advanced.Should().BeFalse("the fault holds until the radio heals");
        radio.RssiCalls.Should().Be(rssiAtFault, "all polling pauses while faulted");

        radio.ConnectionState = TaitConnectionState.Healthy;
        await Settle(clock,
            () => carrier.Problem is null && radio.ProgressCalls > progressBefore && carrier.Busy == true);
        carrier.RadioBusy.Should().BeNull("an old DCD value is not trusted after recovery");
        carrier.LinkDown.Should().BeFalse();
        notices.Should().Contain(n => n.Contains("control link healthy again", StringComparison.Ordinal));
        notices.Should().Contain(n => n.Contains("radio is answering, PROGRESS messages on", StringComparison.Ordinal));

        radio.SetBusy(false);
        await Settle(clock, () => carrier.RadioBusy == false);
    }

    [Fact]
    public async Task Periodic_Progress_Rechecks_Keep_A_Fresh_Dcd_Verdict()
    {
        var clock = new VirtualClock();
        var audio = new FakeBusy(true);
        var radio = new FakeRadio();
        var timing = FastTiming() with { ProgressRecheck = TimeSpan.FromMilliseconds(40) };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait(), _ => { }, audio, _ => radio, timing, clock);

        await Settle(clock, () => radio.ProgressCalls > 0 && carrier.Problem is null);
        radio.SetBusy(false);
        await Settle(clock, () => carrier.RadioBusy == false);
        int progressAtReport = radio.ProgressCalls;
        await Settle(clock, () => radio.ProgressCalls >= progressAtReport + 2);
        carrier.RadioBusy.Should().BeFalse("a routine PROGRESS re-assert does not discard a fresh report");
        carrier.Busy.Should().BeFalse("the radio clear still overrules audio");
        carrier.Problem.Should().BeNull();
    }

    [Fact]
    public async Task A_Radio_Restart_Notice_Invalidates_The_Dcd_And_Reenables_Promptly()
    {
        var clock = new VirtualClock();
        var audio = new FakeBusy(true);
        var radio = new FakeRadio();
        var timing = FastTiming() with { ProgressRecheck = TimeSpan.FromMinutes(5) };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait(), _ => { }, audio, _ => radio, timing, clock);

        await Settle(clock, () => radio.ProgressCalls > 0 && carrier.Problem is null);
        radio.SetBusy(false);
        await Settle(clock, () => carrier.RadioBusy == false);
        int progressBefore = radio.ProgressCalls;

        radio.Restart();
        await Settle(clock,
            () => carrier.RadioBusy is null
                  && carrier.Problem is null
                  && radio.ProgressCalls > progressBefore,
            budget: TimeSpan.FromSeconds(1));
        carrier.Busy.Should().BeTrue("audio decides until a fresh report after the restart");
        carrier.RadioOnly.Busy.Should().BeNull();

        radio.SetBusy(false);
        await Settle(clock, () => carrier.RadioBusy == false);
        carrier.Busy.Should().BeFalse("a fresh report after the restart is believed");
    }

    [Fact]
    public async Task A_Radio_Restart_During_Progress_Enable_Is_Retried_And_Dcd_Still_Works()
    {
        var clock = new VirtualClock();
        var audio = new FakeBusy(true);
        var radio = new FakeRadio();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int blocked = 0;
        radio.OnSetProgress = _ =>
        {
            if (Interlocked.Exchange(ref blocked, 1) == 0)
            {
                entered.TrySetResult();
                return release.Task;
            }

            return Task.CompletedTask;
        };
        var timing = FastTiming() with { ProgressRecheck = TimeSpan.FromMinutes(5) };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait(), _ => { }, audio, _ => radio, timing, clock);

        await entered.Task;
        radio.Restart();
        release.TrySetResult();
        await Settle(clock,
            () => radio.ProgressCalls >= 2 && carrier.Problem is null,
            budget: TimeSpan.FromSeconds(1));
        radio.SetBusy(false);
        await Settle(clock, () => carrier.RadioBusy == false);
        carrier.Busy.Should().BeFalse("DCD is still accepted after the stale enable completes");
    }

    [Theory]
    [InlineData(0x01)]
    [InlineData(0x03)]
    public async Task An_Unsupported_Or_Parameter_Ccdi_Error_Does_Not_Invalidate_Dcd(byte error)
    {
        var clock = new VirtualClock();
        var audio = new FakeBusy(true);
        var radio = new FakeRadio();
        bool failing = false;
        radio.OnRssi = _ => failing
            ? ValueTask.FromException<float>(
                new TaitCcdiException("q0450645C", new CcdiErrorMessage('0', error)))
            : ValueTask.FromResult(-90f);
        var timing = FastTiming() with { ProgressRecheck = TimeSpan.FromMinutes(5) };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait(), _ => { }, audio, _ => radio, timing, clock);

        await Settle(clock, () => radio.ProgressCalls > 0 && carrier.Problem is null);
        radio.SetBusy(false);
        await Settle(clock, () => carrier.RadioBusy == false);
        failing = true;
        await Settle(clock,
            () => carrier.Problem?.Contains("RSSI reads failing", StringComparison.Ordinal) == true);

        carrier.LinkDown.Should().BeFalse("an unsupported query is not a faulted link");
        carrier.RadioBusy.Should().BeFalse("the DCD clear stays trusted");
        carrier.Busy.Should().BeFalse();
    }

    [Fact]
    public async Task A_Radio_Error_Reply_During_Boot_Invalidates_Dcd_Like_A_Timeout()
    {
        var clock = new VirtualClock();
        var audio = new FakeBusy(true);
        var radio = new FakeRadio();
        Exception? rssiError = null;
        radio.OnRssi = _ => rssiError is null
            ? ValueTask.FromResult(-90f)
            : ValueTask.FromException<float>(rssiError);
        var timing = FastTiming() with { ProgressRecheck = TimeSpan.FromSeconds(30) };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait(), _ => { }, audio, _ => radio, timing, clock);

        await Settle(clock, () => radio.ProgressCalls > 0 && carrier.Problem is null);
        radio.SetBusy(false);
        await Settle(clock, () => carrier.RadioBusy == false);

        rssiError = new TaitCcdiException("q0450645C", new CcdiErrorMessage('1', 0x02));
        await Settle(clock, () => carrier.RadioBusy is null);
        carrier.Busy.Should().BeTrue("audio decides while the radio is not answering properly");

        rssiError = null;
        await Settle(clock, () => carrier.Problem is null);
        carrier.RadioBusy.Should().BeNull("the old clear is not trusted again until a fresh report");
        radio.SetBusy(false);
        await Settle(clock, () => carrier.RadioBusy == false);
    }

    [Fact]
    public async Task An_Rssi_Timeout_Invalidates_The_Dcd_Verdict_Until_A_Fresh_Report()
    {
        var clock = new VirtualClock();
        var audio = new FakeBusy(true);
        var radio = new FakeRadio();
        bool timingOut = false;
        radio.OnRssi = _ => timingOut
            ? ValueTask.FromException<float>(new TimeoutException("no reply"))
            : ValueTask.FromResult(-90f);
        var timing = FastTiming() with { ProgressRecheck = TimeSpan.FromSeconds(30) };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait(), _ => { }, audio, _ => radio, timing, clock);

        await Settle(clock, () => radio.ProgressCalls > 0 && carrier.Problem is null);
        radio.SetBusy(false);
        await Settle(clock, () => carrier.RadioBusy == false);
        carrier.Busy.Should().BeFalse();

        timingOut = true;
        await Settle(clock, () => carrier.RadioBusy is null);
        carrier.Busy.Should().BeTrue("the audio detector decides while the radio is not answering");

        timingOut = false;
        await Settle(clock, () => carrier.Problem is null);
        carrier.RadioBusy.Should().BeNull("the old clear is not trusted again until a fresh report");

        radio.SetBusy(false);
        await Settle(clock, () => carrier.RadioBusy == false);
        carrier.Busy.Should().BeFalse();
    }

    [Fact]
    public async Task A_Control_Port_Out_Of_Command_Mode_Falls_Open_Until_It_Returns()
    {
        var clock = new VirtualClock();
        var audio = new FakeBusy(true);
        var radio = new FakeRadio();
        var notices = new ConcurrentQueue<string>();
        var timing = FastTiming() with { ProgressRecheck = TimeSpan.FromSeconds(30) };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait(), notices.Enqueue, audio, _ => radio, timing, clock);

        await Settle(clock, () => radio.ProgressCalls > 0 && carrier.Problem is null);
        radio.SetBusy(true);
        await Settle(clock, () => carrier.RadioBusy == true);
        radio.Mode = TaitProtocolMode.Ccr;
        carrier.RadioBusy.Should().BeNull();
        carrier.Busy.Should().BeTrue("audio decides while the control port is out of command mode");
        carrier.Problem.Should().Contain("not in command mode");
        carrier.RadioOnly.Busy.Should().BeNull();
        await Settle(clock,
            () => notices.Any(n => n.Contains("left command mode", StringComparison.Ordinal)));

        radio.Mode = TaitProtocolMode.Command;
        carrier.RadioBusy.Should().BeTrue();
        carrier.Problem.Should().BeNull();
        await Settle(clock,
            () => notices.Any(n => n.Contains("back in command mode", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task OFDM_FM_Gets_Only_The_Radios_Own_Verdict_Not_The_Audio_Fallback()
    {
        var clock = new VirtualClock();
        var audio = new FakeBusy(true);
        var radio = new FakeRadio();
        var timing = FastTiming() with { ProgressRecheck = TimeSpan.FromSeconds(30) };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait(), _ => { }, audio, _ => radio, timing, clock);
        await Settle(clock, () => radio.ProgressCalls > 0 && carrier.Problem is null);

        var ofdm = OfdmFmStation.CarrierSourceFor(carrier, audio);
        ofdm.Should().BeSameAs(carrier.RadioOnly);
        ofdm.Busy.Should().BeNull("before a report, audio is not passed to OFDM-FM as a radio verdict");
        carrier.Busy.Should().BeTrue("non-OFDM fallback still uses audio");

        radio.SetBusy(false);
        ofdm.Busy.Should().BeFalse("a fresh DCD clear is passed on to OFDM-FM");
        carrier.Busy.Should().BeFalse();

        radio.SetBusy(true);
        radio.ConnectionState = TaitConnectionState.Faulted;
        await Settle(clock,
            () => carrier.Problem?.Contains("faulted", StringComparison.Ordinal) == true);
        ofdm.Busy.Should().BeNull("after a fault OFDM-FM sees no radio verdict, not the audio guess");
        carrier.Busy.Should().BeTrue("the station's own audio fallback still works");
    }

    [Fact]
    public async Task Rssi_Threshold_Polls_Fast_Combine_With_Dcd_And_Surface_Read_Failures()
    {
        RadioCarrierTiming.Default.RssiThresholdPoll.Should().Be(
            TimeSpan.FromMilliseconds(100), "short bursts must not fall between polls");

        var clock = new VirtualClock();
        var audio = new FakeBusy(true);
        var radio = new FakeRadio();
        float rssi = -60f;
        Exception? rssiError = null;
        radio.OnRssi = _ => rssiError is null
            ? ValueTask.FromResult(rssi)
            : ValueTask.FromException<float>(rssiError);
        var settings = Tait() with { TaitBusyAboveDbm = -75 };
        var timing = FastTiming() with
        {
            RssiThresholdPoll = TimeSpan.FromMilliseconds(10),
            RssiDisplayPoll = TimeSpan.FromMilliseconds(10),
            ProgressRecheck = TimeSpan.FromSeconds(30),
        };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            settings, _ => { }, audio, _ => radio, timing, clock);

        await Settle(clock, () => radio.ProgressCalls > 0 && carrier.Problem is null);
        await Settle(clock, () => carrier.RadioBusy == true);
        BusyReading? reading = carrier.BusyReading;
        reading.Should().NotBeNull();
        reading!.Value.LevelDb.Should().Be(-60);
        reading.Value.ThresholdDb.Should().Be(-75);

        rssi = -90f;
        await Settle(clock, () => carrier.RadioBusy == false);
        carrier.RadioOnly.Busy.Should().BeFalse("a freshly polled RSSI below the threshold confirms clear");

        radio.SetBusy(true);
        carrier.RadioBusy.Should().BeTrue("DCD busy still holds when RSSI is clear");
        radio.SetBusy(null);
        carrier.RadioBusy.Should().BeFalse("the fresh RSSI clear stands when DCD has no report");

        int progressBefore = radio.ProgressCalls;
        rssiError = new TimeoutException("silent radio");
        await Settle(clock,
            () => carrier.Problem?.Contains("RSSI reads failing", StringComparison.Ordinal) == true);
        carrier.LinkDown.Should().BeFalse("a failed RSSI poll alone is not a faulted control link");
        carrier.Busy.Should().BeTrue("an unknown radio falls open to audio");
        radio.SetBusy(true);
        carrier.RadioBusy.Should().BeTrue("DCD busy still asserts while RSSI reads fail");
        radio.SetBusy(null);

        rssiError = null;
        rssi = -70f;
        await Settle(clock, () => carrier.Problem is null && carrier.RadioBusy == true);
        await Settle(clock, () => radio.ProgressCalls > progressBefore,
            budget: TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task In_Dcd_Only_Mode_Rssi_Display_Failures_Keep_Dcd_Working_And_Link_Up()
    {
        var clock = new VirtualClock();
        var audio = new FakeBusy(true);
        var radio = new FakeRadio();
        Exception? rssiError = new InvalidOperationException("RSSI unsupported");
        radio.OnRssi = _ => rssiError is null
            ? ValueTask.FromResult(-90f)
            : ValueTask.FromException<float>(rssiError);
        var timing = FastTiming() with { ProgressRecheck = TimeSpan.FromSeconds(30) };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait(), _ => { }, audio, _ => radio, timing, clock);

        await Settle(clock, () => radio.ProgressCalls > 0 && carrier.Problem is null);
        radio.SetBusy(false);
        carrier.Busy.Should().BeFalse("the radio's clear overrules the audio detector");

        await Settle(clock,
            () => carrier.Problem?.Contains("RSSI reads failing", StringComparison.Ordinal) == true);
        carrier.LinkDown.Should().BeFalse("DCD is still working");
        carrier.RadioBusy.Should().BeFalse();
        carrier.Busy.Should().BeFalse("a working DCD verdict is not disabled by RSSI display failures");

        radio.SetBusy(true);
        carrier.RadioBusy.Should().BeTrue("DCD busy is still authoritative while RSSI display polls fail");
        carrier.Busy.Should().BeTrue();

        radio.SetBusy(false);
        carrier.Busy.Should().BeFalse("DCD clear still overrules audio while RSSI display polls fail");

        rssiError = null;
        await Settle(clock, () => carrier.Problem is null);
    }

    [Fact]
    public async Task A_Busy_Held_Past_The_Bound_Falls_Open_Until_The_Radio_Reports_A_Change()
    {
        var clock = new VirtualClock();
        var audio = new FakeBusy(false);
        var radio = new FakeRadio();
        var timing = FastTiming() with
        {
            RssiDisplayPoll = TimeSpan.FromMilliseconds(10),
            ProgressRecheck = TimeSpan.FromSeconds(30),
            BusyBound = TimeSpan.FromMilliseconds(80),
        };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            Tait(), _ => { }, audio, _ => radio, timing, clock);

        await Settle(clock, () => radio.ProgressCalls > 0 && carrier.Problem is null);
        radio.SetBusy(true);
        await Settle(clock, () => carrier.RadioBusy == true);
        await Settle(clock, () => carrier.RadioBusy is null);
        carrier.Busy.Should().BeFalse("the audio detector decides again");
        carrier.Problem.Should().Contain("reported busy");

        radio.SetBusy(false);
        carrier.RadioBusy.Should().BeFalse("a change is believed again");
        carrier.Problem.Should().BeNull();
    }

    [Fact]
    public async Task An_Expired_Busy_Is_Not_Overruled_By_A_Clear_Rssi_Threshold_Reading()
    {
        var clock = new VirtualClock();
        var audio = new FakeBusy(true);
        var radio = new FakeRadio();
        radio.OnRssi = _ => ValueTask.FromResult(-90f);
        var settings = Tait() with { TaitBusyAboveDbm = -75 };
        var timing = FastTiming() with
        {
            RssiThresholdPoll = TimeSpan.FromMilliseconds(10),
            RssiDisplayPoll = TimeSpan.FromMilliseconds(10),
            ProgressRecheck = TimeSpan.FromSeconds(30),
            BusyBound = TimeSpan.FromMilliseconds(50),
        };
        await using RadioCarrier carrier = RadioCarrier.OpenForTest(
            settings, _ => { }, audio, _ => radio, timing, clock);

        await Settle(clock, () => radio.ProgressCalls > 0 && carrier.Problem is null);
        radio.SetBusy(true);
        await Settle(clock, () => carrier.RadioBusy == true);
        await Settle(clock, () => carrier.RadioBusy is null);
        carrier.Busy.Should().BeTrue("the audio fallback decides, not the clear RSSI meter");
        carrier.Problem.Should().Contain("reported busy");
    }

    [Fact]
    public void The_Tait_Driver_Watchdog_Is_Configured_To_Notice_And_Heal_A_Link_Within_Seconds()
    {
        TaitCcdiRadioOptions options = RadioCarrier.DriverOptions();
        options.KeepAliveInterval.Should().Be(TimeSpan.FromSeconds(3));
        options.FaultAfterConsecutivePingFailures.Should().Be(2);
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

    [Fact]
    public async Task A_Tait_Source_With_No_Port_Reports_No_Port_On_Standard_And_Ofdm_Fm_Stations()
    {
        using AudioLink link = AudioLink.Create("bpsk300");
        await using var station = new Station(
            new StationOptions { Callsign = "M0LTE-7" },
            link.DeviceA,
            link.ModemA,
            OpenBusyGate.Instance,
            carrierSense: new CarrierSenseSettings { Kind = CarrierSenseKind.TaitCcdi });

        station.CarrierSense.Source.Should().Be(CarrierSenseSource.Audio);
        station.CarrierSense.Problem.Should().Contain("no control port is set");
        station.CarrierSense.LinkDown.Should().BeFalse();

        await using var ofdm = new OfdmFmStation(
            new StationOptions { Callsign = "M0LTE-7" },
            new FakeAudioDevice(),
            stateDirectory: null,
            timeProvider: new VirtualClock(),
            carrierSense: new CarrierSenseSettings { Kind = CarrierSenseKind.TaitCcdi });

        ofdm.CarrierSense.Source.Should().Be(CarrierSenseSource.Audio);
        ofdm.CarrierSense.Problem.Should().Contain("no control port is set");
        ofdm.CarrierSense.LinkDown.Should().BeFalse();
    }

    [Fact]
    public async Task Disposing_The_Carrier_Stops_Its_Loop_And_Disposes_The_Radio()
    {
        var clock = new VirtualClock();
        var radio = new FakeRadio();
        var carrier = RadioCarrier.OpenForTest(Tait(), _ => { }, null, _ => radio, FastTiming(), clock);
        await Settle(clock, () => radio.ProgressCalls > 0);

        await carrier.DisposeAsync();

        radio.Disposed.Should().BeTrue();
        carrier.Busy.Should().BeNull();
        carrier.RadioOnly.Busy.Should().BeNull();
    }

    private static CarrierSenseSettings Tait() => new()
    {
        Kind = CarrierSenseKind.TaitCcdi,
        TaitPort = "COM9",
        TaitBaud = 28800,
    };

    private static RadioCarrierTiming FastTiming() => new()
    {
        RssiThresholdPoll = TimeSpan.FromMilliseconds(10),
        RssiDisplayPoll = TimeSpan.FromMilliseconds(10),
        ProgressRecheck = TimeSpan.FromSeconds(30),
        ProbeRetry = TimeSpan.FromMilliseconds(20),
        FaultPoll = TimeSpan.FromMilliseconds(10),
    };

    private static async Task Settle(
        VirtualClock clock, Func<bool> done, TimeSpan? budget = null)
    {
        bool settled = await VirtualTime.SettleAsync(
            clock, done, budget: budget ?? TimeSpan.FromSeconds(30));
        settled.Should().BeTrue("the condition should have settled in virtual time");
    }

    private sealed class FakeBusy(bool busy) : IChannelBusySource, IBusyReadingSource
    {
        public bool? Busy { get; set; } = busy;

        public BusyReading? BusyReading => Busy is null ? null : new BusyReading(-50, -45);
    }

    private sealed class FakeAudioDevice : IChannelAudioDevice
    {
        public string Name => "fake:0";
        public int SampleRate => OfdmFmStation.SampleRate;
        public bool CanTransmit => true;
        public bool Ptt { get; set; }
        public IPowerControl Power => NoPowerControl.Instance;

        public event Action<float[]>? SamplesReceived { add { } remove { } }
        public event Action<bool>? PttChanged { add { } remove { } }

        public void Start()
        {
        }

        public Task TransmitAsync(
            ReadOnlyMemory<float> samples, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task RunTransmitterAsync(
            SoundModemChannel channel, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public void Dispose()
        {
        }
    }

    private sealed class FakeRadio : IRadioCarrierDevice
    {
        private bool? _busy;
        private int _progressCalls;
        private int _rssiCalls;
        private volatile bool _disposed;

        public RadioCapabilities Capabilities { get; set; } =
            RadioCapabilities.CarrierSense | RadioCapabilities.RssiRead;

        public bool? ChannelBusy => _busy;

        public TaitProtocolMode Mode { get; set; } = TaitProtocolMode.Command;

        public TaitConnectionState ConnectionState { get; set; } = TaitConnectionState.Healthy;

        public bool Disposed => _disposed;

        public int ProgressCalls => Volatile.Read(ref _progressCalls);

        public int RssiCalls => Volatile.Read(ref _rssiCalls);

        public Func<CancellationToken, Task>? OnSetProgress { get; set; }

        public Func<CancellationToken, ValueTask<float>>? OnRssi { get; set; }

        public event EventHandler<CarrierSenseChange>? CarrierSenseChanged;

        public event EventHandler<CcdiProgressMessage>? ProgressReceived;

        public void Restart() =>
            ProgressReceived?.Invoke(
                this, new CcdiProgressMessage(CcdiProgressType.RadioRestarted, string.Empty));

        public void SetBusy(bool? busy)
        {
            _busy = busy;
            CarrierSenseChanged?.Invoke(
                this, new CarrierSenseChange(busy == true, FixedTime));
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

        public ValueTask DisposeAsync()
        {
            _disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
