using Garmin.Data.Analysis;
using Garmin.Data.Entities;

internal static class RunningEfficiencyQualityChecks
{
    private static readonly DateTime Started = new(2031, 5, 1, 12, 0, 0, DateTimeKind.Utc);

    public static void Run()
    {
        Require(Warning(DropAndRebound) is { Length: > 0 },
            "A sustained mid-run HR drop and sharp rebound at steady pace raises an advisory warning");
        Require(Warning(t => (int)Math.Round(118 + .027 * t)) is null,
            "Ordinary warm-up and gradual drift do not raise a warning");
        Require(Warning(t => t < 620 ? 140 : DropAndRebound(t)) is null,
            "Low opening readings alone do not establish a mid-run drop");
        Require(Warning(DropAndRebound, t => 3 * t + .45 * Math.Max(0, t - 1060)) is null,
            "A change to a faster pace explains the higher HR");
        Require(Warning(t => t is >= 1060 and < 1120 ? null : DropAndRebound(t)) is null,
            "Missing HR samples across the transition do not establish a rebound");
        Require(Warning(t => t is >= 1085 and < 1115 ? 182 : t >= 620 ? 140 : 155) is null,
            "A brief spike does not establish a sustained recovery");
    }

    private static int? DropAndRebound(int seconds) => seconds switch
    {
        < 600 => 155,
        < 1060 => 139,
        < 1120 => 139 + (seconds - 1060) * 34 / 60,
        _ => 173
    };

    private static string? Warning(Func<int, int?> heartRate, Func<int, double>? distance = null)
    {
        const int duration = 1800;
        distance ??= t => 3d * t;
        var activity = new Activity
        {
            Id = 101, ActivityType = "running", StartedAtUtc = Started, OriginalFileName = "fixture",
            SourceKind = "FIT", SourceSha256 = "fixture", DistanceMeters = distance(duration),
            TimerTimeSeconds = duration, ElapsedTimeSeconds = duration
        };
        var records = Enumerable.Range(0, duration / 5 + 1).Select(i =>
        {
            var time = 5 * i;
            return new ActivityRecord
            {
                RecordNumber = i, TimestampUtc = Started.AddSeconds(time), DistanceMeters = distance(time),
                LatitudeDegrees = 51.5, LongitudeDegrees = -.1 + distance(time) / 70000,
                HeartRateBpm = heartRate(time)
            };
        }).ToArray();
        var day = DateOnly.FromDateTime(Started);
        var resting = Enumerable.Range(1, 28).ToDictionary(ago => day.AddDays(-ago), _ => 45);
        var run = RunningEfficiencyPreparation.Prepare(activity, records, resting);
        Require(run.Run is not null, $"Expected a valid activity fixture, got {run.Reason}");
        return RunningEfficiencyQuality.HeartRateWarning(run.Run!, Started, records);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
