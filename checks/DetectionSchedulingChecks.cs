using System.Collections.Concurrent;
using KeqCctv;

internal static class DetectionSchedulingChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows()
            ? "KeqCctv.Checks.exe" : "KeqCctv.Checks");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var access = new DeviceAccess();
        var model = new SlowModel();
        var completed = new[] { new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var received = new[] { new List<byte>(), new List<byte>() };
        await using (var detector = new PersonDetection(model, workerCount: 2))
        {
            var streams = completed.Select((done, index) => detector.RunCamera(
                $"rtsp://scheduler.fixture/{index}", executable, 20, () => .5, access, (_, pixels) =>
                {
                    received[index].Add(pixels[0]);
                    if (pixels[0] == Last(index)) done.TrySetResult();
                }, _ => { }, stop.Token)).ToArray();
            await Task.WhenAll(completed.Select(camera => camera.Task)).WaitAsync(stop.Token);
            await stop.CancelAsync();
            await Task.WhenAll(streams);
        }
        check(model.ConcurrentCameras, "detection scheduler runs two cameras concurrently");
        check(!model.SameCameraOverlap && received.All(frames =>
            frames.Zip(frames.Skip(1), (before, after) => before < after).All(inOrder => inOrder)),
            "parallel inference preserves frame order and runs one call at a time per camera");
        check(received.Select((frames, index) => frames.Count < 30 && frames[^1] == Last(index)).All(keptLatest => keptLatest),
            "inference keeps the latest pending frame per camera when the detector is busy");
    }

    internal static async Task WriteFrames(string url)
    {
        var offset = url.EndsWith("/0", StringComparison.Ordinal) ? 20 : 120;
        var stdout = Console.OpenStandardOutput();
        var frame = new byte[MediaEngine.Stride * MediaEngine.Height];
        for (var index = 0; index < 30; index++)
        {
            await Console.Error.WriteLineAsync($"[Parsed_showinfo_0] n: {index} pts: {index} pts_time:{index} s:640x360");
            frame[0] = (byte)(offset + index);
            await stdout.WriteAsync(frame);
            await Task.Delay(14);
        }
        Console.ReadLine();
    }

    private static int Last(int index) => (index == 0 ? 20 : 120) + 29;

    private sealed class SlowModel : IObjectDetectionModel
    {
        private readonly ConcurrentDictionary<int, int> active = new();
        private int concurrentCameras;
        private int sameCameraOverlap;
        public bool ConcurrentCameras => concurrentCameras != 0;
        public bool SameCameraOverlap => sameCameraOverlap != 0;

        public IReadOnlyList<DetectionBox> Detect(ReadOnlySpan<byte> bgr, VideoFrameArea source, CancellationToken token,
            double confidence = .25)
        {
            var camera = bgr[0] < 100 ? 0 : 1;
            if (active.AddOrUpdate(camera, 1, (_, count) => count + 1) > 1) Interlocked.Exchange(ref sameCameraOverlap, 1);
            try
            {
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                while (System.Diagnostics.Stopwatch.GetElapsedTime(started) < TimeSpan.FromMilliseconds(140))
                {
                    if (active.TryGetValue(1 - camera, out var other) && other > 0)
                        Interlocked.Exchange(ref concurrentCameras, 1);
                    if (token.WaitHandle.WaitOne(5)) token.ThrowIfCancellationRequested();
                }
                return [];
            }
            finally { active.AddOrUpdate(camera, 0, (_, count) => count - 1); }
        }

        public void Dispose() { }
    }
}
