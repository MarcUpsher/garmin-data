using System.Security.Cryptography;
using Dynastream.Fit;
using Garmin.Data;
using Garmin.Data.Entities;
using Garmin.Data.Importing;
using Microsoft.EntityFrameworkCore;
using Activity = Garmin.Data.Entities.Activity;

internal static class ActivityStepsChecks
{
    public static async Task Run(string temp)
    {
        uint serial = 0;
        byte[] Fixture(Sport sport, uint? cycles, bool multiple = false)
        {
            using var stream = new MemoryStream();
            var encoder = new Encode(ProtocolVersion.V20); encoder.Open(stream);
            var id = new FileIdMesg(); id.SetType(Dynastream.Fit.File.Activity); id.SetSerialNumber(++serial); encoder.Write(id);
            var session = new SessionMesg(); session.SetSport(sport);
            if (cycles.HasValue) session.SetTotalCycles(cycles.Value);
            encoder.Write(session);
            if (multiple) { session.SetTotalCycles(999); encoder.Write(session); }
            encoder.Close(); return stream.ToArray();
        }
        void Require(bool condition, string description)
        {
            if (!condition) throw new Exception(description);
            Console.WriteLine($"PASS {description}");
        }
        foreach (var sport in new[] { Sport.Running, Sport.Walking })
            Require(FitActivityDecoder.Decode("test.fit", Fixture(sport, 1234), "test").Steps == 2468,
                $"{sport} FIT gait cycles convert to two steps each");
        Require(FitActivityDecoder.Decode("test.fit", Fixture(Sport.Cycling, 1234), "test").Steps is null,
            "Cycling revolutions never become steps");
        Require(FitActivityDecoder.Decode("test.fit", Fixture(Sport.Running, null), "test").Steps is null
            && FitActivityDecoder.Decode("test.fit", Fixture(Sport.Running, uint.MaxValue - 1), "test").Steps is null,
            "Absent and overflowing step totals remain missing");
        Require(FitActivityDecoder.Decode("test.fit", Fixture(Sport.Running, 0), "test").Steps == 0
            && FitActivityDecoder.Decode("test.fit", Fixture(Sport.Running, 100, true), "test").Steps == 200,
            "Zero is retained and steps follow the same first session as activity distance");
        await using var db = new GarminDbContext(new DbContextOptionsBuilder<GarminDbContext>()
            .UseSqlite($"Data Source={Path.Combine(temp, "steps.db")}").Options);
        await db.Database.MigrateAsync();
        Activity Add(string key, int? steps, bool evidence = false, bool corrupt = false)
        {
            var bytes = Fixture(Sport.Walking, 100);
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var activity = new Activity { SourceKind = "FIT", SourceSha256 = key, FitSha256 = hash,
                OriginalFileName = "walk.fit", Sport = 11, Steps = steps, DistanceMeters = 123, IsHidden = true };
            if (evidence) activity.SourceEvidence.Add(new ActivitySourceEvidence { SourceFormat = "FIT",
                SourceSha256 = corrupt ? "wrong" : hash, SourceBytes = bytes, OriginalFileName = "walk.fit" });
            else activity.SourceFile = new ActivitySourceFile { SourceFormat = "FIT", SourceBytes = bytes };
            db.Activities.Add(activity); return activity;
        }
        var primary = Add("primary", null); var linked = Add("linked", null, true);
        var preserved = Add("preserved", 555); var corrupt = Add("corrupt", null, true, true);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var preview = await ActivityStepsBackfill.RunAsync(db, false);
        Require(preview.Updated == 2 && preview.Errors.Count == 1
            && await db.Activities.CountAsync(x => x.Steps == null) == 3, "Dry run reads both stored FIT sources without writing");
        var applied = await ActivityStepsBackfill.RunAsync(db, true);
        var rows = await db.Activities.AsNoTracking().ToDictionaryAsync(x => x.SourceSha256);
        Require(applied.Updated == 2 && rows["primary"].Steps == 200 && rows["linked"].Steps == 200
            && rows["preserved"].Steps == 555 && rows["corrupt"].Steps is null
            && rows.Values.All(x => x.IsHidden && x.DistanceMeters == 123),
            "Backfill fills gaps, preserves existing summaries and skips corrupt evidence");
        Require((await ActivityStepsBackfill.RunAsync(db, true)).Updated == 0, "Step backfill is repeatable");
    }
}
