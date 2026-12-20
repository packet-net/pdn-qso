namespace PdnQso.Link.Mhi;

/// <summary>Where a serial MHI modem is and how its serial port is set up.</summary>
public sealed record MhiSettings
{
    /// <summary>The serial device.</summary>
    public required string PortName { get; init; }

    /// <summary>The serial rate.</summary>
    public int BaudRate { get; init; } = 57_600;
}
