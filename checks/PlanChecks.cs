using System.Globalization;
using System.Text.Json;
using KeqCctv;

internal static class PlanChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var now = DateTimeOffset.UtcNow;
        var pass = new DiagnosticCheck(DiagnosticState.Pass, "sample");
        var skipped = new DiagnosticCheck(DiagnosticState.NotTested, "no video");
        var csv = RecorderDiagnostics.Csv([
            new ConnectionResult("=SUM(1,2)", 3, "Sub", now, "4.0", "fixture", pass,
                pass, pass, pass, skipped, pass, new DiagnosticCheck(DiagnosticState.NoData, "no event"), [110, 121, 143])
        ], "1.3.0");
        check(csv.Contains("\"'=SUM(1,2)\"", StringComparison.Ordinal) &&
            csv.Contains("110 / 121 / 143", StringComparison.Ordinal) &&
            csv.Contains("ONVIF subscription,ONVIF delivery", StringComparison.Ordinal) &&
            csv.Contains("No data: no event", StringComparison.Ordinal) && csv.Contains("Not tested: no video", StringComparison.Ordinal),
            "CSV retains each stage, samples and spreadsheet-safe camera names");

        var camera = Guid.NewGuid();
        var other = Guid.NewGuid();
        var legacyPerson = new Alarm(camera, new DateTimeOffset(2026, 12, 11, 4, 16, 31, TimeSpan.Zero), "Person", "Video");
        var corroboratedPerson = legacyPerson with { Sources = AlarmSource.Camera | AlarmSource.Ai };
        const string personLabel = "Person at 2026-12-11T04:16:31.0000000+00:00";
        check(legacyPerson.ToString() == personLabel && corroboratedPerson.ToString() == personLabel,
            "legacy and corroborated events have a finite alarm label");
        using (var serialized = JsonDocument.Parse(JsonSerializer.Serialize(corroboratedPerson)))
            check(corroboratedPerson.Identity == legacyPerson &&
                  corroboratedPerson.ReportedSources == (AlarmSource.Camera | AlarmSource.Ai) &&
                  !serialized.RootElement.TryGetProperty(nameof(Alarm.Identity), out _),
                "formatting preserves event identity, source attribution and serialization");

        var history = new EventHistory();
        var alarm = new Alarm(camera, now.AddSeconds(-4), "Motion", "Video", now, "source-1", "notice-5");
        check(history.Accept(alarm, now), "first device event is accepted");
        for (var i = 0; i < 20; i++)
            history.Accept(alarm with { CameraId = other, EventId = "noise-" + i }, now);
        check(!history.Accept(alarm with { ReceivedAt = now.AddSeconds(8) }, now.AddSeconds(8)),
            "a repeated event ID is filtered after reconnect and intervening traffic");
        check(history.Accept(alarm with { CameraId = Guid.NewGuid() }, now) &&
            history.Accept(alarm with { EventId = "notice-6" }, now),
            "close events survive when the channel or device event identifier differs");
        var fallback = new EventHistory();
        check(fallback.Accept(alarm with { EventId = "" }, now) &&
            !fallback.Accept(alarm with { EventId = "", Time = alarm.Time.AddMilliseconds(400) }, now),
            "nearby repeated events without an ID are treated as the same alert");
        fallback.Load([alarm], now.AddSeconds(12));
        check(!fallback.Accept(alarm, now.AddSeconds(13)), "stored event identity survives application restart");

        var detections = new EventHistory();
        var ai = alarm with { Kind = "Person", Topic = EventHistory.AiPersonTopic, EventId = "", SourceToken = "" };
        check(detections.Accept(ai, now) &&
              !detections.Accept(alarm with { Kind = "Person", Time = ai.Time.AddSeconds(1) }, now) &&
              detections.Accept(alarm, now) &&
              detections.Accept(ai with { CameraId = other }, now) &&
              detections.Accept(ai with { Time = ai.Time.AddSeconds(4) }, now),
            "AI and ONVIF person notices coalesce within one camera without dropping motion or subsequent events");

        var eventRoot = Directory.CreateTempSubdirectory("KeqCctv-EventSources-");
        try
        {
            var eventArchive = new Archive(eventRoot.FullName);
            var devicePerson = alarm with { Kind = "Person", Time = ai.Time.AddSeconds(1) };
            // The first line predates explicit source flags.
            File.WriteAllText(Path.Combine(eventRoot.FullName, "events.jsonl"),
                JsonSerializer.Serialize(new
                {
                    ai.CameraId, ai.Time, ai.Kind, ai.Topic, ai.ReceivedAt, ai.SourceToken, ai.EventId, ai.State
                }) + Environment.NewLine);
            var original = eventArchive.ReadAlarms().Single();
            check(original.ReportedSources == AlarmSource.Ai && devicePerson.ReportedSources == AlarmSource.Camera,
                "legacy AI and camera events derive their sources from the original alarm");
            detections.Load([original], now);
            eventArchive.TrackEvent(original);
            check(!detections.Accept(devicePerson, now, out var confirmed) &&
                  confirmed is { Sources: AlarmSource.Ai | AlarmSource.Camera } && confirmed.Identity == original.Identity,
                "corroboration adds both sources while preserving the original alarm identity");
            if (confirmed is not null) eventArchive.AddAlarm(confirmed);
            var restored = new Archive(eventRoot.FullName).ReadAlarms().Single();
            check(restored.ReportedSources == (AlarmSource.Ai | AlarmSource.Camera) &&
                  restored.Identity == original.Identity &&
                  (await eventArchive.ReadEventClipAsync(restored)).Availability == EventClipAvailability.Pending,
                "both sources survive restart and the enriched alarm can still open the same pending clip");
        }
        finally { eventRoot.Delete(recursive: true); }

        var recorder = new Camera(camera, "Fixture", DefaultRecorder.StreamUrl(3, true), "", "", "", "", false, 0);
        check(DeviceAddress.CameraStream(recorder, sub: false) == DefaultRecorder.StreamUrl(3, false) &&
              DeviceAddress.CameraStream(recorder, sub: true) == DefaultRecorder.StreamUrl(3, true),
            "a recorder camera derives main and substream without changing its wall selection");
        var manual = recorder with { Stream = "rtsp://fixture.example/live" };
        check(DeviceAddress.CameraStream(manual, sub: false) == "rtsp://fixture.example/live" &&
              DeviceAddress.CameraStream(manual, sub: true) is null &&
              DeviceAddress.CameraStream(manual with { SubStream = "rtsp://fixture.example/sub" }, sub: true) ==
                "rtsp://fixture.example/sub",
            "legacy manual cameras retain their live source and use an explicit substream for detection");
        var legacySettings = JsonSerializer.Deserialize<Settings>("""{"Ffmpeg":"","Archive":"fixture","Cameras":[]}""");
        check(legacySettings is { AiEnabled: false, AiModel: "", AiFramesPerSecond: 3 },
            "existing settings load with AI detection off and a three FPS target");

        var timeSource = new ManualTime();
        var slow = new PlaybackClock(timeSource);
        slow.Set(now, true, .25);
        timeSource.Timestamp += 4 * TimeSpan.TicksPerSecond;
        check(slow.Now == now.AddSeconds(1), "clip playback at quarter speed advances one media second in four seconds");

        check(MediaEngine.ParsePresentation("[Parsed_showinfo_4 @ 00001] n:  1 pts: 31 pts_time:3.875 fmt:bgr24",
                out var ordinal, out var pts) && ordinal == 1 && pts == TimeSpan.FromSeconds(3.875),
            "FFmpeg presentation timestamp is decoded with its frame ordinal");
        check(!MediaEngine.ParsePresentation("[Parsed_showinfo_0] n: 2 pts:NOPTS pts_time:NOPTS", out _, out _),
            "missing presentation time selects the fallback");
        var available = new PresentationClock(now);
        check(available.Due(0, TimeSpan.FromSeconds(3.625)) == now &&
            available.Due(1, TimeSpan.FromSeconds(3.875)) == now.AddMilliseconds(250) &&
            available.Due(2, null) == now.AddMilliseconds(250),
            "replay retains irregular frame timing and never schedules backward on a missing timestamp");

        var executable = Path.Combine(AppContext.BaseDirectory, "KeqCctv.Checks.exe");
        var decoded = new List<(byte Sample, TimeSpan? Presentation)>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await MediaEngine.DecodeTimed(executable, ["-i", "timing-fixture.mkv"], (bytes, _, time) =>
        {
            decoded.Add((bytes[0], time));
            return ValueTask.FromResult(false);
        }, timeout.Token);
        check(decoded.SequenceEqual(new (byte, TimeSpan?)[] { (24, TimeSpan.FromSeconds(3.625)), (48, TimeSpan.FromSeconds(3.875)) }),
            "decoder pairs each raw frame with its reported presentation timestamp");

        var legacy = new List<TimeSpan?>();
        await MediaEngine.DecodeTimed(executable, ["-i", "legacy-timing-fixture.mkv"], (_, _, time) =>
        {
            legacy.Add(time);
            return ValueTask.FromResult(false);
        }, timeout.Token);
        check(legacy.Count == 2 && legacy.All(time => time is null),
            "a media engine without timestamp options falls back to the legacy pipeline");

        var target1 = new PresentationClock(now);
        var target2 = new PresentationClock(now);
        var all = Enumerable.Range(0, 20).All(i => target1.Due(i, TimeSpan.FromMilliseconds(5000 + i * 170)) ==
            target2.Due(i, TimeSpan.FromMilliseconds(9000 + i * 170)));
        check(all, "twenty sample positions from distinct media clocks align to the same requested timeline");

        using var switchTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var held = new PlaybackClock();
        held.Set(now, false);
        for (var passNumber = 0; passNumber < 2; passNumber++)
        {
            var players = Enumerable.Range(0, 6).Select(_ => new Replay(executable, new Clip("fixture.mkv", now,
                now.AddSeconds(5)), now, held)).ToArray();
            try
            {
                while (players.Any(player => !player.HasFrame && !player.Failed))
                    await Task.Delay(25, switchTimeout.Token);
                check(players.All(player => player.HasFrame), $"six playback workers deliver frames on simulated switch {passNumber + 1}");
            }
            finally
            {
                foreach (var player in players) player.Dispose();
                await Task.WhenAll(players.Select(player => player.Completion)).WaitAsync(switchTimeout.Token);
            }
        }
        check(true, "leaving playback closes the workers across repeated six-camera switches");

        var oldPolicy = JsonSerializer.Deserialize<StoragePolicy>("""{"LimitGiB":42,"KeepDays":30}""");
        check(oldPolicy is { LimitGiB: 42, KeepDays: 30, EndBasedRetentionConfirmed: false },
            "legacy quota and retention configuration loads with the new deletion rule paused");

        var temp = Directory.CreateTempSubdirectory("KeqPlanChecks-").FullName;
        try
        {
            var automaticModel = Path.Combine(temp, "yolo26n.onnx");
            var selectedModel = Path.Combine(temp, "selected.onnx");
            var nano = Path.Combine(temp, "rfdetr-nano.onnx");
            File.WriteAllBytes(automaticModel, []);
            File.WriteAllBytes(selectedModel, []);
            File.WriteAllBytes(nano, []);
            var defaults = Settings.Defaults;
            check(defaults.ResolveAiModel(temp) == automaticModel &&
                  (defaults with { AiModel = selectedModel }).ResolveAiModel(temp) == selectedModel &&
                  (defaults with { AiModel = Path.Combine(temp, "missing.onnx") }).ResolveAiModel(temp) is null,
                "AI discovers the local default model and preserves a custom model choice");

            var crop = new DetectionRegion(.25, .2, .5, .6);
            var line = new TripwireLine(.3, .55, .7, .55, Reverse: true);
            var framed = new DetectionBox(.375, .25, .25, .5, 2, .84, "car");
            var full = DetectionGeometry.ToContent(framed, new VideoFrameArea(160, 0, 320, 360), crop);
            var projected = DetectionGeometry.ToPaddedFrame(full, new VideoFrameArea(0, 20, 640, 320));
            check(Math.Abs(projected.X - .375) < .001 && Math.Abs(projected.Y - 132d / 360) < .001 &&
                Math.Abs(projected.Width - .25) < .001 && projected is { ClassId: 2, Label: "car", Score: .84 },
                "cropped and padded detections preserve class, confidence and the full-frame box");
            var privateCamera = manual with { DetectionCrop = crop, Tripwire = line, Password = "fixture-recorder-secret",
                MainStream = "rtsp://camera.example/high", SubStream = "rtsp://camera.example/low" };
            var database = Path.Combine(temp, "config.db");
            var selected = defaults with { Cameras = [privateCamera], AiDetector = DetectionModelKind.RfDetr,
                AiModel = selectedModel, RfDetrModel = nano, PersonTracking = true, TrailMethod = TrackingMethod.DeepSort };
            ConfigStore.Save(database, selected);
            var loaded = ConfigStore.Load(database);
            check(loaded.Cameras.Single() == privateCamera && loaded.AiDetector == DetectionModelKind.RfDetr &&
                loaded.ResolveAiModel(temp) == nano && loaded.ResolveAiModel(temp, DetectionModelKind.Yolo26n) == selectedModel,
                "SQLite reload restores model choice, both local paths, camera credentials, crop and tripwire");
            check(loaded.PersonTracking && loaded.TrailMethod == TrackingMethod.DeepSort &&
                !defaults.PersonTracking && defaults.TrailMethod == TrackingMethod.ByteTrack,
                "SQLite persists the person trail toggle and tracking method with compatible defaults");
            check(File.ReadAllBytes(database).AsSpan().IndexOf("fixture-recorder-secret"u8) < 0,
                "SQLite stores recorder credentials with Windows DPAPI");
            check(DeviceAddress.DetectionStream(privateCamera) == privateCamera.MainStream &&
                DeviceAddress.DetectionStream(privateCamera with { DetectionCrop = null }) == privateCamera.SubStream &&
                DeviceAddress.DetectionStream(manual with { Tripwire = line }) == manual.Stream,
                "detection uses Main for a crop, Sub by default, and a configured tripwire can use a main-only camera");
            var protectedSettings = Path.Combine(temp, "legacy.dpapi");
            Settings.SaveProtected(protectedSettings, selected);
            check(Settings.LoadProtected<Settings>(protectedSettings)?.Cameras.Single() == privateCamera,
                "DPAPI settings can carry camera geometry and preserve credentials");

            var archive = new Archive(temp);
            var session = archive.NewSession(camera);
            Directory.CreateDirectory(session);
            var expired = Path.Combine(session, "track-000000000.mkv");
            var recent = Path.Combine(session, "track-000000001.mkv");
            var partial = Path.Combine(session, "track-000000002.mkv");
            var epoch = now.AddDays(-40);
            foreach (var file in new[] { expired, recent, partial }) File.WriteAllBytes(file, [10, 20, 30]);
            File.SetLastWriteTimeUtc(recent, now.AddDays(-50).UtcDateTime);
            File.WriteAllText(Path.Combine(session, "epoch"), epoch.ToString("O"));
            var later = (now.AddHours(-2) - epoch).TotalSeconds.ToString("F3", CultureInfo.InvariantCulture);
            var end = (now.AddHours(-1) - epoch).TotalSeconds.ToString("F3", CultureInfo.InvariantCulture);
            File.WriteAllText(Path.Combine(session, "index.csv"),
                $"track-000000000.mkv,0,20\ntrack-000000001.mkv,{later},{end}\ntrack-000000002.mkv,40,60");
            var orphan = archive.NewSession(camera);
            Directory.CreateDirectory(orphan);
            File.WriteAllBytes(Path.Combine(orphan, "import.media.partial"), [1, 2, 3]);

            check(archive.Read(camera).Count == 2 &&
                archive.Read(camera, now.AddHours(-3), now).Single().File == recent,
                "recovery and date filtering include only finalized segments within the requested dates");
            var storage = new ArchiveStorage(temp, new StoragePolicy(50, 30, true));
            check(storage.PreviewRetention(30) is { Count: 1, Bytes: 3 }, "retention preview counts by recording end, even after file modification");
            using (var lease = storage.Pin(expired))
            {
                check(lease is not null && storage.PreviewRetention(30).Count == 0, "retention preview excludes active playback");
                storage.Inspect(refresh: true, prune: true);
                check(File.Exists(expired), "retention cannot delete a pinned clip");
            }
            new ArchiveStorage(temp, new StoragePolicy(50, 30, true)).Inspect(refresh: true, prune: true);
            check(!File.Exists(expired) && File.Exists(recent) && File.Exists(partial) &&
                archive.Read(camera).Single().File == recent,
                "retention deletes the closed old recording and preserves recent and unfinished data");

            var original = Path.Combine(temp, "source.mp4");
            File.WriteAllBytes(original, [3, 1, 4]);
            archive.AddImport(other, original, now.AddSeconds(-3), 2);
            var copied = archive.Read(other).Single();
            check(copied.Start.Offset == TimeSpan.Zero && File.Exists(original) &&
                !Directory.EnumerateFiles(Path.GetDirectoryName(copied.File)!, "*.partial").Any(),
                "import commits in UTC, leaves the source clip and cleans up staging files on success");
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        public long Timestamp { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Timestamp;
    }
}
