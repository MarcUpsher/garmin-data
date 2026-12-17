using Garmin.Data.Entities;

namespace Garmin.Data.Analysis;

internal static class HistoricalRunningTrace
{
    private const int WarmupSeconds = 300;
    private static readonly string[] HistoricalWorkouts =
        ["run walk", "speed repeats", "drill workout", "goal pace repeats", "magic mile",
            "pre-race workout", "time trial", "benchmark run"];

    internal sealed record Result(string Reason, HistoricalPerformanceRun? Run = null,
        IReadOnlyList<RunningEfficiencyTrackPoint>? FullTrack = null,
        IReadOnlyList<RunningEfficiencyTrackPoint>? TrimmedTrack = null);

    internal static DateOnly? Date(Activity activity) => (activity.StartedAtLocal ?? activity.StartedAtUtc) is { } time
        ? DateOnly.FromDateTime(time) : null;

    internal static Result Prepare(Activity activity, IEnumerable<ActivityRecord> records)
    {
        var start = activity.StartedAtUtc!.Value;
        var fullDistance = activity.DistanceMeters!.Value;
        var timer = activity.TimerTimeSeconds!.Value;
        var elapsed = activity.ElapsedTimeSeconds!.Value;
        var timedRecords = records.Where(record => record.TimestampUtc.HasValue).ToArray();
        if (timedRecords.Length < 50)
            return new("InsufficientTimedRecords");

        // Export records can share seconds or step backward slightly while cumulative distance stays ordered.
        var effectiveTimes = new double[timedRecords.Length];
        var previous = double.NegativeInfinity;
        var repaired = false;
        for (var index = 0; index < timedRecords.Length; index++)
        {
            var raw = Math.Round((timedRecords[index].TimestampUtc!.Value - start).TotalSeconds,
                MidpointRounding.AwayFromZero);
            if (raw < -5 || raw < previous - 2)
                return new("InvalidHistoricalTimestamp");
            var effective = index == 0 ? raw : Math.Max(raw, effectiveTimes[index - 1]);
            if (raw < 0 || (index > 0 && effective == effectiveTimes[index - 1]))
                repaired = true;
            previous = raw;
            effectiveTimes[index] = effective;
        }

        var distance = new List<Sample>();
        var heartRate = new List<Sample>();
        var gps = new List<RunningEfficiencyTrackPoint>();
        for (var first = 0; first < timedRecords.Length;)
        {
            var time = effectiveTimes[first];
            var next = first + 1;
            while (next < timedRecords.Length && time == effectiveTimes[next])
                next++;
            var group = timedRecords.AsSpan(first, next - first);
            double? lastDistance = null;
            RunningEfficiencyTrackPoint? lastGps = null;
            var rates = new List<double>(group.Length);
            foreach (var record in group)
            {
                if (record.DistanceMeters is { } meters && double.IsFinite(meters) && meters >= 0)
                {
                    lastDistance = meters;
                    if (record.LatitudeDegrees is { } lat && record.LongitudeDegrees is { } lon
                        && double.IsFinite(lat) && double.IsFinite(lon) && Math.Abs(lat) <= 90
                        && Math.Abs(lon) <= 180 && (lat != 0 || lon != 0))
                        lastGps = new(time, meters, lat, lon);
                }
                if (record.HeartRateBpm is >= 70 and <= 210)
                    rates.Add(record.HeartRateBpm.Value);
            }
            if (lastDistance is { } validDistance)
            {
                if (distance.Count > 0 && validDistance < distance[^1].Value)
                    return new("InvalidHistoricalDistance");
                distance.Add(new(time, validDistance));
            }
            if (lastGps is { } fix)
                gps.Add(fix);
            if (rates.Count > 0 && rates.Max() - rates.Min() <= 12)
                heartRate.Add(new(time, RunningEfficiencyCalculator.Median(rates)));
            first = next;
        }

        if (distance.Count < 50)
            return new("InsufficientHistoricalDistance");
        var end = distance[^1].Time;
        if (Math.Abs(end - elapsed) > 15 || distance[0].Time > WarmupSeconds || end - WarmupSeconds < 850)
            return new("IncompleteHistoricalDistance");
        if (Math.Abs(distance[^1].Value - fullDistance) > Math.Max(50, .025 * fullDistance))
            return new("HistoricalDistanceMismatch");
        if (heartRate.Count < 50)
            return new("InsufficientHeartRate");

        var cutoffDistance = DistanceAt(distance, WarmupSeconds);
        var trimmedDistance = distance[^1].Value - cutoffDistance;
        if (trimmedDistance <= 0)
            return new("InvalidHistoricalDistance");
        var duration = end - WarmupSeconds;
        var speed = trimmedDistance / duration;
        var ratesBySecond = HeartRateBySecond(heartRate, (int)duration);
        var covered = ratesBySecond.Where(sample => sample.Covered).Select(sample => sample.Value).ToArray();
        if (covered.Length < .95 * duration)
            return new("InsufficientHeartRateCoverage");
        var average = covered.Average();

        var quality = new List<string>();
        if (average < 135 && speed >= 2.8)
            quality.Add("Low heart rate at faster pace");
        if (HasAbruptHeartRateChange(ratesBySecond, distance))
            quality.Add("Abrupt heart-rate change at similar pace");
        Array.Sort(covered);
        if (Percentile(covered, .90) - Percentile(covered, .10) >= 35)
            quality.Add("Wide heart-rate range");

        var region = Region(gps);
        var (fullTrack, trimmedTrack) = TerrainTracks(gps, elapsed);
        if (!repaired && trimmedTrack.Count > 0)
        {
            // The sustained-drop check reads only the prepared track and duration. Resting HR is unused.
            var trace = new PreparedRunningEfficiency(activity.Id, Date(activity)!.Value, fullDistance, timer,
                trimmedDistance, duration, average, 0, covered.Length / duration, 0, fullTrack, trimmedTrack);
            if (RunningEfficiencyQuality.HeartRateWarning(trace, start, timedRecords) is { } warning)
                quality.Add(warning);
        }

        var supported = average is >= HistoricalPerformance.MinimumHeartRate and <= HistoricalPerformance.MaximumHeartRate;
        var title = activity.ActivityTitle ?? "";
        return new("", new(activity.Id, Date(activity)!.Value, fullDistance, timer, trimmedDistance, duration, average,
            speed, null, null, null, null, region, quality.Count == 0 ? null : string.Join(". ", quality),
            HistoricalWorkouts.Any(term => title.Contains(term, StringComparison.OrdinalIgnoreCase)), supported, repaired),
            fullTrack, trimmedTrack);
    }

