using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace KeqCctv;

internal readonly record struct VideoFrameArea(int X, int Y, int Width, int Height);

internal sealed class Frame(byte[] pixels, long timestamp, VideoFrameArea? videoArea = null,
    IReadOnlyList<DetectionBox>? recordedDetections = null) : IDisposable
{
    public byte[] Pixels { get; } = pixels;
    public long Timestamp { get; } = timestamp;
    public VideoFrameArea? VideoArea { get; } = videoArea;
    public IReadOnlyList<DetectionBox>? RecordedDetections { get; } = recordedDetections;
    public void Dispose() => ArrayPool<byte>.Shared.Return(Pixels);
}

internal sealed class FrameBuffer : IDisposable
{
    private readonly Queue<Frame> queue = new();
    private bool closed;

    public void Add(Frame frame)
    {
        lock (queue)
        {
            if (closed) { frame.Dispose(); return; }
            queue.Enqueue(frame);
            while (queue.Count > 36) queue.Dequeue().Dispose();
        }
    }

    public Frame? Take(long cutoff)
    {
        lock (queue)
        {
            Frame? result = null;
            while (queue.TryPeek(out var head) && head.Timestamp <= cutoff)
            {
                result?.Dispose();
                result = queue.Dequeue();
            }
            return result;
        }
    }

    public void Dispose()
    {
        lock (queue)
        {
            closed = true;
            while (queue.TryDequeue(out var frame)) frame.Dispose();
        }
    }
}

internal sealed class PlaybackClock(TimeProvider? time = null)
{
    private readonly object gate = new();
    private readonly TimeProvider source = time ?? TimeProvider.System;
    private DateTimeOffset anchor = DateTimeOffset.Now;
    private long? started;
    private double rate = 1;
    private DateTimeOffset Position => started is { } instant ? anchor + source.GetElapsedTime(instant) * rate : anchor;
    public DateTimeOffset Now { get { lock (gate) return Position; } }
    public bool Playing { get { lock (gate) return started.HasValue; } }

    public void Set(DateTimeOffset position, bool playing, double speed = 1)
    {
        lock (gate)
        {
            anchor = position;
            rate = speed;
            started = playing ? source.GetTimestamp() : null;
        }
    }
}

internal sealed class Capture
{
    private const int DisplayHoldMs = 125;
    private readonly CancellationTokenSource stop = new();
    public FrameBuffer Frames { get; } = new();
    public string Status { get; private set; } = "Connecting";

    private readonly Task worker;

    public static long DisplayCutoff(long now, int cameraDelayMs) =>
        now - Stopwatch.Frequency * (DisplayHoldMs + (long)cameraDelayMs) / 1000;

    public Capture(Camera camera, string ffmpeg, Archive archive, DeviceAccess? access = null)
    {
        var token = stop.Token;
        worker = Task.Run(() => Run(ffmpeg, camera, archive, token, access), token);
    }

