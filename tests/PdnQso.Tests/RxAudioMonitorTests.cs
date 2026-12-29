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

    [Fact]
    public async Task A_Failing_Output_Disposes_And_A_Throwing_Fault_Handler_Does_Not_Escape()
    {
        var output = new ThrowingOutput(48000);
        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = new RxAudioMonitor(output, 48000, _ =>
        {
            faulted.TrySetResult();
            throw new InvalidOperationException("the UI has gone");
        });
        monitor.Write(new float[960]);

        await faulted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await output.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        monitor.Closed.IsCompleted.Should().BeTrue();
        monitor.Dispose();
    }

    [Fact]
    public async Task Disposing_Is_Bounded_And_Does_Not_Close_The_Output_While_A_Write_Is_Blocked()
    {
        var output = new BlockingOutput(48000);
        var monitor = new RxAudioMonitor(output, 48000);
        monitor.Write(new float[960]);
        await output.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        monitor.Dispose();
        output.Disposed.Task.IsCompleted.Should().BeFalse(
            "the writer still owns the output until its blocked write returns");
        monitor.Closed.IsCompleted.Should().BeFalse();

        output.Release.TrySetResult();
        await output.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await monitor.Closed.WaitAsync(TimeSpan.FromSeconds(5));
        output.DisposedDuringWrite.Should().BeFalse(
            "the output was closed only after the blocking write returned");
    }

    private sealed class ThrowingOutput(int sampleRate) : IAudioOutput, IDisposable
    {
        public int SampleRate { get; } = sampleRate;

        public TaskCompletionSource Disposed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Write(ReadOnlySpan<float> samples) => throw new IOException("the device went away");

        public void Drain()
        {
        }

        public void Dispose() => Disposed.TrySetResult();
    }

    private sealed class BlockingOutput(int sampleRate) : IAudioOutput, IDisposable
    {
        private int _inWrite;
        private int _disposedDuringWrite;

        public int SampleRate { get; } = sampleRate;

        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Disposed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool DisposedDuringWrite => Volatile.Read(ref _disposedDuringWrite) != 0;

        public void Write(ReadOnlySpan<float> samples)
        {
            Interlocked.Exchange(ref _inWrite, 1);
            Entered.TrySetResult();
            Release.Task.GetAwaiter().GetResult();
            Interlocked.Exchange(ref _inWrite, 0);
        }

        public void Drain()
        {
        }

        public void Dispose()
        {
            if (Volatile.Read(ref _inWrite) != 0)
            {
                Volatile.Write(ref _disposedDuringWrite, 1);
            }

            Disposed.TrySetResult();
        }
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
