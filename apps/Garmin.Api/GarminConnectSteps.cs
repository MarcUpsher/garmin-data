using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Garmin.Data;
using Garmin.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Garmin.Api;

internal sealed class GarminConnectSteps(HttpClient http)
{
    private const int LookbackDays = 90;
    private const int MaxRangeDays = 28;
    private const string Source = DailyWellnessRecord.GarminConnectApiSource;
    private const string ApiRoot = "https://personal.connectapi.garmin.com";

    public static string KeyPath(string databasePath) =>
        Path.Combine(Path.GetDirectoryName(databasePath)!, "garmin-connect.key");

    public async Task<ConnectStepsResult> SyncAsync(GarminDbContext db, string keyPath, DateOnly today,
        CancellationToken cancellationToken)
    {
        var first = today.AddDays(1 - LookbackDays);
        Dictionary<DateOnly, int> totals;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        try
        {
            var key = (await File.ReadAllTextAsync(keyPath, ct)).Trim();
            if (key.Length == 0 || key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
                return new(0, 0, "The Garmin Connect API key file is empty or invalid.");

            using var tokenRequest = new HttpRequestMessage(HttpMethod.Post,
                ApiRoot + "/personalapitoken-service/personal-api/personal-api-key/token");
            tokenRequest.Headers.Authorization = new AuthenticationHeaderValue("ApiKey", key);
            using var tokenResponse = await http.SendAsync(tokenRequest, ct);
            tokenResponse.EnsureSuccessStatusCode();
            var token = (await tokenResponse.Content.ReadAsStringAsync(ct)).Trim();
            if (token.Length == 0 || token.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
                return new(0, 0, "Garmin Connect returned an invalid access token.");

            totals = new();
            for (var start = first; start <= today; start = start.AddDays(MaxRangeDays))
            {
                var end = start.AddDays(Math.Min(MaxRangeDays - 1, today.DayNumber - start.DayNumber));
                using var request = new HttpRequestMessage(HttpMethod.Get, ApiRoot +
                    $"/usersummary-service/stats/steps/daily/{FormatDate(start)}/{FormatDate(end)}");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var response = await http.SendAsync(request, ct);
                response.EnsureSuccessStatusCode();
                if (response.StatusCode == HttpStatusCode.NoContent) continue;

                var rows = await response.Content.ReadFromJsonAsync<DailySteps[]>(ct) ?? throw new JsonException();
                foreach (var row in rows)
                {
                    if (row.CalendarDate >= start && row.CalendarDate <= end && row.TotalSteps is >= 0)
                        totals[row.CalendarDate] = row.TotalSteps.Value;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(0, 0, "Garmin Connect did not respond in time. Sync again to retry.");
        }
        catch (HttpRequestException ex)
        {
            return new(0, 0, ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? "Garmin Connect rejected the API key. Check whether it has expired or been revoked."
                : "Garmin Connect steps could not be downloaded. Sync again to retry.");
        }
        catch (JsonException)
        {
            return new(0, 0, "Garmin Connect returned an unexpected daily steps response.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(0, 0, "The Garmin Connect API key file could not be read.");
        }

        var stored = await db.DailyWellnessRecords.Where(x => x.CalendarDate >= first && x.CalendarDate <= today
            && (x.Source == Source || x.TotalSteps != null)).ToListAsync(cancellationToken);
        var exports = stored.Where(x => x.Source != Source).Select(x => x.CalendarDate).ToHashSet();
        var previous = stored.Where(x => x.Source == Source).ToDictionary(x => x.CalendarDate);
        var added = 0;
        var updated = 0;
        foreach (var (date, count) in totals)
        {
            if (exports.Contains(date)) continue;
            if (previous.TryGetValue(date, out var record))
            {
                if (record.TotalSteps == count) continue;
                record.TotalSteps = count;
                updated++;
            }
            else
            {
                db.DailyWellnessRecords.Add(new DailyWellnessRecord
                {
                    CalendarDate = date,
                    Source = Source,
                    SourceFileName = Source,
                    SourceRecordHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{Source}:{FormatDate(date)}"))),
                    TotalSteps = count
                });
                added++;
            }
        }
        await db.SaveChangesAsync(cancellationToken);
        return new(added, updated, null);
    }

    private static string FormatDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed record DailySteps(DateOnly CalendarDate, int? TotalSteps);
    internal sealed record ConnectStepsResult(int Added, int Updated, string? Error);
}
