using Garmin.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Garmin.Data.Analysis;

public sealed record HistoricalPerformanceYear(
    int Year, int RunCount, double DistanceMeters, int UsableRunCount, int CleanRunCount, int TerrainRunCount);

public sealed record HistoricalPerformanceRun(
    long ActivityId, DateOnly Date, double DistanceMeters, double TimerSeconds,
    double TrimmedDistanceMeters, double TrimmedSeconds, double HeartRateBpm,
    double RawSpeedMetersPerSecond, double? TerrainFactor, double? RouteDifficulty,
    double? RawSpeedAt165, double? TerrainSpeedAt165, string Region, string? QualityWarning,
    bool SessionExcluded, bool HeartRateSupported, bool RepairedTimestamp);

public sealed record HistoricalPerformanceSnapshot(
    IReadOnlyList<HistoricalPerformanceYear> Years, IReadOnlyList<HistoricalPerformanceRun> Runs,
    IReadOnlyDictionary<string, int> ExclusionCounts, double? RawSlopePerTenBpm, double? TerrainSlopePerTenBpm);

public static class HistoricalPerformance
{
    public const double ReferenceHeartRate = 165;
    public const double MinimumHeartRate = 155;
    public const double MaximumHeartRate = 175;
    private const int MinimumRunsPerFittingYear = 8;

    public static async Task<HistoricalPerformanceSnapshot> BuildAsync(GarminDbContext db,
        Func<IReadOnlyList<RunningEfficiencyTrackPoint>, CancellationToken, RunningTerrainResult>? england,
        Func<IReadOnlyList<RunningEfficiencyTrackPoint>, CancellationToken, RunningTerrainResult>? cape,
        CancellationToken cancellationToken = default)
    {
        var activities = await db.Activities.AsNoTracking()
            .Where(activity => !activity.IsHidden && activity.ActivityType != null
                && activity.ActivityType.ToLower() == "running")
            .OrderBy(activity => activity.Id).ToListAsync(cancellationToken);

        var exclusions = new Dictionary<string, int>();
        void Count(string reason) => exclusions[reason] = exclusions.GetValueOrDefault(reason) + 1;
        var candidates = new List<Activity>();
        foreach (var activity in activities)
        {
            var reason = RunningEfficiencyPreparation.ActivityExclusion(activity);
            if (reason == RunningEfficiencyReason.None)
                candidates.Add(activity);
            else
                Count(reason.ToString());
        }

        var runs = new List<HistoricalPerformanceRun>();
        foreach (var batch in candidates.Chunk(100))
        {
            var ids = batch.Select(activity => activity.Id).ToArray();
            var records = await db.ActivityRecords.AsNoTracking()
                .Where(record => ids.Contains(record.ActivityId))
                .OrderBy(record => record.ActivityId).ThenBy(record => record.RecordNumber).ThenBy(record => record.Id)
                .ToListAsync(cancellationToken);
            var grouped = records.ToLookup(record => record.ActivityId);
            foreach (var activity in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var trace = HistoricalRunningTrace.Prepare(activity, grouped[activity.Id]);
                if (trace.Run is not { } run)
                {
                    Count(trace.Reason);
                    continue;
                }

                var analyze = run.Region switch { "england" => england, "cape" => cape, _ => null };
                double? factor = null;
                double? difficulty = null;
                if (analyze is not null && trace.FullTrack is { Count: > 0 } full
                    && trace.TrimmedTrack is { Count: > 0 } trimmed)
                {
                    var fullTerrain = analyze(full, cancellationToken);
                    var trimmedTerrain = analyze(trimmed, cancellationToken);
                    factor = UsableFactor(trimmedTerrain);
                    difficulty = UsableFactor(fullTerrain) * 100;
                }

                if (factor is null)
                    Count("TerrainUnavailable");
                if (run.QualityWarning is not null)
                    Count("HeartRateQuality");
                if (run.SessionExcluded)
                    Count("HistoricalWorkout");
                if (!run.HeartRateSupported)
                    Count("EffortOutsideHistoricalRange");

                runs.Add(run with { TerrainFactor = factor, RouteDifficulty = difficulty });
            }
        }

        var cleaned = runs.Where(IsClean).ToArray();
        var rawSlope = FitSlope(cleaned, run => run.RawSpeedMetersPerSecond);
        var terrainSlope = FitSlope(cleaned, run => run.RawSpeedMetersPerSecond * run.TerrainFactor);
        var scored = runs.OrderBy(run => run.Date).ThenBy(run => run.ActivityId).Select(run => run with
        {
            RawSpeedAt165 = Standardize(run, run.RawSpeedMetersPerSecond, rawSlope),
            TerrainSpeedAt165 = Standardize(run, run.RawSpeedMetersPerSecond * run.TerrainFactor, terrainSlope)
        }).ToArray();

        var runsByYear = scored.ToLookup(run => run.Date.Year);
        var volume = activities.Where(activity => HistoricalRunningTrace.Date(activity).HasValue)
            .GroupBy(activity => HistoricalRunningTrace.Date(activity)!.Value.Year)
            .OrderBy(year => year.Key).Select(year =>
            {
                var usable = runsByYear[year.Key].ToArray();
                var clean = usable.Where(IsClean).ToArray();
                return new HistoricalPerformanceYear(year.Key, year.Count(),
                    year.Sum(activity => activity.DistanceMeters is { } distance && double.IsFinite(distance) && distance > 0
                        ? distance : 0), usable.Length, clean.Length, clean.Count(run => run.TerrainFactor.HasValue));
            }).ToArray();
        return new(volume, scored, exclusions, rawSlope, terrainSlope);
    }

