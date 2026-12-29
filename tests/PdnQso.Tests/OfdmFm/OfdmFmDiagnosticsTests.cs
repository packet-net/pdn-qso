using System.Globalization;
using M0LTE.OfdmFm;
using Packet.ModemHost;
using PdnQso.Link.OfdmFm;
using PdnQso.Tests.Time;

namespace PdnQso.Tests.OfdmFm;

/// <summary>
/// The OFDM-FM diagnostic lines: Flow lines pass, Detail lines are token-bucketed with a
/// suppressed summary, and link states describe the path in operator terms.
/// </summary>
public class OfdmFmDiagnosticsTests
{
    private static TraceEvent Trace(TraceLevel level, string text) =>
        new(0, level, text);

    [Fact]
    public void Flow_Lines_Always_Pass_And_Detail_Lines_Are_Bucketed_With_A_Summary()
    {
        var clock = new VirtualClock();
        var lines = new List<string>();
        var diagnostics = new OfdmFmDiagnostics(lines.Add, clock);

        diagnostics.Trace(Trace(TraceLevel.Flow, "flow line"));
        for (int i = 0; i < 65; i++)
        {
            diagnostics.Trace(Trace(TraceLevel.Detail, $"detail {i}"));
        }

        lines.Should().Contain("flow line");
        lines.Count(l => l.StartsWith("detail ", StringComparison.Ordinal)).Should().Be(60);
        lines.Should().NotContain(l => l.Contains("not shown", StringComparison.Ordinal));

        diagnostics.Trace(Trace(TraceLevel.Flow, "next flow"));
        int summary = lines.IndexOf("(5 modem trace lines not shown)");
        summary.Should().BeGreaterThan(0);
        lines[summary + 1].Should().Be("next flow");

        clock.Advance(TimeSpan.FromSeconds(1));
        lines.Clear();
        for (int i = 0; i < 13; i++)
        {
            diagnostics.Trace(Trace(TraceLevel.Detail, $"after {i}"));
        }

        lines.Count(l => l.StartsWith("after ", StringComparison.Ordinal)).Should().Be(12);
    }

    [Fact]
    public void Stopping_Diagnostics_Drops_Trace_And_Link_State_Lines_Racing_Teardown()
    {
        var clock = new VirtualClock();
        var lines = new List<string>();
        var diagnostics = new OfdmFmDiagnostics(lines.Add, clock);
        diagnostics.Stop();

        diagnostics.Trace(Trace(TraceLevel.Flow, "flow after stop"));
        diagnostics.LinkState(new LinkStateEvent(
            LinkAddress.FromAscii("G0OLD-1"), Located: true, Format: 1,
            RateBitsPerSecond: 12_000, RecommendedRateBitsPerSecond: null,
            DatagramRoom: 200, LinkKnowledge.Report, AgeSeconds: 5, Gone: false,
            BurstRoom: 0, ReplyWaitTypicalSeconds: null, ReplyWaitUpperSeconds: null,
            PathState: LinkPathState.Up));

        lines.Should().BeEmpty();
    }

    [Fact]
    public void Link_States_Format_Rate_Direction_Room_And_Path()
    {
        var clock = new VirtualClock();
        var lines = new List<string>();
        var diagnostics = new OfdmFmDiagnostics(lines.Add, clock);

        diagnostics.LinkState(new LinkStateEvent(
            LinkAddress.FromAscii("G0OLD-1"), Located: true, Format: 1,
            RateBitsPerSecond: 12_000, RecommendedRateBitsPerSecond: 6000,
            DatagramRoom: 200, LinkKnowledge.Report, AgeSeconds: 5, Gone: false,
            BurstRoom: 0, ReplyWaitTypicalSeconds: null, ReplyWaitUpperSeconds: null,
            PathState: LinkPathState.Up));
        diagnostics.LinkState(new LinkStateEvent(
            LinkAddress.FromAscii("G1ABC-2"), Located: false, Format: null,
            RateBitsPerSecond: null, RecommendedRateBitsPerSecond: null,
            DatagramRoom: 331, LinkKnowledge.FirstContact, AgeSeconds: 0, Gone: false,
            BurstRoom: 0, ReplyWaitTypicalSeconds: null, ReplyWaitUpperSeconds: null,
            PathState: null));
        diagnostics.LinkState(new LinkStateEvent(
            LinkAddress.FromAscii("G0OLD-1"), Located: true, Format: null,
            RateBitsPerSecond: null, RecommendedRateBitsPerSecond: null,
            DatagramRoom: 0, LinkKnowledge.Report, AgeSeconds: 0, Gone: true,
            BurstRoom: 0, ReplyWaitTypicalSeconds: null, ReplyWaitUpperSeconds: null,
            PathState: LinkPathState.Gone));

        lines.Should().Equal(
            "G0OLD-1 12.0 kbit/s out, 6.0 back, 200 bytes a burst, report, 5 s old, path up",
            "G1ABC-2 first contact, 331 bytes a burst",
            "G0OLD-1 gone");
    }
}
