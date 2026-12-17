using Garmin.Data;
using Garmin.Data.Analysis;
using Garmin.Data.Entities;
using Microsoft.EntityFrameworkCore;

internal static class HistoricalPerformanceChecks
{
    public static async Task Run(string temp)
    {
        var options = new DbContextOptionsBuilder<GarminDbContext>()
            .UseSqlite($"Data Source={Path.Combine(temp, "historical-checks.db")}").Options;
        await using var db = new GarminDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var england = Enumerable.Range(0, 11).Select(i => Fixture(2030, i, 157 + i, 3.05)).ToArray();
        var cape = Enumerable.Range(0, 11).Select(i => Fixture(2031, i, 164 + i, 3.36)).ToArray();
        var duplicate = england[0].Records.ToArray();
        duplicate[0].TimestampUtc = duplicate[0].TimestampUtc!.Value.AddSeconds(-3);
        duplicate[100].TimestampUtc = duplicate[99].TimestampUtc;
        duplicate[110].TimestampUtc = duplicate[109].TimestampUtc!.Value.AddSeconds(-2);

        var shortRun = Fixture(2030, 11, 165, 2);
        var highHeartRate = Fixture(2030, 12, 182, 3.05);
        var workout = Fixture(2030, 13, 166, 3.05);
        workout.ActivityTitle = "Evening speed repeats";
        var erratic = Fixture(2031, 11, 165, 3.36);
        foreach (var record in erratic.Records)
            record.HeartRateBpm = record.RecordNumber <= 170 ? 133 : 178;
        var gpsMissing = Fixture(2031, 12, 168, 3.36);
        foreach (var record in gpsMissing.Records)
            record.LatitudeDegrees = record.LongitudeDegrees = null;
        var hidden = Fixture(2031, 13, 160, 3.36);
        hidden.IsHidden = true;
        var reversed = Fixture(2031, 14, 165, 3.36);
        var reversedRecords = reversed.Records.ToArray();
        reversedRecords[60].TimestampUtc = reversedRecords[59].TimestampUtc!.Value.AddSeconds(-10);
        db.Activities.AddRange(england.Concat(cape).Concat(
            [shortRun, highHeartRate, workout, erratic, gpsMissing, hidden, reversed]));
        await db.SaveChangesAsync();

        RunningTerrainResult England(IReadOnlyList<RunningEfficiencyTrackPoint> track, CancellationToken _)
        {
            Require(track[0].LatitudeDegrees > 49 && track[0].ElapsedSeconds >= 0,
                "England terrain receives the correct region and a nonnegative elapsed axis");
            return new(RunningTerrainStatus.Ready, track[0].DistanceMeters == 0 && track[0].LongitudeDegrees > -0.129
                ? 1.02 : 1.03);
        }
        RunningTerrainResult Cape(IReadOnlyList<RunningEfficiencyTrackPoint> track, CancellationToken _) =>
            track[0].LatitudeDegrees < -32 ? new(RunningTerrainStatus.Ready, 1.04)
                : throw new InvalidOperationException("Cape terrain received an English track");

        var snapshot = await HistoricalPerformance.BuildAsync(db, England, Cape);
        var volume = snapshot.Years.Single(year => year.Year == 2030);
        Require(volume.RunCount == 14 && volume.UsableRunCount == 13 && volume.CleanRunCount == 12,
            "Volume retains short and unsupported runs while analysis preserves actual candidate counts");
        Require(snapshot.Years.Sum(year => year.RunCount) == 28,
            "Hidden activity does not affect annual recorded volume");
        Require(snapshot.ExclusionCounts.GetValueOrDefault("DistanceOutsideRange") == 1
            && snapshot.ExclusionCounts.GetValueOrDefault("InvalidHistoricalTimestamp") == 1,
            "Out-of-distance and severely reversed timestamps retain exclusion reasons");

        var repaired = snapshot.Runs.Single(run => run.ActivityId == england[0].Id);
        Require(repaired.RepairedTimestamp && repaired.TrimmedSeconds == 1500
            && repaired.QualityWarning is null && repaired.HeartRateBpm == 157,
            "Repair small timestamp collisions without losing continuous elapsed speed or valid HR");
        Require(repaired.RouteDifficulty is { } difficulty && Math.Abs(difficulty - 103) < 1e-8
            && repaired.TerrainFactor is { } factor && Math.Abs(factor - 1.02) < 1e-8,
            "Full difficulty and trimmed speed use their own terrain factors");

        Near(snapshot.RawSlopePerTenBpm, .075, "Robust yr-specific intercepts retain the synthetic within-year HR slope");
        Near(snapshot.TerrainSlopePerTenBpm, .075, "Terrain slope is fitted on paired corrected runs");
        Near(repaired.RawSpeedAt165, 3.05, "Normalize to 165 BPM using elapsed post-warmup speed");
        Near(repaired.TerrainSpeedAt165, 3.05 * 1.02, "Apply terrain before normalizing");
        var unsupported = snapshot.Runs.Single(run => run.ActivityId == highHeartRate.Id);
        Require(!unsupported.HeartRateSupported && unsupported.RawSpeedAt165 is null
            && unsupported.TerrainSpeedAt165 is null && unsupported.QualityWarning is null,
            "Out-of-range HR remains visible as a trace without a normalized comparison");
        Require(snapshot.Runs.Single(run => run.ActivityId == workout.Id).SessionExcluded
            && snapshot.Runs.Single(run => run.ActivityId == erratic.Id).QualityWarning is not null,
            "Distinguish planned interval work from questionable HR without hiding the trace");
        var rawOnly = snapshot.Runs.Single(run => run.ActivityId == gpsMissing.Id);
        Require(rawOnly.RawSpeedAt165.HasValue && rawOnly.TerrainSpeedAt165 is null
            && rawOnly.TerrainFactor is null, "Measured distance can yield raw pace without a terrain fallback");

        var noTerrain = await HistoricalPerformance.BuildAsync(db, null, null);
        Require(noTerrain.TerrainSlopePerTenBpm is null && noTerrain.Runs.All(run => run.TerrainSpeedAt165 is null),
            "Missing terrain produces no terrain-adjusted series");
    }

    private static Activity Fixture(int year, int day, int bpm, double referenceSpeed)
    {
        const int duration = 1800;
        var date = new DateTime(year, 6, 1, 12, 0, 0, DateTimeKind.Utc).AddDays(day);
        var speed = referenceSpeed * Math.Exp(.075 * (bpm - 165) / 10);
        var lat = year == 2030 ? 51.5 : -33.95;
        var lon = year == 2030 ? -.13 : 18.55;
        return new()
        {
            ActivityType = "running", StartedAtUtc = date, OriginalFileName = "fixture.fit",
            SourceKind = "FIT", SourceSha256 = $"historical-{year}-{day}", DistanceMeters = speed * duration,
            TimerTimeSeconds = duration, ElapsedTimeSeconds = duration,
            Records = Enumerable.Range(0, duration / 5 + 1).Select(point => new ActivityRecord
            {
                RecordNumber = point, TimestampUtc = date.AddSeconds(5 * point),
                DistanceMeters = speed * 5 * point, LatitudeDegrees = lat,
                LongitudeDegrees = lon + .00005 * point, HeartRateBpm = bpm
            }).ToArray()
        };
    }

    private static void Near(double? actual, double expected, string label) =>
        Require(actual.HasValue && Math.Abs(actual.Value - expected) < 1e-7, $"{label}: got {actual}");

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
