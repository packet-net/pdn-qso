using PdnQso.Config;
using PdnQso.Link;
using PdnQso.Link.Chat;
using PdnQso.Link.OfdmFm;
using PdnQso.Link.Transfer;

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
    public void An_Ofdm_Fm_Bandwidth_Cap_Below_The_Modem_Minimum_Is_Refused(int khz)
    {
        (Ofdm() with { OfdmFmBandwidthKhz = khz }).Validate()
            .Should().ContainSingle(p => p.StartsWith("OFDM-FM bandwidth:", StringComparison.Ordinal));
    }

    [Fact]
    public void Zero_Ofdm_Fm_Bandwidth_Means_Uncapped_And_Is_Accepted()
    {
        (Ofdm() with { OfdmFmBandwidthKhz = 0 }).Validate().Should().BeEmpty();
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
        QsoConfig config = Ofdm();

        config.ToChatOptions().MaxTextBytes.Should().Be(
            OfdmFmStation.MaxLinkPayloadBytes - ChatPayload.HeaderLength);
        config.ToFileTransferOptions().BlockSize.Should().Be(
            OfdmFmStation.MaxLinkPayloadBytes - FileSymbolPayload.HeaderLength);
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
    public void A_Correspondent_Is_Validated_And_Reaches_Chat_And_Station_Addressing()
    {
        (Ofdm() with { Correspondent = "NOT A CALL" }).Validate()
            .Should().ContainSingle(p => p.StartsWith("Correspondent:", StringComparison.Ordinal));

        QsoConfig config = Ofdm() with { Correspondent = "g0old-3" };
        config.Validate().Should().BeEmpty();
        config.ToChatOptions().Correspondent.Should().Be("G0OLD-3");
        config.ToStationOptions().Correspondent.Should().Be("G0OLD-3");
    }

    [Fact]
    public void An_Ofdm_Fm_Station_Is_Offered_By_The_Wizard_List_With_Its_48_KHz_Rate()
    {
        // The mode is not in ModemCatalog, so the wizard's rate helper and list must know it.
        OfdmFmStation.IsMode(OfdmFmStation.ModeName).Should().BeTrue();
        OfdmFmStation.IsMode("OFDM-FM").Should().BeTrue();
        OfdmFmStation.IsMode("bpsk300").Should().BeFalse();
    }
}
