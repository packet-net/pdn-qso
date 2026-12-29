namespace PdnQso.Link;

/// <summary>
/// A station whose link layer carries a bounded AX.25 frame, so a caller can size a chat line,
/// file block or Perf payload before sending one the station would refuse.
/// </summary>
public interface IStationFrameLimit
{
    /// <summary>The largest whole AX.25 frame, in bytes, the station can send in one burst.</summary>
    int MaxFrameBytes { get; }
}
