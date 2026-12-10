using System.Diagnostics;
using KeqCctv;

internal static class TripwireChecks
{
    public static void Run(Action<bool, string> check)
    {
        var line = new TripwireLine(0.25, 0.50, 0.75, 0.50);
        var tracker = new TripwireTracker(line);
        Feed(tracker, 0, Box(0.5, 0.46));
        check(Feed(tracker, 330, Box(0.5, 0.506)).Count == 0 &&
              Feed(tracker, 660, Box(0.5, 0.496)).Count == 0 &&
              Feed(tracker, 990, Box(0.5, 0.46)).Count == 0,
            "tripwire ignores a person approaching the line and jittering within the deadband");

        tracker.Reset();
        Feed(tracker, 0, Box(0.5, 0.57, label: "car"));
        check(Feed(tracker, 330, Box(0.5, 0.565, label: "car")).Count == 0 &&
              Feed(tracker, 660, Box(0.51, 0.58, label: "car")).Count == 0,
            "tripwire ignores parked cars on one side");

        var forward = new TripwireTracker(line);
        Feed(forward, 0, Box(0.5, 0.43));
        var enter = Feed(forward, 330, Box(0.5, 0.57)).SingleOrDefault();
        check(enter is { Direction: "Entered", Label: "person" },
            "tripwire counts a quick crossing between two observations");
        check(Feed(forward, 660, Box(0.5, 0.504)).Count == 0 &&
              Feed(forward, 990, Box(0.5, 0.496)).Count == 0 &&
              Feed(forward, 1320, Box(0.5, 0.54)).Count == 0,
            "tripwire does not repeat an entry when a tracked person lingers on the line");
        var exit = Feed(forward, 1650, Box(0.5, 0.44)).SingleOrDefault();
        var reenter = Feed(forward, 1980, Box(0.5, 0.55)).SingleOrDefault();
        check(enter is not null && exit is { Direction: "Exited" } && reenter is { Direction: "Entered" } &&
              exit.TrackId == enter.TrackId && reenter.TrackId == enter.TrackId,
            "the same track can cross back and later enter again");

        var reverse = new TripwireTracker(line with { Reverse = true });
        Feed(reverse, 0, Box(0.5, 0.44, label: "car"));
        check(Feed(reverse, 330, Box(0.5, 0.56, label: "car")).SingleOrDefault() is
              { Direction: "Exited", Label: "car" }, "reversing the tripwire swaps the reported direction");

        tracker.Reset();
        Feed(tracker, 0, Box(0.82, 0.44));
        check(Feed(tracker, 330, Box(0.82, 0.56)).Count == 0,
            "tripwire ignores trajectories beyond the line endpoint");

        tracker.Reset();
        Feed(tracker, 0, Box(0.70, 0.47));
        Feed(tracker, 330, Box(0.76, 0.499));
        Feed(tracker, 660, Box(0.76, 0.501));
        check(Feed(tracker, 990, Box(0.72, 0.54)).Count == 0,
            "tripwire follows observed movement around the endpoint through the deadband");

        tracker.Reset();
        Feed(tracker, 0, Box(0.46, 0.37), Box(0.54, 0.63));
        Feed(tracker, 330, Box(0.53, 0.56), Box(0.47, 0.44));
        var both = Feed(tracker, 660, Box(0.51, 0.46), Box(0.49, 0.54));
        check(both.Count == 2 && both[0].TrackId != both[1].TrackId &&
              both.Select(c => c.Direction).Order().SequenceEqual(["Entered", "Exited"]),
            "tripwire follows two people in opposite directions when the detector changes box order");

        tracker.Reset();
        Feed(tracker, 0, Box(0.5, 0.45, score: 0.20));
        check(Feed(tracker, 330, Box(0.5, 0.55)).Count == 0,
            "a low-confidence box cannot create a tripwire track");
        tracker.Reset();
        Feed(tracker, 0, Box(0.5, 0.44));
        Feed(tracker, 330, Box(0.5, 0.49, score: 0.20));
        check(Feed(tracker, 660, Box(0.5, 0.54, score: 0.20)).SingleOrDefault() is { Direction: "Entered" },
            "low-confidence boxes can continue an established track across the tripwire");

        tracker.Reset();
        Feed(tracker, 0, Box(0.5, 0.45));
        check(Feed(tracker, 2200, Box(0.5, 0.55)).Count == 0, "tripwire expires tracks during a long frame gap");
        tracker.Reset();
        Feed(tracker, 0, Box(0.5, 0.45));
        tracker.Reset();
        check(Feed(tracker, 330, Box(0.5, 0.55)).Count == 0, "tripwire resets tracks across decoder reconnects");
    }

    private static DetectionBox Box(double centerX, double bottomY, double score = 0.9, string label = "person") =>
        new(centerX - 0.025, bottomY - 0.10, 0.05, 0.10, label == "car" ? 2 : 0, score, label);

    private static IReadOnlyList<TripwireCrossing> Feed(TripwireTracker tracker, int milliseconds,
        params DetectionBox[] boxes) => tracker.Update(boxes, (long)(milliseconds / 1000.0 * Stopwatch.Frequency));
}
