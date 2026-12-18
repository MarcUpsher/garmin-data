using Garmin.Data.Analysis;

namespace Garmin.Api.Endpoints;

internal static class RunningEfficiencyEndpoint
{
    internal sealed record ExclusionRequest(bool? Excluded);

    public static Task<IResult> SetExclusion(long activityId, ExclusionRequest request,
        RunningEfficiencyWorker worker, CancellationToken ct) =>
        request.Excluded is bool excluded
            ? worker.SetExcludedAsync(activityId, excluded, ct)
            : Task.FromResult(Results.BadRequest("excluded must be true or false."));

    public static IResult Get(string? period, string? distance, RunningEfficiencyWorker worker, HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        if (!TrendDateRange.IsValidPeriod(period))
            return Results.BadRequest("period must be 6m, 1y, or all.");
        if (distance is not (null or "all" or "6k" or "8k"))
            return Results.BadRequest("distance must be all, 6k, or 8k.");
        var band = distance switch
        {
            "6k" => RunningEfficiencyDistanceBand.SixKilometers,
            "8k" => RunningEfficiencyDistanceBand.EightKilometers,
            _ => RunningEfficiencyDistanceBand.All
        };
        var state = worker.Current;
        var snapshot = state.Snapshot;
        var scores = snapshot?.Scores ?? [];
        var exclusions = snapshot?.Exclusions ?? [];
        var today = DateOnly.FromDateTime(DateTime.Today);
        var first = scores.Select(s => (DateOnly?)s.Run.Date)
            .Concat(exclusions.Select(e => (DateOnly?)e.Date)).Min();
        var range = TrendDateRange.Create(period, today, first);
        var trend = RunningEfficiencyTrend.Build(scores, range.RangeStart, today, band);
        var reference = snapshot?.Reference;
        var reasons = exclusions.Where(e => e.Date >= range.RangeStart && e.Date <= today
                && (band == RunningEfficiencyDistanceBand.All ||
                    e.DistanceMeters is double meters && RunningEfficiencyTrend.Includes(band, meters)))
            .GroupBy(e => e.Reason.ToString()).ToDictionary(g => g.Key, g => g.Count());
        return Results.Ok(new
        {
            state.Status, range.RangeStart, range.RangeEnd, Distance = distance ?? "all",
            RunningEfficiencyCalculator.ModelVersion, snapshot?.TerrainVersion, snapshot?.ComputedAtUtc,
            Reference = reference is null ? null : new
            {
                reference.Start, reference.End, reference.RunCount,
                reference.MinimumHeartRateAboveRest, reference.MaximumHeartRateAboveRest
            },
            trend.Current, trend.Previous, trend.Change, trend.TrendStatus,
            LatestSupportedRun = trend.LatestSupportedRun is { } last ? Point(last) : null,
            Points = trend.Points.Select(p => new
            {
                p.Date, p.Trailing, p.BreakBefore, Runs = p.Runs.Select(Point)
            }),
            ExclusionCounts = reasons
        });
    }

    private static object Point(RunningEfficiencyScore value)
    {
        var run = value.Run;
        return new
        {
            run.ActivityId, run.Date, value.Score, value.ManuallyExcluded, run.QualityWarning, value.IsRetrospective, run.FullDistanceMeters,
            run.RouteDifficulty, run.ObservedHeartRateBpm, run.RestingHeartRateBpm,
            FullPaceSecondsPerKm = 1000 * run.TimerSeconds / run.FullDistanceMeters,
            AdjustedPaceSecondsPerKm = 1000 / run.AdjustedSpeed,
            ExpectedPaceSecondsPerKm = 1000 / value.ExpectedSpeed
        };
    }
}
