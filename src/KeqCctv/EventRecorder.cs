using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace KeqCctv;

internal sealed record EventWindow(Guid CameraId, DateTimeOffset Start, DateTimeOffset End, IReadOnlyList<Alarm> Alarms);

internal sealed class EventWindows
{
    private static readonly TimeSpan Padding = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan NotificationBudget = TimeSpan.FromSeconds(20);
    private readonly List<EventWindow> windows = [];
    public static TimeSpan BufferAge { get; } = Padding + NotificationBudget + TimeSpan.FromSeconds(15);

    public static EventCoverageRange Bounds(DateTimeOffset time) => new(Shift(time, -Padding), Shift(time, Padding));

    public void Add(Alarm alarm)
    {
        var bounds = Bounds(alarm.Time);
        var start = bounds.Start;
        var end = bounds.End;
        List<Alarm> alarms = [alarm];
        var overlapping = windows.Where(window => window.CameraId == alarm.CameraId &&
            window.Start < end && window.End > start).ToArray();
        foreach (var window in overlapping)
        {
            if (window.Start < start) start = window.Start;
            if (window.End > end) end = window.End;
            alarms.AddRange(window.Alarms);
            windows.Remove(window);
        }
        windows.Add(new EventWindow(alarm.CameraId, start, end, alarms));
    }

    public IReadOnlyList<EventWindow> TakeReady(DateTimeOffset now, bool flush = false)
    {
        var cutoff = Shift(now, -Padding - NotificationBudget);
        var ready = windows.Where(window => flush || window.End <= cutoff).OrderBy(window => window.Start).ToArray();
        foreach (var window in ready) windows.Remove(window);
        return ready;
    }

    public bool Needs(Clip segment) => windows.Any(window => segment.Start < window.End && segment.End > window.Start);

    private static DateTimeOffset Shift(DateTimeOffset time, TimeSpan offset) =>
        new(Math.Clamp(time.UtcTicks + offset.Ticks, DateTimeOffset.MinValue.UtcTicks, DateTimeOffset.MaxValue.UtcTicks), TimeSpan.Zero);
}

