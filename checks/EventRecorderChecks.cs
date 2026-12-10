using KeqCctv;

internal static class EventRecorderChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "KeqCctvEvents-" + Guid.NewGuid().ToString("N"));
        try
        {
            var archive = new Archive(root);
            var time = DateTimeOffset.UtcNow.AddDays(-2);
            var first = new Alarm(Guid.NewGuid(), time, "Motion", "fixture");
            var second = first with { Time = time.AddSeconds(16), Kind = "Person" };
            var otherCamera = first with { CameraId = Guid.NewGuid() };
            var windows = new EventWindows();
            windows.Add(first);
            check(windows.TakeReady(time.AddSeconds(39)).Count == 0,
                "event windows wait for delayed overlapping notifications");
            windows.Add(second);
            windows.Add(otherCamera);
            var ready = windows.TakeReady(time.AddSeconds(56));
            var shared = ready.Single(window => window.CameraId == first.CameraId);
            check(ready.Count == 2 && shared.Alarms.Count == 2 && shared.Start == time.AddSeconds(-10) &&
                shared.End == time.AddSeconds(26), "overlapping events share a window only on their camera");

            check((await archive.ReadEventClipAsync(first)).Availability == EventClipAvailability.Unavailable,
                "legacy alarm without event footage has no pending clip");
            archive.TrackEvent(first);
            check((await archive.ReadEventClipAsync(first)).Availability == EventClipAvailability.Pending,
                "queued alarm has a pending clip");

            var session = archive.NewSession(first.CameraId);
            Directory.CreateDirectory(session);
            File.WriteAllBytes(Path.Combine(session, "event.partial"), [1, 2, 3]);
            archive.PublishEventClip(shared, session, [new(time.AddSeconds(-6), time.AddSeconds(4)),
                new(time.AddSeconds(6), time.AddSeconds(28))]);
            var restarted = new Archive(root);
            var firstClip = await restarted.ReadEventClipAsync(first);
            var secondClip = await restarted.ReadEventClipAsync(second);
            check(firstClip.Availability == EventClipAvailability.Partial && firstClip.AvailableRanges.Count == 2 &&
                firstClip.WindowStart == time.AddSeconds(-10), "event footage exposes startup and reconnect gaps after restart");
            check(secondClip.Availability == EventClipAvailability.Complete && secondClip.Coverage == firstClip.Coverage &&
                secondClip.AvailableRanges.Single() == new EventCoverageRange(time.AddSeconds(6), time.AddSeconds(26)),
                "second event resolves the same media with its own twenty-second bounds");

            restarted.Storage.Inspect(refresh: true, prune: true);
            check(File.Exists(firstClip.Coverage!.File), "event retention defaults to off");
            var retaining = new Archive(root, new StoragePolicy(50, 1, true));
            check(retaining.Storage.PreviewRetention(1).Count == 1, "retention counts shared event media once");
            using (var pin = restarted.Storage.Pin(firstClip.Coverage.File))
            {
                retaining.Storage.Inspect(refresh: true, prune: true);
                check(pin is not null && File.Exists(firstClip.Coverage.File), "open event media is protected from retention");
            }
            retaining = new Archive(root, new StoragePolicy(50, 1, true));
            retaining.Storage.Inspect(refresh: true, prune: true);
            check((await retaining.ReadEventClipAsync(first)).Availability == EventClipAvailability.Expired &&
                (await retaining.ReadEventClipAsync(second)).Availability == EventClipAvailability.Expired &&
                retaining.Storage.PreviewRetention(1).Count == 0, "retention expires every link to the removed media");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
