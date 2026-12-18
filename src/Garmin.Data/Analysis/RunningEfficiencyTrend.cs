namespace Garmin.Data.Analysis;

public enum RunningEfficiencyDistanceBand
{
    All,
    SixKilometers,
    EightKilometers
}

public sealed record RunningEfficiencyWindow(DateOnly Start, DateOnly End, int Count, double? Median);

public sealed record RunningEfficiencyTrendPoint(
    DateOnly Date, IReadOnlyList<RunningEfficiencyScore> Runs, RunningEfficiencyWindow Trailing,
    bool BreakBefore);

public sealed record EfficiencyTrendStatus(string Label, string Explanation);

public sealed record RunningEfficiencyTrendResult(
    RunningEfficiencyWindow Current, RunningEfficiencyWindow Previous, double? Change,
    RunningEfficiencyScore? LatestSupportedRun, IReadOnlyList<RunningEfficiencyTrendPoint> Points,
    EfficiencyTrendStatus TrendStatus);

public static class RunningEfficiencyTrend
{
    public static RunningEfficiencyTrendResult Build(IEnumerable<RunningEfficiencyScore> scores, DateOnly start,
        DateOnly end, RunningEfficiencyDistanceBand distance = RunningEfficiencyDistanceBand.All)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(end, start);
        var visible = scores.Where(score => score.Score.HasValue && score.Run.Date <= end
                && Includes(distance, score.Run.FullDistanceMeters))
            .OrderBy(score => score.Run.Date).ThenBy(score => score.Run.ActivityId).ToArray();

        var eligible = visible.Where(score => !score.ManuallyExcluded).ToArray();
        var points = new List<RunningEfficiencyTrendPoint>();
        DateOnly? previousPointDate = null;
        foreach (var group in visible.Where(score => score.Run.Date >= start).GroupBy(score => score.Run.Date))
        {
            var breakBefore = previousPointDate is null || group.Key.DayNumber - previousPointDate.Value.DayNumber >= 28;
            points.Add(new(group.Key, group.ToArray(), Window(eligible, group.Key, 0), breakBefore));
            if (group.Any(score => !score.ManuallyExcluded)) previousPointDate = group.Key;
        }

        var current = Window(eligible, end, 0);
        var previous = Window(eligible, end, 28);
        return new(current, previous, current.Median - previous.Median,
            eligible.LastOrDefault(), points.AsReadOnly(), Classify(eligible, current, previous));
    }

    private static EfficiencyTrendStatus Classify(RunningEfficiencyScore[] eligible,
        RunningEfficiencyWindow current, RunningEfficiencyWindow previous)
    {
        var recent = eligible.Where(s => s.Run.Date >= previous.Start).ToArray();
        var clean = recent.Where(s => s.Run.QualityWarning is null).ToArray();
        var note = clean.Length < recent.Length ? " This assessment skips flagged runs." : "";
        var now = clean.Where(s => s.Run.Date >= current.Start).ToArray();
        var before = clean.Where(s => s.Run.Date < current.Start).ToArray();
        if (now.Select(s => s.Run.Date).Distinct().Count() < 4 ||
            before.Select(s => s.Run.Date).Distinct().Count() < 4)
            return new("Insufficient evidence", "Each of the last two 28-day periods needs scored runs on four separate days." + note);
        if (current.End.DayNumber - now.Max(s => s.Run.Date).DayNumber >= 14)
            return new("Insufficient evidence", "No qualifying run in the last 14 days." + note);

        var a = now.Select(s => s.Score!.Value).ToArray();
        var b = before.Select(s => s.Score!.Value).ToArray();
        var currentMedian = RunningEfficiencyCalculator.Median(a);
        var previousMedian = RunningEfficiencyCalculator.Median(b);
        // Centre each period separately so a sustained shift doesn't inflate the noise estimate.
        var deviations = a.Select(x => Math.Abs(x - currentMedian))
            .Concat(b.Select(x => Math.Abs(x - previousMedian)));
        var threshold = Math.Max(2.5, 1.4826 * RunningEfficiencyCalculator.Median(deviations));
        var change = currentMedian - previousMedian;
        var label = Math.Abs(change) <= threshold ? "Maintaining" : change > 0 ? "Improving" : "Declining";
        var summary = FormattableString.Invariant(
            $"28-day medians went from {previousMedian:F2} to {currentMedian:F2}. A shift of more than {threshold:F1} points signals a trend.");
        return new(label, summary + note);
    }

    private static RunningEfficiencyWindow Window(RunningEfficiencyScore[] eligible, DateOnly end, int offset)
    {
        var startDay = Math.Max(0, end.DayNumber - offset - 27);
        var endDay = end.DayNumber - offset;
        var scores = eligible.Where(r => r.Run.Date.DayNumber >= startDay && r.Run.Date.DayNumber <= endDay)
            .Select(r => r.Score!.Value).ToArray();
        return new(DateOnly.FromDayNumber(startDay), DateOnly.FromDayNumber(Math.Max(0, endDay)), scores.Length,
            scores.Length >= 3 ? RunningEfficiencyCalculator.Median(scores) : null);
    }

    public static bool Includes(RunningEfficiencyDistanceBand band, double distanceMeters) => band switch
    {
        RunningEfficiencyDistanceBand.All => true,
        RunningEfficiencyDistanceBand.SixKilometers => distanceMeters is >= 5_500 and <= 6_500,
        RunningEfficiencyDistanceBand.EightKilometers => distanceMeters is >= 7_500 and <= 8_500,
        _ => throw new ArgumentOutOfRangeException(nameof(band))
    };
}
