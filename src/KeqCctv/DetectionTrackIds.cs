using System.Diagnostics;

namespace KeqCctv;

internal readonly record struct DetectionMotion(double XPerSecond, double YPerSecond)
{
    public DetectionBox At(DetectionBox box, long elapsedTicks)
    {
        var seconds = Math.Clamp(elapsedTicks / (double)Stopwatch.Frequency, 0, .45);
        return box with
        {
            X = Math.Clamp(box.X + XPerSecond * seconds, 0, 1 - box.Width),
            Y = Math.Clamp(box.Y + YPerSecond * seconds, 0, 1 - box.Height)
        };
    }
}

internal sealed class DetectionTrackIds
{
    private static readonly long MaximumAge = 3 * Stopwatch.Frequency / 2;
    private readonly List<Track> tracks = [];
    private long nextId;

    public void Reset() => tracks.Clear();

    public void SetIds(DetectionBox[] boxes, long timestamp, Span<DetectionMotion> motion = default)
    {
        tracks.RemoveAll(track => timestamp - track.Timestamp > MaximumAge);
        var tracksByClass = tracks.ToLookup(track => (track.Box.ClassId, track.Box.Label));
        foreach (var group in Enumerable.Range(0, boxes.Length).GroupBy(index => (boxes[index].ClassId, boxes[index].Label)))
        {
            var indexes = group.ToArray();
            var candidates = tracksByClass[group.Key].ToArray();
            Match(candidates, indexes, boxes, timestamp, motion);
            foreach (var index in indexes)
            {
                if (boxes[index].TrackId.HasValue) continue;
                boxes[index] = boxes[index] with { TrackId = ++nextId };
                tracks.Add(new Track(boxes[index], timestamp));
            }
        }
    }

    private static void Match(Track[] candidates, int[] indexes, DetectionBox[] boxes, long timestamp,
        Span<DetectionMotion> motion)
    {
        if (candidates.Length == 0) return;
        var unmatchedCost = candidates.Length + 1d;
        var costs = new double[candidates.Length, indexes.Length + candidates.Length];
        for (var row = 0; row < candidates.Length; row++)
        {
            var track = candidates[row];
            var elapsed = (timestamp - track.Timestamp) / (double)Stopwatch.Frequency;
            var prediction = track.Box with
            {
                X = track.Box.X + track.VelocityX * Math.Min(elapsed, .8),
                Y = track.Box.Y + track.VelocityY * Math.Min(elapsed, .8)
            };
            for (var column = 0; column < indexes.Length; column++)
                costs[row, column] = MatchCost(track.Box, prediction, boxes[indexes[column]], elapsed) ?? 2 * unmatchedCost;
            for (var column = indexes.Length; column < costs.GetLength(1); column++)
                costs[row, column] = unmatchedCost;
        }

        var assignments = TripwireTracker.Assign(costs);
        for (var row = 0; row < candidates.Length; row++)
        {
            var column = assignments[row];
            if (column >= indexes.Length || costs[row, column] >= unmatchedCost) continue;
            var index = indexes[column];
            var track = candidates[row];
            boxes[index] = boxes[index] with { TrackId = track.Box.TrackId };
            track.Advance(boxes[index], timestamp);
            if (!motion.IsEmpty) motion[index] = new DetectionMotion(track.VelocityX, track.VelocityY);
        }
    }

    private static double? MatchCost(DetectionBox previous, DetectionBox predicted, DetectionBox box, double elapsed)
    {
        var size = Math.Max(Math.Max(previous.Width, previous.Height), Math.Max(box.Width, box.Height));
        var radius = Math.Clamp(1.3 * size + .05 * elapsed, .045, .24);
        var predictedDistance = Distance(predicted, box);
        var previousDistance = Distance(previous, box);
        if (Math.Min(predictedDistance, previousDistance) > radius) return null;

        // Prefer the predicted motion, using the previous position when an object stops or reverses.
        var predictedCost = .75 * predictedDistance / radius + .25 * (1 - Overlap(predicted, box));
        var previousCost = .75 * previousDistance / radius + .25 * (1 - Overlap(previous, box)) + .15;
        return Math.Min(1, Math.Min(predictedCost, previousCost));
    }

    private static double Distance(DetectionBox a, DetectionBox b) =>
        double.Hypot(CenterX(a) - CenterX(b), CenterY(a) - CenterY(b));

    private static double CenterX(DetectionBox box) => box.X + box.Width / 2;
    private static double CenterY(DetectionBox box) => box.Y + box.Height / 2;

    private static double Overlap(DetectionBox a, DetectionBox b)
    {
        var width = Math.Max(0, Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X));
        var height = Math.Max(0, Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y));
        var intersection = width * height;
        var union = a.Width * a.Height + b.Width * b.Height - intersection;
        return union > 0 ? intersection / union : 0;
    }

    private sealed class Track(DetectionBox box, long timestamp)
    {
        public DetectionBox Box { get; private set; } = box;
        public long Timestamp { get; private set; } = timestamp;
        public double VelocityX { get; private set; }
        public double VelocityY { get; private set; }

        public void Advance(DetectionBox observation, long timestamp)
        {
            var elapsed = (timestamp - Timestamp) / (double)Stopwatch.Frequency;
            if (elapsed > 0)
            {
                VelocityX = (CenterX(observation) - CenterX(Box)) / elapsed;
                VelocityY = (CenterY(observation) - CenterY(Box)) / elapsed;
            }
            Box = observation;
            Timestamp = timestamp;
        }
    }
}
