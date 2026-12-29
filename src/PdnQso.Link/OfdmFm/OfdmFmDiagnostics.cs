using System.Globalization;
using System.Text;
using M0LTE.OfdmFm;
using Packet.ModemHost;

namespace PdnQso.Link.OfdmFm;

/// <summary>
/// Turns the OFDM-FM host's trace and link-state events into operator-facing diagnostic lines.
/// Flow lines always pass; Detail lines (the measured signal, rate choices, lead learning and
/// hiss hints) are token-bucketed so a busy channel cannot flood the log, and the omission is
/// said once.
/// </summary>
internal sealed class OfdmFmDiagnostics(Action<string> emit, TimeProvider time)
{
    private const double TraceLinesPerSecond = 12;
    private const double TraceBurst = 60;

    private readonly object _gate = new();
    private double _traceTokens = TraceBurst;
    private DateTimeOffset _traceRefilled = time.GetUtcNow();
    private int _traceSuppressed;
    private volatile bool _stopped;

    /// <summary>Stops all diagnostic output: events racing station teardown are dropped.</summary>
    public void Stop() => _stopped = true;

    public void Trace(TraceEvent line)
    {
        if (_stopped)
        {
            return;
        }

        if (line.Level == TraceLevel.Flow)
        {
            FlushSuppressed();
            Emit(line.Text);
            return;
        }

        string? summary = null;
        lock (_gate)
        {
            DateTimeOffset now = time.GetUtcNow();
            double elapsed = (now - _traceRefilled).TotalSeconds;
            if (elapsed > 0)
            {
                _traceRefilled = now;
                _traceTokens = Math.Min(
                    TraceBurst, _traceTokens + (elapsed * TraceLinesPerSecond));
            }

            if (_traceTokens < 1.0)
            {
                _traceSuppressed++;
                return;
            }

            _traceTokens -= 1.0;
            if (_traceSuppressed > 0)
            {
                summary = SuppressedSummary(_traceSuppressed);
                _traceSuppressed = 0;
            }
        }

        if (summary is not null)
        {
            Emit("(" + summary + ")");
        }

        Emit(line.Text);
    }

    public void LinkState(LinkStateEvent e)
    {
        if (_stopped || e.Address.IsEveryone || e.Address.IsKeyOnly || e.Address.Bytes.IsEmpty)
        {
            return;
        }

        string peer = Encoding.ASCII.GetString(e.Address.Bytes);
        if (e.Gone)
        {
            Emit(peer + " gone");
            return;
        }

        if (!e.Located)
        {
            Emit(string.Create(
                CultureInfo.InvariantCulture,
                $"{peer} first contact, {e.DatagramRoom} bytes a burst"));
            return;
        }

        string rate = e.RateBitsPerSecond is double outBits
            ? Kbit(outBits) + " kbit/s out"
            : "rate unknown";
        string back = e.RecommendedRateBitsPerSecond is double backBits
            ? Kbit(backBits) + " back"
            : "no back rate";
        string knowledge = e.Knowledge switch
        {
            LinkKnowledge.Report => "report",
            LinkKnowledge.OwnEstimate => "estimate",
            LinkKnowledge.FirstContact => "first contact",
            _ => "configured",
        };
        string path = e.PathState switch
        {
            LinkPathState.Up => "path up",
            LinkPathState.BeingQueried => "path queried",
            LinkPathState.Gone => "path gone",
            _ => "path unknown",
        };
        Emit(string.Create(
            CultureInfo.InvariantCulture,
            $"{peer} {rate}, {back}, {e.DatagramRoom} bytes a burst, {knowledge}, {e.AgeSeconds:0} s old, {path}"));
    }

    private void FlushSuppressed()
    {
        string? summary = null;
        lock (_gate)
        {
            if (_traceSuppressed > 0)
            {
                summary = SuppressedSummary(_traceSuppressed);
                _traceSuppressed = 0;
            }
        }

        if (summary is not null)
        {
            Emit("(" + summary + ")");
        }
    }

    private static string SuppressedSummary(int count) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} modem trace lines not shown");

    private void Emit(string text)
    {
        if (_stopped)
        {
            return;
        }

        try
        {
            emit(text);
        }
        catch (Exception)
        {
            // A log subscriber's fault must not end the modem's diagnostics.
        }
    }

    private static string Kbit(double bitsPerSecond) =>
        (bitsPerSecond / 1000.0).ToString(
            bitsPerSecond < 1000 ? "0.00" : "0.0", CultureInfo.InvariantCulture);
}
