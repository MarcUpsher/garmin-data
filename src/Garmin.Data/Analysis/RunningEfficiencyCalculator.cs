using System.Security.Cryptography;

namespace Garmin.Data.Analysis;

public sealed record AdjustedRunningEfficiency(
    long ActivityId, DateOnly Date, double FullDistanceMeters, double TimerSeconds,
    double TrimmedDistanceMeters, double TrimmedSeconds, double ObservedHeartRateBpm,
    double RestingHeartRateBpm, double FullTerrainFactor, double TrimmedTerrainFactor, string? QualityWarning = null)
{
    public double HeartRateAboveRest => ObservedHeartRateBpm - RestingHeartRateBpm;
    public double AdjustedSpeed => TrimmedDistanceMeters / TrimmedSeconds * TrimmedTerrainFactor;
    public double RouteDifficulty => 100 * FullTerrainFactor;
}

public sealed record RunningEfficiencyAdjustmentResult(
    RunningEfficiencyReason Reason, AdjustedRunningEfficiency? Run = null);

public sealed record RunningEfficiencyReference(
    DateOnly Start, DateOnly End, int RunCount, double Intercept, double Slope,
    double MinimumHeartRateAboveRest, double MaximumHeartRateAboveRest,
    double MedianSpeedPerBpm, string ModelVersion, string InputFingerprint);

public sealed record RunningEfficiencyReferenceResult(
    RunningEfficiencyReason Reason, RunningEfficiencyReference? Reference = null);

public sealed record RunningEfficiencyScore(
    AdjustedRunningEfficiency Run, RunningEfficiencyReason Reason,
    double? Score, double? ExpectedSpeed, double? SimpleScore, bool IsRetrospective, bool ManuallyExcluded = false);

public static class RunningEfficiencyCalculator
{
    public const string ModelVersion = "running-efficiency-v1";

    public static RunningEfficiencyAdjustmentResult Adjust(
        PreparedRunningEfficiency run, double? fullTerrainFactor, double? trimmedTerrainFactor)
    {
        if (fullTerrainFactor is not { } full || !PositiveFinite(full)
            || trimmedTerrainFactor is not { } trimmed || !PositiveFinite(trimmed))
            return new(RunningEfficiencyReason.TerrainUnavailable);

        var adjusted = new AdjustedRunningEfficiency(run.ActivityId, run.Date, run.FullDistanceMeters,
            run.TimerSeconds, run.TrimmedDistanceMeters, run.TrimmedSeconds, run.ObservedHeartRateBpm,
            run.RestingHeartRateBpm, full, trimmed);
        return PositiveFinite(adjusted.HeartRateAboveRest) && PositiveFinite(adjusted.AdjustedSpeed)
            ? new(RunningEfficiencyReason.None, adjusted)
            : new(RunningEfficiencyReason.InvalidTrace);
    }

    public static RunningEfficiencyReferenceResult FitReference(IEnumerable<AdjustedRunningEfficiency> runs,
        DateOnly start, DateOnly end)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(end, start);
        var members = runs.Where(r => r.Date >= start && r.Date <= end)
            .OrderBy(r => r.Date).ThenBy(r => r.ActivityId).ToArray();
        if (members.Length < 20 || members.Any(r => !PositiveFinite(r.HeartRateAboveRest)
                || !PositiveFinite(r.AdjustedSpeed))
            || members.Select(r => r.ActivityId).Distinct().Count() != members.Length)
            return new(RunningEfficiencyReason.InsufficientReference);

        var x = members.Select(r => Predictor(r.HeartRateAboveRest)).ToArray();
        var y = members.Select(r => Math.Log(r.AdjustedSpeed)).ToArray();
        var weights = Enumerable.Repeat(1d, x.Length).ToArray();
        var residuals = new double[x.Length];
        var intercept = 0d;
        var slope = 0d;
        for (var iteration = 0; iteration < 12; iteration++)
        {
            var sumWeight = weights.Sum();
            var meanX = 0d;
            var meanY = 0d;
            for (var i = 0; i < x.Length; i++)
            {
                meanX += weights[i] * x[i] / sumWeight;
                meanY += weights[i] * y[i] / sumWeight;
            }

            var variance = 0d;
            var covariance = 0d;
            for (var i = 0; i < x.Length; i++)
            {
                variance += weights[i] * (x[i] - meanX) * (x[i] - meanX);
                covariance += weights[i] * (x[i] - meanX) * (y[i] - meanY);
            }
            if (variance <= 1e-12)
                return new(RunningEfficiencyReason.InsufficientReference);

            slope = covariance / variance;
            intercept = meanY - slope * meanX;
            for (var i = 0; i < x.Length; i++)
                residuals[i] = y[i] - intercept - slope * x[i];
            var median = Median(residuals);
            var cutoff = Math.Max(0.025, 1.5 * 1.4826 * Median(residuals.Select(r => Math.Abs(r - median))));
            for (var i = 0; i < x.Length; i++)
                weights[i] = Math.Min(1, cutoff / Math.Max(Math.Abs(residuals[i]), 1e-12));
        }
        if (!PositiveFinite(slope))
            return new(RunningEfficiencyReason.InsufficientReference);

        return new(RunningEfficiencyReason.None, new(start, end, members.Length, intercept, slope,
            members.Min(r => r.HeartRateAboveRest), members.Max(r => r.HeartRateAboveRest),
            Median(members.Select(r => r.AdjustedSpeed / r.HeartRateAboveRest)), ModelVersion,
            Fingerprint(start, end, members)));
    }

    public static RunningEfficiencyScore Score(AdjustedRunningEfficiency run, RunningEfficiencyReference reference)
    {
        var retrospective = run.Date < reference.Start;
        var heartRate = run.HeartRateAboveRest;
        if (!PositiveFinite(heartRate) || !PositiveFinite(run.AdjustedSpeed))
            return new(run, RunningEfficiencyReason.InvalidTrace, null, null, null, retrospective);
        var simple = 100 * (run.AdjustedSpeed / heartRate) / reference.MedianSpeedPerBpm;
        if (heartRate < reference.MinimumHeartRateAboveRest || heartRate > reference.MaximumHeartRateAboveRest)
            return new(run, RunningEfficiencyReason.EffortOutsideReference, null, null, simple, retrospective);

        var expectedSpeed = Math.Exp(reference.Intercept + reference.Slope * Predictor(heartRate));
        return new(run, RunningEfficiencyReason.None, 100 * run.AdjustedSpeed / expectedSpeed,
            expectedSpeed, simple, retrospective);
    }

    internal static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 0 ? (sorted[middle - 1] + sorted[middle]) / 2 : sorted[middle];
    }

    private static double Predictor(double heartRateAboveRest) => (heartRateAboveRest - 110) / 10;

    private static bool PositiveFinite(double value) => value > 0 && double.IsFinite(value);

    private static string Fingerprint(DateOnly start, DateOnly end, IEnumerable<AdjustedRunningEfficiency> members)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(ModelVersion);
            writer.Write(start.DayNumber);
            writer.Write(end.DayNumber);
            foreach (var run in members)
            {
                writer.Write(run.ActivityId);
                writer.Write(run.Date.DayNumber);
                writer.Write(run.TrimmedDistanceMeters);
                writer.Write(run.TrimmedSeconds);
                writer.Write(run.ObservedHeartRateBpm);
                writer.Write(run.RestingHeartRateBpm);
                writer.Write(run.TrimmedTerrainFactor);
            }
        }
        return Convert.ToHexStringLower(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
    }
}
