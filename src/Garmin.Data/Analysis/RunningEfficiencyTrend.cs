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

public sealed record RunningEfficiencyTrendResult(
    RunningEfficiencyWindow Current, RunningEfficiencyWindow Previous, double? Change,
    RunningEfficiencyScore? LatestSupportedRun, IReadOnlyList<RunningEfficiencyTrendPoint> Points);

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
            eligible.LastOrDefault(), points.AsReadOnly());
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
