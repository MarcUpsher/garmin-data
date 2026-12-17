using Garmin.Data.Analysis;
using Garmin.Data.Entities;

internal static class MovementChecks
{
    public static void Run()
    {
        var date = new DateOnly(2026, 11, 10);
        DailyWatchHistory Day(int? steps = 10000, bool partial = false) => new(date, steps, null, null, "WatchFIT", null, null, partial, 0, null);
        Activity Run(int? steps = 4000, double? distance = 5000, DateTime? start = null, double? duration = 1800) => new()
        {
            SourceKind = "FIT", SourceSha256 = "", OriginalFileName = "", ActivityType = "running", Steps = steps,
            DistanceMeters = distance, StartedAtLocal = start ?? date.ToDateTime(new TimeOnly(10, 0)), ElapsedTimeSeconds = duration
        };
        MovementDay Calculate(DailyWatchHistory? day = null, params Activity[] activities) => MovementCalculator.Calculate(
            date, date.AddDays(1), [day ?? Day()], activities, .75, TimeZoneInfo.Utc).Single();
        void Check(bool valid, string message) { if (!valid) throw new Exception(message); Console.WriteLine($"PASS {message}"); }
        Check(Calculate().EstimatedKm == 7.5 && Calculate().Method == "walking-estimate", "Walking-only steps use the chosen step length");
        var mixed = Calculate(Day(), Run());
        Check(mixed.EstimatedKm == 9.5 && mixed.RecordedKm == 5 && mixed.EstimatedWalkingKm == 4.5,
            "Recorded run distance replaces activity steps without double counting");
        Check(Calculate(Day(0)).EstimatedKm == 0 && Calculate(Day(null)).EstimatedKm is null,
            "Zero steps and missing daily steps remain distinct");
        foreach (var activity in new[] { Run(null), Run(11000), Run(distance: null), Run(duration: null) })
            Check(Calculate(Day(), activity).Method == "steps-only" && Calculate(Day(), activity).EstimatedKm == 7.5,
                "Unreconciled activity falls back to the whole-day step estimate");
        Check(Calculate(Day(partial: true), Run()).Method == "steps-only" && Calculate(Day(partial: true)).Partial,
            "Partial days preserve coverage and do not combine incomplete steps with activity distance");
        var crossing = Run(start: date.ToDateTime(new TimeOnly(23, 50)));
        var midnight = MovementCalculator.Calculate(date, date.AddDays(2), [Day(), Day() with { CalendarDate = date.AddDays(1) }], [crossing], .75, TimeZoneInfo.Utc);
        Check(midnight.All(x => x.Method == "steps-only"), "Midnight-crossing activities fall back on both affected days");
        Check(Calculate(Day(), Run(), Run()).Method == "steps-only", "Overlapping activity imports cannot double count recorded distance");
        var endAtMidnight = Run(start: date.ToDateTime(new TimeOnly(23, 30)));
        Check(Calculate(Day(), endAtMidnight).Method == "combined", "An activity ending exactly at midnight belongs to its preceding day");
        var utc = Run(); utc.StartedAtLocal = null; utc.StartedAtUtc = new DateTime(2026, 11, 9, 23, 30, 0, DateTimeKind.Utc);
        var zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(2), "test", "test");
        Check(MovementCalculator.Calculate(date, date.AddDays(1), [Day()], [utc], .75, zone).Single().Method == "combined",
            "UTC activities are assigned using the configured local time zone");
        var hidden = Run(); hidden.IsHidden = true;
        Check(Calculate(Day(), hidden).EstimatedKm == mixed.EstimatedKm, "Hidden activities still reconcile with daily steps");
        var cycle = Run(); cycle.ActivityType = "cycling";
        Check(Calculate(Day(), cycle).EstimatedKm == 7.5, "Cycling distance is excluded from distance on foot");
        Check(MovementCalculator.Calculate(date, date.AddDays(1), [Day()], [], .8, TimeZoneInfo.Utc).Single().EstimatedKm == 8,
            "Changing walking step length recalculates historical estimates");
        var days = new[] { Calculate(), Calculate(Day(partial: true)) with { CalendarDate = date.AddDays(1) },
            Calculate(Day(null)) with { CalendarDate = date.AddDays(2) } };
        var bucket = MovementCalculator.Buckets(days, date, date.AddDays(3), "month").Single();
        Check(bucket.EstimatedKm == 15 && bucket.CompleteDays == 1 && bucket.PartialDays == 1 && bucket.MissingDays == 1,
            "Period totals sum collected days and report complete, partial and missing coverage");
        var missing = MovementCalculator.Buckets([Calculate(Day(null))], date, date.AddDays(1), "week").Single();
        Check(missing.EstimatedKm is null && missing.TotalSteps is null, "Entirely missing periods stay blank");
        Check(!MovementCalculator.ValidStepLength(double.NaN) && !MovementCalculator.ValidStepLength(0), "Invalid step lengths are rejected");
    }
}
