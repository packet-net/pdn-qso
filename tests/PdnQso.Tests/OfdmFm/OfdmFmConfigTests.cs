using PdnQso.Config;
using PdnQso.Link;
using PdnQso.Link.Chat;
using PdnQso.Link.OfdmFm;
using PdnQso.Link.Transfer;
using PdnQso.Ui;

namespace PdnQso.Tests.OfdmFm;

/// <summary>
/// The settings that let pdn-qso start and carry traffic over the adaptive OFDM-FM station:
/// mode recognition, the 48 kHz rate, no audio centre, the bandwidth cap and the first-contact
/// frame ceiling.
/// </summary>
public class OfdmFmConfigTests
{
    private static QsoConfig Ofdm() => new()
    {
        Device = "plughw:CARD=Device,DEV=0",
        Callsign = "M0LTE-7",
        Mode = OfdmFmStation.ModeName,
        AudioCentreHz = null,
        RfFrequencyHz = 14_105_000,
    };

    [Fact]
    public void An_Ofdm_Fm_Station_Config_Is_Valid_And_Runs_At_48_KHz_Without_A_Centre()
    {
        QsoConfig config = Ofdm();

        config.Validate().Should().BeEmpty();
        config.IsOfdmFm.Should().BeTrue();
        config.ModeSampleRateHz.Should().Be(48_000);
        config.ResolvedAudioCentreHz.Should().BeNull();
        config.ToDeviceOptions().AudioCentreHz.Should().Be(0);
    }

