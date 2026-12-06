using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;

namespace KeqCctv;

internal enum DiagnosticState { Pass, Fail, NoData, NotTested }

internal sealed record DiagnosticCheck(DiagnosticState State, string Detail)
{
    public override string ToString() =>
        $"{(State == DiagnosticState.NoData ? "No data" : State == DiagnosticState.NotTested ? "Not tested" : State.ToString())}: {Detail}";
}

internal sealed record ConnectionResult(
    string Camera, int? Channel, string StreamType, DateTimeOffset CheckedAt, string Firmware, string Engine,
    DiagnosticCheck Network, DiagnosticCheck Access, DiagnosticCheck Video, DiagnosticCheck Index,
    DiagnosticCheck Replay, DiagnosticCheck Subscription, DiagnosticCheck Delivery, IReadOnlyList<long> FirstFrameMs,
    AccessRecord? Login = null)
{
    public string FirstFrames => FirstFrameMs.Count == 0 ? "" : string.Join(" / ", FirstFrameMs);
    public string LoginStatus => Login?.Failure is { } failure ? new DeviceAccessException(failure).Message : "";
}

internal static class RecorderDiagnostics
{
    private const int Samples = 5;
    private static DiagnosticCheck Pass(string detail) => new(DiagnosticState.Pass, detail);
    private static DiagnosticCheck Fail(string detail) => new(DiagnosticState.Fail, detail);
    private static DiagnosticCheck Missing(string detail) => new(DiagnosticState.NoData, detail);
    private static DiagnosticCheck Skip(string detail) => new(DiagnosticState.NotTested, detail);

