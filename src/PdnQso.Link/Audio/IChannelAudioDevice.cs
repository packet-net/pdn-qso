using Packet.SoundModem.Channel;

namespace PdnQso.Link.Audio;

/// <summary>
/// A device whose transmitter can be driven by a <see cref="SoundModemChannel"/> rather than by
/// one <see cref="IAudioDevice.TransmitAsync"/> call per burst.
/// </summary>
/// <remarks>
/// OFDM-FM is a station of its own rather than a modulated modem: it owns channel access,
/// renders its own bursts and needs the transmit loop, output and PTT together. A device that
/// implements this can be handed to an OFDM-FM station; the wrapper that locks the transmitter
/// out does not implement it, so a monitor-only session cannot reach the loop.
/// </remarks>
public interface IChannelAudioDevice : IAudioDevice
{
    /// <summary>
    /// Runs the channel's transmit loop until <paramref name="cancellationToken"/> is cancelled
    /// or the channel stops. The task completes when the loop has stopped or faults on an output
    /// failure; a PTT failure is reported through <see cref="SoundModemChannel.PttFailed"/> and
    /// may leave the loop running.
    /// </summary>
    /// <param name="channel">The channel whose transmitter is being driven.</param>
    /// <param name="cancellationToken">Stops the loop; it unkeys before returning.</param>
    Task RunTransmitterAsync(SoundModemChannel channel, CancellationToken cancellationToken = default);
}
