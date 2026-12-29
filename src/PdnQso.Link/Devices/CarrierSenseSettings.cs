using System.Globalization;

namespace PdnQso.Link.Devices;

/// <summary>Where a station reads carrier detect from.</summary>
public enum CarrierSenseKind
{
    /// <summary>The shape of the receiver's audio: FM squelch quieting, or the modem's own
    /// detector on modes without a 48 kHz FM audio path.</summary>
    Audio,

    /// <summary>A Tait TM8100/TM8200 radio's CCDI control port: its own DCD events and RSSI
    /// meter.</summary>
    TaitCcdi,
}

/// <summary>Carrier-sense settings: audio by default, or a Tait radio's control channel.</summary>
public sealed record CarrierSenseSettings
{
    /// <summary>Which source to use.</summary>
    public CarrierSenseKind Kind { get; init; } = CarrierSenseKind.Audio;

    /// <summary>The Tait radio's CCDI serial port (for example /dev/ttyUSB0 or COM4).</summary>
    public string? TaitPort
    {
        get;
        init => field = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>The Tait control port's speed, 1200 to 115200 (the radio's programmed rate);
    /// 28800 is the factory default.</summary>
    public int TaitBaud
    {
        get;
        init => field = value <= 0 ? 28800 : Math.Clamp(value, 1200, 115200);
    } = 28800;

    /// <summary>Also call the channel busy when the Tait's RSSI is above this many dBm; 0 means
    /// the radio's DCD events alone (a positive value is clamped to 0).</summary>
    public int TaitBusyAboveDbm
    {
        get;
        init => field = value < 0 ? value : 0;
    }
}

/// <summary>
/// The one-field spelling of <see cref="CarrierSenseSettings"/> for the settings dialog:
/// <c>audio</c>, or <c>tait:PORT[,BAUD[,RSSI_DBM]]</c>, for example
/// <c>tait:/dev/ttyUSB0,28800,-75</c>.
/// </summary>
public static class CarrierSenseSpec
{
    /// <summary>The compact spelling of <paramref name="settings"/>.</summary>
    /// <param name="settings">The carrier-sense settings to spell.</param>
    public static string Format(CarrierSenseSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Kind != CarrierSenseKind.TaitCcdi)
        {
            return "audio";
        }

        if (string.IsNullOrWhiteSpace(settings.TaitPort))
        {
            return "tait";
        }

        if (settings.TaitBusyAboveDbm != 0)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"tait:{settings.TaitPort},{settings.TaitBaud},{settings.TaitBusyAboveDbm}");
        }

        return settings.TaitBaud == 28800
            ? "tait:" + settings.TaitPort
            : string.Create(CultureInfo.InvariantCulture, $"tait:{settings.TaitPort},{settings.TaitBaud}");
    }

    /// <summary>Parses <c>audio</c> or <c>tait[:PORT[,BAUD[,RSSI_DBM]]]</c>.</summary>
    /// <param name="text">The one-field spelling from the settings dialog.</param>
    /// <param name="settings">The parsed settings; audio by default.</param>
    /// <param name="error">Why the text was refused, or null when it parsed.</param>
    public static bool TryParse(
        string? text, out CarrierSenseSettings settings, out string? error)
    {
        settings = new CarrierSenseSettings();
        error = null;
        string trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0 || string.Equals(trimmed, "audio", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!trimmed.StartsWith("tait", StringComparison.OrdinalIgnoreCase)
            || (trimmed.Length > 4 && trimmed[4] != ':'))
        {
            error = "Carrier sense: expected audio, or tait:PORT[,BAUD[,RSSI_DBM]].";
            return false;
        }

        string tail = trimmed.Length > 5 ? trimmed[5..].Trim() : "";
        if (tail.Length == 0)
        {
            settings = new CarrierSenseSettings { Kind = CarrierSenseKind.TaitCcdi };
            return true;
        }

        string[] parts = tail.Split(',');
        if (parts.Length > 3)
        {
            error = "Carrier sense: too many fields; expected tait:PORT[,BAUD[,RSSI_DBM]].";
            return false;
        }

        string port = parts[0].Trim();
        int baud = 28800;
        int rssi = 0;
        if (parts.Length >= 2 && parts[1].Trim().Length > 0
            && !int.TryParse(parts[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out baud))
        {
            error = "Carrier sense: Tait baud has to be a whole number.";
            return false;
        }

        if (parts.Length >= 3 && parts[2].Trim().Length > 0
            && !int.TryParse(parts[2].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out rssi))
        {
            error = "Carrier sense: Tait RSSI threshold has to be a whole number of dBm.";
            return false;
        }

        settings = new CarrierSenseSettings
        {
            Kind = CarrierSenseKind.TaitCcdi,
            TaitPort = port.Length == 0 ? null : port,
            TaitBaud = baud,
            TaitBusyAboveDbm = rssi,
        };
        return true;
    }
}
