using Garmin.Data.Entities;

namespace Garmin.Data.Analysis;

public sealed record DailyWatchHistory(DateOnly CalendarDate, int? TotalSteps, int? RestingHeartRateBpm,
    int? CurrentDayRestingHeartRateBpm, string? StepsSource, string? RestingHeartRateSource, string? CurrentDayRestingHeartRateSource,
    bool StepsPartial, int StepCounterResets, DateTime? ObservedThroughUtc);

public static class WatchWellnessHistory
{
    /// <summary>Connect's daily summary wins per measurement. USB fills gaps, never adds to Connect totals.</summary>
    public static IReadOnlyList<DailyWatchHistory> MergeDaily(IEnumerable<DailyWellnessRecord> exports,
        IEnumerable<WatchMeasurement> watch)
    {
        var exportDays = exports.GroupBy(x => x.CalendarDate).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.Id).ToArray());
        var watchDays = watch.GroupBy(x => x.CalendarDate).ToDictionary(g => g.Key, g => g.ToArray());
        var today = DateOnly.FromDateTime(DateTime.Today);
        return exportDays.Keys.Union(watchDays.Keys).Order().Select(date =>
        {
            var summaries = exportDays.GetValueOrDefault(date) ?? [];
            var samples = watchDays.GetValueOrDefault(date) ?? [];
            // Multiple devices are independent: choose the most recently observed device, never sum devices.
            var counters = samples.Where(x => x.Kind == "steps-counter").GroupBy(x => x.DeviceId)
                .OrderByDescending(g => g.Max(x => x.TimestampUtc)).ThenBy(g => g.Key).FirstOrDefault()?.ToArray() ?? [];
            var total = 0d; var resets = 0;
            foreach (var channel in counters.GroupBy(x => x.Channel))
            {
                double? previous = null;
                foreach (var sample in channel.OrderBy(x => x.TimestampUtc).ThenBy(x => x.Id))
                {
                    if (previous is null) total += sample.Value;
                    else if (sample.Value < previous.Value) { total += sample.Value; resets++; }
                    else total += sample.Value - previous.Value;
                    previous = sample.Value;
                }
            }
            var hr = samples.Where(x => x.Kind == "resting-heart-rate").OrderByDescending(x => x.TimestampUtc).ThenByDescending(x => x.Id).FirstOrDefault();
            var exportSteps = summaries.FirstOrDefault(x => x.Source != DailyWellnessRecord.GarminConnectApiSource && x.TotalSteps.HasValue)?.TotalSteps;
            var connectSteps = summaries.FirstOrDefault(x => x.Source == DailyWellnessRecord.GarminConnectApiSource)?.TotalSteps;
            // Today's phone sync can lag the USB reading. Keep the higher observed total without combining them.
            var useConnectSteps = connectSteps.HasValue && (date != today || counters.Length == 0 || connectSteps.Value >= total);
            var exportHr = summaries.FirstOrDefault(x => x.RestingHeartRateBpm.HasValue)?.RestingHeartRateBpm;
            var exportCurrent = summaries.FirstOrDefault(x => x.CurrentDayRestingHeartRateBpm.HasValue)?.CurrentDayRestingHeartRateBpm;
            return new DailyWatchHistory(date, exportSteps ?? (useConnectSteps ? connectSteps : counters.Length > 0 ? checked((int)total) : null),
                exportHr ?? (hr?.Value > 0 ? (int)hr.Value : null), exportCurrent ?? (hr?.SecondaryValue is { } v ? (int)v : null),
                exportSteps.HasValue ? "GarminConnectExport" : useConnectSteps ? DailyWellnessRecord.GarminConnectApiSource : counters.Length > 0 ? "WatchFIT" : null,
                exportHr.HasValue ? "GarminConnectExport" : hr?.Value > 0 ? "WatchFIT" : null,
                exportCurrent.HasValue ? "GarminConnectExport" : hr?.SecondaryValue is not null ? "WatchFIT" : null,
                !exportSteps.HasValue && (useConnectSteps ? date == today : counters.Length > 0 && !counters.Any(x => x.IsDayEnd)), resets,
                counters.Length == 0 ? null : DateTime.SpecifyKind(counters.Max(x => x.TimestampUtc), DateTimeKind.Utc));
        }).ToArray();
    }

    public static IReadOnlyList<Vo2MaxRecord> MergeVo2(IEnumerable<Vo2MaxRecord> exports, IEnumerable<WatchMeasurement> watch)
    {
        var existing = exports.ToArray();
        // An export may lack sport; treat that as covering the day rather than making a second conflicting point.
        return existing.Concat(watch.Where(x => x.Kind == "vo2-max"
            && !existing.Any(e => e.CalendarDate == x.CalendarDate
                && (string.IsNullOrEmpty(e.Sport) || string.Equals(e.Sport, x.Channel, StringComparison.OrdinalIgnoreCase))))
            .GroupBy(x => new { x.CalendarDate, x.Channel }).Select(g => g.OrderByDescending(x => x.TimestampUtc).First())
            .Select(x => new Vo2MaxRecord { Id = -x.Id, SourceRecordHash = "", SourceFileName = "WatchFIT",
                CalendarDate = x.CalendarDate, Sport = x.Channel, DeviceId = x.DeviceId,
                UpdatedAtUtc = x.TimestampUtc, Vo2MaxValue = x.Value }))
            .OrderBy(x => x.CalendarDate).ThenBy(x => x.Sport).ToArray();
    }
}
