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
    public async Task A_second_channel_loop_on_one_device_is_refused()
    {
        using var device = new PumpedAudioDevice(
            "test", new SilenceInput(), new CaptureOutput(), new RecordingPtt(),
            NoPowerControl.Instance, blockSamples: 4);
        var channel = new SoundModemChannel(48_000, new VirtualClock(), randomSeed: 1);
        using var stop = new CancellationTokenSource();

        Task first = device.RunTransmitterAsync(channel, stop.Token);
        Action second = () => device.RunTransmitterAsync(channel, stop.Token);

        second.Should().Throw<InvalidOperationException>().WithMessage("*already running*");
        await stop.CancelAsync();
        await FluentActions.Awaiting(() => first).Should().ThrowAsync<OperationCanceledException>();
        device.Ptt.Should().BeFalse();
    }

    [Fact]
    public void A_receive_only_device_refuses_the_channel_transmitter()
    {
        using var device = new PumpedAudioDevice(
            "rx", new SilenceInput(), output: null, ptt: null, NoPowerControl.Instance,
            blockSamples: 4);
        var channel = new SoundModemChannel(48_000, new VirtualClock(), randomSeed: 1);

        Action run = () => device.RunTransmitterAsync(channel);

        run.Should().Throw<InvalidOperationException>().WithMessage("*receive-only*");
    }

    [Fact]
    public void A_channel_at_another_rate_is_refused()
    {
        using var device = new PumpedAudioDevice(
            "test", new SilenceInput(), new CaptureOutput(), new RecordingPtt(),
            NoPowerControl.Instance, blockSamples: 4);
        var channel = new SoundModemChannel(12_000, new VirtualClock(), randomSeed: 1);

        Action run = () => device.RunTransmitterAsync(channel);

        run.Should().Throw<ArgumentException>().WithMessage("*12000*");
    }

    [Fact]
    public async Task A_throwing_ptt_lamp_subscriber_does_not_keep_the_transmitter_keyed()
    {
        var output = new CaptureOutput();
        var ptt = new RecordingPtt();
        var faults = new List<Exception>();
        using var device = new PumpedAudioDevice(
            "test", new SilenceInput(), output, ptt, NoPowerControl.Instance,
            blockSamples: 4, outputGain: 0.5f, faulted: faults.Add);
        device.PttChanged += _ => throw new InvalidOperationException("lamp exploded");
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
        faults.Should().NotBeEmpty();

        await stop.CancelAsync();
        await FluentActions.Awaiting(() => loop).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_failing_ptt_key_is_reported_by_the_channel_and_the_loop_survives()
    {
        var output = new CaptureOutput();
        var ptt = new ThrowingPtt();
        using var device = new PumpedAudioDevice(
            "test", new SilenceInput(), output, ptt, NoPowerControl.Instance, blockSamples: 4);
        var channel = new SoundModemChannel(48_000, new VirtualClock(), randomSeed: 1);
        channel.Csma.TxDelayMilliseconds = 0;
        channel.Csma.TxTailMilliseconds = 0;
        channel.Csma.Persistence = 255;
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.PttFailed += failure => failed.TrySetResult(failure);
        using var stop = new CancellationTokenSource();
        Task loop = device.RunTransmitterAsync(channel, stop.Token);

        Task sent = channel.EnqueueTransmit(_ => [1f]);
        (await failed.Task).Should().BeOfType<IOException>().Which.Message.Should().Be("ptt dead");
        await FluentActions.Awaiting(() => sent).Should().ThrowAsync<IOException>();
        output.Samples.Should().BeEmpty();

        await stop.CancelAsync();
        await FluentActions.Awaiting(() => loop).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void A_disposed_device_refuses_the_channel_loop()
    {
        var device = new PumpedAudioDevice(
            "test", new SilenceInput(), new CaptureOutput(), new RecordingPtt(),
            NoPowerControl.Instance, blockSamples: 4);
        device.Dispose();
        var channel = new SoundModemChannel(48_000, new VirtualClock(), randomSeed: 1);

        Action run = () => device.RunTransmitterAsync(channel);

        run.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task Disposing_waits_for_an_active_single_burst_before_closing_the_output()
    {
        var output = new BlockingOutput();
        var unkeyed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ptt = new SignalPtt(unkeyed);
        using var device = new PumpedAudioDevice(
            "test", new SilenceInput(), output, ptt, NoPowerControl.Instance, blockSamples: 4,
            stopTimeout: TimeSpan.FromMinutes(10));
        Task send = device.TransmitAsync(new float[] { 0.25f });
        await output.Entered.Task;
        try
        {
            Task dispose = Task.Run(device.Dispose);
            await unkeyed.Task;
            await Task.Yield();
            dispose.IsCompleted.Should().BeFalse("dispose waits for the active burst");
            output.Disposed.Should().BeFalse();
            device.Ptt.Should().BeFalse("hardware PTT is released at once on disposal");

            output.Release.Set();
            await send;
            await dispose;
            output.Disposed.Should().BeTrue();
            output.DisposedWhileWriting.Should().BeFalse();
        }
        finally
        {
            output.Release.Set();
        }
    }

    [Fact]
    public async Task A_dispose_timeout_defers_resource_close_until_the_active_burst_returns()
    {
        var output = new BlockingOutput();
        var ptt = new RecordingPtt();
        using var device = new PumpedAudioDevice(
            "test", new SilenceInput(), output, ptt, NoPowerControl.Instance, blockSamples: 4,
            stopTimeout: TimeSpan.Zero);
        Task send = device.TransmitAsync(new float[] { 0.25f });
        await output.Entered.Task;
        try
        {
            device.Dispose();

            output.Disposed.Should().BeFalse("the output is still being written");
            device.Ptt.Should().BeFalse("PTT is dropped even when the write is stalled");

            output.Release.Set();
            await send;
            output.Disposed.Should().BeTrue("the finishing burst closes the deferred resources");
            output.DisposedWhileWriting.Should().BeFalse();
        }
        finally
        {
            output.Release.Set();
        }
    }

    [Fact]
    public async Task A_blocked_ptt_subscriber_does_not_stop_disposal_unkeying()
    {
        var output = new BlockingOutput();
        var unkeyed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ptt = new SignalPtt(unkeyed);
        using var device = new PumpedAudioDevice(
            "test", new SilenceInput(), output, ptt, NoPowerControl.Instance, blockSamples: 4,
            stopTimeout: TimeSpan.Zero);
        var keyedEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var falseSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseKeyed = new ManualResetEventSlim();
        var seen = new List<bool>();
        device.PttChanged += keyed =>
        {
            lock (seen)
            {
                seen.Add(keyed);
            }

            if (keyed)
            {
                keyedEntered.TrySetResult();
                releaseKeyed.Wait();
            }
            else
            {
                falseSeen.TrySetResult();
            }
        };
        var channel = new SoundModemChannel(48_000, new VirtualClock(), randomSeed: 1);
        channel.Csma.TxDelayMilliseconds = 0;
        channel.Csma.TxTailMilliseconds = 0;
        channel.Csma.Persistence = 255;
        using var stop = new CancellationTokenSource();
        using var withdraw = new CancellationTokenSource();
        Task loop = device.RunTransmitterAsync(channel, stop.Token);
        Task sent = channel.EnqueueTransmit(_ => [1f], withdraw: withdraw.Token);
        _ = sent.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
        await keyedEntered.Task;
        try
        {
            Task dispose = Task.Run(device.Dispose);
            await unkeyed.Task;
            await dispose;
            dispose.IsCompleted.Should().BeTrue(
                "disposal completes without waiting on the blocked subscriber");
            output.Disposed.Should().BeFalse("the channel write is still blocked");

            releaseKeyed.Set();
            await falseSeen.Task;
            lock (seen)
            {
                seen.Should().Equal([true, false], "notifications stay in the order of the PTT edges");
            }
        }
        finally
        {
            releaseKeyed.Set();
            output.Release.Set();
        }

        await FluentActions.Awaiting(() => loop).Should().ThrowAsync<OperationCanceledException>();
        await withdraw.CancelAsync();
        device.Ptt.Should().BeFalse();
    }

    private sealed class BlockingOutput : IAudioOutput, IDisposable
    {
        public int SampleRate => 48_000;
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public bool Disposed { get; private set; }
        public bool DisposedWhileWriting { get; private set; }

        public void Write(ReadOnlySpan<float> samples)
        {
            Entered.TrySetResult();
            Release.Wait();
            if (Disposed)
            {
                DisposedWhileWriting = true;
            }
        }

        public void Drain()
        {
        }

        public void Dispose()
        {
            if (!Release.IsSet)
            {
                DisposedWhileWriting = true;
            }

            Disposed = true;
        }
    }

    private sealed class SignalPtt(TaskCompletionSource unkeyed) : IPttControl
    {
        public void Key()
        {
        }

        public void Unkey() => unkeyed.TrySetResult();
    }

    private sealed class ThrowingPtt : IPttControl
    {
        public void Key() => throw new IOException("ptt dead");
        public void Unkey()
        {
        }
    }
}
