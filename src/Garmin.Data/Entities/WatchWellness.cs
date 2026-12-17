namespace Garmin.Data.Entities;

/// <summary>Immutable content-addressed original; changed files retain every observed version.</summary>
public sealed class WatchFitArchive
{
    public long Id { get; set; }
    public required string Sha256 { get; set; }
    public required string DeviceId { get; set; }
    public required string RelativePath { get; set; }
    public required byte[] SourceBytes { get; set; }
    public DateTime ArchivedAtUtc { get; set; }
    public int ParserVersion { get; set; }
}

public sealed class WatchMeasurement
{
    public long Id { get; set; }
    public required string DeviceId { get; set; }
    public required string Kind { get; set; }
    public required string Channel { get; set; }
    public DateTime TimestampUtc { get; set; }
    public DateTime TimestampLocal { get; set; }
    public DateOnly CalendarDate { get; set; }
    public bool IsDayEnd { get; set; }
    public double Value { get; set; }
    public double? SecondaryValue { get; set; }
    public long ArchiveId { get; set; }
}
