using Garmin.Data;
using Garmin.Data.Analysis;
using Garmin.Data.Entities;
using Microsoft.EntityFrameworkCore;

internal static class RunningEfficiencyCacheChecks
{
    public static async Task Run(string temp)
    {
        var start = new DateOnly(2030, 5, 1);
        var end = start.AddDays(20);
        var path = Path.Combine(temp, "efficiency-cache");
        using var terrain = RunningTerrainChecks.Fixture(temp, "cache-flat", (_, _) => 55, tileCount: 28);
        using var newTerrain = RunningTerrainChecks.Fixture(temp, "cache-revised", (_, _) => 55, tileCount: 28);
        var options = new DbContextOptionsBuilder<GarminDbContext>()
            .UseSqlite($"Data Source={Path.Combine(temp, "efficiency-source.db")}").Options;
        await using var db = new GarminDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var runs = Enumerable.Range(0, 21).Select(i => Fixture(start.AddDays(i), i)).ToArray();
        db.Activities.AddRange(runs);
        db.DailyWellnessRecords.AddRange(Enumerable.Range(-28, 56).Select(i => new DailyWellnessRecord
        {
            SourceRecordHash = $"efficiency-wellness-{i}",
            SourceFileName = "fixture",
            CalendarDate = start.AddDays(i),
            CurrentDayRestingHeartRateBpm = 45
        }));
        await db.SaveChangesAsync();

        var cache = new RunningEfficiencyCache(path);
        Require((await cache.ReadAsync()).Status == RunningEfficiencyStatus.NotBuilt, "No cache on initial read");
        var unconfigured = await cache.RefreshAsync(db, terrain);
        Require(unconfigured.Status == RunningEfficiencyStatus.ReferenceRequired
            && !File.Exists(Path.Combine(path, "reference.json")), "Refresh never fits an implicit reference");
        var built = await cache.RebuildReferenceAsync(db, terrain, start, end);
        var reference = built.Reference!;
        Require(built.Status == RunningEfficiencyStatus.Ready && built.Scores.Count == 21
            && built.Exclusions.Count == 0 && reference.RunCount == 21,
            "Build a fixed reference from eligible terrain-adjusted inputs");
        var reopened = new RunningEfficiencyCache(path);
        var persisted = await reopened.ReadAsync();
        Require(persisted.Reference == reference && persisted.Scores.SequenceEqual(built.Scores),
            "Read independently persisted scores and reference after reopening");
        Require((await reopened.RefreshAsync(db, terrain)).ComputedAtUtc == built.ComputedAtUtc,
            "Identical inputs retain the existing cached snapshot");

        var later = Fixture(end.AddDays(2), 10);
        db.Activities.Add(later);
        await db.SaveChangesAsync();
        var added = await reopened.RefreshAsync(db, terrain);
        Require(added.Status == RunningEfficiencyStatus.Ready && added.Reference == reference && added.Scores.Count == 22,
            "A later import adds its score without rebuilding the reference");
        await reopened.SetExcludedAsync(later.Id, true, default);
        var restarted = new RunningEfficiencyCache(path);
        Require((await restarted.ReadAsync()).Status == RunningEfficiencyStatus.NotBuilt,
            "A saved exclusion invalidates the old snapshot before refresh");
        var filtered = await restarted.RefreshAsync(db, terrain);
        var trend = RunningEfficiencyTrend.Build(filtered.Scores, start, end.AddDays(2));
        Require(filtered.Status == RunningEfficiencyStatus.Ready && filtered.Reference == reference
            && filtered.Exclusions.Single().Reason == RunningEfficiencyReason.ManuallyExcluded
            && trend.Current.Count == 21 && trend.LatestSupportedRun?.Run.ActivityId == runs.Last().Id
            && trend.Points.Last().Runs.Single().ManuallyExcluded,
            "Excluded scores remain selectable but do not contribute to the trend");
        await restarted.SetExcludedAsync(later.Id, false, default);
        Require((await restarted.RefreshAsync(db, terrain)).Scores.SequenceEqual(added.Scores),
            "Restoring a score reverses the exclusion");
        await restarted.SetExcludedAsync(runs[0].Id, true, default);
        Require((await restarted.RefreshAsync(db, terrain)).Status == RunningEfficiencyStatus.ReferenceStale,
            "Excluding a reference member flags the frozen calibration");
        await restarted.SetExcludedAsync(runs[0].Id, false, default);
        Require((await restarted.RefreshAsync(db, terrain)).Status == RunningEfficiencyStatus.Ready,
            "Restoring a reference member restores the calibration status");

        var laterSample = later.Records.First(r => r.RecordNumber == 80);
        laterSample.HeartRateBpm += 15;
        await db.SaveChangesAsync();
        var corrected = await reopened.RefreshAsync(db, terrain);
        Require(corrected.Reference == reference && corrected.Status == RunningEfficiencyStatus.Ready
            && corrected.Scores.Single(r => r.Run.ActivityId == later.Id).Score !=
                added.Scores.Single(r => r.Run.ActivityId == later.Id).Score,
            "A changed activity sample invalidates its cached result");

        var priorWellness = await db.DailyWellnessRecords.SingleAsync(r => r.CalendarDate == start.AddDays(-28));
        priorWellness.CurrentDayRestingHeartRateBpm = 46;
        await db.SaveChangesAsync();
        var stale = await reopened.RefreshAsync(db, terrain);
        Require(stale.Status == RunningEfficiencyStatus.ReferenceStale && stale.Reference == reference
            && stale.Scores.Count == 22 && stale.Scores.All(s => s.Score.HasValue),
            "An input in the calibration wellness window marks the old reference stale without refitting");

        runs[0].IsHidden = true;
        db.Activities.Remove(later);
        await db.SaveChangesAsync();
        var removed = await reopened.RefreshAsync(db, terrain);
        Require(removed.Status == RunningEfficiencyStatus.ReferenceStale && removed.Scores.Count == 20
            && removed.Scores.All(s => s.Run.ActivityId != runs[0].Id && s.Run.ActivityId != later.Id),
            "Hide and delete remove cached activities even with a stale reference");
        var rebased = await reopened.RebuildReferenceAsync(db, terrain, start, end);
        Require(rebased.Status == RunningEfficiencyStatus.Ready && rebased.Reference?.RunCount == 20
            && rebased.Reference.InputFingerprint != reference.InputFingerprint,
            "Explicit rebuild replaces the reference and recalculates all scores");
        var failed = await reopened.RebuildReferenceAsync(db, terrain, start, start.AddDays(1));
        Require(failed.Status == RunningEfficiencyStatus.InsufficientReference
            && (await reopened.ReadAsync()).Reference == rebased.Reference,
            "A failed explicit rebuild leaves the established reference in place");

        var retiled = await reopened.RefreshAsync(db, newTerrain);
        Require(retiled.Status == RunningEfficiencyStatus.ReferenceStale && retiled.TerrainVersion == newTerrain.DataVersion
            && retiled.Reference == rebased.Reference,
            "A change to the terrain dataset invalidates calibration inputs without refitting");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await reopened.RefreshAsync(db, terrain, cancelled.Token);
            throw new InvalidOperationException("Expected refresh cancellation");
        }
        catch (OperationCanceledException)
        {
            Require((await reopened.ReadAsync()).ComputedAtUtc == retiled.ComputedAtUtc,
                "A cancelled refresh leaves the prior snapshot intact");
        }

