using System.Diagnostics;

namespace KeqCctv;

internal enum TrackingMethod { ByteTrack, Sort, DeepSort }

internal readonly record struct PersonObservation(DetectionBox Box, float[]? Appearance = null);
internal readonly record struct TrailPoint(double X, double Y, long Timestamp, bool BreakBefore = false);
internal sealed record PersonTrail(long Id, IReadOnlyList<TrailPoint> Points);

internal sealed class PersonTrailTracker(TrackingMethod method, double confidence)
{
    internal const double TrailSeconds = 5;
    private const double LowConfidence = 0.10;
    private const double MaximumContinuousGap = 1.5;
    private const double MaximumAppearanceDistance = 0.25;
    private const double MotionGate = 13.28; // 99% chi-square threshold for four box measurements.
    private const int AppearanceHistory = 20;
    private readonly List<Track> tracks = [];
    private readonly double highConfidence = Math.Clamp(confidence, 0.05, 1);
    private readonly double timeout = method switch
    {
        TrackingMethod.Sort => 1.5,
        TrackingMethod.DeepSort => 3,
        _ => 2.5
    };
    private long? previousTimestamp;
    private long nextId;

    public IReadOnlyList<PersonTrail> Update(IReadOnlyList<PersonObservation> observations, long timestamp)
    {
        if (previousTimestamp is { } previous && timestamp <= previous) return [];

        tracks.RemoveAll(track => SecondsSince(track.Timestamp, timestamp) > timeout);
        var high = new List<PersonObservation>();
        var low = new List<PersonObservation>();
        foreach (var observation in observations)
        {
            var box = observation.Box;
            if (!ValidPerson(box)) continue;
            if (box.Score >= highConfidence)
            {
                var appearance = method == TrackingMethod.DeepSort ? Normalize(observation.Appearance) : null;
                high.Add(observation with { Appearance = appearance });
            }
            else if (method == TrackingMethod.ByteTrack && box.Score >= LowConfidence)
                low.Add(observation with { Appearance = null });
        }

        switch (method)
        {
            case TrackingMethod.DeepSort:
                // Recency takes precedence when appearance is similar across tracks.
                var byRecency = tracks.Where(track => track.HasAppearance)
                    .GroupBy(track => track.Timestamp).OrderByDescending(group => group.Key);
                foreach (var group in byRecency)
                    Associate(group.ToArray(), high, timestamp, AppearanceCost);

                Associate(tracks.Where(track => track.Timestamp != timestamp).ToArray(), high, timestamp,
                    (track, motion, observation) => track.HasAppearance && observation.Appearance is not null
                        ? null
                        : OverlapCost(motion, observation.Box, 0.25));
                break;
            case TrackingMethod.ByteTrack:
                Associate(tracks, high, timestamp, (_, motion, observation) => OverlapCost(motion, observation.Box, 0.20));
                // Weak detections can continue an active track. A lost track needs a strong detection.
                Associate(tracks.Where(track => track.Timestamp == previousTimestamp).ToArray(), low, timestamp,
                    (_, motion, observation) => OverlapCost(motion, observation.Box, 0.25));
                break;
            case TrackingMethod.Sort:
                Associate(tracks, high, timestamp, (_, motion, observation) => OverlapCost(motion, observation.Box, 0.25));
                break;
        }

        foreach (var observation in high)
            tracks.Add(new Track(++nextId, observation, timestamp));

        previousTimestamp = timestamp;
        return tracks.Where(track => track.Timestamp == timestamp)
            .Select(track => new PersonTrail(track.Id, track.Points.ToArray())).ToArray();
    }

