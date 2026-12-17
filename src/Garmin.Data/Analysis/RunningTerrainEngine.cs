namespace Garmin.Data.Analysis;

public enum RunningTerrainStatus
{
    Ready,
    InvalidTrack,
    MissingCoverage,
    ImplausibleGrade
}

public readonly record struct RunningTerrainResult(RunningTerrainStatus Status, double? Factor);

public sealed class RunningTerrainEngine : IDisposable
{
    public const int AlgorithmVersion = 1;
    private const double ElevationSpacingMeters = 5;
    private const double GradeSpanMeters = 75;
    private const double MaximumModeledGrade = .45;

    private readonly RunningTerrainGrid grid;

    private RunningTerrainEngine(RunningTerrainGrid grid) => this.grid = grid;

    public string DataVersion => grid.DataVersion;

    public static RunningTerrainEngine OpenDirectory(string directory) => new(RunningTerrainGrid.Open(directory));

    public RunningTerrainResult Analyze(IReadOnlyList<RunningEfficiencyTrackPoint> track, CancellationToken cancellationToken = default)
    {
        if (track.Count < 2 || track[^1].DistanceMeters - track[0].DistanceMeters < GradeSpanMeters)
            return new(RunningTerrainStatus.InvalidTrack, null);

        var points = new List<ProjectedPoint>(track.Count);
        double? previousElapsed = null;
        double? previousDistance = null;
        foreach (var fix in track)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!double.IsFinite(fix.ElapsedSeconds) || !double.IsFinite(fix.DistanceMeters)
                || !double.IsFinite(fix.LatitudeDegrees) || !double.IsFinite(fix.LongitudeDegrees)
                || fix.ElapsedSeconds < 0 || fix.DistanceMeters < 0
                || Math.Abs(fix.LatitudeDegrees) > 90 || Math.Abs(fix.LongitudeDegrees) > 180
                || fix.ElapsedSeconds < previousElapsed || fix.DistanceMeters < previousDistance)
                return new(RunningTerrainStatus.InvalidTrack, null);

            previousElapsed = fix.ElapsedSeconds;
            if (fix.DistanceMeters == previousDistance)
                continue;

            previousDistance = fix.DistanceMeters;
            if (!grid.TryProject(fix.LongitudeDegrees, fix.LatitudeDegrees, out var east, out var north))
                return new(RunningTerrainStatus.MissingCoverage, null);

            points.Add(new ProjectedPoint(fix.DistanceMeters, east, north));
        }

        var distance = points[^1].Distance - points[0].Distance;
        if (!HasSafeSpacing(points, distance))
            return new(RunningTerrainStatus.InvalidTrack, null);

        var intervalCount = (int)Math.Ceiling(distance / ElevationSpacingMeters);
        var spacing = distance / intervalCount;
        var elevations = new double[intervalCount + 1];
        var segmentEnd = 1;
        for (var i = 0; i <= intervalCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var along = points[0].Distance + i * spacing;
            while (segmentEnd < points.Count - 1 && points[segmentEnd].Distance < along)
                segmentEnd++;

            var start = points[segmentEnd - 1];
            var end = points[segmentEnd];
            var fraction = (along - start.Distance) / (end.Distance - start.Distance);
            var east = Interpolate(start.East, end.East, fraction);
            var north = Interpolate(start.North, end.North, fraction);
            if (!grid.TrySample(east, north, out elevations[i]))
                return new(RunningTerrainStatus.MissingCoverage, null);
        }

        double cost = 0;
        var extremeGrades = 0;
        for (var i = 0; i < intervalCount; i++)
        {
            var midpoint = (i + .5) * spacing;
            var low = Math.Max(0, midpoint - GradeSpanMeters / 2);
            var high = Math.Min(distance, midpoint + GradeSpanMeters / 2);
            var rise = ElevationAt(elevations, high / spacing) - ElevationAt(elevations, low / spacing);
            var grade = rise / (high - low);
            if (Math.Abs(grade) > MaximumModeledGrade)
                extremeGrades++;
            cost += RelativeCost(Math.Clamp(grade, -MaximumModeledGrade, MaximumModeledGrade));
        }

        return extremeGrades > intervalCount * .01
            ? new(RunningTerrainStatus.ImplausibleGrade, null)
            : new(RunningTerrainStatus.Ready, cost / intervalCount);
    }

    public void Dispose() => grid.Dispose();

    private static bool HasSafeSpacing(List<ProjectedPoint> points, double distance)
    {
        double gpsDistance = 0;
        double sparseDistance = 0;
        for (var i = 1; i < points.Count; i++)
        {
            var start = points[i - 1];
            var end = points[i];
            var gpsGap = double.Hypot(end.East - start.East, end.North - start.North);
            var distanceGap = end.Distance - start.Distance;
            if (gpsGap > 250 || distanceGap > 150)
                return false;
            if (distanceGap > 75)
                sparseDistance += distanceGap;

            gpsDistance += gpsGap;
        }

        return sparseDistance <= distance * .05 && gpsDistance >= distance * .8 && gpsDistance <= distance * 1.2;
    }

    private static double Interpolate(double start, double end, double fraction) => start + (end - start) * fraction;

    private static double ElevationAt(double[] samples, double index)
    {
        var left = Math.Min((int)index, samples.Length - 2);
        return Interpolate(samples[left], samples[left + 1], index - left);
    }

    // Minetti et al., J Appl Physiol 93:1039–1046, Eq. 3. Normalize by the flat cost.
    private static double RelativeCost(double grade) =>
        (((((155.4 * grade - 30.4) * grade - 43.3) * grade + 46.3) * grade + 19.5) * grade + 3.6) / 3.6;

    private readonly record struct ProjectedPoint(double Distance, double East, double North);
}
