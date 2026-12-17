using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Garmin.Data;
using Garmin.Data.Importing;

namespace Garmin.Api;

internal sealed class GarminBluetooth(ILogger<GarminBluetooth> logger)
{
    private readonly string? tool = Environment.GetEnvironmentVariable("GARMIN_BLUETOOTH_TOOL");
    private readonly string? address = Environment.GetEnvironmentVariable("GARMIN_BLUETOOTH_ADDRESS");

    public bool Enabled => OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(tool) && !string.IsNullOrWhiteSpace(address);

    public async Task<(FitImportResult Activities, WatchWellnessImportResult Wellness, string? Error)> SyncAsync(GarminDbContext db,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = Directory.CreateTempSubdirectory("garmin-bluetooth-");
        try
        {
            var garmin = directory.CreateSubdirectory("GARMIN");
            var activityDirectory = garmin.CreateSubdirectory("Activity");
            var knownActivities = await FitDirectoryImporter.KnownBluetoothActivitiesAsync(db, address!, cancellationToken);
            var manifest = Path.Combine(directory.FullName, "known-activities.json");
            await File.WriteAllTextAsync(manifest, JsonSerializer.Serialize(knownActivities), cancellationToken);
            var startInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add(tool!);
            startInfo.ArgumentList.Add("--sync-watch");
            startInfo.ArgumentList.Add(address!);
            startInfo.ArgumentList.Add(garmin.FullName);
            startInfo.ArgumentList.Add(manifest);

            var error = await DownloadAsync(startInfo);
            cancellationToken.ThrowIfCancellationRequested();
            var activities = await FitDirectoryImporter.ImportBluetoothAsync(activityDirectory.FullName, db, address!, cancellationToken);
            var wellness = await FitWellnessImporter.ImportBluetoothAsync(garmin.FullName, db, cancellationToken);
            return (activities, wellness, error);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private async Task<string?> DownloadAsync(ProcessStartInfo info)
    {
        try
        {
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Bluetooth helper could not start.");
            var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            var stderr = process.StandardError.ReadToEndAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(320));
            try
            {
                // Let the helper disconnect before releasing the sync lock, even if the browser leaves.
                await process.WaitForExitAsync(deadline.Token);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                await Task.WhenAll(stdout, stderr);
                return "Bluetooth sync timed out. Keep the watch near this computer and try again.";
            }
            await Task.WhenAll(stdout, stderr);
            if (process.ExitCode == 0) return null;
            if (process.ExitCode == 3)
                return "Some FIT files were unavailable on the watch. Sync again to retry.";

            logger.LogWarning("Garmin Bluetooth helper exited with code {ExitCode}.", process.ExitCode);
            var message = await stderr;
            if (message.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
                return "The app could not access the computer's Bluetooth service.";
            if (message.Contains("timed out", StringComparison.OrdinalIgnoreCase))
                return "The watch did not respond over Bluetooth. Disconnect it from your phone and try again. If needed, open Pair Phone on the watch.";
            return "Bluetooth sync could not finish. Keep the watch nearby and disconnect it from your phone before retrying.";
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            logger.LogWarning("Garmin Bluetooth helper could not start.");
            return "The Bluetooth sync helper is unavailable.";
        }
    }
}