    private async Task Run(string ffmpeg, Camera camera, Archive archive, CancellationToken token, DeviceAccess? access)
    {
        while (!token.IsCancellationRequested)
        {
            var warning = camera.Record ? archive.Storage.Inspect(prune: true).Block() : null;
            var session = camera.Record && warning is null ? archive.NewSession(camera.Id) : null;
            using var active = CancellationTokenSource.CreateLinkedTokenSource(token);
            var monitor = camera.Record ? MonitorStorage(archive.Storage, session is not null, active) : Task.CompletedTask;
            try
            {
                if (session is not null) Directory.CreateDirectory(session);
                Status = "Connecting";
                var url = DeviceAddress.Stream(camera);
                var start = new List<string>
                    { "-filter_threads", "1", "-rtsp_transport", "tcp", "-timeout", "7000000", "-threads", "2", "-i", url };
                if (session is not null)
                    start.AddRange(["-map", "0:v:0", "-map", "0:a:0?", "-c", "copy", "-f", "segment",
                        "-segment_time", "20", "-reset_timestamps", "1", "-segment_list", "index.csv",
                        "-segment_list_type", "csv", "track-%09d.mkv"]);
                var first = true;
                VideoFrameArea? area = null;
                await MediaEngine.DecodeLive(ffmpeg, url, start, session, pixels =>
                {
                    if (first)
                    {
                        first = false;
                        if (session is not null)
                            File.WriteAllText(Path.Combine(session, "epoch"),
                                DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                        Status = session is not null ? "Live · recording" : warning is null ? "Live" : "Live · recording paused";
                    }
                    Frames.Add(new Frame(pixels, Stopwatch.GetTimestamp(), area));
                    return ValueTask.FromResult(true);
                }, active.Token, access: access, videoArea: measured => area = measured);
                Status = "Stream ended · retrying";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (OperationCanceledException) when (active.IsCancellationRequested) { continue; }
            catch (DeviceAccessException e) { Status = e.Message; break; }
            catch (MediaException e) { Status = e.Message; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                Status = session is not null && e is UnauthorizedAccessException
                    ? "Archive folder unavailable" : "Connection failed · retrying";
            }
            finally
            {
                await active.CancelAsync();
                await monitor;
            }
            try { await Task.Delay(TimeSpan.FromSeconds(4), token); }
            catch (OperationCanceledException) { break; }
        }
    }

    private static async Task MonitorStorage(ArchiveStorage storage, bool recording, CancellationTokenSource active)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), active.Token);
                var allowed = storage.Inspect(prune: true).Block() is null;
                if (allowed == recording) continue;
                await active.CancelAsync();
                return;
            }
        }
        catch (OperationCanceledException) when (active.IsCancellationRequested) { }
    }

    public async Task Stop()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        try { await worker.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        finally { Frames.Dispose(); stop.Dispose(); }
    }
}

internal sealed class PresentationClock(DateTimeOffset anchor)
{
    private TimeSpan? origin;
    private TimeSpan last;

    public DateTimeOffset Due(long frame, TimeSpan? pts)
    {
        var synthetic = TimeSpan.FromSeconds((double)frame / MediaEngine.PlaybackFps);
        if (pts is { } timestamp) origin ??= timestamp - synthetic;
        var relative = pts is { } actual && origin is { } first ? actual - first : synthetic;
        if (relative < last) relative = last;
        last = relative;
        return anchor.ToUniversalTime() + relative;
    }
}

