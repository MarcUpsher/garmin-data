using System.IO.MemoryMappedFiles;
using System.Text.Json;

namespace Garmin.Data.Analysis;

internal sealed class RunningTerrainGrid : IDisposable
{
    private readonly Dictionary<(int East, int North), Tile> tiles;
    private readonly int tileSize;

    private RunningTerrainGrid(Manifest manifest, Dictionary<(int, int), Tile> tiles)
    {
        tileSize = manifest.TileSize;
        this.tiles = tiles;
        DataVersion = manifest.DataVersion;
    }

    public string DataVersion { get; }

    public static RunningTerrainGrid Open(string directory)
    {
        if (!BitConverter.IsLittleEndian)
            throw new PlatformNotSupportedException("Terrain grids require a little-endian runtime.");

        using var manifestFile = File.OpenRead(Path.Combine(directory, "manifest.json"));
        var manifest = JsonSerializer.Deserialize<Manifest>(manifestFile);
        if (manifest is null || manifest.FormatVersion != 1 || manifest.TileSize is < 2 or > 5000
            || string.IsNullOrWhiteSpace(manifest.DataVersion) || manifest.Tiles is not { Length: > 0 })
            throw new InvalidDataException("Invalid terrain grid manifest.");

        var tiles = new Dictionary<(int, int), Tile>();
        try
        {
            foreach (var spec in manifest.Tiles)
            {
                var key = (spec.West, spec.South);
                if (spec.West % manifest.TileSize != 0 || spec.South % manifest.TileSize != 0
                    || spec.Columns < 2 || spec.Rows < 2 || !double.IsFinite(spec.FirstLongitude)
                    || !double.IsFinite(spec.FirstLatitude) || !double.IsFinite(spec.Step) || spec.Step <= 0
                    || tiles.ContainsKey(key))
                    throw new InvalidDataException("Invalid or duplicate terrain tile metadata.");

                tiles.Add(key, Tile.Open(directory, manifest.TileSize, spec));
            }

            return new RunningTerrainGrid(manifest, tiles);
        }
        catch
        {
            foreach (var tile in tiles.Values)
                tile.Dispose();

            throw;
        }
    }

    public bool TryProject(double longitude, double latitude, out double east, out double north)
    {
        foreach (var tile in tiles.Values)
        {
            if (tile.TryProject(longitude, latitude, out east, out north))
                return true;
        }

        east = north = default;
        return false;
    }

    public bool TrySample(double east, double north, out double elevation)
    {
        // Raster cells represent their centers. Adjacent cells can belong to adjacent tiles.
        var x = east - .5;
        var y = north - .5;
        var west = (int)Math.Floor(x);
        var south = (int)Math.Floor(y);
        var dx = x - west;
        var dy = y - south;
        elevation = 0;
        return AddCell(west, south, (1 - dx) * (1 - dy), ref elevation)
            && AddCell(west + 1, south, dx * (1 - dy), ref elevation)
            && AddCell(west, south + 1, (1 - dx) * dy, ref elevation)
            && AddCell(west + 1, south + 1, dx * dy, ref elevation);
    }

    public void Dispose()
    {
        foreach (var tile in tiles.Values)
            tile.Dispose();
    }

    private bool AddCell(int east, int north, double weight, ref double elevation)
    {
        if (weight == 0)
            return true;

        var west = (int)Math.Floor((double)east / tileSize) * tileSize;
        var south = (int)Math.Floor((double)north / tileSize) * tileSize;
        if (!tiles.TryGetValue((west, south), out var tile))
            return false;

        var height = tile.ReadElevation(east - west, tileSize - 1 - (north - south));
        if (!float.IsFinite(height) || height is < -500 or > 5000)
            return false;

        elevation += weight * height;
        return true;
    }

    internal sealed record Manifest(int FormatVersion, string DataVersion, int TileSize, TileSpec[] Tiles);

    internal sealed record TileSpec(int West, int South, double FirstLongitude, double FirstLatitude,
        double Step, int Columns, int Rows);

    private sealed class Tile(TileSpec spec, int size, MemoryMappedViewAccessor heights, MemoryMappedViewAccessor projection) : IDisposable
    {
        public static Tile Open(string directory, int size, TileSpec spec)
        {
            var stem = FormattableString.Invariant($"{spec.West}_{spec.South}");
            var height = OpenMap(Path.Combine(directory, $"{stem}.dtm"), (long)size * size * sizeof(float));
            try
            {
                var transform = OpenMap(Path.Combine(directory, $"{stem}.projection"),
                    checked((long)spec.Columns * spec.Rows * 2 * sizeof(double)));
                return new Tile(spec, size, height, transform);
            }
            catch
            {
                height.Dispose();
                throw;
            }
        }

        public float ReadElevation(int column, int row) => heights.ReadSingle(((long)row * size + column) * sizeof(float));

        public bool TryProject(double longitude, double latitude, out double east, out double north)
        {
            var x = (longitude - spec.FirstLongitude) / spec.Step;
            var y = (latitude - spec.FirstLatitude) / spec.Step;
            if (x < 0 || x > spec.Columns - 1 || y < 0 || y > spec.Rows - 1)
            {
                east = north = default;
                return false;
            }

            var column = Math.Min((int)x, spec.Columns - 2);
            var row = Math.Min((int)y, spec.Rows - 2);
            east = InterpolateProjection(column, row, x - column, y - row, 0);
            north = InterpolateProjection(column, row, x - column, y - row, 1);
            return double.IsFinite(east) && double.IsFinite(north);
        }

        public void Dispose()
        {
            heights.Dispose();
            projection.Dispose();
        }

        private double InterpolateProjection(int column, int row, double dx, double dy, int coordinate)
        {
            var offset = (((long)row * spec.Columns + column) * 2 + coordinate) * sizeof(double);
            var rowLength = spec.Columns * 2L * sizeof(double);
            const int nextColumn = 2 * sizeof(double);
            var bottom = projection.ReadDouble(offset) * (1 - dx) + projection.ReadDouble(offset + nextColumn) * dx;
            var top = projection.ReadDouble(offset + rowLength) * (1 - dx)
                + projection.ReadDouble(offset + rowLength + nextColumn) * dx;
            return bottom * (1 - dy) + top * dy;
        }

        private static MemoryMappedViewAccessor OpenMap(string path, long length)
        {
            if (new FileInfo(path).Length != length)
                throw new InvalidDataException($"Unexpected terrain grid length in {Path.GetFileName(path)}.");

            using var mapping = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
            return mapping.CreateViewAccessor(0, length, MemoryMappedFileAccess.Read);
        }
    }
}
