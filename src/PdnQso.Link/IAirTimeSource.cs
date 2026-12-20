namespace PdnQso.Link;

/// <summary>
/// A station whose modem is not a local pdn-soundmodem <c>IModem</c>, so Perf needs the
/// station's own estimate of a frame's air time instead of modulating a probe.
/// </summary>
public interface IAirTimeSource
{
    /// <summary>How long a frame of <paramref name="ax25FrameBytes"/> takes on air.</summary>
    TimeSpan EstimateAirTime(int ax25FrameBytes);
}
