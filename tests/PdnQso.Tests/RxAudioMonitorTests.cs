using System.Collections.Concurrent;
using M0LTE.Radio.Audio;
using PdnQso.Link.Audio;

namespace PdnQso.Tests;

/// <summary>
/// The local RX listening monitor: software volume, a bounded queue, muting during transmit,
/// and ownership of the playback output.
/// </summary>
public class RxAudioMonitorTests
{
    [Fact]
    public async Task Received_Audio_Reaches_The_Output_Scaled_And_Muted_While_Transmitting()
    {
        var output = new SignallingOutput(48000);
        var monitor = new RxAudioMonitor(output, 48000);
        try
        {
            monitor.VolumeDb = -6;
            var block = new float[960];
            Array.Fill(block, 1f);
            Task first = output.WaitForNextWrite();
            monitor.Write(block);
            await first;

            output.Written.Take(960).Should().OnlyContain(s => s > 0.4f && s < 0.6f);

            monitor.SetMuted(true);
            int before = output.Written.Count;
            monitor.Write(block);
            output.Written.Count.Should().Be(before, "nothing plays while transmitting");

            monitor.SetMuted(false);
            Task second = output.WaitForNextWrite();
            monitor.Write(block);
            await second;
            output.Written.Count.Should().BeGreaterThan(before);
        }
        finally
        {
            monitor.Dispose();
        }

        output.Disposed.Should().BeTrue("the monitor owns and closes its output");
    }

    private sealed class SignallingOutput(int sampleRate) : IAudioOutput, IDisposable
    {
        private readonly object _gate = new();
        private TaskCompletionSource? _next;
        private int _writes;

        public int SampleRate { get; } = sampleRate;

        public ConcurrentQueue<float> Written { get; } = new();

        public bool Disposed { get; private set; }

        public Task WaitForNextWrite()
        {
            lock (_gate)
            {
                if (_writes > 0)
                {
                    _writes--;
                    return Task.CompletedTask;
                }

                _next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _next.Task;
            }
        }

        public void Write(ReadOnlySpan<float> samples)
        {
            foreach (float sample in samples)
            {
                Written.Enqueue(sample);
            }

            TaskCompletionSource? signal;
            lock (_gate)
            {
                signal = _next;
                _next = null;
                if (signal is null)
                {
                    _writes++;
                }
            }

            signal?.TrySetResult();
        }

        public void Drain()
        {
        }

        public void Dispose() => Disposed = true;
    }
}