    private static CancellationTokenSource Deadline(CancellationToken token, int seconds)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        return timeout;
    }

    public static async Task<ConnectionResult> Test(Camera camera, Settings settings, string? ffmpeg, CancellationToken token,
        AccessTestRun? test = null, DeviceAccess? access = null)
    {
        var checkedAt = DateTimeOffset.UtcNow;
        if (DeviceAddress.Parse(camera.Stream, "rtsp", "rtsps") is not { } stream)
        {
            var skipped = Skip("Invalid stream URL");
            return new(camera.Name, null, "Unknown", checkedAt, "", "", Fail("Invalid stream URL"),
                skipped, skipped, skipped, skipped, skipped, skipped, []);
        }

        var rtsp = AccessKey.Rtsp(new Uri(DeviceAddress.Stream(camera)));
        var onvif = AccessKey.Onvif(camera);
        access ??= DeviceAccess.Shared;
        var status = access.Status(rtsp);
        var blocked = status?.Failure is { } failure && (failure != AccessFailure.NeedsTest || test is null)
            ? new DeviceAccessException(failure).Message : null;
        var network = blocked is null ? await Reach(stream, token) : Skip(blocked);
        var video = network.State == DiagnosticState.Pass
            ? await ReadVideo(camera, ffmpeg, token, test, access)
            : (blocked is null ? Skip("RTSP port unavailable") : Fail(blocked),
                Skip(blocked ?? "RTSP port unavailable"), (IReadOnlyList<long>)[]);
        var recordings = await Recordings(camera, settings, ffmpeg, token, test, access);
        var eventResults = await EventService(camera, token, test, access);
        return new ConnectionResult(camera.Name, Recorder.Channel(camera), StreamType(stream), checkedAt,
            eventResults.Firmware, await MediaEngine.Version(ffmpeg, token), network, video.Item1, video.Item2,
            recordings.Index, recordings.Replay, eventResults.Subscription, eventResults.Delivery, video.Item3,
            access.Status(rtsp) ?? access.Status(onvif) ?? access.Status(AccessKey.Index(camera)));
    }

    internal static string StreamType(Uri stream)
    {
        foreach (var parameter in stream.Query.TrimStart('?').Split('&'))
        {
            var part = parameter.Split('=', 2);
            if (part.Length == 2 && part[0].Equals("subtype", StringComparison.OrdinalIgnoreCase))
                return part[1] switch { "0" => "Main", "1" => "Sub", _ => "Other" };
        }
        return "Unknown";
    }

    internal static string Csv(IEnumerable<ConnectionResult> rows, string appVersion)
    {
        static string Cell(string value)
        {
            // Spreadsheet programs treat these prefixes as formulas even in quoted CSV cells.
            var first = value.AsSpan().TrimStart();
            if ((!first.IsEmpty && "=+-@".Contains(first[0])) ||
                (value.Length > 0 && value[0] is '\t' or '\r' or '\n')) value = "'" + value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        var output = new System.Text.StringBuilder();
        output.AppendLine("App version,Camera,Channel,Stream,Checked UTC,NVR firmware,FFmpeg,Network,RTSP access,Video,First frame ms,NVR index,NVR replay,ONVIF subscription,ONVIF delivery,Login protection,Login status UTC");
        foreach (var row in rows)
        {
            string[] values = [appVersion, row.Camera, row.Channel?.ToString(CultureInfo.InvariantCulture) ?? "",
                row.StreamType, row.CheckedAt.ToString("O", CultureInfo.InvariantCulture), row.Firmware, row.Engine,
                row.Network.ToString(), row.Access.ToString(), row.Video.ToString(), row.FirstFrames, row.Index.ToString(),
                row.Replay.ToString(), row.Subscription.ToString(), row.Delivery.ToString(), row.LoginStatus,
                row.Login?.CheckedUtc.ToString("O", CultureInfo.InvariantCulture) ?? ""];
            output.AppendLine(string.Join(",", values.Select(Cell)));
        }
        return output.ToString();
    }

    private static async Task<DiagnosticCheck> Reach(Uri stream, CancellationToken token)
    {
        using var tcp = new TcpClient();
        using var timeout = Deadline(token, 4);
        try
        {
            await tcp.ConnectAsync(stream.DnsSafeHost, stream.Port > 0 ? stream.Port : stream.Scheme == "rtsps" ? 322 : 554, timeout.Token);
            return Pass("RTSP port reachable");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Fail("Connection timed out"); }
        catch (SocketException error)
        {
            return Fail(error.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => "RTSP port refused",
                SocketError.AccessDenied => "Network access blocked",
                SocketError.HostNotFound or SocketError.NoData => "Host could not be resolved",
                SocketError.TimedOut => "Connection timed out",
                _ => "Host unreachable"
            });
        }
    }

    private static async Task<(DiagnosticCheck Access, DiagnosticCheck Video, IReadOnlyList<long> FirstMs)> ReadVideo(
        Camera camera, string? ffmpeg, CancellationToken token, AccessTestRun? test, DeviceAccess access)
    {
        if (ffmpeg is null) return (Skip("FFmpeg missing"), Skip("FFmpeg missing"), []);
        var url = DeviceAddress.Stream(camera);
        var samples = new List<long>(Samples);
        for (var attempt = 0; attempt < Samples; attempt++)
        {
            var result = await Probe(ffmpeg, url, token, test, access);
            if (result.Milliseconds is long time)
            {
                samples.Add(time);
                continue;
            }
            var accessCheck = result.Denied ? Fail(result.Message) : samples.Count > 0
                ? Pass("Accepted on at least one open") : Skip("No conclusive authorization result");
            return (accessCheck, Fail($"{samples.Count}/{Samples} decoded. {result.Message}"), samples);
        }
        return (Pass("Stream opened"), Pass($"{samples.Count}/{Samples} opens decoded"), samples);
    }

    private static async Task<(long? Milliseconds, bool Denied, string Message)> Probe(
        string ffmpeg, string url, CancellationToken token, AccessTestRun? test, DeviceAccess access)
    {
        using var timeout = Deadline(token, 10);
        try
        {
            long? firstFrame = null;
            var start = Stopwatch.GetTimestamp();
            await MediaEngine.DecodeRemote(ffmpeg, url, ["-rtsp_transport", "tcp", "-timeout", "5000000", "-i",
                url, "-frames:v", "1"], null, (_, _, _) =>
                {
                    firstFrame ??= (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    return ValueTask.FromResult(false);
                }, timeout.Token, test: test, access: access);
            return (firstFrame, false, "No video frame");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return (null, false, "Video timed out"); }
        catch (DeviceAccessException e) { return (null, true, e.Message); }
        catch (MediaException e) { return (null, false, e.Message); }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        { return (null, false, "Video engine could not open the stream"); }
    }

    private static async Task<(DiagnosticCheck Subscription, DiagnosticCheck Delivery, string Firmware)> EventService(
        Camera camera, CancellationToken token, AccessTestRun? test, DeviceAccess access)
    {
        if (camera.Onvif.Length == 0) return (Skip("ONVIF not configured"), Skip("ONVIF not configured"), "");
        using var setup = Deadline(token, 18);
        using var receive = CancellationTokenSource.CreateLinkedTokenSource(token);
        var subscribed = false;
        var types = new HashSet<string>(StringComparer.Ordinal);
        var firmware = "";
        try
        {
            using var client = new Onvif(camera.Onvif, camera.Username, camera.Password, access: access, test: test);
            var device = await client.Inspect(setup.Token);
            firmware = device.Firmware;
            if (device.Events is null)
                return (Missing("No event service advertised"), Skip("No event service"), firmware);
            var source = await client.EventSource(device, camera, setup.Token);
            if (source is null)
                return (Skip("Channel source could not be mapped"), Skip("Channel source unresolved"), firmware);

            receive.CancelAfter(TimeSpan.FromSeconds(14));
            await client.Watch(device.Events, source, _ => subscribed = true, notice =>
            {
                types.Add(notice.Kind);
                if (types.Contains("Motion") && types.Contains("Person")) receive.Cancel();
            }, receive.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (!subscribed) return (Fail("ONVIF setup timed out"), Skip("Subscription not established"), firmware);
        }
        catch (Exception e) when (e is IOException or HttpRequestException or System.Xml.XmlException or ArgumentException)
        {
            return (subscribed ? Pass("Subscription opened") : Fail(OnvifFailure(e)),
                subscribed && types.Count > 0 ? Pass(string.Join(", ", types.Order())) :
                subscribed ? Fail("Event poll failed") : Skip("Subscription not established"),
                firmware);
        }
        return (subscribed ? Pass("Subscription opened") : Fail("Subscription did not start"),
            types.Count > 0 ? Pass(string.Join(", ", types.Order())) : Missing("No event observed during the test"), firmware);
    }

    private static string OnvifFailure(Exception e) =>
        e is DeviceAccessException ? e.Message : "ONVIF service unavailable";

    private static async Task<(DiagnosticCheck Index, DiagnosticCheck Replay)> Recordings(
        Camera camera, Settings settings, string? ffmpeg, CancellationToken token, AccessTestRun? test, DeviceAccess access)
    {
        if (Recorder.Channel(camera) is not int channel)
            return (Skip("PC archive only"), Skip("PC archive only"));
        using var device = Recorder.For(camera, settings.RecorderOffsetMinutes, test, access);
        if (device is null) return (Skip("Recorder address mismatch"), Skip("Recorder address mismatch"));
        using var timeout = Deadline(token, 12);
        IReadOnlyList<Clip> tracks;
        try
        {
            var now = DateTimeOffset.UtcNow;
            tracks = await device.Index(channel, now.AddDays(-1), now, timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return (Fail("Recording index timed out"), Skip("Index unavailable")); }
        catch (Exception e) when (e is IOException or HttpRequestException)
        { return (Fail(e is IOException ? e.Message : "Recording index unreachable"), Skip("Index unavailable")); }

        if (tracks.Count == 0) return (Missing("Index reachable, no recent recordings"), Skip("No recent recordings"));
        var index = Pass($"{tracks.Count} recent recordings");
        if (ffmpeg is null) return (index, Skip("FFmpeg missing"));

        var sample = tracks[^1];
        var end = sample.Start.AddSeconds(8);
        if (end > sample.End) end = sample.End;
        var alternatives = Recorder.ReplayUrls(camera, channel, sample.Start, end, settings.RecorderOffsetMinutes);
        var failure = "No video frame";
        foreach (var url in alternatives)
        {
            var probe = await Probe(ffmpeg, url, token, test, access);
            if (probe.Milliseconds is long ms) return (index, Pass($"Replay frame in {ms} ms"));
            failure = probe.Message;
            if (probe.Denied) break;
        }
        return (index, Fail(failure));
    }
}
