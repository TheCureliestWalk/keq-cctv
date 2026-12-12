using System.Buffers;
using System.Diagnostics;
using KeqCctv;

internal static class LiveLatencyChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var now = Stopwatch.Frequency * 10;
        long AtAge(int milliseconds) => now - Stopwatch.Frequency * milliseconds / 1000;
        using var frames = new FrameBuffer();
        foreach (var age in new[] { 810, 730, 361, 207, 96 })
            frames.Add(new Frame(ArrayPool<byte>.Shared.Rent(1), AtAge(age)));

        var delayedCutoff = Capture.DisplayCutoff(now, 600);
        using var delayed = frames.Take(delayedCutoff);
        check(delayedCutoff == AtAge(725) && delayed?.Timestamp == AtAge(730),
            "live video adds the saved camera delay to its 125 ms hold with irregular arrivals");

        var defaultCutoff = Capture.DisplayCutoff(now, 0);
        using var recent = frames.Take(defaultCutoff);
        using var tooNew = frames.Take(defaultCutoff);
        check(defaultCutoff == AtAge(125) && recent?.Timestamp == AtAge(207) && tooNew is null,
            "the live display selects the newest eligible frame and keeps newer arrivals queued");

        var ffmpeg = MediaEngine.Locate("");
        if (ffmpeg is null)
        {
            Console.WriteLine("SKIP live frame rate fixture because FFmpeg is unavailable");
            return;
        }

        const string url = "rtsp://127.0.0.1/live-rate-fixture";
        string[] input = ["-filter_threads", "1", "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=30:duration=2"];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var access = new DeviceAccess();
        var liveFrames = 0;
        var aspectFrames = 0;
        var playbackFrames = 0;
        TimeSpan? lastPts = null;
        var sampledFrames = 0;

        await MediaEngine.DecodeLive(ffmpeg, url, input, null, _ =>
        {
            liveFrames++;
            return ValueTask.FromResult(false);
        }, timeout.Token, access, area =>
        {
            if (area == new VideoFrameArea(80, 0, 480, 360)) aspectFrames++;
        });
        check(liveFrames == 30 && aspectFrames == liveFrames,
            "live FFmpeg delivers 30 frames in two source seconds at 15 FPS with frame geometry");

        var slowFrames = 0;
        await MediaEngine.DecodeLive(ffmpeg, url,
            ["-filter_threads", "1", "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=6:duration=2"],
            null, _ =>
            {
                slowFrames++;
                return ValueTask.FromResult(false);
            }, timeout.Token, access, _ => { });
        check(slowFrames == 12, "live FFmpeg preserves slow camera cadence without duplicating frames");

        await MediaEngine.DecodeTimed(ffmpeg, input, (_, _, pts) =>
        {
            playbackFrames++;
            lastPts = pts;
            return ValueTask.FromResult(false);
        }, timeout.Token);
        check(playbackFrames == 16 && lastPts == TimeSpan.FromSeconds(1.875) &&
            new PresentationClock(DateTimeOffset.UnixEpoch).Due(4, null) == DateTimeOffset.UnixEpoch.AddSeconds(.5),
            "FFmpeg playback and its timestamp fallback keep the 8 FPS presentation cadence");

        await MediaEngine.DecodeRemote(ffmpeg, url, input, null, (_, _, _) =>
        {
            sampledFrames++;
            return ValueTask.FromResult(false);
        }, timeout.Token, access: access, sampleFps: 3);
        check(sampledFrames == 6, "FFmpeg inference samples six real frames in two source seconds at 3 FPS");
    }
}
