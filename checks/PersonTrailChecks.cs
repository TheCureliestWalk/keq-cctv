using System.Diagnostics;
using KeqCctv;

internal static class PersonTrailChecks
{
    public static void Run(Action<bool, string> check)
    {
        foreach (var method in Enum.GetValues<TrackingMethod>())
        {
            CheckWalking(method, check);
            CheckCrossing(method, check);
        }

        var byteTrack = new PersonTrailTracker(TrackingMethod.ByteTrack, 0.50);
        check(Feed(byteTrack, 0, Person(0.25, score: 0.20)).Count == 0,
            "ByteTrack ignores low confidence detections when creating new tracks");
        var active = Feed(byteTrack, 250, Person(0.25)).Single();
        var recovered = Feed(byteTrack, 500, Person(0.28, score: 0.20)).Single();
        check(recovered.Id == active.Id && recovered.Points.Count == 2,
            "ByteTrack continues a visible track with a low confidence detection");
        Feed(byteTrack, 750);
        check(Feed(byteTrack, 1000, Person(0.30, score: 0.20)).Count == 0,
            "ByteTrack requires a high confidence detection to recover a lost track");
        var sparse = new PersonTrailTracker(TrackingMethod.ByteTrack, 0.50);
        var sparseStart = Feed(sparse, 0, Person(0.25)).Single();
        var nextSparse = Feed(sparse, 1700, Person(0.25)).Single();
        check(sparseStart.Id == nextSparse.Id && nextSparse.Points[^1].BreakBefore,
            "ByteTrack preserves stationary identity across a delayed frame and breaks the trail");

        var deepSort = new PersonTrailTracker(TrackingMethod.DeepSort, 0.50);
        var first = Person(0.43, appearance: [10, 0]);
        var second = Person(0.57, appearance: [0, 5]);
        var original = Feed(deepSort, 0, first, second);
        Feed(deepSort, 250, first, second);
        var crossed = Feed(deepSort, 500, Person(0.53, appearance: [3, 0]), Person(0.47, appearance: [0, 2]));
        check(LastX(crossed, original[0].Id) is > 0.50 && LastX(crossed, original[1].Id) is < 0.50,
            "Deep SORT uses cosine distance to preserve identities when the geometry favors swapping them");

        var slowSort = new PersonTrailTracker(TrackingMethod.Sort, 0.50);
        var slowStart = Feed(slowSort, 0, Person(0.25)).Single();
        var nextSlow = Feed(slowSort, 1100, Person(0.28)).Single();
        check(slowStart.Id == nextSlow.Id && !nextSlow.Points[^1].BreakBefore,
            "SORT maintains a continuous trail at one observation per second with capture jitter");
    }

    private static void CheckWalking(TrackingMethod method, Action<bool, string> check)
    {
        var tracker = new PersonTrailTracker(method, 0.50);
        var first = Feed(tracker, 0, Person(0.25)).Single();
        var next = Feed(tracker, 250, Person(0.28, 0.75)).Single();
        check(first.Id == next.Id && next.Points.Count == 2 &&
              Math.Abs(next.Points[1].X - 0.28) < 1e-9 && Math.Abs(next.Points[1].Y - 0.75) < 1e-9,
            $"{method} records observed bottom centers for the same person");
        check(first.Points.Count == 1 && Feed(tracker, 250, Person(0.75)).Count == 0,
            $"{method} publishes snapshots and ignores duplicate timestamps");
        check(Feed(tracker, 500).Count == 0, $"{method} hides a trail during an occlusion");
        var recovered = Feed(tracker, 750, Person(0.31, 0.75)).Single();
        check(recovered.Id == first.Id && recovered.Points[2].BreakBefore,
            $"{method} breaks the trail when the person returns after a missed observation");

        for (var milliseconds = 1000; milliseconds <= 6000; milliseconds += 250)
            recovered = Feed(tracker, milliseconds, Person(0.31, 0.75)).Single();
        check(recovered.Id == first.Id && recovered.Points.Count == 21 &&
              recovered.Points.All(point => point.Timestamp >= Ticks(1000)),
            $"{method} retains exactly five seconds of observed trail for a stationary person");
        var afterTimeout = Feed(tracker, 9500, Person(0.31, 0.75)).Single();
        check(afterTimeout.Id != first.Id && afterTimeout.Points.Count == 1,
            $"{method} starts a fresh trail after a track expires");
        check(Feed(tracker, 9750, new PersonObservation(new DetectionBox(0.2, 0.2, 0.2, 0.2, 2, 0.9, "car"))).Count == 0,
            $"{method} excludes non-person detections from walking trails");
    }

    private static void CheckCrossing(TrackingMethod method, Action<bool, string> check)
    {
        var tracker = new PersonTrailTracker(method, 0.50);
        var original = Feed(tracker, 0, Person(0.39), Person(0.61, 0.72));
        Feed(tracker, 250, Person(0.57, 0.72), Person(0.43));
        Feed(tracker, 500, Person(0.47), Person(0.53, 0.72));
        Feed(tracker, 750, Person(0.49, 0.72), Person(0.51));
        var crossed = Feed(tracker, 1000, Person(0.55), Person(0.45, 0.72));
        check(LastX(crossed, original[0].Id) is > 0.50 && LastX(crossed, original[1].Id) is < 0.50,
            $"{method} follows two people as their paths cross and detection order changes");
    }

    private static double? LastX(IReadOnlyList<PersonTrail> trails, long id) =>
        trails.SingleOrDefault(trail => trail.Id == id)?.Points[^1].X;

    private static PersonObservation Person(double x, double y = 0.70, double score = 0.90,
        float[]? appearance = null) => new(new DetectionBox(x - 0.07, y - 0.18, 0.14, 0.18, Score: score), appearance);

    private static IReadOnlyList<PersonTrail> Feed(PersonTrailTracker tracker, int milliseconds,
        params PersonObservation[] observations) => tracker.Update(observations, Ticks(milliseconds));

    private static long Ticks(int milliseconds) => milliseconds * Stopwatch.Frequency / 1000;
}
