using Garmin.Api.Contracts;
using Garmin.Data;
using Garmin.Data.Analysis;
using Garmin.Data.Entities;
using Garmin.Data.Importing;
using Microsoft.EntityFrameworkCore;
using static Garmin.Data.Analysis.ActivityMetrics;

namespace Garmin.Api.Endpoints;

internal static class WellnessEndpoints
{
    public static void MapWellnessEndpoints(this IEndpointRouteBuilder app, SemaphoreSlim syncLock)
    {
        app.MapGet("/api/wellness/collection", async (GarminDbContext db, CancellationToken ct) =>
        {
            var measurements = await db.WatchMeasurements.AsNoTracking().GroupBy(x => x.Kind)
                .Select(g => new { Kind = g.Key, Count = g.LongCount(), FirstDate = g.Min(x => x.CalendarDate),
                    LastDate = g.Max(x => x.CalendarDate), LatestReadingUtc = g.Max(x => x.TimestampUtc) })
                .ToListAsync(ct);
            var lastArchivedAtUtc = await db.WatchFitArchives.MaxAsync(x => (DateTime?)x.ArchivedAtUtc, ct);
            var latestConnectStepDate = await db.DailyWellnessRecords
                .Where(x => x.Source == DailyWellnessRecord.GarminConnectApiSource && x.TotalSteps != null)
                .MaxAsync(x => (DateOnly?)x.CalendarDate, ct);
            return Results.Ok(new {
                measurements = measurements.Select(x => new { x.Kind, x.Count, x.FirstDate, x.LastDate,
                    LatestReadingUtc = DateTime.SpecifyKind(x.LatestReadingUtc, DateTimeKind.Utc) }),
                latestConnectStepDate,
                lastArchivedAtUtc = lastArchivedAtUtc.HasValue ? (DateTime?)DateTime.SpecifyKind(lastArchivedAtUtc.Value, DateTimeKind.Utc) : null
            });
        });
        app.MapGet("/api/wellness/heart-rate/day", async (DateOnly date, GarminDbContext db, CancellationToken ct) =>
        {
            var readings = await db.WatchMeasurements.AsNoTracking()
                .Where(x => x.Kind == "heart-rate" && x.CalendarDate == date).OrderBy(x => x.TimestampUtc)
                .Select(x => new { x.Id, x.TimestampUtc, x.TimestampLocal, HeartRateBpm = x.Value,
                    x.DeviceId, x.ArchiveId }).ToListAsync(ct);
            return Results.Ok(readings.Select(x => new { x.Id,
                TimestampUtc = DateTime.SpecifyKind(x.TimestampUtc, DateTimeKind.Utc), x.TimestampLocal,
                x.HeartRateBpm, x.DeviceId, x.ArchiveId }));
        });
        app.MapGet("/api/wellness/watch-files/{id:long}", async (long id, GarminDbContext db, CancellationToken ct) =>
        {
            var archive = await db.WatchFitArchives.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            return archive is null ? Results.NotFound() : Results.File(archive.SourceBytes,
                "application/octet-stream", $"{archive.Sha256}.fit");
        });
        app.MapGet("/api/wellness/watch-measurements", async (DateOnly start, DateOnly end, GarminDbContext db, CancellationToken ct) =>
        {
            if (end <= start || end.DayNumber - start.DayNumber > 31)
                return Results.BadRequest("Use an exclusive end after start, spanning at most 31 days.");
            return Results.Ok(await db.WatchMeasurements.AsNoTracking()
                .Where(x => x.CalendarDate >= start && x.CalendarDate < end).OrderBy(x => x.TimestampUtc).ToListAsync(ct));
        });
        app.MapGet("/api/wellness/heart-rate", async (DateTime start, DateTime end, GarminDbContext db, CancellationToken ct) =>
        {
            if (end <= start || end - start > TimeSpan.FromDays(31))
                return Results.BadRequest("Use an exclusive end after start, spanning at most 31 days (UTC).");
            return Results.Ok(await db.WatchMeasurements.AsNoTracking()
                .Where(x => x.Kind == "heart-rate" && x.TimestampUtc >= start && x.TimestampUtc < end)
                .OrderBy(x => x.TimestampUtc).Select(x => new { x.Id, x.TimestampUtc, x.TimestampLocal,
                    HeartRateBpm = x.Value, x.DeviceId, x.ArchiveId }).ToListAsync(ct));
        });
        app.MapGet("/api/wellness/daily", async (DateOnly start, DateOnly end, double? stepLength, GarminDbContext db, CancellationToken ct) =>
        {
            if (end <= start || end.DayNumber - start.DayNumber > 3660)
                return Results.BadRequest("Use an exclusive end after start, spanning at most ten years.");
            var exports = await db.DailyWellnessRecords.AsNoTracking().Where(x => x.CalendarDate >= start && x.CalendarDate < end).ToListAsync(ct);
            var watch = await db.WatchMeasurements.AsNoTracking().Where(x => x.CalendarDate >= start && x.CalendarDate < end
                && (x.Kind == "steps-counter" || x.Kind == "resting-heart-rate")).ToListAsync(ct);
            var length = stepLength ?? MovementCalculator.DefaultStepLength;
            if (!MovementCalculator.ValidStepLength(length)) return Results.BadRequest("stepLength must be between 0.2 and 1.5 metres.");
            var daily = WatchWellnessHistory.MergeDaily(exports, watch);
            var movement = (await MovementData.Load(db, start, end, length, ct, daily)).ToDictionary(x => x.CalendarDate);
            return Results.Ok(daily.Select(x => new { x.CalendarDate, x.TotalSteps, x.RestingHeartRateBpm,
                x.CurrentDayRestingHeartRateBpm, x.StepsSource, x.RestingHeartRateSource, x.CurrentDayRestingHeartRateSource,
                x.StepsPartial, x.StepCounterResets, x.ObservedThroughUtc, Movement = movement[x.CalendarDate] }));
        });
        app.MapPost("/api/wellness/import", async (
            WellnessImportRequest request, GarminDbContext db, CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.DirectoryPath)) return Results.BadRequest("Enter the DI_CONNECT directory from your Garmin export.");
            if (!await syncLock.WaitAsync(0, cancellationToken)) return Results.Conflict(new { message = "Another import or sync is already running." });
            try
            {
                var result = await GarminWellnessExportImporter.ImportAsync(request.DirectoryPath, db, cancellationToken);
                return Results.Ok(result);
            }
            catch (DirectoryNotFoundException) { return Results.Problem("Select the DI_CONNECT folder containing the Garmin export subfolders.", statusCode: 400); }
            catch (System.Text.Json.JsonException) { return Results.Problem("An export file contains invalid JSON. The import was not saved.", statusCode: 400); }
            catch (UnauthorizedAccessException) { return Results.Problem("The export folder cannot be read. Check its file permissions.", statusCode: 400); }
            catch (IOException ex) { return Results.Problem($"The export could not be read: {ex.Message}", statusCode: 400); }
            catch (ArgumentException) { return Results.Problem("Enter a valid DI_CONNECT folder path.", statusCode: 400); }
            finally { syncLock.Release(); }
        });

        app.MapGet("/api/wellness/status", async (GarminDbContext db, CancellationToken cancellationToken) =>
        {
            var sleepCount = await db.SleepRecords.CountAsync(cancellationToken);
            var daily = WatchWellnessHistory.MergeDaily(await db.DailyWellnessRecords.AsNoTracking().ToListAsync(cancellationToken),
                await db.WatchMeasurements.AsNoTracking().Where(x => x.Kind == "steps-counter" || x.Kind == "resting-heart-rate").ToListAsync(cancellationToken));
            var vo2 = WatchWellnessHistory.MergeVo2(await db.Vo2MaxRecords.AsNoTracking().ToListAsync(cancellationToken),
                await db.WatchMeasurements.AsNoTracking().Where(x => x.Kind == "vo2-max").ToListAsync(cancellationToken));
            var wellnessCount = daily.Count;
            var vo2Count = vo2.Count;
            return Results.Ok(new
            {
                sleepRecords = sleepCount,
                sleepFirstDate = sleepCount == 0 ? (DateOnly?)null : await db.SleepRecords.MinAsync(x => x.CalendarDate, cancellationToken),
                sleepLastDate = sleepCount == 0 ? (DateOnly?)null : await db.SleepRecords.MaxAsync(x => x.CalendarDate, cancellationToken),
                dailyWellnessRecords = wellnessCount,
                dailyWellnessNeedsUpdate = await db.DailyWellnessRecords.CountAsync(x => x.Source != DailyWellnessRecord.GarminConnectApiSource
                    && x.ImportVersion < GarminWellnessExportImporter.CurrentWellnessImportVersion, cancellationToken),
                connectStepsConfigured = File.Exists(GarminConnectSteps.KeyPath(db.Database.GetDbConnection().DataSource)),
                wellnessFirstDate = wellnessCount == 0 ? (DateOnly?)null : daily.Min(x => x.CalendarDate),
                wellnessLastDate = wellnessCount == 0 ? (DateOnly?)null : daily.Max(x => x.CalendarDate),
                vo2MaxRecords = vo2Count,
                vo2FirstDate = vo2Count == 0 ? (DateOnly?)null : vo2.Min(x => x.CalendarDate),
                vo2LastDate = vo2Count == 0 ? (DateOnly?)null : vo2.Max(x => x.CalendarDate)
            });
        });
    }
}