    private static HeartRateSecond[] HeartRateBySecond(List<Sample> heartRate, int duration)
    {
        var output = new HeartRateSecond[duration];
        var next = 0;
        for (var offset = 0; offset < output.Length; offset++)
        {
            var time = WarmupSeconds + offset + .5;
            while (next < heartRate.Count && heartRate[next].Time < time)
                next++;
            if (next == 0)
                output[offset] = new(heartRate[0].Value, false);
            else if (next == heartRate.Count)
                output[offset] = new(heartRate[^1].Value, false);
            else
            {
                var before = heartRate[next - 1];
                var after = heartRate[next];
                output[offset] = new(Interpolate(before, after, time), after.Time - before.Time <= 30);
            }
        }
        return output;
    }

    private static bool HasAbruptHeartRateChange(HeartRateSecond[] rates, List<Sample> distance)
    {
        const int window = 30;
        var lastRate = 0d;
        var lastSpeed = 0d;
        var lastCoverage = false;
        var startDistance = DistanceAt(distance, WarmupSeconds);
        for (var offset = 0; offset + window <= rates.Length; offset += window)
        {
            var endDistance = DistanceAt(distance, WarmupSeconds + offset + window);
            var speed = (endDistance - startDistance) / window;
            var total = 0d;
            var covered = 0;
            foreach (var rate in rates.AsSpan(offset, window))
            {
                total += rate.Value;
                if (rate.Covered)
                    covered++;
            }
            var average = total / window;
            if (covered >= 28 && lastCoverage && Math.Abs(average - lastRate) >= 16
                && Math.Abs(speed - lastSpeed) <= .12 * Math.Max(1, lastSpeed))
                return true;

            lastCoverage = covered >= 28;
            lastSpeed = speed;
            lastRate = average;
            startDistance = endDistance;
        }
        return false;
    }