    private void Associate(IReadOnlyList<Track> candidates, List<PersonObservation> detections, long timestamp,
        Func<Track, BoxMotion, PersonObservation, double?> matchCost)
    {
        if (candidates.Count == 0 || detections.Count == 0) return;

        // Each track can choose a dummy column. Prefer the greatest number of valid matches, then the lowest cost.
        var unmatchedCost = candidates.Count + 1;
        var costs = new double[candidates.Count, detections.Count + candidates.Count];
        var predictions = new BoxMotion[candidates.Count];
        for (var row = 0; row < candidates.Count; row++)
        {
            var track = candidates[row];
            var prediction = track.Motion.Predict(SecondsSince(track.Timestamp, timestamp), track.Box);
            predictions[row] = prediction;
            for (var column = 0; column < detections.Count; column++)
                costs[row, column] = matchCost(track, prediction, detections[column]) ?? 2 * unmatchedCost;
            for (var column = detections.Count; column < costs.GetLength(1); column++)
                costs[row, column] = unmatchedCost;
        }

        var matched = new bool[detections.Count];
        var assignments = TripwireTracker.Assign(costs);
        for (var row = 0; row < candidates.Count; row++)
        {
            var column = assignments[row];
            if (column >= detections.Count || costs[row, column] >= unmatchedCost) continue;
            var track = candidates[row];
            var gap = track.Timestamp != previousTimestamp || SecondsSince(track.Timestamp, timestamp) > MaximumContinuousGap;
            track.Observe(detections[column], timestamp, predictions[row], gap);
            matched[column] = true;
        }

        for (var column = detections.Count - 1; column >= 0; column--)
            if (matched[column]) detections.RemoveAt(column);
    }

    private static bool ValidPerson(DetectionBox box) =>
        string.Equals(box.Label, "person", StringComparison.OrdinalIgnoreCase) && double.IsFinite(box.Score) &&
        box.Width is > 0 and <= 1 && box.Height is > 0 and <= 1 &&
        double.IsFinite(box.X + box.Width) && double.IsFinite(box.Y + box.Height);

    private static double? OverlapCost(BoxMotion prediction, DetectionBox box, double minimumIou)
    {
        var predicted = prediction.PredictedBox;
        var width = Math.Max(0, Math.Min(predicted.X + predicted.Width, box.X + box.Width) - Math.Max(predicted.X, box.X));
        var height = Math.Max(0, Math.Min(predicted.Y + predicted.Height, box.Y + box.Height) - Math.Max(predicted.Y, box.Y));
        var intersection = width * height;
        var iou = intersection / (predicted.Width * predicted.Height + box.Width * box.Height - intersection);
        return iou >= minimumIou ? 1 - iou : null;
    }

    private static double? AppearanceCost(Track track, BoxMotion prediction, PersonObservation observation)
    {
        if (observation.Appearance is not { } appearance || prediction.Innovation(observation.Box) > MotionGate)
            return null;

        var distance = track.AppearanceDistance(appearance);
        return distance <= MaximumAppearanceDistance ? distance : null;
    }

    private static float[]? Normalize(float[]? appearance)
    {
        if (appearance is not { Length: > 0 }) return null;
        double sumOfSquares = 0;
        foreach (var component in appearance)
            sumOfSquares += (double)component * component;
        if (sumOfSquares <= 0 || !double.IsFinite(sumOfSquares)) return null;

        var norm = Math.Sqrt(sumOfSquares);
        var normalized = new float[appearance.Length];
        for (var i = 0; i < appearance.Length; i++)
            normalized[i] = (float)(appearance[i] / norm);
        return normalized;
    }

    private static double SecondsSince(long earlier, long later) => (later - earlier) / (double)Stopwatch.Frequency;

    private static double CenterX(DetectionBox box) => box.X + box.Width / 2;
    private static double CenterY(DetectionBox box) => box.Y + box.Height / 2;

    private sealed class Track
    {
        private readonly Queue<float[]> appearances = new();

        public Track(long id, PersonObservation observation, long timestamp)
        {
            Id = id;
            Box = observation.Box;
            Motion = BoxMotion.Create(Box);
            Append(observation, timestamp, breakBefore: false);
        }

        public long Id { get; }
        public Queue<TrailPoint> Points { get; } = new();
        public DetectionBox Box { get; private set; }
        public BoxMotion Motion { get; private set; }
        public long Timestamp { get; private set; }
        public bool HasAppearance => appearances.Count != 0;

        public void Observe(PersonObservation observation, long timestamp, BoxMotion prediction, bool breakBefore)
        {
            Box = observation.Box;
            Motion = prediction.Correct(Box);
            Append(observation, timestamp, breakBefore);
        }

