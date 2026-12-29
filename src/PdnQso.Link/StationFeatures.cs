using PdnQso.Link.Audio;
using PdnQso.Link.Devices;

namespace PdnQso.Link;

/// <summary>Where a station's carrier detect comes from.</summary>
public enum CarrierSenseSource
{
    /// <summary>No carrier detection is available.</summary>
    None,

    /// <summary>The shape of the receiver's audio, or the modem's own detector.</summary>
    Audio,

    /// <summary>A radio's own DCD events and RSSI meter over its control link (a Tait CCDI).</summary>
    Radio,
}

/// <summary>A station's current carrier-detect source and reading.</summary>
/// <param name="Source">Where the answers come from.</param>
/// <param name="Description">What the source is, for the DCD line and the log.</param>
/// <param name="RssiDbm">The radio's last RSSI reading, when it has one.</param>
/// <param name="DetectorLevelDb">The detector's last reading on its own scale, when known.</param>
/// <param name="DetectorThresholdDb">The reading at which that detector asserts busy.</param>
/// <param name="LinkDown">True when a radio control link is configured but not answering.</param>
/// <param name="Problem">What is wrong with the source, if anything.</param>
public sealed record CarrierSenseStatus(
    CarrierSenseSource Source,
    string Description,
    double? RssiDbm = null,
    double? DetectorLevelDb = null,
    double? DetectorThresholdDb = null,
    bool LinkDown = false,
    string? Problem = null);

/// <summary>A station that can say where its carrier sense comes from and what it last read.</summary>
public interface ICarrierSenseFeature
{
    /// <summary>The current source and its latest reading.</summary>
    CarrierSenseStatus CarrierSense { get; }
}

/// <summary>A station whose received audio can be tapped for local listening.</summary>
public interface IReceiveAudioFeature
{
    /// <summary>The sample rate of the blocks <see cref="ReceiveAudio"/> carries.</summary>
    int ReceiveAudioRate { get; }

    /// <summary>
    /// Receiver audio at the device's rate, raised on the receive thread once per block, silent
    /// while the station is transmitting. The memory is only valid during the call; copy it to
    /// keep it, and return promptly.
    /// </summary>
    event Action<ReadOnlyMemory<float>>? ReceiveAudio;

    /// <summary>
    /// Raised immediately when the station keys up or drops, so a listener can mute and flush
    /// on the edge rather than waiting for its next poll.
    /// </summary>
    event Action<bool>? TransmittingChanged;
}
