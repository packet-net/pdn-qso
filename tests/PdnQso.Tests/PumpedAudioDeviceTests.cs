using M0LTE.Radio.Audio;
using Packet.SoundModem.Channel;
using PdnQso.Link.Audio;
using PdnQso.Link.Devices;
using PdnQso.Tests.Time;

namespace PdnQso.Tests;

/// <summary>
/// The device's channel-transmitter path: output gain, PTT keying and unkeying, and the refusal
/// to run two transmitters on one device.
/// </summary>
public class PumpedAudioDeviceTests
{
    private sealed class SilenceInput : IAudioInput
    {
        public int SampleRate => 48_000;

        public int Read(Span<float> destination)
        {
            destination.Clear();
            return destination.Length;
        }
    }

    private sealed class CaptureOutput : IAudioOutput
    {
        public int SampleRate => 48_000;
        public List<float> Samples { get; } = [];
        public int Drains { get; private set; }

        public void Write(ReadOnlySpan<float> samples)
        {
            foreach (float sample in samples)
            {
                Samples.Add(sample);
            }
        }

        public void Drain() => Drains++;
    }

    private sealed class RecordingPtt : IPttControl
    {
        public List<string> Calls { get; } = [];

        public void Key() => Calls.Add("key");
        public void Unkey() => Calls.Add("unkey");
    }

    [Fact]
    public async Task The_channel_transmitter_keys_applies_output_gain_and_unkeys_on_stop()
    {
        var output = new CaptureOutput();
        var ptt = new RecordingPtt();
        using var device = new PumpedAudioDevice(
            "test", new SilenceInput(), output, ptt, NoPowerControl.Instance,
            blockSamples: 4, outputGain: 0.5f);
        var channel = new SoundModemChannel(48_000, new VirtualClock(), randomSeed: 1);
        channel.Csma.TxDelayMilliseconds = 0;
        channel.Csma.TxTailMilliseconds = 0;
        channel.Csma.Persistence = 255;

        var unkeyed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.PttChanged += keyed =>
        {
            if (!keyed)
            {
                unkeyed.TrySetResult();
            }
        };
        using var stop = new CancellationTokenSource();
        Task loop = device.RunTransmitterAsync(channel, stop.Token);
        await channel.EnqueueTransmit(_ => [1f, 2f, 3f, 4f]);
        await unkeyed.Task;

        ptt.Calls.Should().Equal(["key", "unkey"]);
        output.Samples.Should().Equal(0.5f, 1f, 1.5f, 2f);
        device.Ptt.Should().BeFalse();

        await stop.CancelAsync();
        await FluentActions.Awaiting(() => loop).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void A_second_channel_loop_on_one_device_is_refused()
    {
        using var device = new PumpedAudioDevice(
            "test", new SilenceInput(), new CaptureOutput(), new RecordingPtt(),
            NoPowerControl.Instance, blockSamples: 4);
        var channel = new SoundModemChannel(48_000, new VirtualClock(), randomSeed: 1);
        using var stop = new CancellationTokenSource();

        Task first = device.RunTransmitterAsync(channel, stop.Token);
        Action second = () => device.RunTransmitterAsync(channel, stop.Token);

        second.Should().Throw<InvalidOperationException>().WithMessage("*already running*");
        stop.Cancel();
        _ = first;
    }
}
