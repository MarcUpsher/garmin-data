using System.Security.Cryptography;
using System.Text.Json;
using Garmin.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Garmin.Data.Analysis;

public enum RunningEfficiencyStatus
{
    NotBuilt,
    TerrainUnavailable,
    ReferenceRequired,
    InsufficientReference,
    ReferenceStale,
    Ready
}

public sealed record RunningEfficiencyExclusion(
    long ActivityId, DateOnly? Date, double? DistanceMeters, RunningEfficiencyReason Reason,
    RunningTerrainStatus? TerrainStatus = null);

public sealed record RunningEfficiencySnapshot(
    RunningEfficiencyStatus Status, DateTimeOffset? ComputedAtUtc, string? TerrainVersion,
    RunningEfficiencyReference? Reference, IReadOnlyList<RunningEfficiencyScore> Scores,
    IReadOnlyList<RunningEfficiencyExclusion> Exclusions);

/// <summary>Stores derived results and the explicit calibration in separate atomic sidecar files.</summary>
public sealed class RunningEfficiencyCache(string directory)
{
    private const int CacheFormatVersion = 2;
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly string directory = Path.GetFullPath(directory);
    private string CachePath => Path.Combine(directory, "cache.json");
    private string ExclusionPath => Path.Combine(directory, "exclusions.json");
    private string ReferencePath => Path.Combine(directory, "reference.json");

    public async Task SetExcludedAsync(long activityId, bool excluded, CancellationToken cancellationToken)
    {
        await writer.WaitAsync(cancellationToken);
        try
        {
            var ids = await ReadFileAsync<HashSet<long>>(ExclusionPath, cancellationToken) ?? [];
            if (excluded ? ids.Add(activityId) : ids.Remove(activityId))
                await WriteAsync(ExclusionPath, ids, cancellationToken);
        }
        finally
        {
            writer.Release();
        }
    }

    public async Task<RunningEfficiencySnapshot> ReadAsync(CancellationToken cancellationToken = default)
    {
        var reference = await ReadReferenceAsync(cancellationToken);
        var cached = await ReadCacheAsync(cancellationToken);
        if (cached is null || cached.ReferenceState != reference)
            return new(RunningEfficiencyStatus.NotBuilt, null, null, reference?.Reference, [], []);
        var manual = await ReadFileAsync<HashSet<long>>(ExclusionPath, cancellationToken) ?? [];
        if (cached.Snapshot.Scores.Any(s => s.ManuallyExcluded != manual.Contains(s.Run.ActivityId)))
            return new(RunningEfficiencyStatus.NotBuilt, null, null, reference?.Reference, [], []);
        return cached.Snapshot;
    }

    public Task<RunningEfficiencySnapshot> RefreshAsync(GarminDbContext db, RunningTerrainEngine? terrain,
        CancellationToken cancellationToken = default) => UpdateAsync(db, terrain, null, cancellationToken);

    public Task<RunningEfficiencySnapshot> RebuildReferenceAsync(GarminDbContext db, RunningTerrainEngine terrain,
        DateOnly start, DateOnly end, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(end, start);
        return UpdateAsync(db, terrain, (start, end), cancellationToken);
    }

