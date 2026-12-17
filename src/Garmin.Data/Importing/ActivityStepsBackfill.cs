using System.Security.Cryptography;
using Dynastream.Fit;
using Microsoft.EntityFrameworkCore;

namespace Garmin.Data.Importing;

public sealed record ActivityStepsBackfillResult(int Examined, int Updated, int Missing, IReadOnlyList<string> Errors);

public static class ActivityStepsBackfill
{
    // Existing summary values always win. Re-running only considers still-missing values.
    public static async Task<ActivityStepsBackfillResult> RunAsync(GarminDbContext db, bool apply,
        CancellationToken cancellationToken = default)
    {
        var ids = await db.Activities.Where(x => x.Steps == null && (x.Sport == 1 || x.Sport == 11
            || x.ActivityType == "running" || x.ActivityType == "walking" || x.ActivityType == "casual_walking"))
            .Select(x => x.Id).ToListAsync(cancellationToken);
        var updated = 0;
        var errors = new List<string>();
        foreach (var id in ids)
        {
            var sources = await db.ActivitySourceFiles.AsNoTracking()
                .Where(x => x.ActivityId == id && x.SourceFormat == "FIT")
                .Select(x => new { x.SourceBytes, Hash = x.Activity.FitSha256 }).ToListAsync(cancellationToken);
            sources.AddRange(await db.ActivitySourceEvidence.AsNoTracking()
                .Where(x => x.ActivityId == id && x.SourceFormat == "FIT")
                .Select(x => new { x.SourceBytes, Hash = (string?)x.SourceSha256 }).ToListAsync(cancellationToken));
            var values = new HashSet<int>();
            var failed = false;
            foreach (var source in sources)
            {
                try
                {
                    if (source.Hash is null || Convert.ToHexStringLower(SHA256.HashData(source.SourceBytes)) != source.Hash)
                        throw new InvalidDataException("Stored FIT hash mismatch.");
                    var decoder = new Decode();
                    SessionMesg? first = null;
                    decoder.MesgEvent += (_, e) => { if (e.mesg.Num == MesgNum.Session) first ??= new SessionMesg(e.mesg); };
                    using var stream = new MemoryStream(source.SourceBytes, writable: false);
                    if (!decoder.CheckIntegrity(stream)) throw new InvalidDataException("FIT integrity check failed.");
                    stream.Position = 0;
                    decoder.Read(stream);
                    if (first is not null && FitActivityDecoder.ReadSteps(first) is { } steps) values.Add(steps);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed = true;
                    errors.Add($"Activity {id}: {ex.Message}");
                }
            }
            if (values.Count > 1) errors.Add($"Activity {id}: conflicting FIT step totals; left unchanged.");
            if (failed || values.Count != 1) continue;
            if (apply)
                updated += await db.Activities.Where(x => x.Id == id && x.Steps == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Steps, values.Single()), cancellationToken);
            else updated++;
        }
        return new(ids.Count, updated, ids.Count - updated, errors);
    }
}
