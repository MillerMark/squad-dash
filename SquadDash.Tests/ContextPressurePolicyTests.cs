using System.Windows.Media;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class ContextPressurePolicyTests {
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-28T12:00:00Z");
    private static ContextPressureInput Input(int turns = 0, double days = 0) =>
        new("stream", "session", "boundary", Now.AddDays(-days), turns, 1);

    [TestCase(0, 0, 0, ContextPressureBand.Green)]
    [TestCase(15, 0, 25, ContextPressureBand.Green)]
    [TestCase(29, 0, 48.333333333, ContextPressureBand.Green)]
    [TestCase(30, 0, 50, ContextPressureBand.Yellow)]
    [TestCase(45, 0, 62.5, ContextPressureBand.Yellow)]
    [TestCase(59, 0, 74.166666667, ContextPressureBand.Yellow)]
    [TestCase(60, 0, 75, ContextPressureBand.Orange)]
    [TestCase(80, 0, 75, ContextPressureBand.Orange)]
    [TestCase(99, 0, 75, ContextPressureBand.Orange)]
    [TestCase(100, 0, 75, ContextPressureBand.Orange)]
    [TestCase(125, 0, 87.5, ContextPressureBand.Orange)]
    [TestCase(149, 0, 99.5, ContextPressureBand.Orange)]
    [TestCase(150, 0, 100, ContextPressureBand.Red)]
    [TestCase(1000, 0, 100, ContextPressureBand.Red)]
    [TestCase(0, 7, 25, ContextPressureBand.Green)]
    [TestCase(0, 13.999, 49.996428571, ContextPressureBand.Green)]
    [TestCase(0, 14, 50, ContextPressureBand.Yellow)]
    [TestCase(0, 21, 62.5, ContextPressureBand.Yellow)]
    [TestCase(0, 27.999, 74.998214286, ContextPressureBand.Yellow)]
    [TestCase(0, 28, 75, ContextPressureBand.Orange)]
    [TestCase(0, 2800, 75, ContextPressureBand.Orange)]
    [TestCase(99, 28, 75, ContextPressureBand.Orange)]
    [TestCase(100, 27.999, 75, ContextPressureBand.Orange)]
    [TestCase(100, 28, 100, ContextPressureBand.Red)]
    [TestCase(101, 29, 100, ContextPressureBand.Red)]
    [TestCase(0, -1, 0, ContextPressureBand.Green)]
    public void History_IsContinuousAndBandIsIndependent(int turns, double days, double score, ContextPressureBand band) {
        var result = ContextPressurePolicy.Evaluate(Input(turns, days), Now);
        Assert.Multiple(() => {
            Assert.That(result.Score, Is.EqualTo(score).Within(.000001));
            Assert.That(result.HistoryScore, Is.EqualTo(score).Within(.000001));
            Assert.That(result.Band, Is.EqualTo(band));
            Assert.That(result.TokenUtilization, Is.Null);
            Assert.That(result.Guidance, Does.StartWith(ContextPressurePolicy.UnavailableTelemetrySentence));
        });
    }

    [TestCase(0, 0, ContextPressureBand.Green)]
    [TestCase(2500, 25, ContextPressureBand.Green)]
    [TestCase(4999, 49.99, ContextPressureBand.Green)]
    [TestCase(5000, 50, ContextPressureBand.Yellow)]
    [TestCase(6000, 62.5, ContextPressureBand.Yellow)]
    [TestCase(6999, 74.9875, ContextPressureBand.Yellow)]
    [TestCase(7000, 75, ContextPressureBand.Orange)]
    [TestCase(7750, 87.5, ContextPressureBand.Orange)]
    [TestCase(8499, 99.983333333, ContextPressureBand.Orange)]
    [TestCase(8500, 100, ContextPressureBand.Red)]
    [TestCase(10000, 100, ContextPressureBand.Red)]
    [TestCase(20000, 100, ContextPressureBand.Red)]
    public void ExactTokens_UseRetainedOverMaximum(int retained, double score, ContextPressureBand band) {
        var sample = new ExactContextTelemetry("stream", "session", "boundary", 1, Now, retained, 10000);
        var result = ContextPressurePolicy.Evaluate(Input(), Now, sample);
        Assert.Multiple(() => {
            Assert.That(result.Score, Is.EqualTo(score).Within(.000001));
            Assert.That(result.Band, Is.EqualTo(band));
        });
    }

    [TestCase("missing")]
    [TestCase("stream")]
    [TestCase("session")]
    [TestCase("boundary")]
    [TestCase("revision")]
    [TestCase("old")]
    [TestCase("future")]
    [TestCase("negative")]
    [TestCase("zero-limit")]
    [TestCase("negative-limit")]
    public void UnavailableOrInapplicableTelemetry_DoesNotSnapHistory(string invalid) {
        ExactContextTelemetry? sample = new("stream", "session", "boundary", 1, Now, 9999, 10000);
        sample = invalid switch {
            "missing" => null,
            "stream" => sample with { WorkstreamId = "other" },
            "session" => sample with { SessionId = "other" },
            "boundary" => sample with { BoundaryId = "other" },
            "revision" => sample with { ContextRevision = 0 },
            "old" => sample with { ObservedAt = Now.AddDays(-1) },
            "future" => sample with { ObservedAt = Now.AddSeconds(1) },
            "negative" => sample with { RetainedTokens = -1 },
            "zero-limit" => sample with { MaximumTokens = 0 },
            _ => sample with { MaximumTokens = -1 }
        };
        var result = ContextPressurePolicy.Evaluate(Input(15), Now, sample);
        Assert.Multiple(() => {
            Assert.That(result.Score, Is.EqualTo(25));
            Assert.That(result.Band, Is.EqualTo(ContextPressureBand.Green));
            Assert.That(result.Guidance, Is.EqualTo(
                "Token utilization unavailable; pressure is based on session age and completed turns."));
        });
    }

    [Test]
    public void MaximumsAreIndependent_AndRedRecommendsFreshening() {
        var sample = new ExactContextTelemetry("stream", "session", "boundary", 1, Now, 6000, 10000);
        var historyDominates = ContextPressurePolicy.Evaluate(Input(125), Now, sample);
        var red = ContextPressurePolicy.Evaluate(Input(100, 28), Now, sample);
        Assert.Multiple(() => {
            Assert.That(historyDominates.Score, Is.EqualTo(87.5));
            Assert.That(historyDominates.Band, Is.EqualTo(ContextPressureBand.Orange));
            Assert.That(red.Score, Is.EqualTo(100));
            Assert.That(red.Band, Is.EqualTo(ContextPressureBand.Red));
            Assert.That(red.Guidance, Does.Contain("freshening"));
            Assert.That(red.Guidance, Does.Not.Contain("clear").And.Not.Contain("limit"));
        });
    }

    [TestCase(0, 0, 255, 0)]
    [TestCase(12.5, 0, 255, 0)]
    [TestCase(25, 0, 255, 0)]
    [TestCase(37.5, 128, 255, 0)]
    [TestCase(50, 255, 255, 0)]
    [TestCase(62.5, 255, 210, 0)]
    [TestCase(75, 255, 165, 0)]
    [TestCase(87.5, 255, 82, 0)]
    [TestCase(100, 255, 0, 0)]
    public void SingleFillColor_InterpolatesAcrossNormativeStops(double score, int r, int g, int b) =>
        Assert.That(ContextPressurePolicy.FillColor(score, _ => null),
            Is.EqualTo(Color.FromRgb((byte)r, (byte)g, (byte)b)));

    [Test]
    public void ThemeResourcesOverrideFallbacks() =>
        Assert.That(ContextPressurePolicy.FillColor(62.5, _ => Colors.Blue), Is.EqualTo(Colors.Blue));

    [Test]
    public void Monitor_UsesExactScopedSamplesNeverBillingOrModelNames_AndRestartsPreserveHistory() {
        var state = WorkspaceConversationState.Empty with {
            WorkstreamStableId = "stream", SessionId = "session", ContextBoundaryId = "boundary",
            ContextBoundaryOriginAt = Now.AddDays(-7), CompletedCoordinatorTurnCount = 15
        };
        var monitor = new WorkstreamPressureMonitor();
        monitor.BeginTurn("stream");
        var evt = new SquadSdkEvent {
            Type = "context_usage", WorkstreamStableId = "stream", SessionId = "session",
            WorkstreamContextBoundaryId = "boundary", WorkstreamContextRevision = 1,
            ContextTelemetryAvailable = true, ContextTelemetryAt = Now.ToString("O"),
            RetainedTokens = 85, MaxContextWindowTokens = 100
        };
        monitor.Observe(state, evt);
        Assert.That(monitor.Evaluate(state, Now).Score, Is.EqualTo(100));
        monitor.BeginTurn("stream");
        monitor.Observe(state, evt);
        Assert.That(monitor.Evaluate(state, Now).Score, Is.EqualTo(25), "stale request revision");
        monitor.Observe(state, new SquadSdkEvent {
            Type = "usage", Model = "1000000-token-model", TotalInputTokens = int.MaxValue,
            TotalOutputTokens = int.MaxValue, TotalTokens = int.MaxValue
        });
        Assert.That(monitor.Evaluate(state, Now).Score, Is.EqualTo(25));
        Assert.That(new WorkstreamPressureMonitor().Evaluate(state, Now).Score, Is.EqualTo(25));
    }
}
