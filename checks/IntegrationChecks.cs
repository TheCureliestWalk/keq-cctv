using System.Net;
using System.Net.Http;
using System.Text;
using System.Xml.Linq;
using KeqCctv;

internal static class IntegrationChecks
{
    public static async Task<bool> RunFixture(string[] args)
    {
        if (args.Contains("-show_entries") && args.Contains("format=duration"))
        {
            Console.WriteLine("2.625");
            return true;
        }
        if (!args.Contains("pipe:1")) return false;
        if (args.FirstOrDefault(value => value.StartsWith("rtsp://scheduler.fixture/", StringComparison.Ordinal))
            is { } schedulerUrl)
        {
            await DetectionSchedulingChecks.WriteFrames(schedulerUrl);
            return true;
        }
        if (args.Any(value => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Host == "auth-test.fixture"))
        {
            var markers = Environment.GetEnvironmentVariable("KEQ_CCTV_AUTH_FIXTURE_LOG");
            if (!string.IsNullOrEmpty(markers)) File.WriteAllText(Path.Combine(markers, Guid.NewGuid() + ".attempt"), "");
            Console.Error.WriteLine("[rtsp @ fixture] method DESCRIBE failed: 401 Unauthorized");
            Environment.ExitCode = 1;
            return true;
        }
        if (args.Any(arg => arg.Contains("/rtsp/playback?", StringComparison.Ordinal)))
        {
            Console.Error.WriteLine("404 Not Found");
            Environment.ExitCode = 1;
            return true;
        }
        if (args.Contains("-segment_list"))
        {
            await File.WriteAllTextAsync("index.csv", "track-000000000.mkv,0,2.625\n");
            await File.WriteAllBytesAsync("track-000000000.mkv", [7, 8, 9]);
        }
        if (args.Contains("legacy-timing-fixture.mkv") && args.Contains("-fps_mode"))
        {
            Console.Error.WriteLine("Unrecognized option 'fps_mode'.");
            Environment.ExitCode = 1;
            return true;
        }
        if (args.Any(s => s.Contains("showinfo", StringComparison.Ordinal)))
        {
            await Console.Error.WriteLineAsync("[Parsed_showinfo_4] n: 0 pts: 29 pts_time:3.625 fmt:bgr24");
            await Console.Error.WriteLineAsync("[Parsed_showinfo_4] n: 1 pts: 31 pts_time:3.875 fmt:bgr24");
        }
        var stdout = Console.OpenStandardOutput();
        var frame = new byte[MediaEngine.Stride * MediaEngine.Height];
        if (args.Contains("-rtsp_transport") && !args.Any(arg => arg.Contains("/cam/playback?", StringComparison.Ordinal)))
        {
            var stop = Task.Run(Console.ReadLine);
            Array.Fill<byte>(frame, 54);
            while (!stop.IsCompleted)
            {
                await stdout.WriteAsync(frame);
                await stdout.FlushAsync();
                await Task.WhenAny(stop, Task.Delay(60));
            }
        }
        else
        {
            Array.Fill<byte>(frame, 24);
            await stdout.WriteAsync(frame);
            Array.Fill<byte>(frame, 48);
            await stdout.WriteAsync(frame);
            await stdout.WriteAsync(frame.AsMemory(0, 32));
        }
        return true;
    }

