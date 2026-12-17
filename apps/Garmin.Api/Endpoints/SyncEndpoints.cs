using System.Text.Json;
using Garmin.Data;
using Garmin.Data.Importing;

namespace Garmin.Api.Endpoints;

internal static class SyncEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static void MapSyncEndpoints(this IEndpointRouteBuilder app, SemaphoreSlim syncLock, string connectKeyPath)
    {
        app.MapPost("/api/sync", async (bool? progress, HttpResponse response, GarminDbContext db,
            GarminBluetooth bluetooth, GarminConnectSteps connect,
            CancellationToken cancellationToken) =>
        {
            if (!await syncLock.WaitAsync(0, cancellationToken))
                return Results.Conflict(new { message = "A watch import is already running." });

            var stage = "watch import";
            try
            {
                var connectEnabled = File.Exists(connectKeyPath);
                var activityDirectory = GarminWatchDiscovery.FindActivityDirectory(
                    Environment.GetEnvironmentVariable("GARMIN_WATCH_ROOTS"));
                var useBluetooth = activityDirectory is null && bluetooth.Enabled;
                if (activityDirectory is null && !useBluetooth && !connectEnabled)
                    return Results.Conflict(new { message = "No mounted Garmin watch found. Plug it in, choose File Transfer on the watch if prompted, and wait for GARMIN/Activity to appear in the file manager." });

                if (progress == true)
                    response.ContentType = "application/x-ndjson; charset=utf-8";

                var result = new FitImportResult(0, 0, 0, 0, 0, 0, 0, []);
                WatchWellnessImportResult? wellness = null;
                string? bluetoothError = null;
                if (activityDirectory is not null)
                {
                    if (progress == true)
                        await WriteEventAsync(response, new { phase = "watch" }, cancellationToken);
                    result = await FitDirectoryImporter.ImportAsync(activityDirectory, db, cancellationToken);
                    wellness = await FitWellnessImporter.ImportAsync(Path.GetDirectoryName(activityDirectory)!, db, cancellationToken);
                }
                else if (useBluetooth)
                {
                    stage = "Bluetooth watch sync";
                    if (progress == true)
                        await WriteEventAsync(response, new { phase = "bluetooth" }, cancellationToken);
                    (result, wellness, bluetoothError) = await bluetooth.SyncAsync(db, cancellationToken);
                }

                GarminConnectSteps.ConnectStepsResult? connectSteps = null;
                if (connectEnabled && (!useBluetooth || bluetoothError is not null))
                {
                    stage = "Garmin Connect step update";
                    if (progress == true)
                        await WriteEventAsync(response, new { phase = "connect" }, cancellationToken);
                    connectSteps = await connect.SyncAsync(db, connectKeyPath, DateOnly.FromDateTime(DateTime.Today), cancellationToken);
                }

                if (activityDirectory is null && (!useBluetooth
                    || (bluetoothError is not null && wellness?.FilesScanned == 0 && result.FilesScanned == 0))
                    && (connectSteps is null || connectSteps.Error is not null))
                {
                    var error = bluetoothError ?? connectSteps!.Error!;
                    if (progress != true) return Results.Problem(error, statusCode: 502);
                    await WriteEventAsync(response, new { error }, cancellationToken);
                    return Results.Empty;
                }

                stage = "movement trend update";
                if (progress == true)
                    await WriteEventAsync(response, new { phase = "movement" }, cancellationToken);
                var movement = await ActivityStepsBackfill.RunAsync(db, apply: true, cancellationToken);

                stage = "running performance trend update";
                if (progress == true)
                    await WriteEventAsync(response, new { phase = "performance" }, cancellationToken);
                var performance = await TrendsEndpoints.RebuildPerformanceAsync(db, cancellationToken);

                var summary = new
                {
                    Wellness = wellness,
                    Bluetooth = useBluetooth ? new { Error = bluetoothError } : null,
                    ConnectSteps = connectSteps,
                    Movement = movement,
                    Performance = performance,
                    result.Imported,
                    result.Skipped,
                    result.Failed,
                    result.RecordCount,
                    result.LapCount,
                    result.FilesScanned,
                    result.FilesHashed,
                    result.Errors,
                    Mount = Path.GetDirectoryName(Path.GetDirectoryName(activityDirectory))
                };
                if (progress != true)
                    return Results.Ok(summary);

                await WriteEventAsync(response, new { result = summary }, cancellationToken);
                return Results.Empty;
            }
            catch (OperationCanceledException)
            {
                return response.HasStarted ? Results.Empty : Results.Problem("The watch sync was cancelled.", statusCode: 499);
            }
            catch (Exception ex)
            {
                var message = $"The {stage} failed. {ex.Message}";
                if (!response.HasStarted)
                    return Results.Problem(message, statusCode: 500);
                await WriteEventAsync(response, new { error = message }, cancellationToken);
                return Results.Empty;
            }
            finally
            {
                syncLock.Release();
            }
        });
    }

    private static async Task WriteEventAsync(HttpResponse response, object value, CancellationToken cancellationToken)
    {
        await response.WriteAsync(JsonSerializer.Serialize(value, JsonOptions) + "\n", cancellationToken);
        await response.Body.FlushAsync(cancellationToken);
    }
}
