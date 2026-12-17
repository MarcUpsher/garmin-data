using System.Text.Json;
using Garmin.Data.Analysis;

internal static class RunningTerrainChecks
{
    private const int TileSize = 200;

    public static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(), $"garmin-terrain-checks-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            using var flat = Fixture(root, "flat", (x, y) => 60);
            using var slope = Fixture(root, "slope", (x, y) => 60 + .10 * x);
            using var steep = Fixture(root, "steep", (x, y) => 60 + .50 * x);
            using var oneTile = Fixture(root, "one-tile", (x, y) => 60, tileCount: 1);
            using var gap = Fixture(root, "gap", (x, y) => x is > 150 and < 170 ? double.NaN : 60);
            var acrossBoundary = Track(100.25, 300.25);
            var reverse = Track(300.25, 100.25);

            Check(flat.DataVersion == "synthetic-flat", "terrain exposes the installed dataset version");
            CheckFactor(flat.Analyze(acrossBoundary), 1, "flat terrain stays neutral across a tile seam");
            CheckFactor(slope.Analyze(acrossBoundary), 1.6578372222, "terrain applies the signed uphill cost across tiles");
            CheckFactor(slope.Analyze(reverse), .5976961111, "reversing the track applies the downhill cost");
            CheckMissing(steep.Analyze(acrossBoundary), RunningTerrainStatus.ImplausibleGrade,
                "terrain rejects too many out-of-model grades");
            CheckMissing(oneTile.Analyze(acrossBoundary), RunningTerrainStatus.MissingCoverage,
                "terrain rejects a missing adjacent tile");
            CheckMissing(gap.Analyze(acrossBoundary), RunningTerrainStatus.MissingCoverage,
                "terrain rejects missing raster cells instead of flattening them");
            CheckMissing(slope.Analyze([acrossBoundary[0], acrossBoundary[^1]]), RunningTerrainStatus.InvalidTrack,
                "terrain rejects an unsafe distance gap");

            var reset = Track(100.25, 300.25);
            reset[10] = reset[10] with { DistanceMeters = 5 };
            CheckMissing(slope.Analyze(reset), RunningTerrainStatus.InvalidTrack, "terrain rejects a distance reset");

            using var fabdem = FabdemFixture(root, "fabdem");
            using var fabdemMissing = FabdemFixture(root, "fabdem-missing", tileCount: 1);
            var capeTrack = GeographicTrack();
            CheckFactor(fabdem.Analyze(capeTrack), 1.6578372222,
                "FABDEM samples native WGS84 point cells across a seam on a southern latitude");
            CheckFactor(fabdem.Analyze(GeographicTrack(reverse: true)), .5976961111,
                "FABDEM applies the signed downhill cost on the reversed track");
            CheckMissing(fabdemMissing.Analyze(capeTrack), RunningTerrainStatus.MissingCoverage,
                "FABDEM rejects missing geographic coverage");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    internal static RunningTerrainEngine Fixture(string root, string label, Func<double, double, double> height, int tileCount = 2)
    {
        var path = Path.Combine(root, label);
        Directory.CreateDirectory(path);
        var tiles = new List<object>();
        for (var i = 0; i < tileCount; i++)
        {
            var west = i * TileSize;
            var firstLongitude = west / 1000d - .1;
            const double firstLatitude = -.1;
            const double step = .1;
            const int columns = 6;
            const int rows = 5;
            tiles.Add(new { West = west, South = 0, FirstLongitude = firstLongitude, FirstLatitude = firstLatitude,
                Step = step, Columns = columns, Rows = rows });

            using var raster = new BinaryWriter(File.Create(Path.Combine(path, $"{west}_0.dtm")));
            for (var row = 0; row < TileSize; row++)
            for (var column = 0; column < TileSize; column++)
                raster.Write((float)height(west + column + .5, TileSize - row - .5));

            using var projection = new BinaryWriter(File.Create(Path.Combine(path, $"{west}_0.projection")));
            for (var row = 0; row < rows; row++)
            for (var column = 0; column < columns; column++)
            {
                projection.Write(1000 * (firstLongitude + column * step));
                projection.Write(1000 * (firstLatitude + row * step));
            }
        }

        var manifest = new { FormatVersion = 1, DataVersion = $"synthetic-{label}", TileSize, Tiles = tiles };
        File.WriteAllText(Path.Combine(path, "manifest.json"), JsonSerializer.Serialize(manifest));
        return RunningTerrainEngine.OpenDirectory(path);
    }

    private static RunningEfficiencyTrackPoint[] Track(double start, double end)
    {
        return Enumerable.Range(0, 21).Select(i =>
            new RunningEfficiencyTrackPoint(i * 5, i * 10, .10025, (start + (end - start) * i / 20) / 1000)).ToArray();
    }

    private static RunningTerrainEngine FabdemFixture(string root, string label, int tileCount = 2)
    {
        var path = Path.Combine(root, label);
        Directory.CreateDirectory(path);
        const int south = -122600;
        var tiles = new List<object>();
        for (var i = 0; i < tileCount; i++)
        {
            var west = 64800 + i * TileSize;
            tiles.Add(new { West = west, South = south });
            using var raster = new BinaryWriter(File.Create(Path.Combine(path, $"{west}_{south}.dtm")));
            for (var row = 0; row < TileSize; row++)
            for (var column = 0; column < TileSize; column++)
                raster.Write((float)(60 + .10 * 25.6 * (west + column - 64900)));
        }

        var manifest = new { FormatVersion = 2, DataVersion = $"synthetic-{label}", TileSize, Tiles = tiles };
        File.WriteAllText(Path.Combine(path, "manifest.json"), JsonSerializer.Serialize(manifest));
        return RunningTerrainEngine.OpenDirectory(path);
    }

    private static RunningEfficiencyTrackPoint[] GeographicTrack(bool reverse = false)
    {
        return Enumerable.Range(0, 21).Select(i =>
        {
            var longitude = (65000 + (reverse ? 1 : -1) * (100 - i * 10) / 25.6) / 3600;
            return new RunningEfficiencyTrackPoint(i * 5, i * 10, -34, longitude);
        }).ToArray();
    }

    private static void CheckFactor(RunningTerrainResult result, double expected, string message) =>
        Check(result.Status == RunningTerrainStatus.Ready && result.Factor is { } factor && Math.Abs(factor - expected) < .00001,
            $"{message} (factor {result.Factor}, expected {expected})");

    private static void CheckMissing(RunningTerrainResult result, RunningTerrainStatus expected, string message) =>
        Check(result.Status == expected && result.Factor is null, $"{message} (status {result.Status})");

    private static void Check(bool valid, string message)
    {
        if (!valid)
            throw new Exception(message);

        Console.WriteLine($"PASS {message}");
    }
}
