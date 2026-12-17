using Garmin.Data;
using Garmin.Data.Analysis;
using Garmin.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Garmin.Api.Endpoints;

internal static class MovementData
{
    public static async Task<IReadOnlyList<MovementDay>> Load(GarminDbContext db, DateOnly start, DateOnly end,
        double stepLength, CancellationToken ct, IReadOnlyList<DailyWatchHistory>? daily = null)
    {
        daily ??= WatchWellnessHistory.MergeDaily(
            await db.DailyWellnessRecords.AsNoTracking().Where(x => x.CalendarDate >= start && x.CalendarDate < end).ToListAsync(ct),
            await db.WatchMeasurements.AsNoTracking().Where(x => x.CalendarDate >= start && x.CalendarDate < end
                && x.Kind == "steps-counter").ToListAsync(ct));
        var activities = await db.Activities.AsNoTracking()
            .Where(x => x.ActivityType == "running" || x.ActivityType == "walking" || x.ActivityType == "casual_walking" || x.Sport == 1 || x.Sport == 11)
            .Select(x => new Activity { SourceKind = "", SourceSha256 = "", OriginalFileName = "", ActivityType = x.ActivityType,
                Sport = x.Sport, StartedAtLocal = x.StartedAtLocal, StartedAtUtc = x.StartedAtUtc,
                ElapsedTimeSeconds = x.ElapsedTimeSeconds, DistanceMeters = x.DistanceMeters, Steps = x.Steps }).ToListAsync(ct);
        return MovementCalculator.Calculate(start, end, daily, activities, stepLength, TimeZoneInfo.Local);
    }
}
