using Garmin.Data.Analysis;
using Garmin.Data.Entities;

internal static class RunningEfficiencyChecks
{
    private static readonly DateOnly Day = new(2030, 2, 1);
    private static readonly DateTime Start = new(2030, 2, 2, 0, 0, 0, DateTimeKind.Utc);

    public static void Run()
    {
        Preparation();
        ReferenceAndScoring();
        Trend();
    }

    private static void Preparation()
    {
        var activity = Activity();
        var records = Trace();
        var wellness = Enumerable.Range(1, 6).ToDictionary(i => Day.AddDays(-i), i => 40 + i);
        wellness.Add(Day.AddDays(-28), 60);
        wellness.Add(Day.AddDays(-29), 35);
        wellness.Add(Day, 75);

        var preparation = RunningEfficiencyPreparation.Prepare(activity, records, wellness);
        var run = preparation.Run ?? throw new InvalidOperationException($"Expected prepared run: {preparation.Reason}");
        Require(run.Date == Day && run.RestingHeartRateDays == 7 && run.RestingHeartRateBpm == 44,
            "Local run date, 28 preceding dates, seven distinct resting days");
        Require(run.TrimmedSeconds == 1500 && run.TrimmedDistanceMeters == 4500
            && run.TrimmedTrack[0].ElapsedSeconds == 0 && run.TrimmedTrack[0].DistanceMeters == 0
            && Math.Abs(run.TrimmedTrack[0].LatitudeDegrees - 51.003) < 1e-10
            && run.TrimmedTrack[^1].DistanceMeters == 4500 && run.FullTrack.Count == records.Length,
            "Exactly 300 seconds interpolated in position and cumulative distance, then rebased");
        Require(run.ObservedHeartRateBpm == 155 && run.HeartRateCoverage == 1,
            "Time-weighted HR over elapsed trimmed segment");
        var adjusted = RunningEfficiencyCalculator.Adjust(run, 1.01, 1.04).Run!;
        Near(adjusted.AdjustedSpeed, 3.12, 1e-12, "Trimmed factor multiplies trimmed speed");
        Near(adjusted.RouteDifficulty, 101, 1e-12, "Full factor defines full-route difficulty");
        Require(RunningEfficiencyCalculator.Adjust(run, null, 1.04).Reason == RunningEfficiencyReason.TerrainUnavailable
            && RunningEfficiencyCalculator.Adjust(run, 1.01, null).Reason == RunningEfficiencyReason.TerrainUnavailable,
            "Both terrain factors are required");

        var dropped = Trace(t => t is >= 500 and < 540 ? null : 155);
        var smallGap = RunningEfficiencyPreparation.Prepare(activity, dropped, wellness).Run!;
        Require(smallGap.HeartRateCoverage < 1 && smallGap.HeartRateCoverage >= .95
            && smallGap.ObservedHeartRateBpm == 155, "Exclude uncovered gap and average only covered midpoints");
        var largeGap = Trace(t => t is >= 500 and < 600 ? null : 155);
        Require(RunningEfficiencyPreparation.Prepare(activity, largeGap, wellness).Reason ==
            RunningEfficiencyReason.InsufficientHeartRateCoverage, "Reject HR coverage below 95%");
        var linear = Enumerable.Range(0, 61).Select(i => Sample(i, 30 * i, 90 + i)).ToArray();
        Near(RunningEfficiencyPreparation.Prepare(activity, linear, wellness).Run!.ObservedHeartRateBpm,
            125, 1e-12, "Exactly 30-second spans interpolate at one-second midpoints");
        var invalid = Trace();
        invalid[110].DistanceMeters = 1;
        Require(RunningEfficiencyPreparation.Prepare(activity, invalid, wellness).Reason ==
            RunningEfficiencyReason.InvalidTrace, "Reject distance reset");
        invalid = Trace();
        invalid[110].TimestampUtc = invalid[109].TimestampUtc;
        Require(RunningEfficiencyPreparation.Prepare(activity, invalid, wellness).Reason ==
            RunningEfficiencyReason.InvalidTrace, "Reject conflicting duplicate timestamps");
        Require(RunningEfficiencyPreparation.Prepare(activity, records[..^5], wellness).Reason ==
            RunningEfficiencyReason.IncompleteGpsTrace, "GPS end must be within 15 seconds");
        wellness.Remove(Day.AddDays(-28));
        Require(RunningEfficiencyPreparation.Prepare(activity, records, wellness).Reason ==
            RunningEfficiencyReason.InsufficientRestingHeartRate, "Require seven distinct prior days");
        activity.ActivityTitle = "4 × 1 km INTERVAL session";
        Require(RunningEfficiencyPreparation.Prepare(activity, records, wellness).Reason ==
            RunningEfficiencyReason.IncompatibleSession, "Case-insensitive session exclusion");
        activity.IsHidden = true;
        Require(RunningEfficiencyPreparation.Prepare(activity, records, wellness).Reason ==
            RunningEfficiencyReason.NotVisibleRunning, "Hidden activities are excluded first");

        var imported = RunningEfficiencyPreparation.RestingHeartRates([
            new() { Id = 1, CalendarDate = Day, SourceRecordHash = "older", SourceFileName = "fixture",
                CurrentDayRestingHeartRateBpm = 42, RestingHeartRateBpm = 41 },
            new() { Id = 2, CalendarDate = Day, SourceRecordHash = "newer", SourceFileName = "fixture",
                CurrentDayRestingHeartRateBpm = 46 }
        ]);
        Require(imported[Day] == 46,
            "Use existing daily import precedence and prefer current-day resting HR");
    }

