using Garmin.Data;
using Garmin.Data.Analysis;
using Microsoft.Data.Sqlite;

namespace Garmin.Api;

// Historical scans are independent of the fixed running-efficiency reference.
// Hold one read-only connection so PRAGMA data_version is comparable across requests.
internal sealed class HistoricalPerformanceService(string databasePath, IConfiguration config,
    ILogger<HistoricalPerformanceService> log) : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SqliteConnection monitor = new(new SqliteConnectionStringBuilder
    {
        DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
    }.ToString());
    private readonly string? englandPath = config["GARMIN_TERRAIN_DIRECTORY"];
    private readonly string? capePath = config["GARMIN_CAPE_TERRAIN_DIRECTORY"];
    private sealed record Stamp(long Version, DateTime England, DateTime Cape);
    private Stamp? stamp;
    private HistoricalPerformanceSnapshot? cached;

    private static DateTime Modified(string? path) => string.IsNullOrWhiteSpace(path)
        ? DateTime.MinValue : File.GetLastWriteTimeUtc(Path.Combine(path, "manifest.json"));

    private Stamp Current()
    {
        using var query = monitor.CreateCommand();
        query.CommandText = "PRAGMA data_version";
        return new((long)query.ExecuteScalar()!, Modified(englandPath), Modified(capePath));
    }

    private RunningTerrainEngine? Open(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return RunningTerrainEngine.OpenDirectory(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
            or System.Text.Json.JsonException)
        {
            log.LogWarning(e, "Historical terrain unavailable. Recorded pace remains available.");
            return null;
        }
    }

    public async Task<IResult> GetAsync(GarminDbContext db, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (monitor.State != System.Data.ConnectionState.Open)
            {
                stamp = null;
                await monitor.OpenAsync(ct);
            }
            var before = Current();
            if (stamp == before && cached is not null) return Results.Ok(cached);
            using var england = Open(englandPath);
            using var cape = Open(capePath);
            var result = await HistoricalPerformance.BuildAsync(db,
                england is null ? null : england.Analyze, cape is null ? null : cape.Analyze, ct);
            if (before != Current()) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            cached = result;
            stamp = before;
            return Results.Ok(result);
        }
        finally { gate.Release(); }
    }

    public void Dispose()
    {
        monitor.Dispose();
        gate.Dispose();
    }
}
