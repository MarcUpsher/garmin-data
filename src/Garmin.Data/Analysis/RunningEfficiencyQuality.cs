using Garmin.Data.Entities;

namespace Garmin.Data.Analysis;

public static class RunningEfficiencyQuality
{
    private const int WindowSeconds = 30;
    private const int StableWindows = 8;
    private const int TransitionWindows = 2;
    private const int MinuteWindows = 2;

    private const string Warning =
        "Heart rate stayed unusually low, then rose sharply at a similar pace. Check the recorded heart-rate trace.";

    /// <summary>Looks for a sustained drop and rebound after warm-up. The warning does not change scores.</summary>
    public static string? HeartRateWarning(PreparedRunningEfficiency run, DateTime startedAtUtc,
        IEnumerable<ActivityRecord> records)
    {
        var windowCount = (int)(run.TrimmedSeconds / WindowSeconds);
        if (windowCount < 2 * StableWindows + TransitionWindows + MinuteWindows)
            return null;

        var heart = records.Where(record => record.TimestampUtc.HasValue && record.HeartRateBpm is >= 70 and <= 210)
            .OrderBy(record => record.RecordNumber)
            .Select(record => (Time: (record.TimestampUtc!.Value - startedAtUtc).TotalSeconds -
                RunningEfficiencyPreparation.WarmupSeconds, Bpm: record.HeartRateBpm!.Value))
            .ToArray();
        var windows = new Window[windowCount];
        var track = run.TrimmedTrack;
        var next = 1;
        var distance = track[0].DistanceMeters;
        for (var i = 0; i < windows.Length; i++)
        {
            var start = i * WindowSeconds;
            var end = start + WindowSeconds;
            var (average, coverage) = RunningEfficiencyPreparation.CoveredHeartRate(heart, start, end);
            var nextDistance = DistanceAt(track, end, ref next);
            windows[i] = new(coverage >= 28d / WindowSeconds ? average : double.NaN,
                (nextDistance - distance) / WindowSeconds);
            distance = nextDistance;
        }

        for (var transition = StableWindows + MinuteWindows;
             transition + TransitionWindows + StableWindows <= windows.Length; transition++)
        {
            var low = windows[(transition - StableWindows)..transition];
            var highStart = transition + TransitionWindows;
            var high = windows[highStart..(highStart + StableWindows)];
            if (!low.All(IsUsable) || !high.All(IsUsable) || !windows[transition..highStart].All(IsUsable))
                continue;

            var lowMedian = RunningEfficiencyCalculator.Median(low.Select(window => window.HeartRate));
            var highMedian = RunningEfficiencyCalculator.Median(high.Select(window => window.HeartRate));
            var lowMinimum = low.Min(window => window.HeartRate);
            var lowMaximum = low.Max(window => window.HeartRate);
            var highMinimum = high.Min(window => window.HeartRate);
            var highMaximum = high.Max(window => window.HeartRate);
            if (highMedian - lowMedian < 22 || highMinimum - lowMaximum < 12
                || lowMaximum - lowMinimum > 16 || highMaximum - highMinimum > 12)
                continue;

            var lowSpeed = low.Average(window => window.Speed);
            var highSpeed = high.Average(window => window.Speed);
            var before = low[^MinuteWindows..];
            var after = high[..MinuteWindows];
            if (!SimilarSpeed(lowSpeed, highSpeed, .05)
                || !SimilarSpeed(before.Average(window => window.Speed), after.Average(window => window.Speed), .07)
                || after.Average(window => window.HeartRate) - before.Average(window => window.HeartRate) < 18)
                continue;

            // An earlier higher rate at the same pace distinguishes a dip from drift or gradual warm-up.
            for (var prior = 0; prior + MinuteWindows <= transition - StableWindows; prior++)
            {
                var earlier = windows[prior..(prior + MinuteWindows)];
                if (earlier.All(IsUsable) && SimilarSpeed(lowSpeed, earlier.Average(window => window.Speed), .05)
                    && earlier.Average(window => window.HeartRate) >= lowMedian + 6)
                    return Warning;
            }
        }

        return null;
    }

    private static double DistanceAt(IReadOnlyList<RunningEfficiencyTrackPoint> track, double seconds, ref int next)
    {
        while (next < track.Count - 1 && track[next].ElapsedSeconds < seconds)
            next++;
        var before = track[next - 1];
        var after = track[next];
        if (after.ElapsedSeconds == seconds)
            return after.DistanceMeters;
        var gap = after.ElapsedSeconds - before.ElapsedSeconds;
        if (gap > WindowSeconds || gap <= 0 || after.ElapsedSeconds < seconds)
            return double.NaN;
        return before.DistanceMeters + (after.DistanceMeters - before.DistanceMeters) * (seconds - before.ElapsedSeconds) / gap;
    }

    private static bool IsUsable(Window window) => double.IsFinite(window.HeartRate)
        && double.IsFinite(window.Speed) && window.Speed > 0;

    private static bool SimilarSpeed(double first, double second, double tolerance) =>
        Math.Abs(second / first - 1) <= tolerance;

    private readonly record struct Window(double HeartRate, double Speed);
}
