using System.Diagnostics;

namespace KeqCctv;

internal sealed record TripwireCrossing(string Label, string Direction, long TrackId);

internal sealed class TripwireTracker(TripwireLine line, double confidence = 0.50)
{
    private const double Deadband = 0.012;
    private const double TrackTimeout = 1.5;
    private const double LowConfidence = 0.10;
    private readonly List<Track> tracks = [];
    private readonly double highConfidence = Math.Clamp(confidence, 0.05, 1);
    private long? lastTimestamp;
    private long nextId;

    public void Reset()
    {
        tracks.Clear();
        lastTimestamp = null;
    }

    public IReadOnlyList<TripwireCrossing> Update(IReadOnlyList<DetectionBox> boxes, long timestamp)
    {
        if (!line.IsValid || lastTimestamp is { } previous && timestamp <= previous) return [];

        var lineVector = new Point(line.EndX - line.StartX, line.EndY - line.StartY);
        var length = lineVector.Length;
        tracks.RemoveAll(track => Elapsed(track.Timestamp, timestamp) > TrackTimeout);
        var high = new List<DetectionBox>();
        var low = new List<DetectionBox>();
        foreach (var box in boxes)
        {
            if (!double.IsFinite(box.Score) || !double.IsFinite(box.X + box.Width) ||
                !double.IsFinite(box.Y + box.Height) || box.Width <= 0 || box.Height <= 0) continue;
            if (box.Score >= highConfidence) high.Add(box);
            else if (box.Score >= LowConfidence) low.Add(box);
        }

        var crossings = new List<TripwireCrossing>();
        var matchedHigh = Associate(tracks, high, lowConfidence: false);
        // ByteTrack associates high-confidence detections first, then lets weaker boxes continue active tracks.
        var remainingActive = tracks.Where(track => track.Timestamp == lastTimestamp).ToList();
        Associate(remainingActive, low, lowConfidence: true);

        for (var i = 0; i < high.Count; i++)
        {
            if (matchedHigh[i]) continue;
            var track = new Track(++nextId, high[i], timestamp);
            track.StableSide = StableSide(SignedDistance(track.Foot, lineVector, length));
            tracks.Add(track);
        }
        lastTimestamp = timestamp;
        return crossings;

        bool[] Associate(IReadOnlyList<Track> candidates, IReadOnlyList<DetectionBox> detections,
            bool lowConfidence)
        {
            var matched = new bool[detections.Count];
            if (candidates.Count == 0 || detections.Count == 0) return matched;

            // Extra assignment columns let each track remain unmatched. Prefer valid matches before minimizing cost.
            var unmatchedCost = 2.0 * candidates.Count + 1;
            var costs = new double[candidates.Count, detections.Count + candidates.Count];
            for (var row = 0; row < candidates.Count; row++)
            {
                var track = candidates[row];
                var elapsed = Elapsed(track.Timestamp, timestamp);
                var movement = track.Velocity * Math.Min(elapsed, 0.8);
                var predicted = track.Box with { X = track.Box.X + movement.X, Y = track.Box.Y + movement.Y };
                for (var column = 0; column < detections.Count; column++)
                {
                    var detection = detections[column];
                    costs[row, column] = MatchCost(track, predicted, detection, elapsed, lowConfidence, unmatchedCost);
                }
                for (var column = detections.Count; column < costs.GetLength(1); column++)
                    costs[row, column] = unmatchedCost;
            }

            var assignments = Assign(costs);
            for (var row = 0; row < candidates.Count; row++)
            {
                var column = assignments[row];
                if (column >= detections.Count || costs[row, column] >= unmatchedCost) continue;
                matched[column] = true;
                var track = candidates[row];
                var detection = detections[column];
                var nextFoot = GroundPoint(detection);
                ObserveCrossing(track, nextFoot, detection.Label, lineVector, length, crossings);
                track.Advance(detection, nextFoot, timestamp);
            }
            return matched;
        }
    }

    private void ObserveCrossing(Track track, Point foot, string label, Point lineVector, double length,
        List<TripwireCrossing> crossings)
    {
        var previousDistance = SignedDistance(track.Foot, lineVector, length);
        var distance = SignedDistance(foot, lineVector, length);
        var side = Math.Sign(distance);
        // Inspect each observed segment, including segments inside the deadband, so a path around an endpoint is ignored.
        if (side != 0 && side != Math.Sign(previousDistance))
        {
            var fraction = previousDistance / (previousDistance - distance);
            var crossing = track.Foot + (foot - track.Foot) * fraction;
            var fromStart = crossing - new Point(line.StartX, line.StartY);
            var projection = fromStart.X * lineVector.X + fromStart.Y * lineVector.Y;
            track.IntersectionSide = projection >= 0 && projection <= length * length ? side : 0;
        }

        var stableSide = StableSide(distance);
        if (stableSide == 0) return;
        if (track.StableSide == -stableSide && track.IntersectionSide == stableSide)
        {
            var entering = (stableSide > 0) != line.Reverse;
            crossings.Add(new TripwireCrossing(label, entering ? "Entered" : "Exited", track.Id));
        }
        track.StableSide = stableSide;
        track.IntersectionSide = 0;
    }