    private static double DistanceAt(List<Sample> distance, double time)
    {
        var index = distance.BinarySearch(new(time, 0), SampleTimeComparer.Instance);
        if (index >= 0)
            return distance[index].Value;
        var next = ~index;
        return Interpolate(distance[next - 1], distance[next], time);
    }

    private static double Interpolate(Sample before, Sample after, double time) =>
        before.Value + (after.Value - before.Value) * (time - before.Time) / (after.Time - before.Time);

    private static double Percentile(double[] sorted, double fraction)
    {
        var index = (sorted.Length - 1) * fraction;
        var lower = (int)index;
        var upper = (int)Math.Ceiling(index);
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (index - lower);
    }

    private static string Region(List<RunningEfficiencyTrackPoint> gps)
    {
        if (gps.Count == 0)
            return "no GPS";
        var lat = RunningEfficiencyCalculator.Median(gps.Select(fix => fix.LatitudeDegrees));
        var lon = RunningEfficiencyCalculator.Median(gps.Select(fix => fix.LongitudeDegrees));
        if (lat is >= -35.2 and <= -32.8 && lon is >= 17 and <= 20)
            return "cape";
        if (lat is >= 49 and <= 56 && lon is >= -6.5 and <= 2.5)
            return "england";
        return "other";
    }

    private static (IReadOnlyList<RunningEfficiencyTrackPoint> Full,
        IReadOnlyList<RunningEfficiencyTrackPoint> Trimmed) TerrainTracks(List<RunningEfficiencyTrackPoint> gps, double elapsed)
    {
        if (gps.Count < 50 || gps[0].ElapsedSeconds > WarmupSeconds || gps[^1].ElapsedSeconds <= WarmupSeconds
            || Math.Abs(gps[^1].ElapsedSeconds - elapsed) > 15)
            return ([], []);

        for (var i = 1; i < gps.Count; i++)
            if (gps[i].DistanceMeters < gps[i - 1].DistanceMeters)
                return ([], []);

        var next = gps.FindIndex(point => point.ElapsedSeconds > WarmupSeconds);
        var before = gps[next - 1];
        var after = gps[next];
        var ratio = (WarmupSeconds - before.ElapsedSeconds) / (after.ElapsedSeconds - before.ElapsedSeconds);
        var distance = Lerp(before.DistanceMeters, after.DistanceMeters, ratio);
        var trimmed = new List<RunningEfficiencyTrackPoint>(gps.Count - next + 1)
        {
            new(0, 0, Lerp(before.LatitudeDegrees, after.LatitudeDegrees, ratio),
                Lerp(before.LongitudeDegrees, after.LongitudeDegrees, ratio))
        };
        for (var i = next; i < gps.Count; i++)
            trimmed.Add(gps[i] with { ElapsedSeconds = gps[i].ElapsedSeconds - WarmupSeconds,
                DistanceMeters = gps[i].DistanceMeters - distance });

        if (gps[0].ElapsedSeconds >= 0)
            return (gps, trimmed);

        // A pre-start fix preserves position and distance for terrain while keeping the adapter's elapsed axis nonnegative.
        var offset = -gps[0].ElapsedSeconds;
        return (gps.Select(point => point with { ElapsedSeconds = point.ElapsedSeconds + offset }).ToArray(), trimmed);
    }

    private static double Lerp(double a, double b, double ratio) => a + (b - a) * ratio;

    private readonly record struct Sample(double Time, double Value);
    private readonly record struct HeartRateSecond(double Value, bool Covered);

    private sealed class SampleTimeComparer : IComparer<Sample>
    {
        internal static readonly SampleTimeComparer Instance = new();
        public int Compare(Sample first, Sample second) => first.Time.CompareTo(second.Time);
    }
}
