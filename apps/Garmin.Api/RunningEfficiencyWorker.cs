using System.Globalization;
using Garmin.Data;
using Garmin.Data.Analysis;
using Microsoft.Data.Sqlite;

namespace Garmin.Api;

// Publish complete snapshots only. SQLite data_version changes on commits by other connections.
internal sealed class RunningEfficiencyWorker(
    IServiceScopeFactory scopes, IConfiguration config, ILogger<RunningEfficiencyWorker> logger,
    string databasePath) : BackgroundService
{
    internal sealed record State(string Status, RunningEfficiencySnapshot? Snapshot = null);
    private volatile State state = new("Building");
    public State Current => state;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var directory = config["GARMIN_TERRAIN_DIRECTORY"];
        if (string.IsNullOrWhiteSpace(directory))
        {
            state = new("TerrainUnavailable");
            return;
        }

        var cache = new RunningEfficiencyCache(databasePath + ".efficiency");
        using var monitor = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        using var version = monitor.CreateCommand();
        version.CommandText = "PRAGMA data_version";
        (long Database, DateTime Manifest)? published = null;
        var manifest = Path.Combine(directory, "manifest.json");
        (long, DateTime) Stamp() => ((long)version.ExecuteScalar()!, File.GetLastWriteTimeUtc(manifest));

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try
            {
                if (monitor.State != System.Data.ConnectionState.Open)
                    await monitor.OpenAsync(stoppingToken);
                var before = Stamp();
                if (published == before) continue;
                published = null;
                if (!File.Exists(manifest))
                {
                    state = new("TerrainUnavailable");
                    continue;
                }
                if (state.Status != "Unavailable") state = new("Building");
                using var terrain = RunningTerrainEngine.OpenDirectory(directory);
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<GarminDbContext>();
                var snapshot = await cache.RefreshAsync(db, terrain, stoppingToken);
                if (snapshot.Status is RunningEfficiencyStatus.ReferenceRequired or RunningEfficiencyStatus.InsufficientReference
                    && TryDate("GARMIN_EFFICIENCY_START", out var start)
                    && TryDate("GARMIN_EFFICIENCY_END", out var end) && start <= end)
                    snapshot = await cache.RebuildReferenceAsync(db, terrain, start, end, stoppingToken);

                if (before != Stamp()) continue;
                published = before;
                state = new(snapshot.Status.ToString(), snapshot);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                published = null;
                if (state.Status != "Unavailable")
                    logger.LogWarning(error, "Could not prepare running efficiency. Retrying in the background.");
                state = new("Unavailable");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private bool TryDate(string key, out DateOnly date) =>
        DateOnly.TryParseExact(config[key], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
}
