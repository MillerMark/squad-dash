using System;
using System.Collections.Immutable;
using System.Windows.Media;

namespace SquadDash;

internal enum ContextPressureBand { Green, Yellow, Orange, Red }

internal sealed record ExactContextTelemetry(
    string WorkstreamId, string SessionId, string? BoundaryId,
    long ContextRevision, DateTimeOffset ObservedAt, long RetainedTokens, long MaximumTokens);

internal sealed record ContextPressureInput(
    string WorkstreamId, string? SessionId, string? BoundaryId,
    DateTimeOffset Origin, int CompletedTurns, long ContextRevision);

internal sealed record ContextPressureResult(
    double Score, double HistoryScore, ContextPressureBand Band, double? TokenUtilization) {
    public string Guidance => TokenUtilization is null
        ? ContextPressurePolicy.UnavailableTelemetrySentence + Recommendation
        : $"Token utilization: {TokenUtilization:P1}." + Recommendation;

    private string Recommendation => Band == ContextPressureBand.Red
        ? " Consider freshening context." : "";
}

internal static class ContextPressurePolicy {
    public const string UnavailableTelemetrySentence =
        "Token utilization unavailable; pressure is based on session age and completed turns.";

    public static ImmutableArray<(double Input, double Score)> TurnAnchors { get; } =
        [(0, 0), (30, 50), (60, 75), (100, 75), (150, 100)];
    public static ImmutableArray<(double Input, double Score)> AgeAnchors { get; } =
        [(0, 0), (14, 50), (28, 75)];
    public static ImmutableArray<(double Input, double Score)> TokenAnchors { get; } =
        [(0, 0), (.50, 50), (.70, 75), (.85, 100)];
    public static ImmutableArray<(double Score, string Resource, Color Fallback)> ColorStops { get; } = [
        (0, "ContextPressureGreen", Color.FromRgb(0, 255, 0)),
        (25, "ContextPressureGreen", Color.FromRgb(0, 255, 0)),
        (50, "ContextPressureYellow", Color.FromRgb(255, 255, 0)),
        (75, "ContextPressureOrange", Color.FromRgb(255, 165, 0)),
        (100, "ContextPressureRed", Color.FromRgb(255, 0, 0))
    ];

    public static ContextPressureResult Evaluate(
        ContextPressureInput input, DateTimeOffset now, ExactContextTelemetry? telemetry = null) {
        ArgumentNullException.ThrowIfNull(input);
        if (input.CompletedTurns < 0)
            throw new ArgumentOutOfRangeException(nameof(input), "Completed turns cannot be negative.");
        var turns = input.CompletedTurns;
        var days = Math.Max(0, (now - input.Origin).TotalDays);
        var combined = turns >= TurnAnchors[3].Input && days >= AgeAnchors[2].Input;
        var historyBand = turns >= TurnAnchors[4].Input || combined ? ContextPressureBand.Red
            : turns >= TurnAnchors[2].Input || days >= AgeAnchors[2].Input ? ContextPressureBand.Orange
            : turns >= TurnAnchors[1].Input || days >= AgeAnchors[1].Input ? ContextPressureBand.Yellow
            : ContextPressureBand.Green;
        var history = combined ? 100 : Math.Max(Interpolate(turns, TurnAnchors), Interpolate(days, AgeAnchors));
        double? utilization = telemetry is not null &&
            !string.IsNullOrWhiteSpace(input.SessionId) &&
            telemetry.WorkstreamId == input.WorkstreamId &&
            telemetry.SessionId == input.SessionId &&
            telemetry.BoundaryId == input.BoundaryId &&
            telemetry.ContextRevision == input.ContextRevision &&
            telemetry.ObservedAt >= input.Origin && telemetry.ObservedAt <= now &&
            telemetry.RetainedTokens >= 0 && telemetry.MaximumTokens > 0
                ? (double)telemetry.RetainedTokens / telemetry.MaximumTokens : null;
        if (utilization is not { } tokens)
            return new(history, history, historyBand, null);
        var tokenBand = tokens >= TokenAnchors[3].Input ? ContextPressureBand.Red
            : tokens >= TokenAnchors[2].Input ? ContextPressureBand.Orange
            : tokens >= TokenAnchors[1].Input ? ContextPressureBand.Yellow : ContextPressureBand.Green;
        return new(Math.Max(history, Interpolate(tokens, TokenAnchors)), history,
            (ContextPressureBand)Math.Max((int)historyBand, (int)tokenBand), tokens);
    }

    public static Color FillColor(double score, Func<string, Color?> resolveThemeColor) {
        ArgumentNullException.ThrowIfNull(resolveThemeColor);
        if (!double.IsFinite(score))
            throw new ArgumentOutOfRangeException(nameof(score));
        score = Math.Clamp(score, 0, 100);
        for (var i = 1; i < ColorStops.Length; i++) {
            if (score > ColorStops[i].Score)
                continue;
            var from = ColorStops[i - 1];
            var to = ColorStops[i];
            var a = resolveThemeColor(from.Resource) ?? from.Fallback;
            var b = resolveThemeColor(to.Resource) ?? to.Fallback;
            var fraction = (score - from.Score) / (to.Score - from.Score);
            byte Blend(byte x, byte y) => (byte)Math.Round(x + (y - x) * fraction);
            return Color.FromArgb(Blend(a.A, b.A), Blend(a.R, b.R), Blend(a.G, b.G), Blend(a.B, b.B));
        }
        throw new InvalidOperationException("The pressure palette must cover the entire score range.");
    }

    private static double Interpolate(double value, ImmutableArray<(double Input, double Score)> anchors) {
        for (var i = 1; i < anchors.Length; i++) {
            if (value <= anchors[i].Input) {
                var (x, y) = anchors[i - 1];
                var (nextX, nextY) = anchors[i];
                return y + (value - x) / (nextX - x) * (nextY - y);
            }
        }
        return anchors[^1].Score;
    }
}
