using Dynastream.Fit;
using Garmin.Data.Entities;
using FitDateTime = Dynastream.Fit.DateTime;
using DateTime = System.DateTime;

namespace Garmin.Data.Importing;

public sealed record DecodedWellness(string DeviceId, IReadOnlyList<WatchMeasurement> Measurements);

/// <summary>Only documented FIT fields are interpreted. Other messages remain in the archive.</summary>
public static class FitWellnessDecoder
{
    public const int Version = 1;
    public static DecodedWellness Decode(byte[] bytes)
    {
        var samples = new List<WatchMeasurement>();
        string? device = null;
        uint? clock = null;
        long? offset = null;
        var decoder = new Decode();
        decoder.MesgEvent += (_, e) =>
        {
            var m = e.mesg;
            if (m.Num == MesgNum.FileId)
                device = new FileIdMesg(m).GetSerialNumber()?.ToString();
            if (m.Num == MesgNum.MonitoringInfo)
            {
                var info = new MonitoringInfoMesg(m);
                if (info.GetTimestamp() is { } anchor) clock = anchor.GetTimeStamp();
                if (info.GetTimestamp() is { } utc && info.GetLocalTimestamp() is { } local)
                    offset = (long)local - utc.GetTimeStamp();
            }
            // Monitoring has its own clock: other message types can precede older monitoring windows.
            uint? time = m.GetField(253)?.GetValue() is { } full ? Convert.ToUInt32(full) : null;
            if (m.Num == MesgNum.Monitoring && time.HasValue) clock = time;
            if (m.Num == MesgNum.Monitoring)
            {
                var monitoring = new MonitoringMesg(m);
                if (!time.HasValue && monitoring.GetTimestamp16() is { } low)
                {
                    if (clock is null) throw new InvalidDataException("Monitoring timestamp_16 has no full timestamp anchor.");
                    time = ExpandTimestamp(clock.Value, low);
                    clock = time;
                }
                if (time is not { } timestamp) return;
                if (monitoring.GetHeartRate() is > 0 and < 255)
                    Add("heart-rate", "", timestamp, monitoring.GetHeartRate()!.Value);
                // The SDK steps subfield applies to walking/running; cycles use a scale of 2.
                if (monitoring.GetActivityType() is ActivityType.Walking or ActivityType.Running
                    && monitoring.GetSteps() is { } steps)
                    Add("steps-counter", ((byte)monitoring.GetActivityType()!.Value).ToString(), timestamp, steps, dayEnd: monitoring.GetDurationMin() == 1440);
            }
            else if (m.Num == MesgNum.MonitoringHrData && time is { } timestamp)
            {
                var hr = new MonitoringHrDataMesg(m);
                if (hr.GetRestingHeartRate() is > 0 and < 255 || hr.GetCurrentDayRestingHeartRate() is > 0 and < 255)
                    Add("resting-heart-rate", "", timestamp,
                        hr.GetRestingHeartRate() is > 0 and < 255 ? hr.GetRestingHeartRate()!.Value : 0,
                        hr.GetCurrentDayRestingHeartRate() is > 0 and < 255 ? hr.GetCurrentDayRestingHeartRate() : null);
            }
            else if (m.Num == MesgNum.MaxMetData)
            {
                var met = new MaxMetDataMesg(m);
                if (met.GetUpdateTime() is { } updated && met.GetVo2Max() is > 0 and < 150)
                    Add("vo2-max", met.GetSport()?.ToString().ToUpperInvariant() ?? "UNKNOWN",
                        updated.GetTimeStamp(), met.GetVo2Max()!.Value);
            }
        };
        using var stream = new MemoryStream(bytes, writable: false);
        if (!decoder.IsFIT(stream)) throw new InvalidDataException("Not a FIT file.");
        stream.Position = 0;
        if (!decoder.CheckIntegrity(stream)) throw new InvalidDataException("FIT integrity check failed; retry after the watch finishes writing.");
        stream.Position = 0;
        decoder.Read(stream);
        if (device is null) throw new InvalidDataException("FIT file has no device serial number.");
        foreach (var sample in samples) sample.DeviceId = device;
        return new(device, samples);

        void Add(string kind, string channel, uint seconds, double value, double? secondary = null, bool dayEnd = false)
        {
            var utc = DateTime.SpecifyKind(new FitDateTime(seconds).GetDateTime(), DateTimeKind.Utc);
            // Metrics have no local timestamp; use UTC date rather than the server's timezone.
            var local = DateTime.SpecifyKind(utc.AddSeconds(offset ?? 0), DateTimeKind.Unspecified);
            samples.Add(new WatchMeasurement { DeviceId = "", Kind = kind, Channel = channel,
                TimestampUtc = utc, TimestampLocal = local, CalendarDate = DateOnly.FromDateTime(dayEnd || (kind == "resting-heart-rate" && local.TimeOfDay == TimeSpan.Zero) ? local.AddTicks(-1) : local),
                IsDayEnd = dayEnd, Value = value, SecondaryValue = secondary });
        }
    }

    public static uint ExpandTimestamp(uint anchor, ushort low)
    {
        var result = (anchor & 0xffff0000) | low;
        return result < anchor ? checked(result + 65536) : result;
    }
}