internal sealed class Replay : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    public FrameBuffer Frames { get; } = new();
    public string Status { get; private set; } = "Loading recording";

    private readonly Task worker;
    private volatile bool failed;
    private volatile bool hasFrame;
    private volatile bool mediaTimestamps;
    public bool Failed => failed;
    public string? AccessError { get; private set; }
    public bool HasFrame => hasFrame;
    public bool HasMediaTimestamps => mediaTimestamps;
    internal Task Completion => worker;

    public Replay(string ffmpeg, Clip clip, DateTimeOffset from, PlaybackClock clock, Camera? camera = null,
        int offsetMinutes = 420, IDisposable? recordingLease = null, DeviceAccess? access = null,
        Archive? detectionArchive = null, Guid? detectionCamera = null)
    {
        var token = stop.Token;
        var remote = clip.NvrChannel is not null && camera is not null;
        var inputs = remote
            ? Recorder.ReplayUrls(camera!, clip.NvrChannel!.Value, from, clip.End, offsetMinutes)
                .Select(url => new[] { "-rtsp_transport", "tcp", "-timeout", "6500000", "-i", url }).ToArray()
            : new[] { new[] { "-protocol_whitelist", "file,crypto,data", "-ss",
                Math.Max(0, (from - clip.Start).TotalSeconds).ToString("0.000", CultureInfo.InvariantCulture), "-i", clip.File } };

        worker = Task.Run(async () =>
        {
            try
            {
                var stoppedLabel = remote ? "Recorder replay unavailable" : "Recording unavailable";
                var overlay = !remote && detectionCamera is { } cameraId
                    ? detectionArchive?.ReadDetectionTimeline(cameraId, from, clip.End, token) : null;
                foreach (var input in inputs)
                {
                    var decoded = false;
                    var presentation = new PresentationClock(from);
                    VideoFrameArea? videoArea = null;
                    try
                    {
                        async ValueTask<bool> Receive(byte[] pixels, long frame, TimeSpan? pts)
                        {
                            decoded = true;
                            mediaTimestamps = pts.HasValue;
                            var due = presentation.Due(frame, pts);
                            while (clock.Now < due) await Task.Delay(25, token);
                            token.ThrowIfCancellationRequested();
                            if (clock.Now - due > TimeSpan.FromMilliseconds(500)) return false;
                            Status = remote ? "NVR playback" : "Playback";
                            var boxes = videoArea is { } area && overlay is not null ? overlay.At(due, area) : [];
                            Frames.Add(new Frame(pixels, 0, videoArea, boxes));
                            hasFrame = true;
                            return true;
                        }
                        if (remote)
                            await MediaEngine.DecodeRemote(ffmpeg, input[^1], input, null, Receive, token, timed: true, access: access);
                        else
                            await MediaEngine.DecodeTimed(ffmpeg, input, Receive, token, videoArea: area => videoArea = area);
                        if (decoded) return;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                    catch (DeviceAccessException e) { AccessError = stoppedLabel = e.Message; break; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                    {
                        if (decoded)
                        {
                            if (e is MediaException media) stoppedLabel = media.Message;
                            break;
                        }
                    }
                }

                Status = stoppedLabel;
                failed = true;
            }
            finally { recordingLease?.Dispose(); }
        });
    }

    public void Dispose()
    {
        stop.Cancel();
        Frames.Dispose();
        _ = worker.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
    }
}

internal sealed class MediaException(string message, bool timingUnavailable = false) : IOException(message)
{
    public bool TimingUnavailable { get; } = timingUnavailable;
}

internal static class MediaEngine
{
    public const int Width = 640;
    public const int Height = 360;
    public const int PlaybackFps = 8;
    public const int Stride = Width * 3;
    private const int LiveFps = 15;
    private const int FrameBytes = Stride * Height;

    public static string? Locate(string preferred)
    {
        if (File.Exists(preferred)) return preferred;
        var local = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(local)) return local;
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (directory.Length == 0) continue;
            var candidate = Path.Combine(directory.Trim('"'), "ffmpeg.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    internal static Process Start(string executable, IEnumerable<string> arguments, string? directory = null)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, CreateNoWindow = true,
            WorkingDirectory = directory ?? AppContext.BaseDirectory
        };
        start.Environment.Remove("FFREPORT");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new IOException("The media process could not be opened.");
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    public static Task Decode(string ffmpeg, IEnumerable<string> input, string? directory,
        Func<byte[], long, ValueTask<bool>> receive, CancellationToken token) =>
        DecodeCore(ffmpeg, input, directory, (bytes, frame, _) => receive(bytes, frame), false, token);

    public static Task DecodeLive(string ffmpeg, string url, IEnumerable<string> input, string? directory,
        Func<byte[], ValueTask<bool>> receive, CancellationToken token, DeviceAccess? access,
        Action<VideoFrameArea?> videoArea) =>
        DecodeRemote(ffmpeg, url, input, directory, (pixels, _, _) => receive(pixels), token,
            access: access, videoArea: videoArea, outputFps: LiveFps);

    public static async Task DecodeRemote(string ffmpeg, string url, IEnumerable<string> input, string? directory,
        Func<byte[], long, TimeSpan?, ValueTask<bool>> receive, CancellationToken token, bool timed = false,
        AccessTestRun? test = null, DeviceAccess? access = null, Action<VideoFrameArea?>? videoArea = null,
        int? sampleFps = null, DetectionRegion? crop = null, int outputFps = PlaybackFps)
    {
        using var lease = await (access ?? DeviceAccess.Shared).Open(AccessKey.Rtsp(new Uri(url)), AccessProtocol.Rtsp,
            token, test).ConfigureAwait(false);
        var first = true;
        ValueTask<bool> Receive(byte[] pixels, long frame, TimeSpan? pts)
        {
            if (first)
            {
                first = false;
                lease.Accepted();
            }
            return receive(pixels, frame, pts);
        }

        try
        {
            try
            {
                await (timed
                    ? DecodeTimed(ffmpeg, input, Receive, lease.Token, lease, crop)
                    : DecodeCore(ffmpeg, input, directory, Receive, false, lease.Token, lease, videoArea, sampleFps,
                        crop, outputFps))
                    .ConfigureAwait(false);
            }
            catch (MediaException e) when (e.TimingUnavailable && first && videoArea is not null && sampleFps is null)
            {
                await DecodeCore(ffmpeg, input, directory, Receive, false, lease.Token, lease, crop: crop)
                    .ConfigureAwait(false);
            }
        }
        catch (DeviceAccessException e) { lease.Reject(e.Failure); throw; }
        catch (OperationCanceledException) when (lease.BlockedDuringOperation() is { } blocked) { throw blocked; }
    }

    public static async Task DecodeTimed(string ffmpeg, IEnumerable<string> input,
        Func<byte[], long, TimeSpan?, ValueTask<bool>> receive, CancellationToken token, DeviceAccess.Lease? lease = null,
        DetectionRegion? crop = null, Action<VideoFrameArea?>? videoArea = null)
    {
        var received = false;
        try
        {
            await DecodeCore(ffmpeg, input, null, (bytes, index, pts) =>
            {
                received = true;
                return receive(bytes, index, pts);
            }, true, token, lease, videoArea, crop: crop);
        }
        catch (MediaException e) when (e.TimingUnavailable && !received)
        {
            await DecodeCore(ffmpeg, input, null, receive, false, token, lease, crop: crop);
        }
    }

    private static async Task DecodeCore(string ffmpeg, IEnumerable<string> input, string? directory,
        Func<byte[], long, TimeSpan?, ValueTask<bool>> receive, bool timed, CancellationToken token,
        DeviceAccess.Lease? lease = null, Action<VideoFrameArea?>? videoArea = null, int? sampleFps = null,
        DetectionRegion? crop = null, int outputFps = PlaybackFps)
    {
        var measure = timed || videoArea is not null;
        var sampledRate = sampleFps ?? (outputFps == LiveFps ? outputFps : (int?)null);
        var rateFilter = sampledRate is int rate ? SamplingFilter(rate) : $"fps={outputFps}";
        var cropFilter = crop is null ? "" : $",{CropFilter(crop)}";
        const string ShowFrame = ",showinfo=checksum=0";
        string[] render = ["-map", "0:v:0", "-vf",
            $"{rateFilter}{cropFilter},scale={Width}:{Height}:force_original_aspect_ratio=decrease:force_divisible_by=2" +
            (videoArea is not null ? ShowFrame : "") + $",pad={Width}:{Height}:(ow-iw)/2:(oh-ih)/2,setsar=1" +
            (timed && videoArea is null ? ShowFrame : ""),
            "-an", .. (timed || sampledRate.HasValue ? new[] { "-fps_mode", "passthrough" } : Array.Empty<string>()),
            "-c:v", "rawvideo", "-threads:v", "1", "-pix_fmt", "bgr24", "-f", "rawvideo", "pipe:1"];
        token.ThrowIfCancellationRequested();
        Process Launch(CancellationToken _) =>
            Start(ffmpeg, ["-hide_banner", "-loglevel", measure ? "info" : "error", "-nostats", "-y", .. input, .. render], directory);
        using var process = lease is null ? Launch(token) : lease.Start(Launch);
        var timing = measure ? new TimestampPipe() : null;
        var stderr = ReadDiagnostic(process.StandardError, timing);
        using var cancellation = token.Register(() =>
        {
            // Let the segmenter close any in-progress recording before terminating.
            if (directory is not null)
            {
                try
                {
                    process.StandardInput.WriteLine("q");
                    process.StandardInput.Flush();
                    if (process.WaitForExit(1250)) return;
                }
                catch (InvalidOperationException) { }
                catch (IOException) { }
            }
            Kill(process);
        });
        var stream = process.StandardOutput.BaseStream;
        try
        {
            for (long frame = 0; ; frame++)
            {
                var buffer = ArrayPool<byte>.Shared.Rent(FrameBytes);
                var transferred = false;
                try
                {
                    if (await stream.ReadAtLeastAsync(buffer.AsMemory(0, FrameBytes), FrameBytes, false, token)
                        != FrameBytes) break;
                    var metadata = timing is null ? default : await timing.Get(frame, token);
                    videoArea?.Invoke(metadata.Area);
                    transferred = await receive(buffer, frame, timed ? metadata.Time : null);
                }
                finally { if (!transferred) ArrayPool<byte>.Shared.Return(buffer); }
            }
            await process.WaitForExitAsync(token);
            var diagnostic = await stderr;
            if (process.ExitCode != 0) throw diagnostic;
        }
        finally { Kill(process); }
    }

    private static readonly Regex ShowInfo = new(
        @"\bn:\s*(?<frame>\d+)\s+pts:\s*\S+\s+pts_time:(?<pts>\S+)");
    private static readonly Regex ShowInfoSize = new(@"\bs:(?<width>\d+)x(?<height>\d+)\b");

    internal static string SamplingFilter(int rate)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rate, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rate, 20);
        // Admit at most one real frame in each source-time slot without synthesizing frames.
        return $"select='isnan(t)+isnan(prev_selected_t)+gt(floor((t-start_t)*{rate}+1e-6),floor((prev_selected_t-start_t)*{rate}+1e-6))'";
    }

    private static string CropFilter(DetectionRegion crop)
    {
        if (!crop.IsValid) throw new ArgumentOutOfRangeException(nameof(crop));

        return FormattableString.Invariant(
            $"crop=w='max(2,iw*{crop.Width})':h='max(2,ih*{crop.Height})':x=iw*{crop.X}:y=ih*{crop.Y}:exact=1");
    }

    internal static bool ParsePresentation(string line, out long index, out TimeSpan time)
    {
        index = 0;
        time = default;
        if (!line.Contains("showinfo", StringComparison.OrdinalIgnoreCase)) return false;
        var values = ShowInfo.Match(line);
        if (!values.Success || !long.TryParse(values.Groups["frame"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out index) ||
            !double.TryParse(values.Groups["pts"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
            !double.IsFinite(seconds) || Math.Abs(seconds) > 315_576_000) return false;
        time = TimeSpan.FromSeconds(seconds);
        return true;
    }

    internal static bool ParseVideoArea(string line, out long index, out VideoFrameArea area)
    {
        area = default;
        index = 0;
        if (!line.Contains("showinfo", StringComparison.OrdinalIgnoreCase)) return false;
        var frame = ShowInfo.Match(line);
        if (!frame.Success || !long.TryParse(frame.Groups["frame"].Value, NumberStyles.None,
                CultureInfo.InvariantCulture, out index) || ReadVideoArea(line) is not { } parsed) return false;
        area = parsed;
        return true;
    }

    private static VideoFrameArea? ReadVideoArea(string line)
    {
        var size = ShowInfoSize.Match(line);
        if (!size.Success || !int.TryParse(size.Groups["width"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var width) ||
            !int.TryParse(size.Groups["height"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var height) ||
            width <= 0 || width > Width || height <= 0 || height > Height) return null;
        return new VideoFrameArea((Width - width) / 2, (Height - height) / 2, width, height);
    }

    private readonly record struct FrameMetadata(TimeSpan? Time, VideoFrameArea? Area);

    private sealed class TimestampPipe
    {
        private readonly ConcurrentDictionary<long, FrameMetadata> metadata = new();
        private long previousIndex = -1;
        private long frameOffset;
        public volatile bool Complete;

        public void Add(long index, FrameMetadata frame)
        {
            if (index <= previousIndex) frameOffset += previousIndex + 1;
            previousIndex = index;
            var sequence = index + frameOffset;
            metadata[sequence] = frame;
            if (sequence >= 64) metadata.TryRemove(sequence - 64, out _);
        }

        public async ValueTask<FrameMetadata> Get(long index, CancellationToken token)
        {
            var started = Stopwatch.GetTimestamp();
            do
            {
                if (metadata.TryRemove(index, out var value)) return value;
                if (Complete) return default;
                await Task.Delay(10, token);
            } while (Stopwatch.GetElapsedTime(started).TotalMilliseconds < 100);
            return metadata.TryRemove(index, out var last) ? last : default;
        }
    }

    private static async Task<IOException> ReadDiagnostic(StreamReader reader, TimestampPipe? timing)
    {
        var code = 0;
        AccessFailure? access = null;
        try
        {
            while (await reader.ReadLineAsync() is { } text)
            {
                if (timing is not null && ParsePresentation(text, out var frame, out var pts))
                    timing.Add(frame, new FrameMetadata(pts, ReadVideoArea(text)));
                else if (timing is not null && ParseVideoArea(text, out frame, out var area))
                    timing.Add(frame, new FrameMetadata(null, area));
                if (ReadRtspFailure(text) is { } failure &&
                    (failure == AccessFailure.Locked || access is not (AccessFailure.Locked or AccessFailure.Rejected)))
                    access = failure;
                if (code == 0 && text.Contains("404 Not Found", StringComparison.OrdinalIgnoreCase)) code = 404;
                else if (code == 0 && text.Contains("timed out", StringComparison.OrdinalIgnoreCase)) code = 408;
                else if (code == 0 && timing is not null &&
                    (text.Contains("Unrecognized option 'fps_mode'", StringComparison.OrdinalIgnoreCase) ||
                     text.Contains("No such filter: 'showinfo'", StringComparison.OrdinalIgnoreCase) ||
                     text.Contains("Option 'checksum' not found", StringComparison.OrdinalIgnoreCase))) code = 422;
            }
        }
        finally { if (timing is not null) timing.Complete = true; }
        if (access is { } rejection) return new DeviceAccessException(rejection);
        return code switch
        {
            404 => new MediaException("Stream not found"),
            408 => new MediaException("Video connection timed out"),
            422 => new MediaException("Video timestamps unavailable on this FFmpeg build", timingUnavailable: true),
            _ => new MediaException("Video decoding failed")
        };
    }

    internal static AccessFailure? ReadRtspFailure(string line)
    {
        var diagnostic = line.Split(["rtsp://", "rtsps://"], 2, StringSplitOptions.None)[0];
        const string Reply = "Server returned ";
        const string Failed = " failed: ";
        var start = diagnostic.IndexOf(Reply, StringComparison.OrdinalIgnoreCase);
        if (start >= 0) start += Reply.Length;
        else
        {
            if (!diagnostic.Contains("] method ", StringComparison.OrdinalIgnoreCase)) return null;
            start = diagnostic.IndexOf(Failed, StringComparison.OrdinalIgnoreCase);
            if (start < 0) return null;
            start += Failed.Length;
        }
        if (!int.TryParse(diagnostic.AsSpan(start, Math.Min(3, diagnostic.Length - start)), out var status)) return null;
        return DeviceAccessException.FromResponse((System.Net.HttpStatusCode)status, diagnostic[start..]);
    }

    public static async Task<string> Version(string? ffmpeg, CancellationToken token)
    {
        if (ffmpeg is null) return "";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var process = Start(ffmpeg, ["-version"]);
            using var stop = timeout.Token.Register(() => Kill(process));
            var error = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(error, process.WaitForExitAsync(timeout.Token));
            var first = output.Split('\n', 2)[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var version = first.Length >= 3 && first[0] == "ffmpeg" && first[1] == "version" ? first[2].Trim() : "";
            return version.Length <= 64 && version.All(c => char.IsAsciiLetterOrDigit(c) || ".-_+".Contains(c)) ? version : "";
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return ""; }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException) { return ""; }
    }

    public static async Task<double> Duration(string ffmpeg, string path, CancellationToken token)
    {
        var probe = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? "", "ffprobe.exe");
        if (!File.Exists(probe)) throw new FileNotFoundException("Place ffprobe.exe next to ffmpeg.exe to import clips.");
        using var process = Start(probe, ["-v", "error", "-protocol_whitelist", "file,crypto,data",
            "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", "-i", path]);
        using var cancel = token.Register(() => Kill(process));
        var discard = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        var result = await process.StandardOutput.ReadToEndAsync(token);
        await Task.WhenAll(process.WaitForExitAsync(token), discard);
        if (process.ExitCode != 0 || !double.TryParse(result.Trim(), CultureInfo.InvariantCulture, out var duration) ||
            !double.IsFinite(duration) || duration <= 0)
            throw new IOException("The clip has no readable duration.");
        return duration;
    }
}