    public static async Task VerifyMedia(Action<bool, string> check)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows()
            ? "KeqCctv.Checks.exe" : "KeqCctv.Checks");
        var signed = new List<byte>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await MediaEngine.Decode(executable, ["-i", "fixture.mkv"], null, (bytes, _) =>
        {
            signed.Add(bytes[0]);
            return ValueTask.FromResult(false);
        }, timeout.Token);
        check(signed.SequenceEqual(new byte[] { 24, 48 }), "media process reads full frames and discards a partial final frame");

        var root = Directory.CreateTempSubdirectory("KeqMediaCheck-").FullName;
        try
        {
            var stem = Path.Combine(root, "KeqCctv.Checks");
            foreach (var suffix in new[] { ".dll", ".runtimeconfig.json", ".deps.json" })
                File.Copy(Path.Combine(AppContext.BaseDirectory, "KeqCctv.Checks" + suffix), stem + suffix);
            File.Copy(executable, Path.Combine(root, "ffprobe.exe"));
            var mockedFfmpeg = Path.Combine(root, "ffmpeg.exe");
            var duration = await MediaEngine.Duration(mockedFfmpeg, "fixture.mkv", timeout.Token);
            check(duration == 2.625, "clip import reads the duration from the media probe");

            var archive = new Archive(root);
            var camera = new Camera(Guid.NewGuid(), "Fixture", "rtsp://fixture.local/demo", "", "", "", "", true, 0);
            var capture = new Capture(camera, executable, archive);
            Frame? first = null;
            try
            {
                while (first is null)
                {
                    await Task.Delay(35, timeout.Token);
                    first = capture.Frames.Take(long.MaxValue);
                }
                check(first.Pixels[0] == 54 && capture.Status.StartsWith("Live", StringComparison.Ordinal),
                    "live capture hands frames to the wall through the process pipe");
            }
            finally
            {
                first?.Dispose();
                await capture.Stop();
            }
            var clip = archive.Read(camera.Id).Single();
            check((clip.End - clip.Start).TotalSeconds == 2.625, "capture publishes a closed local recording on shutdown");
            var clock = new PlaybackClock();
            clock.Set(clip.Start.AddSeconds(.5), false);
            using var replay = new Replay(executable, clip, clock.Now, clock);
            Frame? image = null;
            while (image is null)
            {
                await Task.Delay(35, timeout.Token);
                image = replay.Frames.Take(long.MaxValue);
            }
            using (image)
                check(image.Pixels[0] == 24 && replay.Status == "Playback", "archive replay renders a frame at the shared seek position");
            await Task.Delay(175, timeout.Token);
            using var paused = replay.Frames.Take(long.MaxValue);
            check(paused is null, "paused playback holds subsequent frames");
            clock.Set(clock.Now, true);
            Frame? resumed = null;
            while (resumed is null)
            {
                await Task.Delay(35, timeout.Token);
                resumed = replay.Frames.Take(long.MaxValue);
            }
            using (resumed)
                check(resumed.Pixels[0] == 48, "resumed playback releases frames on the shared clock");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    public static async Task VerifyOnvif(Action<bool, string> check)
    {
        using var handler = new OnvifFixture();
        using var connection = new Onvif("http://camera.fixture/onvif/device_service", "viewer", "fixture-password", handler);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var details = await connection.Inspect(timeout.Token);
        check(details.Model == "Fixture NVR" && details.Media is not null && details.Events is not null,
            "ONVIF discovery reads capabilities and device model");
        var profiles = await connection.Profiles(details.Media!, timeout.Token);
        var stream = await connection.Stream(details.Media!, profiles.Single(), timeout.Token);
        check(stream.Stream == "rtsp://camera.fixture:554/live" && stream.SourceToken == "channel-1",
            "ONVIF profile selects the stream URI and device event source");

        var messages = new List<Notice>();
        var listening = false;
        await connection.Watch(details.Events!, stream.SourceToken, state => listening = state == "Listening",
            notice => { messages.Add(notice); if (messages.Count == 2) timeout.Cancel(); }, timeout.Token);
        check(listening && messages.Select(n => n.Kind).SequenceEqual(new[] { "Motion", "Person" }),
            "ONVIF subscribes, polls and routes both supported event types");
        check(handler.Actions.Contains("UnsubscribeRequest") && handler.CheckedDigest,
            "ONVIF sends a digest login and unsubscribes on shutdown");
    }

    private sealed class OnvifFixture : HttpMessageHandler
    {
        public List<string> Actions { get; } = [];
        public bool CheckedDigest { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var xml = XDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var action = xml.Descendants().First(x => x.Name.LocalName == "Action").Value.Split('/')[^1];
            Actions.Add(action);
            var hasToken = xml.Descendants().Any(x => x.Name.LocalName == "UsernameToken");
            if (action != "GetSystemDateAndTime" && !hasToken)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            if (action != "GetSystemDateAndTime")
            {
                string Read(string name) => xml.Descendants().First(x => x.Name.LocalName == name).Value;
                var expected = Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(
                    [.. Convert.FromBase64String(Read("Nonce")), .. Encoding.UTF8.GetBytes(Read("Created") + "fixture-password")]));
                if (Read("Username") != "viewer" || Read("Password") != expected) throw new InvalidOperationException("Invalid ONVIF digest.");
                CheckedDigest = true;
            }
            const string endpoint = "http://camera.fixture";
            var body = action switch
            {
                "GetSystemDateAndTime" => "<GetSystemDateAndTimeResponse/>",
                "GetCapabilities" => $"""
                    <GetCapabilitiesResponse><Capabilities><Media><XAddr>{endpoint}/media</XAddr></Media>
                    <Events><XAddr>{endpoint}/events</XAddr></Events></Capabilities></GetCapabilitiesResponse>
                    """,
                "GetDeviceInformation" => "<Info><Manufacturer>Fixture</Manufacturer><Model>NVR</Model></Info>",
                "GetProfiles" => "<GetProfilesResponse><Profiles token='stream-1'><Name>Gate</Name><SourceToken>channel-1</SourceToken></Profiles></GetProfilesResponse>",
                "GetStreamUri" => "<GetStreamUriResponse><MediaUri><Uri>rtsp://camera.fixture:554/live</Uri></MediaUri></GetStreamUriResponse>",
                "CreatePullPointSubscriptionRequest" => $"""
                    <CreatePullPointSubscriptionResponse><SubscriptionReference>
                    <Address>{endpoint}/pull</Address></SubscriptionReference></CreatePullPointSubscriptionResponse>
                    """,
                "PullMessagesRequest" => """
                    <PullMessagesResponse>
                    <NotificationMessage><Topic>MotionAlarm</Topic><Message UtcTime="2026-12-04T02:00:00Z">
                    <Source><SimpleItem Name="Source" Value="channel-1"/></Source><Data><SimpleItem Name="State" Value="true"/></Data></Message></NotificationMessage>
                    <NotificationMessage><Topic>PersonDetection</Topic><Message UtcTime="2026-12-04T02:00:01Z">
                    <Source><SimpleItem Name="Source" Value="channel-1"/></Source><Data><SimpleItem Name="State" Value="true"/></Data></Message></NotificationMessage>
                    </PullMessagesResponse>
                    """,
                "UnsubscribeRequest" => "<UnsubscribeResponse/>",
                _ => throw new InvalidOperationException(action)
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/soap+xml") };
        }
    }
}