        public double AppearanceDistance(float[] appearance)
        {
            var best = double.PositiveInfinity;
            foreach (var sample in appearances)
            {
                if (sample.Length != appearance.Length) continue;
                double dot = 0;
                for (var i = 0; i < sample.Length; i++)
                    dot += (double)sample[i] * appearance[i];
                best = Math.Min(best, 1 - Math.Clamp(dot, -1, 1));
            }
            return best;
        }

        private void Append(PersonObservation observation, long timestamp, bool breakBefore)
        {
            Timestamp = timestamp;
            while (Points.TryPeek(out var oldest) && SecondsSince(oldest.Timestamp, timestamp) > TrailSeconds)
                Points.Dequeue();
            Points.Enqueue(new TrailPoint(Math.Clamp(CenterX(Box), 0, 1),
                Math.Clamp(Box.Y + Box.Height, 0, 1), timestamp, breakBefore));

            if (observation.Appearance is not { } appearance) return;
            if (appearances.Count == AppearanceHistory) appearances.Dequeue();
            appearances.Enqueue(appearance);
        }
    }

    private readonly record struct BoxMotion(KalmanAxis X, KalmanAxis Y, KalmanAxis Width, KalmanAxis Height)
    {
        public static BoxMotion Create(DetectionBox box) =>
            new(KalmanAxis.Create(CenterX(box), box.Width), KalmanAxis.Create(CenterY(box), box.Height),
                KalmanAxis.Create(box.Width, box.Width), KalmanAxis.Create(box.Height, box.Height));

        public DetectionBox PredictedBox
        {
            get
            {
                var width = Math.Clamp(Width.Position, 0.001, 1);
                var height = Math.Clamp(Height.Position, 0.001, 1);
                return new DetectionBox(X.Position - width / 2, Y.Position - height / 2, width, height);
            }
        }

        public BoxMotion Predict(double elapsed, DetectionBox last) =>
            new(X.Predict(elapsed, last.Width), Y.Predict(elapsed, last.Height),
                Width.Predict(elapsed, last.Width), Height.Predict(elapsed, last.Height));

        public BoxMotion Correct(DetectionBox box) =>
            new(X.Correct(CenterX(box), box.Width), Y.Correct(CenterY(box), box.Height),
                Width.Correct(box.Width, box.Width), Height.Correct(box.Height, box.Height));

        public double Innovation(DetectionBox box) =>
            X.Innovation(CenterX(box), box.Width) + Y.Innovation(CenterY(box), box.Height) +
            Width.Innovation(box.Width, box.Width) + Height.Innovation(box.Height, box.Height);
    }

    // Each measured box component has an independent constant-velocity Kalman filter.
    private readonly record struct KalmanAxis(double Position, double Velocity, double PositionVariance,
        double Covariance, double VelocityVariance)
    {
        public static KalmanAxis Create(double measurement, double size) =>
            new(measurement, 0, 4 * MeasurementVariance(size), 0, Square(2 * size));

        public KalmanAxis Predict(double elapsed, double size)
        {
            var velocityNoise = 4 * size * elapsed;
            var positionNoise = velocityNoise * elapsed * 0.5;
            return new KalmanAxis(Position + Velocity * elapsed, Velocity,
                PositionVariance + 2 * elapsed * Covariance + Square(elapsed) * VelocityVariance + Square(positionNoise),
                Covariance + elapsed * VelocityVariance + positionNoise * velocityNoise,
                VelocityVariance + Square(velocityNoise));
        }

        public KalmanAxis Correct(double measurement, double size)
        {
            var variance = PositionVariance + MeasurementVariance(size);
            var positionGain = PositionVariance / variance;
            var velocityGain = Covariance / variance;
            var error = measurement - Position;
            return new KalmanAxis(Position + positionGain * error, Velocity + velocityGain * error,
                (1 - positionGain) * PositionVariance, (1 - positionGain) * Covariance,
                VelocityVariance - velocityGain * Covariance);
        }

        public double Innovation(double measurement, double size) =>
            Square(measurement - Position) / (PositionVariance + MeasurementVariance(size));

        private static double MeasurementVariance(double size) => Square(Math.Max(0.001, size * 0.1));
        private static double Square(double value) => value * value;
    }
}
