using Garmin.Data.Entities;

namespace Garmin.Data.Analysis;

public enum RunningEfficiencyReason
{
    None,
    NotVisibleRunning,
    MissingStart,
    DistanceOutsideRange,
    DurationOutsideRange,
    PausedOrMissingElapsedTime,
    IncompatibleSession,
    InsufficientGps,
    InsufficientHeartRate,
    InvalidTrace,
    InsufficientTrimmedDuration,
    IncompleteGpsTrace,
    InsufficientHeartRateCoverage,
    InsufficientRestingHeartRate,
    TerrainUnavailable,
    InsufficientReference,
    EffortOutsideReference,
    ManuallyExcluded
}

public readonly record struct RunningEfficiencyTrackPoint(
    double ElapsedSeconds, double DistanceMeters, double LatitudeDegrees, double LongitudeDegrees);

public sealed record PreparedRunningEfficiency(
    long ActivityId, DateOnly Date, double FullDistanceMeters, double TimerSeconds,
    double TrimmedDistanceMeters, double TrimmedSeconds, double ObservedHeartRateBpm,
    double RestingHeartRateBpm, double HeartRateCoverage, int RestingHeartRateDays,
    IReadOnlyList<RunningEfficiencyTrackPoint> FullTrack,
    IReadOnlyList<RunningEfficiencyTrackPoint> TrimmedTrack);

public sealed record RunningEfficiencyPreparationResult(
    RunningEfficiencyReason Reason, PreparedRunningEfficiency? Run = null);

public static class RunningEfficiencyPreparation
{
    internal const double WarmupSeconds = 300;
    private static readonly string[] IncompatibleTitles = ["interval", "fartlek", "treadmill", "hill rep"];

    /// <summary>Use imported daily summaries and their existing precedence for each measurement.</summary>
    public static IReadOnlyDictionary<DateOnly, int> RestingHeartRates(IEnumerable<DailyWellnessRecord> dailySummaries)
    {
        var result = new Dictionary<DateOnly, int>();
        foreach (var day in WatchWellnessHistory.MergeDaily(dailySummaries, []))
        {
            if (day.CurrentDayRestingHeartRateBpm is >= 35 and <= 75)
                result.Add(day.CalendarDate, day.CurrentDayRestingHeartRateBpm.Value);
            else if (day.RestingHeartRateBpm is >= 35 and <= 75)
                result.Add(day.CalendarDate, day.RestingHeartRateBpm.Value);
        }
        return result;
    }

    public static RunningEfficiencyPreparationResult Prepare(Activity activity, IEnumerable<ActivityRecord> records,
        IReadOnlyDictionary<DateOnly, int> restingHeartRates)
    {
        var reason = ActivityExclusion(activity);
        if (reason != RunningEfficiencyReason.None)
            return new(reason);
        var start = activity.StartedAtUtc!.Value;
        var fullDistance = activity.DistanceMeters!.Value;
        var timer = activity.TimerTimeSeconds!.Value;
        var elapsed = activity.ElapsedTimeSeconds!.Value;
        var date = DateOnly.FromDateTime(activity.StartedAtLocal ?? start);
        var gps = new List<RunningEfficiencyTrackPoint>();
        var heart = new List<(double Time, int Bpm)>();
        double previousTime = -1;
        double? previousDistance = null;
        foreach (var record in records.OrderBy(r => r.RecordNumber))
        {
            if (record.TimestampUtc is not { } timestamp)
                continue;
            var time = (timestamp - start).TotalSeconds;
            if (time < 0 || time < previousTime)
                return new(RunningEfficiencyReason.InvalidTrace);
            previousTime = time;
            if (record.DistanceMeters is { } distance && double.IsFinite(distance) && distance >= 0)
            {
                if (distance < previousDistance)
                    return new(RunningEfficiencyReason.InvalidTrace);
                previousDistance = distance;
                if (record.LatitudeDegrees is { } lat && record.LongitudeDegrees is { } lon
                    && double.IsFinite(lat) && double.IsFinite(lon) && lat is >= -90 and <= 90
                    && lon is >= -180 and <= 180 && (lat != 0 || lon != 0))
                {
                    var point = new RunningEfficiencyTrackPoint(time, distance, lat, lon);
                    if (gps.Count == 0 || gps[^1].ElapsedSeconds < time)
                        gps.Add(point);
                    else if (gps[^1] != point)
                        return new(RunningEfficiencyReason.InvalidTrace);
                }
            }
            if (record.HeartRateBpm is >= 70 and <= 210)
            {
                if (heart.Count == 0 || heart[^1].Time < time)
                    heart.Add((time, record.HeartRateBpm.Value));
                else if (heart[^1].Bpm != record.HeartRateBpm)
                    return new(RunningEfficiencyReason.InvalidTrace);
            }
        }

        if (gps.Count < 50)
            return new(RunningEfficiencyReason.InsufficientGps);
        if (heart.Count < 50)
            return new(RunningEfficiencyReason.InsufficientHeartRate);
        var end = gps[^1].ElapsedSeconds;
        if (gps[0].ElapsedSeconds > WarmupSeconds || end - WarmupSeconds < 850)
            return new(RunningEfficiencyReason.InsufficientTrimmedDuration);
        if (Math.Abs(end - elapsed) > 15)
            return new(RunningEfficiencyReason.IncompleteGpsTrace);
        var afterCutoff = gps.FindIndex(point => point.ElapsedSeconds > WarmupSeconds);
        var before = gps[afterCutoff - 1];
        var after = gps[afterCutoff];
        var fraction = (WarmupSeconds - before.ElapsedSeconds) / (after.ElapsedSeconds - before.ElapsedSeconds);
        var cutoffDistance = Interpolate(before.DistanceMeters, after.DistanceMeters, fraction);
        var trimmedDistance = gps[^1].DistanceMeters - cutoffDistance;
        if (trimmedDistance <= 0)
            return new(RunningEfficiencyReason.InvalidTrace);
        var trimmed = new List<RunningEfficiencyTrackPoint>(gps.Count - afterCutoff + 1)
        {
            new(0, 0, Interpolate(before.LatitudeDegrees, after.LatitudeDegrees, fraction),
                InterpolateLongitude(before.LongitudeDegrees, after.LongitudeDegrees, fraction))
        };
        for (var i = afterCutoff; i < gps.Count; i++)
        {
            var point = gps[i];
            trimmed.Add(point with
            {
                ElapsedSeconds = point.ElapsedSeconds - WarmupSeconds,
                DistanceMeters = point.DistanceMeters - cutoffDistance
            });
        }

        var (meanHeartRate, coverage) = CoveredHeartRate(heart, WarmupSeconds, end);
        if (coverage < 0.95)
            return new(RunningEfficiencyReason.InsufficientHeartRateCoverage);

        var resting = new List<double>(28);
        for (var i = 1; i <= 28 && i <= date.DayNumber; i++)
            if (restingHeartRates.TryGetValue(date.AddDays(-i), out var hr) && hr is >= 35 and <= 75)
                resting.Add(hr);
        if (resting.Count < 7)
            return new(RunningEfficiencyReason.InsufficientRestingHeartRate);

        return new(RunningEfficiencyReason.None, new(activity.Id, date, fullDistance, timer, trimmedDistance,
            end - WarmupSeconds, meanHeartRate, RunningEfficiencyCalculator.Median(resting), coverage,
            resting.Count, gps.AsReadOnly(), trimmed.AsReadOnly()));
    }