    private static double? UsableFactor(RunningTerrainResult terrain) =>
        terrain.Status == RunningTerrainStatus.Ready && terrain.Factor is { } factor
        && double.IsFinite(factor) && factor > 0 ? factor : null;

    private static bool IsClean(HistoricalPerformanceRun run) => run.QualityWarning is null && !run.SessionExcluded;

    private static double? Standardize(HistoricalPerformanceRun run, double? speed, double? slope) =>
        run.HeartRateSupported && speed.HasValue && slope.HasValue
            ? speed.Value * Math.Exp(-slope.Value * Predictor(run.HeartRateBpm))
            : null;

    private static double Predictor(double bpm) => (bpm - ReferenceHeartRate) / 10;

    internal static double? FitSlope(IEnumerable<HistoricalPerformanceRun> source,
        Func<HistoricalPerformanceRun, double?> speed)
    {
        var runs = source.Where(run => run.HeartRateSupported)
            .Select(run => (run.Date.Year, X: Predictor(run.HeartRateBpm), Speed: speed(run)))
            .Where(value => value.Speed is > 0 && double.IsFinite(value.Speed.Value))
            .GroupBy(value => value.Year)
            .Where(group => group.Count() >= MinimumRunsPerFittingYear).ToArray();
        var points = runs.SelectMany((group, index) => group.Select(value =>
            (Year: index, value.X, Y: Math.Log(value.Speed!.Value)))).ToArray();
        if (points.Length == 0)
            return null;

        var count = runs.Length;
        var weights = Enumerable.Repeat(1d, points.Length).ToArray();
        var residuals = new double[points.Length];
        var slope = 0d;
        for (var iteration = 0; iteration < 12; iteration++)
        {
            var weightByYear = new double[count];
            var meanX = new double[count];
            var meanY = new double[count];
            for (var i = 0; i < points.Length; i++)
            {
                var point = points[i];
                weightByYear[point.Year] += weights[i];
                meanX[point.Year] += weights[i] * point.X;
                meanY[point.Year] += weights[i] * point.Y;
            }
            for (var year = 0; year < count; year++)
            {
                meanX[year] /= weightByYear[year];
                meanY[year] /= weightByYear[year];
            }

            var variance = 0d;
            var covariance = 0d;
            for (var i = 0; i < points.Length; i++)
            {
                var point = points[i];
                var x = point.X - meanX[point.Year];
                variance += weights[i] * x * x;
                covariance += weights[i] * x * (point.Y - meanY[point.Year]);
            }
            if (variance <= 1e-12)
                return null;

            slope = covariance / variance;
            for (var i = 0; i < points.Length; i++)
            {
                var point = points[i];
                residuals[i] = point.Y - meanY[point.Year] - slope * (point.X - meanX[point.Year]);
            }
            var median = RunningEfficiencyCalculator.Median(residuals);
            var cutoff = Math.Max(.025, 1.5 * 1.4826 *
                RunningEfficiencyCalculator.Median(residuals.Select(value => Math.Abs(value - median))));
            for (var i = 0; i < points.Length; i++)
                weights[i] = Math.Min(1, cutoff / Math.Max(Math.Abs(residuals[i]), 1e-12));
        }
        return double.IsFinite(slope) ? slope : null;
    }
}