        var unavailable = await reopened.RefreshAsync(db, null);
        Require(unavailable.Status == RunningEfficiencyStatus.TerrainUnavailable && unavailable.Scores.Count == 0
            && unavailable.Reference == rebased.Reference, "Missing terrain has no flat fallback");
        await File.WriteAllTextAsync(Path.Combine(path, "cache.json"), "{broken");
        Require((await reopened.ReadAsync()).Status == RunningEfficiencyStatus.NotBuilt
            && (await reopened.RefreshAsync(db, terrain)).Reference == rebased.Reference,
            "Corrupt disposable results are rebuilt using the independently stored calibration");
        await File.WriteAllTextAsync(Path.Combine(path, "reference.json"), "null");
        try
        {
            await reopened.RefreshAsync(db, terrain);
            throw new InvalidOperationException("Expected invalid reference metadata to fail the refresh");
        }
        catch (InvalidDataException)
        {
            Require(await File.ReadAllTextAsync(Path.Combine(path, "reference.json")) == "null",
                "An invalid reference fails closed and is never silently replaced");
        }
    }

    private static Activity Fixture(DateOnly date, int effort)
    {
        var time = date.ToDateTime(new(12, 0), DateTimeKind.Utc);
        var duration = 1800 - 10 * effort;
        var records = Enumerable.Range(0, duration / 10 + 1).Select(i =>
        {
            var seconds = 10 * i;
            var distance = 5400d * seconds / duration;
            return new ActivityRecord { RecordNumber = i, TimestampUtc = time.AddSeconds(seconds),
                DistanceMeters = distance, LatitudeDegrees = .075, LongitudeDegrees = (100 + distance) / 1000,
                HeartRateBpm = 145 + effort };
        }).ToArray();
        return new Activity
        {
            SourceKind = "FIT", SourceSha256 = $"efficiency-{date.DayNumber}", OriginalFileName = "fixture.fit",
            ActivityType = "running", StartedAtUtc = time, DistanceMeters = 5400, TimerTimeSeconds = duration,
            ElapsedTimeSeconds = duration, Records = records
        };
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
