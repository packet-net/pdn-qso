namespace PdnQso.Link.Host;

/// <summary>Where the NinoTNC native host modem is and how its serial port is set up.</summary>
public sealed record NinoTncSettings
{
    /// <summary>The serial device.</summary>
    public required string PortName { get; init; }

    /// <summary>The serial rate.</summary>
    public int BaudRate { get; init; } = 57_600;
}

/// <summary>
/// The over-air modes the shipped NinoTNC native host firmware images run, using the same
/// pdn-qso mode names as the equivalent pdn-soundmodem modes. The host interface is the
/// transport, not a mode of its own.
/// </summary>
public static class NinoModes
{
    /// <summary>1200 baud Bell 202 AFSK AX.25, the protocol mule image.</summary>
    public const string Afsk1200 = "afsk1200";

    /// <summary>600 bit/s QPSK IL2P+CRC, NinoTNC mode 9.</summary>
    public const string Qpsk600 = "qpsk600";

    /// <summary>3600 bit/s QPSK IL2P+CRC, NinoTNC mode 5.</summary>
    public const string Qpsk3600 = "qpsk3600";

    /// <summary>The modes the native host firmware images run, in the order a list shows them.</summary>
    public static IReadOnlyList<string> All { get; } = [Afsk1200, Qpsk600, Qpsk3600];

    /// <summary>True for a mode one of the shipped NinoTNC native host images runs.</summary>
    public static bool IsSupported(string? mode) => mode is Afsk1200 or Qpsk600 or Qpsk3600;

    /// <summary>One line for a mode list.</summary>
    public static string Describe(string mode) => mode switch
    {
        Afsk1200 => "1200 AFSK AX.25 (protocol mule)",
        Qpsk600 => "600 QPSK IL2P+CRC (NinoTNC mode 9)",
        Qpsk3600 => "3600 QPSK IL2P+CRC (NinoTNC mode 5)",
        _ => mode,
    };
}
