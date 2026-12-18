using System.Text.Json;
using Garmin.Api.Endpoints;
using Garmin.Data;
using Garmin.Data.Importing;

namespace Garmin.Api;

internal sealed class UsbSyncWorker(IServiceScopeFactory scopes, SemaphoreSlim syncLock,
    IConfiguration configuration, ILogger<UsbSyncWorker> logger, string databasePath) : BackgroundService
{
    internal sealed record Outcome(DateTimeOffset At, bool Automatic, string Status, int Imported);
    private readonly string outcomePath = databasePath + ".usb-sync.json";
    private readonly bool enabled = configuration.GetValue("GARMIN_USB_AUTO_SYNC", true);
    private volatile Outcome? last;
    private volatile bool running;
    // Both entry points hold the same import lock when changing connection state.
    private string? connection;
    private bool handled;
    private int attempts;
    private int missing;
    private DateTimeOffset nextAttempt;

    public static string? FindWatch() => GarminWatchDiscovery.FindActivityDirectory(
        Environment.GetEnvironmentVariable("GARMIN_WATCH_ROOTS"));

    public object Status() => new { ready = FindWatch() is not null, running, automatic = enabled, last };

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            if (File.Exists(outcomePath))
                last = JsonSerializer.Deserialize<Outcome>(await File.ReadAllTextAsync(outcomePath, ct));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(ex, "Cannot load previous USB sync status");
        }
        if (!enabled) return;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        while (await timer.WaitForNextTickAsync(ct))
        {
            if (!await syncLock.WaitAsync(0, ct)) continue;
            try
            {
                var path = FindWatch();
                if (path is null)
                {
                    // Ignore a single transient failure to read a mounted watch.
                    if (++missing >= 2) connection = null;
                    continue;
                }
                missing = 0;
                if (connection != path)
                {
                    connection = path;
                    attempts = 0;
                    handled = false;
                    nextAttempt = DateTimeOffset.UtcNow.AddSeconds(2);
                    continue;
                }
                if (handled || DateTimeOffset.UtcNow < nextAttempt) continue;
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<GarminDbContext>();
                await ImportAsync(path, db, null, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Automatic USB sync failed");
            }
            finally { syncLock.Release(); }
        }
    }

    public async Task<object> ImportAsync(string path, GarminDbContext db, Func<string, Task>? progress,
        CancellationToken ct)
    {
        var automatic = progress is null;
        connection = path;
        missing = 0;
        running = true;
        handled = true;
        var imported = 0;
        var status = "failed";
        try
        {
            if (progress != null) await progress("watch");
            var result = await FitDirectoryImporter.ImportAsync(path, db, ct);
            imported = result.Imported;
            var wellness = await FitWellnessImporter.ImportAsync(Path.GetDirectoryName(path)!, db, ct);
            if (progress != null) await progress("movement");
            var movement = await ActivityStepsBackfill.RunAsync(db, apply: true, ct);
            if (progress != null) await progress("performance");
            var performance = await TrendsEndpoints.RebuildPerformanceAsync(db, ct);
            if (!Directory.Exists(path)) throw new IOException("Watch disconnected during sync.");
            status = result.Failed + wellness.Failed + movement.Errors.Count > 0 ? "warning" : "success";
            return new
            {
                wellness, movement, performance, result.Imported, result.Skipped, result.Failed,
                result.RecordCount, result.LapCount, result.FilesScanned, result.FilesHashed, result.Errors,
                Mount = Path.GetDirectoryName(Path.GetDirectoryName(path))
            };
        }
        catch (IOException) when (automatic && ++attempts < 3)
        {
            handled = false;
            nextAttempt = DateTimeOffset.UtcNow.AddSeconds(6 * attempts);
            status = "retrying";
            throw;
        }
        finally
        {
            last = new Outcome(DateTimeOffset.UtcNow, automatic, status, imported);
            running = false;
            logger.LogInformation("USB sync {Status}, automatic={Automatic}, imported={Imported}", status, automatic, imported);
            try
            {
                await File.WriteAllTextAsync(outcomePath + ".tmp", JsonSerializer.Serialize(last), CancellationToken.None);
                File.Move(outcomePath + ".tmp", outcomePath, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Cannot save USB sync status");
            }
        }
    }
}