    internal static RunningEfficiencyReason ActivityExclusion(Activity activity)
    {
        if (activity.IsHidden || !string.Equals(activity.ActivityType, "running", StringComparison.OrdinalIgnoreCase))
            return RunningEfficiencyReason.NotVisibleRunning;
        if (activity.StartedAtUtc is null)
            return RunningEfficiencyReason.MissingStart;
        if (activity.DistanceMeters is not { } fullDistance || !double.IsFinite(fullDistance)
            || fullDistance is < 4_750 or > 10_500)
            return RunningEfficiencyReason.DistanceOutsideRange;
        if (activity.TimerTimeSeconds is not { } timer || !double.IsFinite(timer) || timer is < 1_200 or > 3_900)
            return RunningEfficiencyReason.DurationOutsideRange;
        if (activity.ElapsedTimeSeconds is not { } elapsed || !double.IsFinite(elapsed)
            || elapsed <= 0 || elapsed > 1.02 * timer)
            return RunningEfficiencyReason.PausedOrMissingElapsedTime;
        if (activity.SubSport == 1 || IncompatibleTitles.Any(term =>
            activity.ActivityTitle?.Contains(term, StringComparison.OrdinalIgnoreCase) == true))
            return RunningEfficiencyReason.IncompatibleSession;

        return RunningEfficiencyReason.None;
    }

    internal static (double Mean, double Coverage) CoveredHeartRate(
        IReadOnlyList<(double Time, int Bpm)> heart, double start, double end)
    {
        var next = 0;
        var covered = 0;
        var sum = 0d;
        for (var midpoint = start + 0.5; midpoint < end; midpoint++)
        {
            while (next < heart.Count && heart[next].Time < midpoint)
                next++;
            if (next == heart.Count)
                break;
            if (heart[next].Time == midpoint)
            {
                sum += heart[next].Bpm;
                covered++;
                continue;
            }
            if (next == 0)
                continue;
            var before = heart[next - 1];
            var after = heart[next];
            var gap = after.Time - before.Time;
            if (gap > 30)
                continue;
            sum += Interpolate(before.Bpm, after.Bpm, (midpoint - before.Time) / gap);
            covered++;
        }
        var total = (int)Math.Ceiling(end - start - 0.5);
        return (covered == 0 ? 0 : sum / covered, (double)covered / total);
    }

    private static double Interpolate(double start, double end, double fraction) => start + (end - start) * fraction;

    private static double InterpolateLongitude(double start, double end, double fraction)
    {
        var offset = (end - start + 540) % 360 - 180;
        return (start + fraction * offset + 540) % 360 - 180;
    }
}
