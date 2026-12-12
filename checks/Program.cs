using System.Buffers;
using System.Globalization;
using System.Xml.Linq;
using KeqCctv;

if (await IntegrationChecks.RunFixture(args)) return;

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    Console.WriteLine("PASS " + message);
}

var start = DateTimeOffset.Parse("2026-12-04T09:00:00+07:00", CultureInfo.InvariantCulture);
var root = Path.Combine(Path.GetTempPath(), "KeqCctvChecks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var archive = new Archive(root);
var first = Guid.NewGuid();
var second = Guid.NewGuid();
var fixture = Path.Combine(root, "synthetic.mp4");
File.WriteAllBytes(fixture, [1, 2, 3]);
archive.AddImport(first, fixture, start, 30);
archive.AddImport(second, fixture, start.AddSeconds(8), 24);
var now = start.AddSeconds(12).ToUniversalTime();
var a = Archive.Find(archive.Read(first), now);
var b = Archive.Find(archive.Read(second), now);
Check(a is not null && b is not null && (now - a.Start).TotalSeconds == 12 &&
    (now - b.Start).TotalSeconds == 4, "two cameras seek to distinct positions on one UTC timeline");
Check(Archive.Find(archive.Read(second), start.AddSeconds(3)) is null, "a camera gap stays empty");
Check(Archive.Find(archive.Read(first), start.AddSeconds(30)) is null, "clip end is an exclusive boundary");
var session = archive.NewSession(first);
Directory.CreateDirectory(session);
File.WriteAllText(Path.Combine(session, "epoch"), start.ToString("O"));
File.WriteAllText(Path.Combine(session, "index.csv"), "track-000000000.mkv,40,60\n../outside.mkv,60,70\n");
File.WriteAllBytes(Path.Combine(session, "track-000000000.mkv"), [0]);
Check(Archive.Find(archive.Read(first), start.AddSeconds(42))?.Start == start.AddSeconds(40),
    "closed recording segments use their session epoch and manifest offset");
Check(Archive.Find(archive.Read(first), start.AddSeconds(65)) is null, "invalid recording paths are ignored");

var xml = XDocument.Parse("""
    <root xmlns:tt="http://www.onvif.org/ver10/schema">
      <NotificationMessage><Topic>VideoSource/MotionAlarm</Topic><Message>
        <tt:Message UtcTime="2026-12-04T02:00:00Z" PropertyOperation="Changed">
          <tt:Source><tt:SimpleItem Name="VideoSourceToken" Value="video-1"/></tt:Source>
          <tt:Data><tt:SimpleItem Name="State" Value="true"/></tt:Data>
        </tt:Message>
      </Message></NotificationMessage>
      <NotificationMessage><Topic>RuleEngine/ObjectDetection</Topic><Message>
        <tt:Message UtcTime="2026-12-04T02:00:01Z" PropertyOperation="Changed">
          <tt:Source><tt:SimpleItem Name="VideoSourceToken" Value="video-1"/></tt:Source>
          <tt:Data><tt:SimpleItem Name="Class" Value="Human"/></tt:Data>
        </tt:Message>
      </Message></NotificationMessage>
      <NotificationMessage><Topic>VideoSource/MotionAlarm</Topic><Message>
        <tt:Message UtcTime="2026-12-04T02:00:02Z" PropertyOperation="Changed">
          <tt:Source><tt:SimpleItem Name="VideoSourceToken" Value="video-1"/></tt:Source>
          <tt:Data><tt:SimpleItem Name="State" Value="false"/></tt:Data>
        </tt:Message>
      </Message></NotificationMessage>
      <NotificationMessage><Topic>VideoSource/Person</Topic><Message>
        <tt:Message UtcTime="2026-12-04T02:00:03Z" PropertyOperation="Initialized"/>
      </Message></NotificationMessage>
    </root>
    """);
var alarms = Onvif.Parse(xml, "video-1").ToArray();
Check(alarms.Select(a => a.Kind).SequenceEqual(["Motion", "Person"]) && alarms[0].Time == start,
    "ONVIF parser reads active motion and person events in UTC");
Check(!Onvif.Parse(xml, "video-2").Any(), "events are filtered by channel source token");
Check(Onvif.Parse(xml, "").Count() == 2, "inactive and initialization notifications are ignored");
archive.AddAlarm(new Alarm(first, alarms[0].Time, alarms[0].Kind, alarms[0].Topic));
Check(archive.ReadAlarms().Single().CameraId == first, "event timestamps and channel attribution persist");

using var frames = new FrameBuffer();
Frame Fake(long t) => new(ArrayPool<byte>.Shared.Rent(1), t);
frames.Add(Fake(11));
frames.Add(Fake(13));
using var recent = frames.Take(12);
using var next = frames.Take(13);
Check(recent?.Timestamp == 11 && next?.Timestamp == 13, "live buffer respects the shared cutoff");
var clock = new PlaybackClock();
clock.Set(start, false);
Check(clock.Now == start && !clock.Playing, "paused playback clock remains exact");
clock.Set(start, true);
await Task.Delay(35);
Check(clock.Now > start && clock.Playing, "all tracks can use one advancing playback clock");

var camera = new Camera(first, "Example", "rtsp://camera.local:554/live", "", "test@user", "a:b/?#", "", false, 0);
var uri = new Uri(DeviceAddress.Stream(camera));
Check(Uri.UnescapeDataString(uri.UserInfo) == "test@user:a:b/?#" && uri.AbsolutePath == "/live",
    "RTSP credentials are encoded without altering the stream path");
Check(Onvif.DeviceUrl("camera.local:8080") == "http://camera.local:8080/onvif/device_service",
    "custom ONVIF port is preserved");

foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.Delete(path);
foreach (var folder in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
    .OrderByDescending(path => path.Length)) Directory.Delete(folder);
Directory.Delete(root);
var defaultEndpoint = Onvif.DeviceUrl(DefaultRecorder.Host);
var matching = new Camera(Guid.NewGuid(), "Recorder channel", "rtsp://camera.local/stream", defaultEndpoint,
    DefaultRecorder.Username, "fixture-only", "", false, 0);
Check(defaultEndpoint == "http://192.168.1.199/onvif/device_service" && DefaultRecorder.Username == "admin",
    "default connection addresses the requested recorder and account");
Check(DefaultRecorder.SavedPassword([]) == "" && DefaultRecorder.SavedPassword([matching]) == "fixture-only",
    "first connection prompts for a password and subsequent channels can reuse it");
Check(DefaultRecorder.SavedPassword([
    matching with { Onvif = "http://192.168.1.199:8080/onvif/device_service" },
    matching with { Username = "viewer" },
    matching with { Onvif = "http://192.168.1.198/onvif/device_service" }
]) == "", "password reuse is scoped to the same endpoint and account");
Check(DefaultRecorder.StreamUrl(1, false) == "rtsp://192.168.1.199:554/cam/realmonitor?channel=1&subtype=0"
    && DefaultRecorder.StreamUrl(8, true) == "rtsp://192.168.1.199:554/cam/realmonitor?channel=8&subtype=1",
    "recorder presets use the verified channel range, port and stream type");
await IntegrationChecks.VerifyMedia(Check);
await IntegrationChecks.VerifyOnvif(Check);

await RecorderChecks.Run(Check);

await PlanChecks.Run(Check);
await EventRecorderChecks.Run(Check);
DetectionChecks.Run(Check);
TripwireChecks.Run(Check);
PersonTrailChecks.Run(Check);
await CropInputChecks.Run(Check);
await LiveLatencyChecks.Run(Check);
await DetectionSchedulingChecks.Run(Check);
await AccessChecks.Run(Check);