    private static void ReferenceAndScoring()
    {
        var referenceRuns = Enumerable.Range(0, 21).Select(i =>
        {
            var reserve = 100 + i;
            return Adjusted(i, Day.AddDays(i), reserve, Math.Exp(1.1 + .09 * (reserve - 110) / 10));
        }).ToArray();
        var start = Day;
        var end = Day.AddDays(20);
        var reference = RunningEfficiencyCalculator.FitReference(referenceRuns, start, end).Reference!;
        Near(reference.Intercept, 1.1, 1e-12, "Recover known model intercept");
        Near(reference.Slope, .09, 1e-12, "Recover known model slope");
        Require(reference.RunCount == 21 && reference.MinimumHeartRateAboveRest == 100
            && reference.MaximumHeartRateAboveRest == 120, "Record support and baseline size");
        var later = Adjusted(99, end.AddDays(2), 110, 8);
        var repeat = RunningEfficiencyCalculator.FitReference(referenceRuns.Reverse().Append(later), start, end).Reference!;
        Require(reference == repeat, "Order-independent fixed reference after later import");

        var altered = referenceRuns.ToArray();
        altered[10] = altered[10] with { TrimmedTerrainFactor = 2 };
        var robust = RunningEfficiencyCalculator.FitReference(altered, start, end).Reference!;
        Require(robust.InputFingerprint != reference.InputFingerprint && robust.RunCount == 21,
            "Fingerprint changes and the reference retains the outlier");
        Near(robust.Intercept, reference.Intercept, .002, "Robust fit downweights rather than deletes an outlier");
        Near(robust.Slope, reference.Slope, 1e-12, "Balanced outlier retains expected slope");

        var supported = RunningEfficiencyCalculator.Score(
            Adjusted(100, start.AddDays(-1), 110, Math.Exp(1.1) * 1.05), reference);
        Near(supported.Score!.Value, 105, 1e-12, "Speed ratio yields score centered at 100");
        Require(supported.IsRetrospective && supported.SimpleScore.HasValue,
            "Pre-reference score is retrospective and has a simple diagnostic");
        var unsupported = RunningEfficiencyCalculator.Score(Adjusted(101, end, 120.01, 3), reference);
        Require(unsupported.Reason == RunningEfficiencyReason.EffortOutsideReference && unsupported.Score is null
            && unsupported.ExpectedSpeed is null && unsupported.SimpleScore.HasValue,
            "Out-of-support effort is flagged, with diagnostic retained");
        Require(RunningEfficiencyCalculator.Score(referenceRuns[^1], reference).Score.HasValue,
            "Support endpoint is inclusive");
        Require(RunningEfficiencyCalculator.FitReference(referenceRuns.Take(19), start, end).Reference is null
            && RunningEfficiencyCalculator.FitReference(referenceRuns.Select(r =>
                r with { ObservedHeartRateBpm = 150 }), start, end).Reference is null
            && RunningEfficiencyCalculator.FitReference(referenceRuns.Select(r =>
                r with { ObservedHeartRateBpm = 320 - r.ObservedHeartRateBpm }), start, end).Reference is null,
            "Reject insufficient count, no effort variation and nonpositive slope");
    }

