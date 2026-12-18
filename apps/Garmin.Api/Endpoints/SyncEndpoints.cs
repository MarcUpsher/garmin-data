using System.Text.Json;
using Garmin.Data;

namespace Garmin.Api.Endpoints;

internal static class SyncEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static void MapSyncEndpoints(this IEndpointRouteBuilder app, SemaphoreSlim syncLock)
    {
        app.MapGet("/api/sync/usb", (HttpResponse response, UsbSyncWorker worker) =>
        {
            response.Headers.CacheControl = "no-store";
            return Results.Ok(worker.Status());
        });

        app.MapPost("/api/sync", async (bool? progress, HttpResponse response, GarminDbContext db, UsbSyncWorker worker,
            CancellationToken cancellationToken) =>
        {
            if (!await syncLock.WaitAsync(0, cancellationToken))
                return Results.Conflict(new { message = "A watch import is already running." });

            var stage = "watch import";
            try
            {
                var activityDirectory = UsbSyncWorker.FindWatch();
                if (activityDirectory is null)
                    return Results.Conflict(new { message = "No mounted Garmin watch found. Plug it in, choose File Transfer on the watch if prompted, and wait for GARMIN/Activity to appear in the file manager." });

                if (progress == true)
                    response.ContentType = "application/x-ndjson; charset=utf-8";

                async Task Progress(string phase)
                {
                    stage = phase switch
                    {
                        "movement" => "movement trend update",
                        "performance" => "running performance trend update",
                        _ => "watch import"
                    };
                    if (progress == true)
                        await WriteEventAsync(response, new { phase }, cancellationToken);
                }
                var summary = await worker.ImportAsync(activityDirectory, db, Progress, cancellationToken);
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
