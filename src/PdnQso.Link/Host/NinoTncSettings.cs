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
/// The mode name pdn-qso uses for a NinoTNC running the native host interface firmware.
/// The firmware image fixes the over-air mode; this is the host-side mode identity.
/// </summary>
public static class NinoModes
{
    /// <summary>The NinoTNC native host interface mode.</summary>
    public const string Host = "nino-host";

    /// <summary>True for a mode that only a native host-interface NinoTNC runs.</summary>
    public static bool IsNino(string? mode) => mode == Host;

    /// <summary>One line for a mode list.</summary>
    public static string Describe(string mode) =>
        mode == Host ? "NinoTNC native host interface (fixed mode in firmware)" : mode;
}