    private static void Trend()
    {
        var end = Day.AddDays(90);
        RunningEfficiencyScore Point(int id, int ago, double score, double distance = 6000) =>
            new(Adjusted(id, end.AddDays(-ago), 110, 3) with { FullDistanceMeters = distance },
                RunningEfficiencyReason.None, score, 3, score, false);
        RunningEfficiencyScore[] scores =
        [
            Point(1, 56, 40), Point(2, 55, 90), Point(3, 45, 91), Point(4, 28, 95),
            Point(5, 27, 100, 5500), Point(6, 10, 104, 6500), Point(7, 9, 108),
            Point(8, 9, 1000, 8000), Point(9, 3, 106), Point(10, 2, 80, 6501),
            Point(11, 1, 105) with { Score = null, Reason = RunningEfficiencyReason.EffortOutsideReference },
            Point(12, -1, 80)
        ];
        var trend = RunningEfficiencyTrend.Build(scores, end.AddDays(-15), end, RunningEfficiencyDistanceBand.SixKilometers);
        Require(trend.Current.Count == 4 && trend.Current.Median == 105 && trend.Previous.Count == 3
            && trend.Previous.Median == 91 && trend.Change == 14, "Even median and non-overlapping date boundaries");
        Require(trend.Points.Count == 3 && trend.Points[0].Trailing.Count == 3
            && trend.Points[0].Trailing.Median == 100 && trend.LatestSupportedRun?.Run.ActivityId == 9,
            "Include offscreen scores in windows and ignore missing or future scores");
        Require(trend.Points[1].Runs[0].Score == 108, "Distance filter never changes a run score");
        Require(trend.TrendStatus.Label == "Insufficient evidence", "Three days do not establish direction");
        RunningEfficiencyScore[] Period(int offset, params double[] values) =>
            values.Select((value, i) => Point(offset + i, offset + i * 6, value)).ToArray();
        string Status(params RunningEfficiencyScore[] runs) =>
            RunningEfficiencyTrend.Build(runs, end.AddDays(-60), end).TrendStatus.Label;
        var baseline = Period(28, 100, 100, 100, 100);
        var improved = Period(0, 104, 104, 104, 104);
        Require(Status([.. baseline, .. improved]) == "Improving", "Sustained improvement");
        Require(Status([.. baseline, .. Period(0, 94, 94, 94, 94)]) == "Declining", "Sustained decline");
        Require(Status([.. baseline, .. Period(0, 102, 102, 102, 150)]) == "Maintaining", "Small change and single outlier");
        Require(Status([.. Period(28, 92, 94, 106, 108), .. Period(0, 96, 98, 110, 112)]) == "Maintaining",
            "High variability raises the threshold");
        var flagged = improved[0] with { Run = improved[0].Run with { QualityWarning = "Check HR" } };
        Require(Status([.. baseline, flagged, .. improved.Skip(1)]) == "Insufficient evidence", "Skip warned days");
        Require(Status([.. baseline, improved[0] with { ManuallyExcluded = true }, .. improved.Skip(1)]) ==
            "Insufficient evidence", "Skip manually excluded runs");
        Require(Status([.. baseline, .. improved.Select(s => s with { Run = s.Run with { Date = end } })]) ==
            "Insufficient evidence", "Multiple sessions on one day are insufficient");
        Require(Status([.. baseline, .. Enumerable.Range(14, 4).Select(i => Point(i, i, 105))]) ==
            "Insufficient evidence", "Stale data");
        var eight = RunningEfficiencyTrend.Build(scores, end.AddDays(-15), end, RunningEfficiencyDistanceBand.EightKilometers);
        Require(eight.Current.Count == 1 && eight.Current.Median is null && eight.Change is null,
            "Fewer than three supported runs gives no median or change");
        var gap = RunningEfficiencyTrend.Build([Point(1, 50, 100), Point(2, 22, 110)], end.AddDays(-55), end);
        Require(gap.Points[1].BreakBefore && gap.LatestSupportedRun?.Run.Date == end.AddDays(-22),
            "Break at a 28-day gap and retain date of most recent supported run");
    }

    private static Activity Activity() => new()
    {
        Id = 1, SourceKind = "FIT", SourceSha256 = "fixture", OriginalFileName = "fixture.fit",
        ActivityType = "running", StartedAtLocal = Day.ToDateTime(new(23, 30)), StartedAtUtc = Start,
        DistanceMeters = 5400, TimerTimeSeconds = 1800, ElapsedTimeSeconds = 1800
    };

    private static ActivityRecord[] Trace(Func<int, int?>? bpm = null) =>
        Enumerable.Range(0, 258).Select(i => 7 * i).Append(1800)
            .Select((t, i) => Sample(i, t, bpm is null ? 155 : bpm(t))).ToArray();

    private static ActivityRecord Sample(int sequence, int seconds, int? bpm) => new()
    {
        RecordNumber = sequence, TimestampUtc = Start.AddSeconds(seconds), DistanceMeters = 3 * seconds,
        LatitudeDegrees = 51 + seconds * .00001, LongitudeDegrees = -.25, HeartRateBpm = bpm
    };

    private static AdjustedRunningEfficiency Adjusted(int id, DateOnly date, double reserve, double speed) =>
        new(id, date, 6000, 1800, 1500 * speed, 1500, 45 + reserve, 45, 1, 1);

    private static void Near(double actual, double expected, double tolerance, string message) =>
        Require(Math.Abs(actual - expected) <= tolerance, $"{message}: expected {expected}, got {actual}");

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
