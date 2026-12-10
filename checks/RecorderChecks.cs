using System.Net;
using System.Text;
using KeqCctv;

internal static class RecorderChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var start = DateTimeOffset.Parse("2026-12-05T08:30:00+07:00", System.Globalization.CultureInfo.InvariantCulture);
        var camera = new Camera(Guid.NewGuid(), "Test channel", "rtsp://nvr.fixture:554/cam/realmonitor?channel=3&subtype=1",
            "http://nvr.fixture/onvif/device_service", "viewer", "fixture-pass", "", false, 0);
        check(Recorder.Channel(camera) == 3, "legacy camera entries recover their physical recorder channel");
        var edited = camera with { Stream = DefaultRecorder.StreamUrl(4, true), RecorderChannel = 3 };
        check(Recorder.Channel(edited) == 4, "an edited RTSP channel takes precedence over stale saved channel metadata");
        check(Recorder.AdvertisedChannel(new Uri(camera.Stream), "another.fixture") is null,
            "foreign stream hosts cannot claim a recorder channel");
        var urls = Recorder.ReplayUrls(camera, 3, start, start.AddMinutes(2), 420).Select(u => new Uri(u)).ToArray();
        check(urls[0].AbsolutePath == "/rtsp/playback" && urls[0].Query.Contains("2026-12-05T01:30:00", StringComparison.Ordinal) &&
              urls[1].Query.Contains("2026_12_05_08_30_00", StringComparison.Ordinal),
            "modern replay uses UTC and the legacy replay uses recorder local time");
        check(urls.All(u => u.Host == "nvr.fixture" && u.Port == 554), "replay variants preserve the configured recorder origin");

        using var handler = new IndexFixture();
        using var backend = new Recorder(new Uri(camera.Onvif), camera.Username, camera.Password, TimeSpan.FromHours(7), handler);
        var clips = await backend.Index(3, start, start.AddMinutes(2), CancellationToken.None);
        check(clips.Single() is { NvrChannel: 3 } item && item.Start == start && item.End == start.AddMinutes(1),
            "recording index keeps only valid windows for the requested camera");
        check(handler.Calls.SequenceEqual(["factory.create", "findFile", "findNextFile", "findNextFile", "close", "destroy"]),
            "recorder search pages and releases its finder");
        check(handler.UsesLocalTime, "recording search sends the correct clock offset");

        using var denied = new IndexFixture { Denied = true };
        using var restricted = new Recorder(new Uri(camera.Onvif), camera.Username, camera.Password, TimeSpan.FromHours(7), denied);
        try
        {
            await restricted.Index(3, start, start.AddMinutes(2), CancellationToken.None);
            check(false, "restricted recorder rejected query");
        }
        catch (IOException e)
        {
            check(e.Message.Contains("denied", StringComparison.OrdinalIgnoreCase) && denied.Calls.Contains("destroy"),
                "authorization errors are shown without credentials and release the finder");
        }

        using var profiles = new ProfileFixture();
        using var client = new Onvif(camera.Onvif, camera.Username, camera.Password, profiles);
        var details = new DeviceDetails("Fixture", new Uri("http://nvr.fixture/media"), new Uri("http://nvr.fixture/events"), true, true);
        check(await client.EventSource(details, camera, CancellationToken.None) == "source-three",
            "ONVIF events are mapped by the channel advertised in the stream URI");
        profiles.Ambiguous = true;
        check(await client.EventSource(details, camera, CancellationToken.None) is null,
            "ambiguous shared event sources are withheld rather than assigned to the wrong channel");

        var executable = Path.Combine(AppContext.BaseDirectory, "KeqCctv.Checks.exe");
        var clock = new PlaybackClock();
        clock.Set(start, false);
        using var replay = new Replay(executable, clips.Single(), start, clock, camera);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!replay.HasFrame && !replay.Failed) await Task.Delay(20, timeout.Token);
        using var frame = replay.Frames.Take(long.MaxValue);
        check(frame?.Pixels[0] == 24 && replay.Status == "NVR playback", "replay tries the legacy URI when the modern recorder route is unsupported");

        var policy = new StoragePolicy(4);
        var free = 10 * StoragePolicy.GiB;
        check(new StorageStatus(policy.Limit, free, policy.Limit).Block() == "PC archive limit reached",
            "a full local archive pauses recording");
        check(new StorageStatus(0, StoragePolicy.Reserve - 1, policy.Limit).Block() == "PC disk space low",
            "local recording respects the disk free-space reserve");
        check(new StorageStatus(policy.Limit - 200, free, policy.Limit).Block(201) is not null,
            "clip imports cannot exceed the remaining archive budget");

        var temp = Directory.CreateTempSubdirectory("KeqRetentionCheck-").FullName;
        try
        {
            var folder = Path.Combine(temp, Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            string Old(string name)
            {
                var file = Path.Combine(folder, name);
                File.WriteAllBytes(file, [12, 23, 34]);
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-40));
                return file;
            }
            var expired = Old("track-000000000.mkv");
            var unwritten = Old("track-000000001.mkv");
            var unrelated = Old("family.mp4");
            var recent = Path.Combine(folder, "track-000000002.mkv");
            File.WriteAllBytes(recent, [1, 2, 3]);
            File.WriteAllText(Path.Combine(folder, "epoch"), DateTimeOffset.UtcNow.AddDays(-40).ToString("O"));
            File.WriteAllText(Path.Combine(folder, "index.csv"), "track-000000000.mkv,0,10\ntrack-000000002.mkv,3456000,3456015\n");
            var import = Path.Combine(temp, Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(import);
            var saved = Path.Combine(import, "import.mp4");
            File.WriteAllBytes(saved, [1, 2, 3]);
            File.SetLastWriteTimeUtc(saved, DateTime.UtcNow.AddDays(-40));
            File.WriteAllText(Path.Combine(import, "import.json"), "{}");

            _ = new ArchiveStorage(temp, policy).Inspect(prune: true);
            check(File.Exists(expired), "retention is off by default");
            var summary = new ArchiveStorage(temp, policy with { KeepDays = 30, EndBasedRetentionConfirmed = true }).Inspect(prune: true);
            check(summary.Error is null && !File.Exists(expired) && File.Exists(unwritten) && File.Exists(recent) &&
                File.Exists(unrelated) && File.Exists(saved),
                "opt-in retention removes only expired indexed recordings and keeps imported or unclosed files");
        }
        finally { Directory.Delete(temp, recursive: true); }
    }

    private sealed class IndexFixture : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];
        public bool Denied { get; init; }
        public bool UsesLocalTime { get; private set; }
        private int pages;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri?.Host != "nvr.fixture") throw new InvalidOperationException("Unexpected host.");
            var query = Uri.UnescapeDataString(request.RequestUri.Query);
            var action = query[8..].Split('&')[0];
            Calls.Add(action);
            if (action == "findFile")
            {
                UsesLocalTime = query.Contains("condition.Channel=3&condition.StartTime=2026-12-05 08:30:00", StringComparison.Ordinal);
                if (Denied) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }
            var result = action switch
            {
                "factory.create" => "result=0042",
                "findNextFile" when pages++ == 0 => """
                    found=3
                    items[0].Channel=2
                    items[0].StartTime=2026-12-05 08:28:00
                    items[0].EndTime=2026-12-05 08:31:00
                    items[0].Type=dav
                    items[1].Channel=3
                    items[1].StartTime=2026-12-05 08:30:20
                    items[1].EndTime=2026-12-05 08:31:00
                    items[2].Channel=2
                    items[2].StartTime=2026-12-05 08:30:40
                    items[2].EndTime=2026-12-05 08:31:00
                    items[2].Type=jpg
                    """,
                "findNextFile" => "found=0",
                _ => "OK"
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(result) });
        }
    }

    private sealed class ProfileFixture : HttpMessageHandler
    {
        public bool Ambiguous { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var content = await request.Content!.ReadAsStringAsync(token);
            var response = content.Contains("GetProfiles", StringComparison.Ordinal)
                ? "<Result><Profiles token='three'><SourceToken>source-three</SourceToken></Profiles><Profiles token='other'><SourceToken>" +
                    (Ambiguous ? "source-three" : "source-other") + "</SourceToken></Profiles></Result>"
                : "<Result><Uri>rtsp://nvr.fixture:554/cam/realmonitor?channel=" +
                    (content.Contains(">three<", StringComparison.Ordinal) ? "3" : "4") + "&amp;subtype=0</Uri></Result>";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "text/xml") };
        }
    }
}
