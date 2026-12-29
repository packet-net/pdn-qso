using PdnQso.Config;
using PdnQso.Link.Chat;
using PdnQso.Link.Devices;
using PdnQso.Link.Mhi;
using PdnQso.Link.Tait;
using PdnQso.Link.Transfer;

namespace PdnQso.Tests;

/// <summary>
/// The settings of design.md section 6: what they are worth on disk, and what the dialog
/// refuses to save.
/// </summary>
/// <remarks>
/// Validation is a pure function so the same check runs in the settings dialog, at start-up
/// and here. Every message is written for an operator to act on, which is why several of these
/// assert on the wording and not only on the count.
/// </remarks>
public class QsoConfigTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), $"pdn-qso-config-{Guid.NewGuid():N}");

    private string Path_(string name) => System.IO.Path.Combine(_directory, name);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    private static QsoConfig Good() => new()
    {
        Device = "plughw:CARD=Device,DEV=0",
        Callsign = "M0LTE-7",
        Mode = "bpsk300",
        AudioCentreHz = 1500,
        RfFrequencyHz = 14_105_000,
        Power = 10,
        PttType = "cm108",
        PttDevice = "/dev/hidraw0",
    };

    [Fact]
    public void A_Saved_Config_Comes_Back_Exactly()
    {
        string path = Path_("config.json");
        QsoConfig written = Good() with
        {
            FrameLogPath = "/tmp/frames.db",
            IdentCallsign = "M0LTE",
            Correspondent = "G0OLD-3",
            OfdmFmBandwidthKhz = 16,
        };

        written.Save(path);
        QsoConfig? read = QsoConfig.Load(path);

        read.Should().Be(written);
    }

    [Fact]
    public void The_Written_File_Holds_Settings_And_Not_Anything_Worked_Out_From_Them()
    {
        string path = Path_("config.json");
        Good().Save(path);

        string json = File.ReadAllText(path);

        json.Should().Contain("\"callsign\"");
        foreach (string computed in new[]
                 { "resolved_frame_log_path", "resolved_ident_callsign", "resolved_audio_centre_hz" })
        {
            json.Should().NotContain(
                computed,
                "a file full of things the program works out for itself invites somebody to edit "
                + "one and wonder why nothing happened");
        }
    }

    [Fact]
    public void A_Config_That_Is_Not_There_Is_Not_An_Error()
    {
        QsoConfig.Load(Path_("nothing.json")).Should().BeNull();
    }

    [Fact]
    public void A_Config_With_One_Line_In_It_Is_Still_A_Config()
    {
        string path = Path_("sparse.json");
        Directory.CreateDirectory(_directory);
        File.WriteAllText(path, """{ "callsign": "M0LTE" }""");

        QsoConfig? read = QsoConfig.Load(path);

        read.Should().NotBeNull();
        read!.Callsign.Should().Be("M0LTE");
        read.Mode.Should().Be("bpsk300", "everything else keeps its default");
        read.TxDelayMs.Should().Be(300);
    }

    [Fact]
    public void A_Config_That_Has_Been_Hand_Edited_Into_A_Corner_Says_So_Rather_Than_Being_Replaced()
    {
        string path = Path_("broken.json");
        Directory.CreateDirectory(_directory);
        File.WriteAllText(path, "{ this is not json");

        Action load = () => QsoConfig.Load(path);

        load.Should().Throw<InvalidDataException>().WithMessage("*not readable as a pdn-qso config*");
    }

    [Fact]
    public void Saving_Over_An_Existing_Config_Leaves_No_Half_File_Behind()
    {
        string path = Path_("config.json");
        Good().Save(path);

        (Good() with { Callsign = "G0OLD" }).Save(path);

        QsoConfig.Load(path)!.Callsign.Should().Be("G0OLD");
        File.Exists(path + ".new").Should().BeFalse("the temporary file is moved, not left");
    }

    [Fact]
    public void A_Config_That_Will_Start_A_Station_Has_Nothing_To_Say()
    {
        Good().Validate().Should().BeEmpty();
    }

    [Fact]
    public void A_Station_Without_A_Callsign_Is_Refused()
    {
        (Good() with { Callsign = "" }).Validate()
            .Should().ContainSingle().Which.Should().Contain("Callsign");
    }

    [Fact]
    public void A_Callsign_With_A_Slash_In_It_Is_Refused_With_The_Grammar()
    {
        (Good() with { Callsign = "M0LTE/P" }).Validate()
            .Should().ContainSingle().Which.Should().Contain("CALL or CALL-SSID");
    }

    [Fact]
    public void A_Mode_That_Does_Not_Exist_Gets_A_Did_You_Mean()
    {
        IReadOnlyList<string> problems = (Good() with { Mode = "bpsk3000" }).Validate();

        problems.Should().ContainSingle();
        problems[0].Should().Contain("bpsk300");
    }

    [Fact]
    public void A_Centre_Outside_The_Modes_Nyquist_Is_Refused()
    {
        (Good() with { AudioCentreHz = 9000 }).Validate()
            .Should().ContainSingle().Which.Should().Contain("Nyquist");
    }

    [Fact]
    public void An_UberSdr_With_No_Frequency_Is_Refused_Because_A_Receiver_Cannot_Guess()
    {
        (Good() with { Device = "ubersdr:example.org", RfFrequencyHz = null }).Validate()
            .Should().ContainSingle().Which.Should().Contain("where to listen");
    }

    [Fact]
    public void A_Capture_Rate_The_Mode_Does_Not_Divide_Is_Refused_With_The_Fix()
    {
        (Good() with { CaptureRateHz = 44100 }).Validate()
            .Should().ContainSingle().Which.Should().Contain("48000");
    }

    [Fact]
    public void A_Ptt_Kind_With_No_Device_To_Key_Is_Refused()
    {
        (Good() with { PttDevice = null }).Validate()
            .Should().ContainSingle().Which.Should().Contain("/dev/hidraw0");
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Non_Finite_Numbers_Are_Refused_In_Every_Floating_Setting(double bad)
    {
        (Good() with { RfFrequencyHz = bad }).Validate()
            .Should().Contain(p => p.StartsWith("RF frequency:", StringComparison.Ordinal));
        (Good() with { AudioCentreHz = bad }).Validate()
            .Should().Contain(p => p.StartsWith("Audio centre:", StringComparison.Ordinal));
        (Good() with { InputGain = bad }).Validate()
            .Should().Contain(p => p.StartsWith("Gain:", StringComparison.Ordinal));
        (Good() with { OutputGain = bad }).Validate()
            .Should().Contain(p => p.StartsWith("Gain:", StringComparison.Ordinal));
        (Good() with { Power = bad }).Validate()
            .Should().Contain(p => p.StartsWith("Power:", StringComparison.Ordinal));
        (Good() with { IdentWpm = bad }).Validate()
            .Should().Contain(p => p.StartsWith("Ident speed:", StringComparison.Ordinal));
        (Good() with { FountainC = bad }).Validate()
            .Should().Contain(p => p.StartsWith("Fountain:", StringComparison.Ordinal));
        (Good() with { FountainDelta = bad }).Validate()
            .Should().Contain(p => p.StartsWith("Fountain:", StringComparison.Ordinal));
    }

    [Fact]
    public void A_Gain_Too_Large_For_Single_Precision_Is_Refused()
    {
        (Good() with { InputGain = 1e300 }).Validate()
            .Should().Contain(p => p.StartsWith("Gain:", StringComparison.Ordinal));
        (Good() with { OutputGain = 1e300 }).Validate()
            .Should().Contain(p => p.StartsWith("Gain:", StringComparison.Ordinal));
        (Good() with { InputGain = 1e-300 }).Validate()
            .Should().Contain(p => p.StartsWith("Gain:", StringComparison.Ordinal));
        (Good() with { OutputGain = 1e-300 }).Validate()
            .Should().Contain(p => p.StartsWith("Gain:", StringComparison.Ordinal));
    }

    [Fact]
    public void Everything_Wrong_Is_Listed_At_Once_Rather_Than_One_Thing_At_A_Time()
    {
        IReadOnlyList<string> problems = (Good() with
        {
            Callsign = "",
            Mode = "nonsense",
            TxDelayMs = -1,
            MaxRetries = -2,
        }).Validate();

        problems.Should().HaveCount(4);
    }

    [Fact]
    public void An_Empty_Frame_Log_Path_Means_No_Log_And_A_Missing_One_Means_The_Default()
    {
        (Good() with { FrameLogPath = "" }).ResolvedFrameLogPath.Should().BeNull();
        (Good() with { FrameLogPath = null }).ResolvedFrameLogPath
            .Should().Be(QsoConfig.DefaultFrameLogPath);
        (Good() with { FrameLogPath = "/tmp/x.db" }).ResolvedFrameLogPath.Should().Be("/tmp/x.db");
    }

    [Fact]
    public void The_Ident_Falls_Back_To_The_Station_Callsign()
    {
        (Good() with { IdentCallsign = null }).ResolvedIdentCallsign.Should().Be("M0LTE-7");
        (Good() with { IdentCallsign = "M0LTE" }).ResolvedIdentCallsign.Should().Be("M0LTE");
    }

    [Fact]
    public void A_Mode_With_A_Centre_Fixed_By_Its_Spec_Reports_No_Centre_At_All()
    {
        // fsk9600 is baseband: it occupies DC upwards and has no centre to speak of, and the
        // library throws if one is handed to it.
        QsoConfig config = Good() with { Mode = "fsk9600", AudioCentreHz = null };

        config.ResolvedAudioCentreHz.Should().BeNull(
            "a baseband mode occupies DC upwards, and the modem is not asked for a centre");
    }

    [Fact]
    public void A_Baseband_Mode_Tunes_The_Dial_To_The_Frequency_Itself()
    {
        // fsk9600 occupies DC upwards, so there is no centre to offset the dial by and the
        // radio is tuned to where the operator said.
        DeviceOptions options = (Good() with { Mode = "fsk9600", AudioCentreHz = null })
            .ToDeviceOptions();

        options.AudioCentreHz.Should().Be(0);
        DialFrequency.For(options.RfFrequencyHz!.Value, options.AudioCentreHz)
            .Should().Be(14_105_000);
    }

    [Fact]
    public void The_Config_Turns_Into_The_Device_Options_It_Describes()
    {
        DeviceOptions options = Good().ToDeviceOptions();

        options.Ptt.Should().Be(PttKind.Cm108);
        options.PttDevice.Should().Be("/dev/hidraw0");
        options.AudioCentreHz.Should().Be(1500);
        options.RfFrequencyHz.Should().Be(14_105_000);
        options.CaptureRateHz.Should().Be(48_000);
    }
    [Fact]
    public void The_Config_Turns_Into_The_Chat_Options_The_Ladder_And_The_Arq_Read()
    {
        ChatOptions options = (Good() with
        {
            AckTimeoutMs = 4500,
            MaxRetries = 7,
            StepWaveform = false,
        }).ToChatOptions();

        options.AckTimeoutBase.Should().Be(TimeSpan.FromMilliseconds(4500));
        options.MaxRetries.Should().Be(7);
        options.StepWaveform.Should().BeFalse();
        options.MaxTextBytes.Should().Be(
            new ChatOptions().MaxTextBytes, "the rest keeps the library's default");

        Action validate = options.Validate;
        validate.Should().NotThrow();
    }

    [Fact]
    public void The_Config_Turns_Into_The_Fountain_Shape_The_Transfer_Uses()
    {
        FileTransferOptions options = (Good() with { FountainC = 0.05, FountainDelta = 0.2 })
            .ToFileTransferOptions();

        options.Fountain.C.Should().Be(0.05);
        options.Fountain.Delta.Should().Be(0.2);

        Action validate = options.Validate;
        validate.Should().NotThrow();
    }

    [Fact]
    public void Downloads_And_The_Perf_Csv_Have_Defaults_Under_The_Home_Directory()
    {
        var bare = new QsoConfig();

        bare.ResolvedDownloadDirectory.Should().Be(QsoConfig.DefaultDownloadDirectory);
        bare.ResolvedDownloadDirectory.Should().EndWith("pdn-qso-received");
        bare.ResolvedPerfCsvPath.Should().Be(QsoConfig.DefaultPerfCsvPath);
        bare.ResolvedPerfCsvPath.Should().EndWith("pdn-qso-perf.csv");

        (bare with { DownloadDirectory = "/srv/qso/in" }).ResolvedDownloadDirectory
            .Should().Be("/srv/qso/in");
        (bare with { PerfCsvPath = "/srv/qso/perf.csv" }).ResolvedPerfCsvPath
            .Should().Be("/srv/qso/perf.csv");
    }

    [Fact]
    public void A_Relative_Download_Directory_Is_Refused_Because_Nobody_Knows_Where_It_Lands()
    {
        (Good() with { DownloadDirectory = "received" }).Validate()
            .Should().ContainSingle().Which.Should().StartWith("Download directory:");
        (Good() with { PerfCsvPath = "perf.csv" }).Validate()
            .Should().ContainSingle().Which.Should().StartWith("Perf CSV:");
        (Good() with { DownloadDirectory = "/tmp/received", PerfCsvPath = "/tmp/perf.csv" })
            .Validate().Should().BeEmpty();
    }

    [Fact]
    public void A_Config_From_Before_These_Settings_Existed_Still_Loads()
    {
        // Migration is by omission: a key that is not there takes its default, and a key this
        // version has never heard of is ignored rather than refused. An operator's config
        // outliving one release of the tool is the whole point.
        string path = Path_("older.json");
        Directory.CreateDirectory(_directory);
        File.WriteAllText(
            path,
            "{ \"callsign\": \"M0LTE-7\", \"mode\": \"qpsk2400\", \"a_key_from_a_later_version\": 42 }");

        QsoConfig? read = QsoConfig.Load(path);

        read.Should().NotBeNull();
        read!.Callsign.Should().Be("M0LTE-7");
        read.Mode.Should().Be("qpsk2400");
        read.StepWaveform.Should().BeTrue("a missing field takes its default");
        read.DownloadDirectory.Should().BeNull();
        read.ResolvedDownloadDirectory.Should().Be(QsoConfig.DefaultDownloadDirectory);
        read.PerfCsvPath.Should().BeNull();
        read.OfdmFmBandwidthKhz.Should().Be(11);
        read.Correspondent.Should().BeNull();
    }

    private static QsoConfig MhiDevice(string mode = "qpsk600") => new()
    {
        Device = "mhi:/dev/ttyACM0",
        Callsign = "M0LTE-7",
        Mode = mode,
    };

    [Theory]
    [InlineData("afsk1200")]
    [InlineData("qpsk600")]
    [InlineData("qpsk3600")]
    public void A_Host_Interface_Modem_Will_Start_In_Its_Over_Air_Mode(string mode)
    {
        MhiDevice(mode).Validate().Should().BeEmpty();
    }

    [Fact]
    public void A_Host_Interface_Device_With_An_Unknown_Mode_Is_Refused()
    {
        (MhiDevice() with { Mode = "madeup" }).Validate()
            .Should().ContainSingle(p => p.Contains("not a mode this tool has"));
    }

    [Fact]
    public void A_Host_Interface_Device_Takes_No_Audio_Centre()
    {
        (MhiDevice() with { AudioCentreHz = 1500 }).Validate()
            .Should().ContainSingle(p => p.StartsWith("Audio centre", StringComparison.Ordinal));
    }

    [Fact]
    public void The_Host_Settings_Come_From_The_Device_String()
    {
        MhiSettings? settings = (MhiDevice() with { Device = "mhi:/dev/ttyACM1,115200" }).ToMhiSettings();

        settings.Should().BeEquivalentTo(new MhiSettings
        {
            PortName = "/dev/ttyACM1",
            BaudRate = 115200,
        });
        Good().ToMhiSettings().Should().BeNull();
    }

    private static QsoConfig Tait(string mode = TaitModes.Sdm) => new()
    {
        Device = "tait:/dev/ttyUSB0",
        Callsign = "M0LTE-7",
        Mode = mode,
    };

    [Theory]
    [InlineData(TaitModes.Ffsk)]
    [InlineData(TaitModes.Sdm)]
    public void A_Tait_Radio_On_One_Of_Its_Own_Modems_Will_Start(string mode)
    {
        Tait(mode).Validate().Should().BeEmpty();
    }

    [Fact]
    public void A_Tait_Mode_On_A_Sound_Card_Is_Refused_Because_The_Card_Has_No_Such_Modem()
    {
        (Good() with { Mode = TaitModes.Ffsk, AudioCentreHz = null }).Validate()
            .Should().ContainSingle(p => p.Contains("tait:/dev/ttyUSB0"));
    }

    [Fact]
    public void A_Soundmodem_Mode_On_A_Tait_Radio_Is_Refused_With_The_Two_It_Can_Run()
    {
        (Tait() with { Mode = "bpsk300" }).Validate()
            .Should().ContainSingle(p => p.Contains("tait-ffsk or tait-sdm"));
    }

    [Fact]
    public void A_Tait_Mode_Takes_No_Audio_Centre()
    {
        (Tait() with { AudioCentreHz = 1500 }).Validate()
            .Should().ContainSingle(p => p.StartsWith("Audio centre", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("PDN0001")]
    [InlineData("pdn00001")]
    [InlineData("PDN-0001")]
    public void An_Sdm_Destination_That_Is_Not_Eight_Of_The_Radios_Characters_Is_Refused(string destination)
    {
        (Tait() with { TaitSdmDestination = destination }).Validate()
            .Should().ContainSingle(p => p.StartsWith("Tait SDM destination", StringComparison.Ordinal));
    }

    [Fact]
    public void An_Ffsk_Rate_The_Radio_Does_Not_Have_Is_Refused()
    {
        (Tait() with { TaitFfskBaud = 9600 }).Validate()
            .Should().ContainSingle(p => p.StartsWith("Tait FFSK rate", StringComparison.Ordinal));
    }

    [Fact]
    public void On_Sdm_A_Chat_Line_And_A_File_Block_Are_Cut_To_What_One_Message_Carries()
    {
        QsoConfig config = Tait(TaitModes.Sdm);

        int payload = SdmFrameCodec.MaxFrameBytes - 18;
        config.ToChatOptions().MaxTextBytes.Should().Be(payload - 2);
        config.ToFileTransferOptions().BlockSize.Should().Be(payload - 4);
        config.ToFileTransferOptions().Validate();
    }

    [Fact]
    public void On_Ffsk_The_Usual_Limits_Stand()
    {
        QsoConfig config = Tait(TaitModes.Ffsk);

        config.ToChatOptions().MaxTextBytes.Should().Be(new ChatOptions().MaxTextBytes);
        config.ToFileTransferOptions().BlockSize.Should().Be(LinkCapacity.MaxBlockSize);
    }

    [Fact]
    public void The_Tait_Settings_Come_From_The_Device_String_And_The_Two_Tait_Fields()
    {
        TaitSettings? settings = (Tait() with
        {
            Device = "tait:/dev/ttyUSB1,19200",
            TaitFfskBaud = 1200,
            TaitSdmDestination = "PDN00002",
        }).ToTaitSettings();

        settings.Should().BeEquivalentTo(new TaitSettings
        {
            PortName = "/dev/ttyUSB1",
            BaudRate = 19200,
            FfskBaud = 1200,
            SdmDestination = "PDN00002",
        });
        Good().ToTaitSettings().Should().BeNull();
    }
}