    private double SignedDistance(Point point, Point vector, double length) =>
        (vector.X * (point.Y - line.StartY) - vector.Y * (point.X - line.StartX)) / length;

    private static int StableSide(double distance) => Math.Abs(distance) > Deadband ? Math.Sign(distance) : 0;

    private static double MatchCost(Track track, DetectionBox predicted, DetectionBox detection, double elapsed,
        bool lowConfidence, double unmatchedCost)
    {
        if (track.Box.ClassId != detection.ClassId) return 2 * unmatchedCost;
        var foot = GroundPoint(detection);
        var observedDistance = (track.Foot - foot).Length;
        if (observedDistance > Math.Min(0.30, 0.035 + 0.75 * elapsed)) return 2 * unmatchedCost;

        var boxSize = new Point(Math.Max(track.Box.Width, detection.Width), Math.Max(track.Box.Height, detection.Height));
        var radius = Math.Clamp(boxSize.Length * (lowConfidence ? 0.8 : 1.45) + 0.1 * elapsed, 0.045, 0.24);
        var predictedDistance = (GroundPoint(predicted) - foot).Length;
        if (Math.Min(predictedDistance, observedDistance) > radius) return 2 * unmatchedCost;

        // The last observed box is a secondary match for objects that stop or reverse between samples.
        var predictionCost = 0.7 * predictedDistance / radius + 0.3 * (1 - Overlap(predicted, detection));
        var observedCost = 0.7 * observedDistance / radius + 0.3 * (1 - Overlap(track.Box, detection)) + 0.12;
        return Math.Min(predictionCost, observedCost);
    }

    private static double Overlap(DetectionBox a, DetectionBox b)
    {
        var width = Math.Max(0, Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X));
        var height = Math.Max(0, Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y));
        var intersection = width * height;
        return intersection / (a.Width * a.Height + b.Width * b.Height - intersection);
    }

    // Hungarian assignment for a rectangular cost matrix with at least one column per row.
    internal static int[] Assign(double[,] costs)
    {
        var rows = costs.GetLength(0);
        var columns = costs.GetLength(1);
        var rowPotential = new double[rows + 1];
        var columnPotential = new double[columns + 1];
        var rowByColumn = new int[columns + 1];
        var path = new int[columns + 1];
        for (var row = 1; row <= rows; row++)
        {
            rowByColumn[0] = row;
            var current = 0;
            var visited = new bool[columns + 1];
            var nearestCost = new double[columns + 1];
            Array.Fill(nearestCost, double.PositiveInfinity);
            do
            {
                visited[current] = true;
                var activeRow = rowByColumn[current];
                var step = double.PositiveInfinity;
                var nextColumn = 0;
                for (var column = 1; column <= columns; column++)
                {
                    if (visited[column]) continue;
                    var cost = costs[activeRow - 1, column - 1] - rowPotential[activeRow] - columnPotential[column];
                    if (cost < nearestCost[column])
                    {
                        nearestCost[column] = cost;
                        path[column] = current;
                    }
                    if (nearestCost[column] >= step) continue;
                    step = nearestCost[column];
                    nextColumn = column;
                }

                for (var column = 0; column <= columns; column++)
                {
                    if (visited[column])
                    {
                        rowPotential[rowByColumn[column]] += step;
                        columnPotential[column] -= step;
                    }
                    else nearestCost[column] -= step;
                }
                current = nextColumn;
            } while (rowByColumn[current] != 0);

            do
            {
                var previous = path[current];
                rowByColumn[current] = rowByColumn[previous];
                current = previous;
            } while (current != 0);
        }

        var result = new int[rows];
        for (var column = 1; column <= columns; column++)
            if (rowByColumn[column] != 0) result[rowByColumn[column] - 1] = column - 1;
        return result;
    }

    private static double Elapsed(long start, long end) => (end - start) / (double)Stopwatch.Frequency;

    private static Point GroundPoint(DetectionBox box) => new(box.X + box.Width / 2, box.Y + box.Height);

    private readonly record struct Point(double X, double Y)
    {
        public double Length => Math.Sqrt(X * X + Y * Y);
        public static Point operator +(Point a, Point b) => new(a.X + b.X, a.Y + b.Y);
        public static Point operator -(Point a, Point b) => new(a.X - b.X, a.Y - b.Y);
        public static Point operator *(Point point, double amount) => new(point.X * amount, point.Y * amount);
    }

    private sealed class Track(long id, DetectionBox box, long timestamp)
    {
        private bool hasVelocity;
        public long Id { get; } = id;
        public DetectionBox Box { get; private set; } = box;
        public long Timestamp { get; private set; } = timestamp;
        public Point Foot { get; private set; } = GroundPoint(box);
        public Point Velocity { get; private set; }
        public int StableSide { get; set; }
        public int IntersectionSide { get; set; }

        public void Advance(DetectionBox current, Point foot, long time)
        {
            var measuredVelocity = (foot - Foot) * (1 / Math.Max(0.05, Elapsed(Timestamp, time)));
            Velocity = hasVelocity ? Velocity * 0.25 + measuredVelocity * 0.75 : measuredVelocity;
            hasVelocity = true;
            Box = current;
            Foot = foot;
            Timestamp = time;
        }
    }
}
