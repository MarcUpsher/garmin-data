using Garmin.Data.Entities;

namespace Garmin.Data.Analysis;

public sealed record MovementDay(DateOnly CalendarDate, int? TotalSteps, bool Partial,
    double? EstimatedKm, double RecordedKm, double? EstimatedWalkingKm, string Method, string? Reason);
public sealed record MovementBucket(DateOnly StartDate, DateOnly EndDate, string Label,
    double? EstimatedKm, long? TotalSteps, double RecordedKm, double? EstimatedWalkingKm,
    int CompleteDays, int PartialDays, int MissingDays, int StepOnlyDays);

public static class MovementCalculator
{
    public const double DefaultStepLength = .75;
    public static bool ValidStepLength(double value) => double.IsFinite(value) && value >= .2 && value <= 1.5;

    public static IReadOnlyList<MovementDay> Calculate(DateOnly start, DateOnly end,
        IEnumerable<DailyWatchHistory> history, IEnumerable<Activity> activities, double stepLength, TimeZoneInfo zone)
    {
        if (!ValidStepLength(stepLength)) throw new ArgumentOutOfRangeException(nameof(stepLength));
        var days = history.ToDictionary(x => x.CalendarDate);
        var foot = activities.Where(x => x.ActivityType is "running" or "walking" or "casual_walking"
            || x.Sport is 1 or 11).ToArray();
        // Include hidden activities: hiding a library row does not remove steps from daily totals.
        var windows = foot.Select(x =>
        {
            var local = x.StartedAtLocal ?? (x.StartedAtUtc is { } utc
                ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone) : (DateTime?)null);
            var duration = x.ElapsedTimeSeconds;
            var validDuration = duration.HasValue && double.IsFinite(duration.Value) && duration >= 0 && duration <= 7 * 86400;
            var last = local.HasValue && validDuration ? local.Value.AddSeconds(duration!.Value) : local;
            return new { Activity = x, Start = local, End = last, ValidDuration = validDuration };
        }).ToArray();
        var result = new List<MovementDay>();
        for (var date = start; date < end; date = date.AddDays(1))
        {
            var daily = days.GetValueOrDefault(date);
            if (daily?.TotalSteps is not { } steps || steps < 0)
            {
                result.Add(new(date, null, false, null, 0, null, "missing", "No daily step total.")); continue;
            }
            var matches = windows.Where(x => x.Start is null || (DateOnly.FromDateTime(x.Start.Value) <= date
                && DateOnly.FromDateTime(x.End!.Value.AddTicks(x.End > x.Start ? -1 : 0)) >= date)).ToArray();
            string? reason = null;
            if (matches.Any(x => x.Start is null)) reason = "An activity has no date.";
            else if (matches.Any(x => !x.ValidDuration)) reason = "An activity has no usable elapsed duration.";
            else if (matches.Any(x => DateOnly.FromDateTime(x.Start!.Value) != date
                || DateOnly.FromDateTime(x.End!.Value.AddTicks(x.End > x.Start ? -1 : 0)) != date))
                reason = "An activity crosses midnight.";
            else if (daily.StepsPartial && matches.Length > 0) reason = "The daily step total is still partial.";
            else if (matches.Any(x => x.Activity.Steps is null or < 0 || x.Activity.DistanceMeters is null or < 0
                || !double.IsFinite(x.Activity.DistanceMeters.Value))) reason = "An activity is missing steps or distance.";
            var ordered = matches.OrderBy(x => x.Start).ToArray();
            if (reason is null && ordered.Zip(ordered.Skip(1)).Any(x => x.First.End > x.Second.Start))
                reason = "Recorded activities overlap.";
            var activitySteps = matches.Sum(x => (long)(x.Activity.Steps ?? 0));
            if (reason is null && activitySteps > steps) reason = "Activity steps exceed the daily total.";
            if (reason is not null)
                result.Add(new(date, steps, daily.StepsPartial, steps * stepLength / 1000, 0, null, "steps-only", reason));
            else
            {
                var recorded = matches.Sum(x => x.Activity.DistanceMeters!.Value) / 1000;
                var walking = (steps - activitySteps) * stepLength / 1000;
                result.Add(new(date, steps, daily.StepsPartial, recorded + walking, recorded, walking,
                    matches.Length > 0 ? "combined" : "walking-estimate", null));
            }
        }
        return result;
    }

    public static IReadOnlyList<MovementBucket> Buckets(IReadOnlyList<MovementDay> days, DateOnly start, DateOnly end, string bucket)
    {
        var result = new List<MovementBucket>();
        var cursor = bucket == "week" ? start.AddDays(-(((int)start.DayOfWeek + 6) % 7)) : new DateOnly(start.Year, start.Month, 1);
        while (cursor < end)
        {
            var next = bucket == "week" ? cursor.AddDays(7) : cursor.AddMonths(1);
            var from = cursor < start ? start : cursor; var to = next > end ? end : next;
            var rows = days.Where(x => x.CalendarDate >= from && x.CalendarDate < to).ToArray();
            var measured = rows.Where(x => x.EstimatedKm.HasValue).ToArray();
            result.Add(new(from, to, bucket == "week" ? $"Week of {cursor:dd MMM yyyy}" : cursor.ToString("yyyy-MM"),
                measured.Length == 0 ? null : measured.Sum(x => x.EstimatedKm!.Value),
                measured.Length == 0 ? null : measured.Sum(x => (long)x.TotalSteps!.Value), measured.Sum(x => x.RecordedKm),
                measured.Any(x => x.EstimatedWalkingKm.HasValue) ? measured.Sum(x => x.EstimatedWalkingKm ?? 0) : null,
                measured.Count(x => !x.Partial), measured.Count(x => x.Partial), rows.Length - measured.Length,
                measured.Count(x => x.Method == "steps-only")));
            cursor = next;
        }
        return result;
    }
}
