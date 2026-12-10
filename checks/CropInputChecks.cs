using KeqCctv;

internal static class CropInputChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var ffmpeg = MediaEngine.Locate("");
        if (ffmpeg is null)
        {
            Console.WriteLine("SKIP crop decode fixture because FFmpeg is unavailable");
            return;
        }

        const string url = "rtsp://127.0.0.1/crop-fixture";
        string[] input =
        [
            "-filter_threads", "1", "-f", "lavfi", "-i",
            "color=blue:size=1920x1080:rate=5:duration=0.2,drawbox=x=1440:y=540:w=480:h=540:color=red:t=fill"
        ];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var access = new DeviceAccess();

        var cropped = await Sample(new DetectionRegion(.75, .5, .25, .5));
        check(cropped is { Frames: 1, Area: { X: 160, Y: 0, Width: 320, Height: 360 }, Blue: < 15, Red: > 200 },
            "the inference crop selects the red native region and reports its padded frame area");
        var full = await Sample(null);
        check(full is { Frames: 1, Area: { X: 0, Y: 0, Width: 640, Height: 360 }, Blue: > 200, Red: < 15 },
            "uncropped inference keeps the blue center and full frame area");

        async Task<(int Frames, VideoFrameArea? Area, byte Blue, byte Red)> Sample(DetectionRegion? region)
        {
            VideoFrameArea? area = null;
            var frames = 0;
            byte blue = 0, red = 0;
            await MediaEngine.DecodeRemote(ffmpeg, url, input, null, (pixels, _, _) =>
            {
                var center = MediaEngine.Height / 2 * MediaEngine.Stride + MediaEngine.Width / 2 * 3;
                blue = pixels[center];
                red = pixels[center + 2];
                frames++;
                return ValueTask.FromResult(false);
            }, timeout.Token, access: access, videoArea: value => area = value, sampleFps: 5, crop: region);
            return (frames, area, blue, red);
        }
    }
}
