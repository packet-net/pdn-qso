namespace PdnQso.Link.Host;

/// <summary>Where a serial host-interface modem is and how its serial port is set up.</summary>
public sealed record SerialHostSettings
{
    /// <summary>The serial device.</summary>
    public required string PortName { get; init; }

    /// <summary>The serial rate.</summary>
    public int BaudRate { get; init; } = 57_600;
}