    [Fact]
    public void An_Ofdm_Fm_Config_Takes_No_Audio_Centre()
    {
        (Ofdm() with { AudioCentreHz = 1500 }).Validate()
            .Should().ContainSingle(p => p.StartsWith("Audio centre:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(8)]
    public void An_Ofdm_Fm_Bandwidth_Cap_Below_The_Modem_Minimum_Is_Refused(int khz)
    {
        (Ofdm() with { OfdmFmBandwidthKhz = khz }).Validate()
            .Should().ContainSingle(p => p.StartsWith("OFDM-FM bandwidth:", StringComparison.Ordinal)
                                         && p.Contains("9 kHz", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    [InlineData(11)]
    [InlineData(16)]
    public void An_Ofdm_Fm_Bandwidth_At_Or_Above_The_Minimum_Or_Uncapped_Is_Accepted(int khz)
    {
        (Ofdm() with { OfdmFmBandwidthKhz = khz }).Validate().Should().BeEmpty();
    }

    [Fact]
    public void An_Ofdm_Fm_Mode_On_An_Mhi_Modem_Is_Refused_As_Needing_Audio()
    {
        (Ofdm() with { Device = "mhi:/dev/ttyACM0" }).Validate()
            .Should().ContainSingle(p => p.Contains("needs a radio with audio", StringComparison.Ordinal));
    }

    [Fact]
    public void An_Ofdm_Fm_Capture_Rate_Must_Be_A_Whole_Multiple_Of_48_KHz()
    {
        (Ofdm() with { CaptureRateHz = 44_100 }).Validate()
            .Should().ContainSingle(p => p.Contains("48000", StringComparison.Ordinal));
        (Ofdm() with { CaptureRateHz = 96_000 }).Validate().Should().BeEmpty();
    }

    [Fact]
    public void On_Ofdm_Fm_Chat_Lines_And_File_Blocks_Fit_The_First_Contact_Frame()
    {
        OfdmFmStation.MaxAx25FrameBytes.Should().Be(331);
        OfdmFmStation.MaxLinkPayloadBytes.Should().Be(313);
        QsoConfig config = Ofdm();

        config.ToChatOptions().MaxTextBytes.Should().Be(311);
        config.ToFileTransferOptions().BlockSize.Should().Be(309);
        config.ToChatOptions().Validate();
        config.ToFileTransferOptions().Validate();
    }

    [Fact]
    public void On_Other_Modes_The_Ofdm_Fm_Ceiling_Does_Not_Apply()
    {
        QsoConfig config = Ofdm() with { Mode = "bpsk300", AudioCentreHz = 1500 };

        config.ToChatOptions().MaxTextBytes.Should().Be(new ChatOptions().MaxTextBytes);
        config.ToFileTransferOptions().BlockSize.Should().Be(LinkCapacity.MaxBlockSize);
    }

    [Fact]
    public void A_Correspondent_Is_Validated_Canonicalised_And_Reaches_Chat_And_Station_Addressing()
    {
        (Ofdm() with { Correspondent = "NOT A CALL" }).Validate()
            .Should().ContainSingle(p => p.StartsWith("Correspondent:", StringComparison.Ordinal));

        QsoConfig config = Ofdm() with { Correspondent = "g0old-0" };
        config.Validate().Should().BeEmpty();
        config.ToChatOptions().Correspondent.Should().Be("G0OLD");
        config.ToStationOptions().Correspondent.Should().Be("G0OLD");

        QsoConfig leading = Ofdm() with { Correspondent = "g0old-03" };
        leading.ToStationOptions().Correspondent.Should().Be("G0OLD-3");
    }

    [Fact]
    public void The_Wizard_Offers_Ofdm_Fm_On_Audio_Radios_With_Its_48_KHz_Rate()
    {
        IReadOnlyList<Choice> audio = FirstRunWizard.ModeChoices("plughw:CARD=Device,DEV=0");
        audio.Should().Contain(c => c.Value == OfdmFmStation.ModeName);
        audio.Single(c => c.Value == OfdmFmStation.ModeName).Label.Should().Contain("48000 Hz");
        FirstRunWizard.RateFor(OfdmFmStation.ModeName).Should().Be(48_000);
        FirstRunWizard.ModeLabel(OfdmFmStation.ModeName).Should().Contain("ofdm-fm");

        FirstRunWizard.ModeChoices("mhi:/dev/ttyACM0").Should()
            .NotContain(c => c.Value == OfdmFmStation.ModeName);
        FirstRunWizard.ModeChoices("tait:/dev/ttyUSB0").Should()
            .NotContain(c => c.Value == OfdmFmStation.ModeName);
    }

    [Fact]
    public void A_Callsign_Is_Canonicalised_For_Station_And_Ident_Use()
    {
        QsoConfig config = Ofdm() with { Callsign = " m0lte-03 " };

        config.Validate().Should().BeEmpty();
        config.ToStationOptions().Callsign.Should().Be("M0LTE-3");
        config.ResolvedIdentCallsign.Should().Be("M0LTE-3");

        QsoConfig zero = Ofdm() with { Callsign = "M0LTE-0" };
        zero.ToStationOptions().Callsign.Should().Be("M0LTE");
        zero.ResolvedIdentCallsign.Should().Be("M0LTE");
    }

    [Fact]
    public void The_Wizard_Parses_Only_Positive_Finite_Rf_Frequencies()
    {
        FirstRunWizard.TryParseRfFrequency("145725000", out double hz).Should().BeTrue();
        hz.Should().Be(145_725_000);
        FirstRunWizard.TryParseRfFrequency(" 7.0475e6 ", out hz).Should().BeTrue();
        hz.Should().Be(7_047_500);

        foreach (string bad in new[] { "", "0", "-1", "abc", "NaN", "Infinity" })
        {
            FirstRunWizard.TryParseRfFrequency(bad, out hz).Should().BeFalse(bad);
            hz.Should().Be(0);
        }
    }

    [Fact]
    public void The_New_Settings_Round_Trip_Through_The_Config_File()
    {
        string path = Path.Combine(Path.GetTempPath(), $"pdn-qso-ofdm-{Guid.NewGuid():N}.json");
        try
        {
            QsoConfig written = Ofdm() with { Correspondent = "G0OLD-3", OfdmFmBandwidthKhz = 16 };
            written.Save(path);

            QsoConfig? read = QsoConfig.Load(path);

            read.Should().Be(written);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
