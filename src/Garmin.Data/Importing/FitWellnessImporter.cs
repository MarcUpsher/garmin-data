using System.Security.Cryptography;
using Garmin.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Garmin.Data.Importing;

public sealed class MeasurementImportCounts
{
    public int Imported { get; set; }
    public int Updated { get; set; }
    public int Skipped { get; set; }
}
public sealed record WatchWellnessImportResult(int FilesScanned, int Archived, int Skipped, int Failed,
    IReadOnlyDictionary<string, MeasurementImportCounts> Measurements, IReadOnlyList<string> Errors);

public static class FitWellnessImporter
{
    public static Task<WatchWellnessImportResult> ImportAsync(string garminDirectory, GarminDbContext db,
        CancellationToken cancellationToken = default) => ImportAsync(garminDirectory, db, false, cancellationToken);

    public static Task<WatchWellnessImportResult> ImportBluetoothAsync(string garminDirectory, GarminDbContext db,
        CancellationToken cancellationToken = default) => ImportAsync(garminDirectory, db, true, cancellationToken);

    private static async Task<WatchWellnessImportResult> ImportAsync(string garminDirectory, GarminDbContext db,
        bool bluetooth, CancellationToken cancellationToken)
    {
        var counts = new Dictionary<string, MeasurementImportCounts>();
        var errors = new List<string>();
        var scanned = 0; var archived = 0; var skipped = 0; var failed = 0;
        foreach (var folder in Directory.EnumerateDirectories(garminDirectory)
                     .Where(p => Path.GetFileName(p).Equals("Monitor", StringComparison.OrdinalIgnoreCase)
                              || Path.GetFileName(p).Equals("Metrics", StringComparison.OrdinalIgnoreCase)))
        foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                     .Where(p => Path.GetExtension(p).Equals(".fit", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            scanned++;
            try
            {
                // Always hash: FAT timestamps and file sizes cannot reliably identify an evolving file.
                var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
                var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                var relative = Path.GetRelativePath(garminDirectory, path);
                // Bluetooth and USB can expose the same bytes under different names. Reuse any
                // archived copy for Bluetooth, including one already imported through USB.
                var archive = bluetooth
                    ? await db.WatchFitArchives.Where(x => x.Sha256 == hash)
                        .OrderByDescending(x => x.ParserVersion).ThenBy(x => x.Id).FirstOrDefaultAsync(cancellationToken)
                    : await db.WatchFitArchives.SingleOrDefaultAsync(x => x.DeviceId == garminDirectory
                        && x.RelativePath == relative && x.Sha256 == hash, cancellationToken);
                if (archive is null)
                {
                    archive = new WatchFitArchive { Sha256 = hash, DeviceId = bluetooth ? "Bluetooth" : garminDirectory,
                        RelativePath = relative, SourceBytes = bytes, ArchivedAtUtc = DateTime.UtcNow };
                    db.WatchFitArchives.Add(archive);
                    await db.SaveChangesAsync(cancellationToken); // Preserve even malformed files for recovery.
                    archived++;
                }
                if (archive.ParserVersion >= FitWellnessDecoder.Version) { skipped++; continue; }
                var decoded = FitWellnessDecoder.Decode(bytes);
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                var fileCounts = new Dictionary<string, MeasurementImportCounts>();
                if (decoded.Measurements.Count > 0)
                {
                    var first = decoded.Measurements.Min(x => x.TimestampUtc);
                    var last = decoded.Measurements.Max(x => x.TimestampUtc);
                    var existing = (await db.WatchMeasurements.Where(x => x.DeviceId == decoded.DeviceId
                        && x.TimestampUtc >= first && x.TimestampUtc <= last).ToListAsync(cancellationToken))
                        .ToDictionary(x => (x.Kind, x.Channel, x.TimestampUtc, x.CalendarDate));
                    foreach (var sample in decoded.Measurements)
                    {
                        var key = (sample.Kind, sample.Channel, sample.TimestampUtc, sample.CalendarDate);
                        if (!fileCounts.TryGetValue(sample.Kind, out var count)) fileCounts[sample.Kind] = count = new();
                        sample.ArchiveId = archive.Id;
                        if (existing.TryGetValue(key, out var prior))
                        {
                            if (prior.Value == sample.Value && prior.SecondaryValue == sample.SecondaryValue
                                && prior.TimestampLocal == sample.TimestampLocal && prior.IsDayEnd == sample.IsDayEnd) count.Skipped++;
                            else
                            {
                                prior.IsDayEnd = sample.IsDayEnd; prior.Value = sample.Value; prior.SecondaryValue = sample.SecondaryValue;
                                prior.TimestampLocal = sample.TimestampLocal; prior.CalendarDate = sample.CalendarDate;
                                prior.ArchiveId = archive.Id; count.Updated++;
                            }
                        }
                        else { db.WatchMeasurements.Add(sample); existing.Add(key, sample); count.Imported++; }
                    }
                }
                archive.ParserVersion = FitWellnessDecoder.Version;
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                foreach (var (kind, count) in fileCounts)
                {
                    if (!counts.TryGetValue(kind, out var total)) counts[kind] = total = new();
                    total.Imported += count.Imported; total.Updated += count.Updated; total.Skipped += count.Skipped;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++; errors.Add($"{Path.GetRelativePath(garminDirectory, path)}: {ex.Message}");
                db.ChangeTracker.Clear();
            }
        }
        return new(scanned, archived, skipped, failed, counts, errors);
    }
}