internal sealed class EventRecorder
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(4);
    private readonly Camera camera;
    private readonly string ffmpeg;
    private readonly Archive archive;
    private readonly DeviceAccess access;
    private readonly CancellationTokenSource stop = new();
    private readonly object gate = new();
    private readonly Queue<Alarm> inbox = new();
    private readonly EventWindows windows = new();
    private readonly List<Buffer> buffers = [];
    private readonly Task worker;
    private Task? stopping;
    private volatile string status = "Preparing event buffer";

    public string Status => status;

    public EventRecorder(Camera camera, string ffmpeg, Archive archive, DeviceAccess? access = null)
    {
        this.camera = camera;
        this.ffmpeg = ffmpeg;
        this.archive = archive;
        this.access = access ?? DeviceAccess.Shared;
        worker = Task.Run(Run);
    }

    public bool Enqueue(Alarm alarm)
    {
        lock (gate)
        {
            if (stopping is not null || alarm.CameraId != camera.Id ||
                alarm.Kind is not ("Motion" or "Person" or "Entered" or "Exited") ||
                !archive.TrackEvent(alarm)) return false;
            inbox.Enqueue(alarm);
            return true;
        }
    }

    public Task Stop()
    {
        lock (gate) return stopping ??= StopCore();
    }

    private async Task StopCore()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        try { await worker.ConfigureAwait(false); }
        finally { stop.Dispose(); }
    }

    private async Task Run()
    {
        var token = stop.Token;
        Buffer? active = null;
        var retryAt = DateTimeOffset.MinValue;
        try
        {
            try { archive.RemoveStaleEventBuffers(camera.Id); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { status = "Event archive unavailable"; }
            while (!token.IsCancellationRequested)
            {
                var now = DateTimeOffset.UtcNow;
                DrainInbox();
                foreach (var buffer in buffers) buffer.Refresh();
                await SaveReady(now, flush: false).ConfigureAwait(false);
                Trim(now);

                if (active is { } source && source.Work.IsCompleted)
                {
                    await source.Work.ConfigureAwait(false);
                    active = null;
                    retryAt = now + RetryDelay;
                }
                var warning = archive.Storage.InspectEventBuffer().Block();
                if (warning is not null && active is not null) await active.Cancel().ConfigureAwait(false);
                if (warning is not null) status = warning;
                else if (active is null && now >= retryAt)
                {
                    try
                    {
                        active = new Buffer(archive.NewSession(camera.Id), token);
                        buffers.Add(active);
                        active.Work = Capture(active);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        retryAt = now + RetryDelay;
                        status = "Event archive unavailable";
                    }
                }
                await Task.Delay(Poll, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (active is not null)
            {
                await active.Cancel().ConfigureAwait(false);
                await active.Work.ConfigureAwait(false);
            }
            DrainInbox();
            foreach (var buffer in buffers) buffer.Refresh();
            await SaveReady(DateTimeOffset.UtcNow, flush: true).ConfigureAwait(false);
            foreach (var buffer in buffers) buffer.Dispose();
        }
    }

    private void DrainInbox()
    {
        lock (gate)
            while (inbox.TryDequeue(out var alarm)) windows.Add(alarm);
    }

    private void Trim(DateTimeOffset now)
    {
        var cutoff = now - EventWindows.BufferAge;
        foreach (var buffer in buffers)
        foreach (var segment in buffer.Tracks.Values.Where(track => track.End < cutoff && !windows.Needs(track)).ToArray())
        {
            try
            {
                File.Delete(segment.File);
                buffer.Tracks.Remove(segment.File);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        for (var i = buffers.Count - 1; i >= 0; i--)
            if (buffers[i].Work.IsCompleted && buffers[i].Tracks.Count == 0)
            {
                buffers[i].Dispose();
                buffers.RemoveAt(i);
            }
    }

    private async Task SaveReady(DateTimeOffset now, bool flush)
    {
        foreach (var window in windows.TakeReady(now, flush))
        {
            try
            {
                var tracks = buffers.SelectMany(buffer => buffer.Tracks.Values)
                    .Where(track => track.Start < window.End && track.End > window.Start);
                var segments = SelectSegments(tracks);
                if (segments.Length > 0) await Save(window, segments).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or OperationCanceledException)
            { status = e is ArchiveCapacityException ? e.Message : "Event recording could not be saved"; }
            finally
            {
                foreach (var alarm in window.Alarms) archive.UntrackEvent(alarm);
            }
        }
    }

    internal static Clip[] SelectSegments(IEnumerable<Clip> tracks)
    {
        var result = new List<Clip>();
        foreach (var track in tracks.OrderBy(t => t.Start).ThenByDescending(t => t.End))
        {
            // A reconnect can supply timestamps slightly earlier than the previous connection's tail.
            // Keep the earlier complete segment and resume at the first independently decodable boundary.
            if (result.Count == 0 || track.Start >= result[^1].End - TimeSpan.FromMilliseconds(25)) result.Add(track);
        }
        return result.ToArray();
    }

    internal static EventCoverageRange[] Ranges(Clip[] segments)
    {
        var result = new List<EventCoverageRange>();
        foreach (var segment in segments)
        {
            if (result.Count > 0 && segment.Start <= result[^1].End + TimeSpan.FromMilliseconds(100))
                result[^1] = result[^1] with { End = segment.End > result[^1].End ? segment.End : result[^1].End };
            else result.Add(new EventCoverageRange(segment.Start, segment.End));
        }
        return result.ToArray();
    }

    private async Task Save(EventWindow window, Clip[] segments)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        await archive.EventWrites.WaitAsync(token).ConfigureAwait(false);
        var session = archive.NewSession(camera.Id);
        var saved = false;
        try
        {
            var bytes = segments.Sum(segment => new FileInfo(segment.File).Length);
            const long muxerMargin = 128 * 1024;
            var limit = bytes + muxerMargin;
            if (archive.Storage.Inspect(refresh: true, prune: true).Block(limit + muxerMargin) is { } warning)
                throw new ArchiveCapacityException(warning);
            Directory.CreateDirectory(session);
            await Remux(ffmpeg, segments, session, limit, token).ConfigureAwait(false);
            var status = archive.Storage.Inspect(refresh: true);
            if (status.WriteHeadroom < muxerMargin) throw new ArchiveCapacityException(status.Block(muxerMargin)!);
            archive.PublishEventClip(window, session, Ranges(segments));
            saved = true;
        }
        finally
        {
            if (!saved) Archive.RemoveEventSession(session);
            archive.EventWrites.Release();
        }
    }

    internal static async Task Remux(string ffmpeg, Clip[] segments, string session, long limit, CancellationToken token)
    {
        var lines = new List<string> { "ffconcat version 1.0" };
        for (var i = 0; i < segments.Length; i++)
        {
            var path = Path.GetFullPath(segments[i].File).Replace('\\', '/').Replace("'", "'\\''", StringComparison.Ordinal);
            lines.Add($"file '{path}'");
            if (i + 1 < segments.Length)
                lines.Add(FormattableString.Invariant($"duration {(segments[i + 1].Start - segments[i].Start).TotalSeconds:0.000000}"));
        }
        var index = Path.Combine(session, "event.ffconcat");
        await File.WriteAllLinesAsync(index, lines, token).ConfigureAwait(false);
        try
        {
            var output = Path.Combine(session, Archive.EventStageName);
            using var process = StartProcess(ffmpeg, session, ["-nostdin", "-protocol_whitelist", "file", "-safe", "0",
                "-f", "concat", "-i", "event.ffconcat", "-map", "0:v:0", "-map", "0:a:0?", "-c", "copy",
                "-fs", limit.ToString(CultureInfo.InvariantCulture), "-f", "matroska", Archive.EventStageName]);
            var errors = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                await StopProcess(process, graceful: false).ConfigureAwait(false);
                throw;
            }
            await errors.ConfigureAwait(false);
            var media = new FileInfo(output);
            if (process.ExitCode != 0 || !media.Exists || media.Length == 0 || media.Length >= limit)
                throw new IOException("Event clip could not be assembled.");
        }
        finally { File.Delete(index); }
    }

    private async Task Capture(Buffer buffer)
    {
        try
        {
            var url = DeviceAddress.Stream(camera);
            if (DeviceAddress.Parse(url, "rtsp", "rtsps") is not { } endpoint)
            {
                status = "Main stream unavailable";
                return;
            }
            using var lease = await access.Open(AccessKey.Rtsp(endpoint), AccessProtocol.Rtsp, buffer.Token).ConfigureAwait(false);
            using var process = lease.Start(_ => StartProcess(ffmpeg, buffer.Path,
                ["-progress", "pipe:1", "-stats_period", "0.25", "-rtsp_transport", "tcp", "-timeout", "7000000",
                    "-i", url, "-map", "0:v:0", "-map", "0:a:0?", "-c", "copy", "-f", "segment", "-segment_time", "2",
                    "-reset_timestamps", "1", "-segment_list", "index.csv", "-segment_list_type", "csv", "-segment_list_size", "128",
                    "track-%09d.mkv"], progress: true));
            var diagnostic = CheckAccess(process.StandardError, lease);
            var progress = ReportProgress(process.StandardOutput, buffer.Path, lease);
            try { await process.WaitForExitAsync(lease.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { await StopProcess(process, graceful: true).ConfigureAwait(false); }
            await progress.ConfigureAwait(false);
            var rejection = await diagnostic.ConfigureAwait(false);
            if (rejection is { } failure) status = new DeviceAccessException(failure).Message;
            else if (!buffer.Token.IsCancellationRequested) status = "Main stream disconnected";
        }
        catch (OperationCanceledException) when (buffer.Token.IsCancellationRequested) { }
        catch (DeviceAccessException e) { status = e.Message; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or UriFormatException)
        { status = "Main stream unavailable"; }
    }

    private async Task ReportProgress(StreamReader output, string session, DeviceAccess.Lease lease)
    {
        var accepted = false;
        while (await output.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            const string field = "out_time_us=";
            if (accepted || !line.StartsWith(field, StringComparison.Ordinal) ||
                !long.TryParse(line.AsSpan(field.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var elapsed) ||
                elapsed < 0 || elapsed > 120_000_000) continue;
            accepted = true;
            lease.Accepted();
            var epoch = DateTimeOffset.UtcNow - TimeSpan.FromMicroseconds(elapsed);
            File.WriteAllText(Path.Combine(session, "epoch"), epoch.ToString("O", CultureInfo.InvariantCulture));
            status = "Buffering event footage";
        }
    }

    private static async Task<AccessFailure?> CheckAccess(StreamReader errors, DeviceAccess.Lease lease)
    {
        AccessFailure? failure = null;
        while (await errors.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (MediaEngine.ReadRtspFailure(line) is not { } result) continue;
            if (failure == AccessFailure.Locked || failure == AccessFailure.Rejected && result != AccessFailure.Locked) continue;
            failure = result;
            lease.Reject(result);
        }
        return failure;
    }

    private static Process StartProcess(string ffmpeg, string path, IEnumerable<string> arguments, bool progress = false)
    {
        var start = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = progress,
            RedirectStandardOutput = progress,
            RedirectStandardError = true,
            WorkingDirectory = path
        };
        foreach (var argument in new[] { "-hide_banner", "-loglevel", "error", "-nostats", "-y" }.Concat(arguments))
            start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new IOException("The media process could not be opened.");
    }

    private static async Task StopProcess(Process process, bool graceful)
    {
        if (graceful && !process.HasExited)
        {
            try
            {
                await process.StandardInput.WriteLineAsync("q").ConfigureAwait(false);
                await process.StandardInput.FlushAsync().ConfigureAwait(false);
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException) { }
        }
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
        await process.WaitForExitAsync().ConfigureAwait(false);
    }

    private sealed class Buffer : IDisposable
    {
        private readonly FileStream marker;
        private readonly CancellationTokenSource source;
        private (long Length, DateTime Modified)? indexState;
        public string Path { get; }
        public CancellationToken Token => source.Token;
        public Task Work { get; set; } = Task.CompletedTask;
        public Dictionary<string, Clip> Tracks { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Buffer(string path, CancellationToken token)
        {
            Path = path;
            Directory.CreateDirectory(path);
            marker = new FileStream(System.IO.Path.Combine(path, Archive.EventBufferMarker), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            source = CancellationTokenSource.CreateLinkedTokenSource(token);
        }

        public Task Cancel() => source.CancelAsync();

        public void Refresh()
        {
            var index = new FileInfo(System.IO.Path.Combine(Path, "index.csv"));
            try
            {
                if (!index.Exists || (index.Length, index.LastWriteTimeUtc) == indexState ||
                    !File.Exists(System.IO.Path.Combine(Path, "epoch"))) return;
                var snapshot = (index.Length, index.LastWriteTimeUtc);
                foreach (var segment in Archive.ReadClosed(Path))
                {
                    var media = new FileInfo(segment.File);
                    if (media.Exists && media.Length > 0) Tracks.TryAdd(segment.File, segment);
                }
                indexState = snapshot;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            marker.Dispose();
            source.Dispose();
            Archive.RemoveEventSession(Path);
        }
    }
}
