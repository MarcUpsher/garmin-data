using Garmin.Data;
using Garmin.Data.Analysis;
using Garmin.Data.Entities;
using Garmin.Data.Importing;
using Microsoft.EntityFrameworkCore;
using Dynastream.Fit;
using DateTime = System.DateTime;
using File = System.IO.File;

internal static class WatchWellnessChecks
{
    public static async Task Run(string temp, GarminDbContext db)
    {
        Require(FitWellnessDecoder.ExpandTimestamp(0x1234fff0, 0x0010) == 0x12350010,
            "16-bit monitoring clock rolls over correctly");
        var root = Path.Combine(temp, "wellness-watch");
        Directory.CreateDirectory(Path.Combine(root, "Monitor"));
        Directory.CreateDirectory(Path.Combine(root, "Metrics"));
        var closing = FitWellnessDecoder.Decode(Fixture(200, closeDay: true)).Measurements.Single(x => x.IsDayEnd);
        Require(closing.CalendarDate == new DateOnly(2026, 1, 2)
            && closing.TimestampUtc == new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc),
            "Midnight closing counters belong to the preceding local calendar day");
        var path = Path.Combine(root, "Monitor", "day.FIT");
        await File.WriteAllBytesAsync(path, Fixture(200));
        var first = await FitWellnessImporter.ImportAsync(root, db);
        Require(first.Failed == 0 && first.Archived == 1, "Monitoring FIT parses and archives");
        var rows = await db.WatchMeasurements.ToListAsync();
        var heart = rows.Single(x => x.Kind == "heart-rate");
        Require(heart.Value == 62 && heart.TimestampUtc == new DateTime(2026, 1, 2, 0, 1, 0, DateTimeKind.Utc),
            "Monitoring timestamps ignore later timestamps in unrelated messages");
        var day = WatchWellnessHistory.MergeDaily([], rows).Single();
        Require(day.TotalSteps == 350 && day.StepCounterResets == 1 && day.StepsPartial
            && day.RestingHeartRateBpm == 45 && day.CurrentDayRestingHeartRateBpm == 47,
            "Separate walking/running counters, reset and both resting HR fields survive");
        var again = await FitWellnessImporter.ImportAsync(root, db);
        Require(again.Skipped == 1 && again.Archived == 0 && await db.WatchMeasurements.CountAsync() == rows.Count,
            "Repeat sync creates no duplicate measurements or archives");
        var bluetoothRoot = Path.Combine(temp, "bluetooth-monitor");
        var bluetoothMonitor = Directory.CreateDirectory(Path.Combine(bluetoothRoot, "Monitor"));
        File.Copy(path, Path.Combine(bluetoothMonitor.FullName, "monitor-over-bluetooth.fit"));
        var bluetooth = await FitWellnessImporter.ImportBluetoothAsync(bluetoothRoot, db);
        Require(bluetooth.Skipped == 1 && bluetooth.Archived == 0 && await db.WatchMeasurements.CountAsync() == rows.Count,
            "Bluetooth reuses an identical FIT already archived over USB");
        // Same path, length and mtime: the content hash must still detect changes.
        var stamp = File.GetLastWriteTimeUtc(path);
        await File.WriteAllBytesAsync(path, Fixture(220)); File.SetLastWriteTimeUtc(path, stamp);
        var changed = await FitWellnessImporter.ImportAsync(root, db);
        Require(changed.Archived == 1 && changed.Failed == 0 && await db.WatchFitArchives.CountAsync() == 2
            && await db.WatchMeasurements.CountAsync() == rows.Count,
            "Changed bytes retain both originals and update logical samples without duplicates");
        db.ChangeTracker.Clear(); rows = await db.WatchMeasurements.ToListAsync();
        var export = new DailyWellnessRecord { SourceRecordHash = "history", SourceFileName = "history.json",
            CalendarDate = day.CalendarDate, TotalSteps = 5000, RestingHeartRateBpm = 44 };
        var merged = WatchWellnessHistory.MergeDaily([export], rows).Single();
        Require(merged.TotalSteps == 5000 && merged.RestingHeartRateBpm == 44
            && merged.CurrentDayRestingHeartRateBpm == 47 && !merged.StepsPartial
            && merged.RestingHeartRateSource == "GarminConnectExport" && merged.CurrentDayRestingHeartRateSource == "WatchFIT",
            "Connect summaries win per metric; USB fills missing values");
        var vo2 = rows.Single(x => x.Kind == "vo2-max");
        var vo2Export = new Vo2MaxRecord { SourceRecordHash = "vo2", SourceFileName = "metrics.json",
            CalendarDate = vo2.CalendarDate, Sport = "RUNNING", Vo2MaxValue = 48 };
        Require(WatchWellnessHistory.MergeVo2([vo2Export], rows).Single().Vo2MaxValue == 48,
            "VO2 history reconciliation works regardless of import order");
        var midnight = new WatchMeasurement { DeviceId = "1", Kind = "steps-counter", Channel = "6",
            CalendarDate = day.CalendarDate, TimestampUtc = heart.TimestampUtc.AddDays(1), IsDayEnd = true, Value = 300 };
        Require(!WatchWellnessHistory.MergeDaily([], rows.Append(midnight)).Single().StepsPartial,
            "Closing summary marks a day complete");
        await File.WriteAllBytesAsync(Path.Combine(root, "Metrics", "bad.fit"), [1,2,3]);
        var bad = await FitWellnessImporter.ImportAsync(root, db);
        Require(bad.Failed == 1 && bad.Skipped == 1 && await db.WatchFitArchives.CountAsync() == 3,
            "Malformed files are archived and isolated from successful files");
        await db.WatchMeasurements.ExecuteDeleteAsync(); await db.WatchFitArchives.ExecuteDeleteAsync();
        db.ChangeTracker.Clear();
    }

    private static byte[] Fixture(uint running, bool closeDay = false)
    {
        using var stream = new MemoryStream();
        var encoder = new Encode(ProtocolVersion.V20); encoder.Open(stream);
        var id = new FileIdMesg(); id.SetType(Dynastream.Fit.File.MonitoringB); id.SetSerialNumber(123); encoder.Write(id);
        var timestamp = new Dynastream.Fit.DateTime(new DateTime(2026,1,2,0,0,0,DateTimeKind.Utc)).GetTimeStamp();
        var info = new MonitoringInfoMesg(); info.SetTimestamp(new Dynastream.Fit.DateTime(timestamp));
        info.SetLocalTimestamp(timestamp); encoder.Write(info);
        void Counter(uint at, ActivityType type, uint steps)
        {
            var m = new MonitoringMesg(); m.SetTimestamp(new Dynastream.Fit.DateTime(at)); m.SetActivityType(type);
            m.SetSteps(steps); encoder.Write(m);
        }
        Counter(timestamp, ActivityType.Walking, 100); Counter(timestamp, ActivityType.Running, running);
        Counter(timestamp+10, ActivityType.Walking, 10); // device reset
        Counter(timestamp+20, ActivityType.Walking, 50);
        // Anchor near a low-16 wrap; an unrelated stream may have a later timestamp.
        var anchor = new MonitoringMesg(); anchor.SetTimestamp(new Dynastream.Fit.DateTime(timestamp+30)); encoder.Write(anchor);
        var other = new RecordMesg(); other.SetTimestamp(new Dynastream.Fit.DateTime(timestamp+90)); encoder.Write(other);
        var hr = new MonitoringMesg(); hr.SetTimestamp16((ushort)((timestamp+60)&0xffff)); hr.SetHeartRate(62); encoder.Write(hr);
        var resting = new MonitoringHrDataMesg(); resting.SetTimestamp(new Dynastream.Fit.DateTime(timestamp+120));
        resting.SetRestingHeartRate(45); resting.SetCurrentDayRestingHeartRate(47); encoder.Write(resting);
        var met = new MaxMetDataMesg(); met.SetUpdateTime(new Dynastream.Fit.DateTime(timestamp+180));
        met.SetVo2Max(49); met.SetSport(Sport.Running); encoder.Write(met);
        if (closeDay)
        {
            var close = new MonitoringMesg(); close.SetTimestamp(new Dynastream.Fit.DateTime(timestamp + 86400));
            close.SetActivityType(ActivityType.Walking); close.SetSteps(999); close.SetDurationMin(1440); encoder.Write(close);
        }
        encoder.Close(); return stream.ToArray();
    }
    private static void Require(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }
}