    private async Task<RunningEfficiencySnapshot> UpdateAsync(GarminDbContext db, RunningTerrainEngine? terrain,
        (DateOnly Start, DateOnly End)? requested, CancellationToken cancellationToken)
    {
        await writer.WaitAsync(cancellationToken);
        try
        {
            var reference = await ReadReferenceAsync(cancellationToken);
            var cached = await ReadCacheAsync(cancellationToken);
            var entries = cached?.Entries ?? [];
            if (terrain is null)
            {
                var unavailable = new RunningEfficiencySnapshot(RunningEfficiencyStatus.TerrainUnavailable,
                    DateTimeOffset.UtcNow, null, reference?.Reference, [], []);
                await WriteAsync(CachePath, new CacheDocument(CacheFormatVersion, reference, entries, unavailable),
                    cancellationToken);
                return unavailable;
            }

            var inputs = await ReadDatabaseAsync(db, cancellationToken);
            var prior = entries.ToDictionary(e => e.ActivityId);
            var refreshed = new List<CacheEntry>(inputs.Activities.Count);
            foreach (var activity in inputs.Activities)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var reason = RunningEfficiencyPreparation.ActivityExclusion(activity);
                var records = inputs.Records[activity.Id];
                var fingerprint = ActivityFingerprint(activity, records, inputs.RestingHeartRates, terrain.DataVersion);
                if (prior.TryGetValue(activity.Id, out var entry) && entry.InputFingerprint == fingerprint)
                    refreshed.Add(entry);
                else
                    refreshed.Add(BuildEntry(activity, records, reason, inputs.RestingHeartRates, terrain, fingerprint,
                        cancellationToken));
            }

            var manual = await ReadFileAsync<HashSet<long>>(ExclusionPath, cancellationToken) ?? [];
            var referenceEntries = refreshed.Where(e => !manual.Contains(e.ActivityId)).ToArray();
            var adjusted = refreshed.Select(entry => entry.Run).OfType<AdjustedRunningEfficiency>().ToArray();
            var exclusions = refreshed.Select(entry => entry.Exclusion).OfType<RunningEfficiencyExclusion>().ToList();
            var attemptedRebuildFailed = false;
            if (requested is { } dates)
            {
                var fitted = RunningEfficiencyCalculator.FitReference(adjusted.Where(r => !manual.Contains(r.ActivityId)), dates.Start, dates.End);
                attemptedRebuildFailed = fitted.Reference is null;
                if (fitted.Reference is not null || reference?.Reference is null)
                {
                    reference = new(dates.Start, dates.End, ReferenceFingerprint(referenceEntries, dates.Start, dates.End),
                        fitted.Reference);
                    await WriteAsync(ReferencePath, reference, cancellationToken);
                }
            }

            var status = RunningEfficiencyStatus.ReferenceRequired;
            RunningEfficiencyScore[] scores = [];
            if (reference is not null)
            {
                status = RunningEfficiencyStatus.InsufficientReference;
                if (reference.Reference is { } model)
                {
                    var current = ReferenceFingerprint(referenceEntries, reference.Start, reference.End);
                    status = current == reference.InputFingerprint && model.ModelVersion == RunningEfficiencyCalculator.ModelVersion
                        ? RunningEfficiencyStatus.Ready : RunningEfficiencyStatus.ReferenceStale;
                    scores = adjusted.Select(run => RunningEfficiencyCalculator.Score(run, model)
                        with { ManuallyExcluded = manual.Contains(run.ActivityId) }).ToArray();
                    exclusions.AddRange(scores.Where(s => s.ManuallyExcluded && s.Score.HasValue)
                        .Select(s => new RunningEfficiencyExclusion(s.Run.ActivityId, s.Run.Date,
                            s.Run.FullDistanceMeters, RunningEfficiencyReason.ManuallyExcluded)));
                    exclusions.AddRange(scores.Where(score => score.Reason != RunningEfficiencyReason.None)
                        .Select(score => new RunningEfficiencyExclusion(score.Run.ActivityId, score.Run.Date,
                            score.Run.FullDistanceMeters, score.Reason)));
                }
            }

            if (requested is null && cached is not null && cached.ReferenceState == reference && cached.Snapshot.Status == status
                && cached.Snapshot.TerrainVersion == terrain.DataVersion
                && cached.Snapshot.Scores.SequenceEqual(scores)
                && entries.Select(e => e.InputFingerprint).SequenceEqual(refreshed.Select(e => e.InputFingerprint)))
                return cached.Snapshot;

            var snapshot = new RunningEfficiencySnapshot(status, DateTimeOffset.UtcNow, terrain.DataVersion, reference?.Reference,
                scores, exclusions.OrderBy(e => e.Date).ThenBy(e => e.ActivityId).ToArray());
            await WriteAsync(CachePath, new CacheDocument(CacheFormatVersion, reference, refreshed.ToArray(), snapshot),
                cancellationToken);
            return attemptedRebuildFailed ? snapshot with { Status = RunningEfficiencyStatus.InsufficientReference } : snapshot;
        }
        finally
        {
            writer.Release();
        }
    }

    private static CacheEntry BuildEntry(Activity activity, IEnumerable<ActivityRecord> records,
        RunningEfficiencyReason reason, IReadOnlyDictionary<DateOnly, int> resting, RunningTerrainEngine terrain,
        string fingerprint, CancellationToken cancellationToken)
    {
        CacheEntry Exclude(RunningEfficiencyReason exclusion, RunningTerrainStatus? terrainStatus = null) =>
            new(activity.Id, fingerprint, null, new(activity.Id, ActivityDate(activity),
                activity.DistanceMeters is { } distance && double.IsFinite(distance) ? distance : null,
                exclusion, terrainStatus));

        if (reason != RunningEfficiencyReason.None)
            return Exclude(reason);

        var prepared = RunningEfficiencyPreparation.Prepare(activity, records, resting);
        if (prepared.Run is not { } run)
            return Exclude(prepared.Reason);
        var full = terrain.Analyze(run.FullTrack, cancellationToken);
        if (full.Status != RunningTerrainStatus.Ready)
            return Exclude(RunningEfficiencyReason.TerrainUnavailable, full.Status);
        var trimmed = terrain.Analyze(run.TrimmedTrack, cancellationToken);
        if (trimmed.Status != RunningTerrainStatus.Ready)
            return Exclude(RunningEfficiencyReason.TerrainUnavailable, trimmed.Status);

        var adjusted = RunningEfficiencyCalculator.Adjust(run, full.Factor, trimmed.Factor);
        return adjusted.Run is { } ready
            ? new(activity.Id, fingerprint, ready with
            {
                QualityWarning = RunningEfficiencyQuality.HeartRateWarning(run, activity.StartedAtUtc!.Value, records)
            }, null)
            : Exclude(adjusted.Reason);
    }

    private static async Task<DatabaseInputs> ReadDatabaseAsync(GarminDbContext db, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is not null)
            return await ReadInputsAsync(db, cancellationToken);

        // A deferred SQLite transaction pins the reads to one snapshot without reserving a write lock.
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            await using var transaction = connection.BeginTransaction(deferred: true);
            await using var enlistment = await db.Database.UseTransactionAsync(transaction, cancellationToken);
            return await ReadInputsAsync(db, cancellationToken);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static async Task<DatabaseInputs> ReadInputsAsync(GarminDbContext db, CancellationToken cancellationToken)
    {
        var activities = await db.Activities.AsNoTracking()
            .Where(a => a.ActivityType != null && a.ActivityType.ToLower() == "running" && !a.IsHidden)
            .OrderBy(a => a.Id).ToListAsync(cancellationToken);
        var candidates = activities.Where(a => RunningEfficiencyPreparation.ActivityExclusion(a) == RunningEfficiencyReason.None).ToArray();
        if (candidates.Length == 0)
            return new(activities, Array.Empty<ActivityRecord>().ToLookup(r => r.ActivityId), new Dictionary<DateOnly, int>());

        var records = new List<ActivityRecord>();
        foreach (var batch in candidates.Chunk(300))
        {
            var ids = batch.Select(a => a.Id).ToArray();
            records.AddRange(await db.ActivityRecords.AsNoTracking().Where(r => ids.Contains(r.ActivityId))
                .OrderBy(r => r.ActivityId).ThenBy(r => r.RecordNumber).ThenBy(r => r.Id)
                .ToListAsync(cancellationToken));
        }

        var dates = candidates.Select(a => ActivityDate(a)!.Value).ToArray();
        var earliest = DateOnly.FromDayNumber(Math.Max(0, dates.Min().DayNumber - 28));
        var latest = dates.Max();
        var wellness = await db.DailyWellnessRecords.AsNoTracking()
            .Where(w => w.CalendarDate >= earliest && w.CalendarDate < latest).ToListAsync(cancellationToken);
        return new(activities, records.ToLookup(r => r.ActivityId), RunningEfficiencyPreparation.RestingHeartRates(wellness));
    }

    private static string ActivityFingerprint(Activity activity, IEnumerable<ActivityRecord> records,
        IReadOnlyDictionary<DateOnly, int> resting, string terrainVersion) => Fingerprint(writer =>
    {
        writer.Write(RunningEfficiencyCalculator.ModelVersion);
        writer.Write(RunningTerrainEngine.AlgorithmVersion);
        writer.Write(terrainVersion);
        writer.Write(activity.Id);
        writer.Write(activity.ActivityTitle ?? "");
        writer.Write(activity.ActivityType ?? "");
        writer.Write(activity.StartedAtLocal?.Ticks ?? -1);
        writer.Write(activity.StartedAtUtc?.Ticks ?? -1);
        writer.Write(activity.DistanceMeters ?? double.NaN);
        writer.Write(activity.TimerTimeSeconds ?? double.NaN);
        writer.Write(activity.ElapsedTimeSeconds ?? double.NaN);
        writer.Write(activity.SubSport ?? -1);
        if (ActivityDate(activity) is { } date)
        {
            for (var i = 1; i <= 28 && i <= date.DayNumber; i++)
                writer.Write(resting.GetValueOrDefault(date.AddDays(-i), -1));
        }
        foreach (var sample in records)
        {
            writer.Write(sample.RecordNumber);
            writer.Write(sample.TimestampUtc?.Ticks ?? -1);
            writer.Write(sample.DistanceMeters ?? double.NaN);
            writer.Write(sample.LatitudeDegrees ?? double.NaN);
            writer.Write(sample.LongitudeDegrees ?? double.NaN);
            writer.Write(sample.HeartRateBpm ?? -1);
        }
    });

    private static string ReferenceFingerprint(IEnumerable<CacheEntry> entries, DateOnly start, DateOnly end) =>
        Fingerprint(writer =>
        {
            writer.Write(start.DayNumber);
            writer.Write(end.DayNumber);
            foreach (var entry in entries.Where(e => e.Run is { } run && run.Date >= start && run.Date <= end))
                writer.Write(entry.InputFingerprint);
        });

    private static string Fingerprint(Action<BinaryWriter> append)
    {
        using var stream = new MemoryStream();
        using (var bytes = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
            append(bytes);
        return Convert.ToHexStringLower(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
    }

    private async Task<CacheDocument?> ReadCacheAsync(CancellationToken cancellationToken)
    {
        try
        {
            var cache = await ReadFileAsync<CacheDocument>(CachePath, cancellationToken);
            return cache is { FormatVersion: CacheFormatVersion, Entries: not null,
                Snapshot: { Scores: not null, Exclusions: not null } }
                && cache.Entries.All(entry => entry is not null && !string.IsNullOrWhiteSpace(entry.InputFingerprint))
                && cache.Entries.Select(entry => entry.ActivityId).Distinct().Count() == cache.Entries.Length
                ? cache : null;
        }
        catch (JsonException)
        {
            return null; // Derived cache is disposable.
        }
    }

    private async Task<ReferenceState?> ReadReferenceAsync(CancellationToken cancellationToken)
    {
        try
        {
            var state = await ReadFileAsync<ReferenceState>(ReferencePath, cancellationToken);
            if (state is not null && (state.Start > state.End || string.IsNullOrWhiteSpace(state.InputFingerprint)
                || state.Reference is { } model && (model.Start != state.Start || model.End != state.End
                    || model.RunCount < 20 || !double.IsFinite(model.Intercept) || !(model.Slope > 0)
                    || !(model.MedianSpeedPerBpm > 0) || !(model.MinimumHeartRateAboveRest > 0)
                    || !(model.MaximumHeartRateAboveRest > model.MinimumHeartRateAboveRest)
                    || string.IsNullOrWhiteSpace(model.ModelVersion) || string.IsNullOrWhiteSpace(model.InputFingerprint))))
                throw new InvalidDataException("The running efficiency reference sidecar has invalid calibration metadata.");
            return state;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The running efficiency reference sidecar is invalid.", exception);
        }
    }

    private static async Task<T?> ReadFileAsync<T>(string path, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return await JsonSerializer.DeserializeAsync<T>(stream, cancellationToken: cancellationToken)
                ?? throw new JsonException("Expected a sidecar document.");
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private async Task WriteAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, value, cancellationToken: cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static DateOnly? ActivityDate(Activity activity) => (activity.StartedAtLocal ?? activity.StartedAtUtc) is { } time
        ? DateOnly.FromDateTime(time) : null;

    private sealed record DatabaseInputs(List<Activity> Activities, ILookup<long, ActivityRecord> Records,
        IReadOnlyDictionary<DateOnly, int> RestingHeartRates);

    private sealed record ReferenceState(DateOnly Start, DateOnly End, string InputFingerprint,
        RunningEfficiencyReference? Reference);

    private sealed record CacheEntry(long ActivityId, string InputFingerprint, AdjustedRunningEfficiency? Run,
        RunningEfficiencyExclusion? Exclusion);

    private sealed record CacheDocument(int FormatVersion, ReferenceState? ReferenceState, CacheEntry[] Entries,
        RunningEfficiencySnapshot Snapshot);
}
