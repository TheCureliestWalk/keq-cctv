using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace KeqCctv;

internal enum EventClipAvailability { Pending, Unavailable, Partial, Complete, Expired }

internal sealed record EventCoverageRange(DateTimeOffset Start, DateTimeOffset End);

internal sealed record EventClip(Clip? Coverage, DateTimeOffset WindowStart, DateTimeOffset WindowEnd,
    IReadOnlyList<EventCoverageRange> AvailableRanges, EventClipAvailability Availability);

internal sealed record EventManifest(Clip Coverage, EventCoverageRange[] Ranges, string[] Alarms);

internal sealed partial class Archive
{
    internal const string EventBufferMarker = "event-buffer.lock";
    internal const string EventExpiredMarker = "event.expired";
    internal const string EventMediaName = "event.mkv";
    internal const string EventStageName = "event.partial";
    private const string EventManifestName = "event.json";
    private readonly ConcurrentDictionary<Alarm, byte> pendingEvents = new();
    internal SemaphoreSlim EventWrites { get; } = new(1, 1);

    internal bool TrackEvent(Alarm alarm) => pendingEvents.TryAdd(alarm.Identity, 0);
    internal void UntrackEvent(Alarm alarm) => pendingEvents.TryRemove(alarm.Identity, out _);

    public Task<EventClip> ReadEventClipAsync(Alarm alarm, CancellationToken token = default) =>
        Task.Run(() => ReadEventClip(alarm, token), token);

    private EventClip ReadEventClip(Alarm alarm, CancellationToken token)
    {
        var bounds = EventWindows.Bounds(alarm.Time);
        var key = AlarmKey(alarm);
        var camera = new DirectoryInfo(CameraFolder(alarm.CameraId));
        var unavailable = new EventClip(null, bounds.Start, bounds.End, [], EventClipAvailability.Unavailable);
        try
        {
            if (!camera.Exists || ArchiveStorage.IsLink(camera)) return PendingOrUnavailable();
            foreach (var session in camera.EnumerateDirectories())
            {
                token.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(session.Name, "N", out _) || ArchiveStorage.IsLink(session) ||
                    ReadEventManifest(session.FullName) is not { } manifest || !manifest.Alarms.Contains(key)) continue;

                var media = new FileInfo(Path.Combine(session.FullName, EventMediaName));
                if (!media.Exists || ArchiveStorage.IsLink(media))
                    return File.Exists(Path.Combine(session.FullName, EventExpiredMarker))
                        ? unavailable with { Availability = EventClipAvailability.Expired } : unavailable;

                var ranges = manifest.Ranges.Where(r => r.Start < bounds.End && r.End > bounds.Start)
                    .Select(r => new EventCoverageRange(r.Start > bounds.Start ? r.Start : bounds.Start,
                        r.End < bounds.End ? r.End : bounds.End)).ToArray();
                if (ranges.Length == 0) return unavailable;
                var availability = ranges.Length == 1 && ranges[0] == bounds
                    ? EventClipAvailability.Complete : EventClipAvailability.Partial;
                return new EventClip(manifest.Coverage with { File = media.FullName }, bounds.Start, bounds.End, ranges, availability);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return PendingOrUnavailable();

        EventClip PendingOrUnavailable() => pendingEvents.ContainsKey(alarm.Identity)
            ? unavailable with { Availability = EventClipAvailability.Pending } : unavailable;
    }

    internal void PublishEventClip(EventWindow window, string session, EventCoverageRange[] ranges)
    {
        var manifest = new EventManifest(new Clip(EventMediaName, ranges[0].Start, ranges[^1].End), ranges,
            window.Alarms.Select(AlarmKey).ToArray());
        var target = Path.Combine(session, EventManifestName);
        using (var stream = new FileStream(target + ".partial", FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, manifest);
            stream.Flush(flushToDisk: true);
        }
        File.Move(Path.Combine(session, EventStageName), Path.Combine(session, EventMediaName));
        File.Move(target + ".partial", target);
    }

    internal static EventManifest? ReadEventManifest(string session)
    {
        var path = new FileInfo(Path.Combine(session, EventManifestName));
        try
        {
            if (!path.Exists || ArchiveStorage.IsLink(path)) return null;
            using var file = new FileStream(path.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
            var manifest = JsonSerializer.Deserialize<EventManifest>(file);
            return manifest is { Coverage.File: EventMediaName, Coverage.NvrChannel: null, Ranges.Length: > 0, Alarms.Length: > 0 }
                ? manifest : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static string AlarmKey(Alarm alarm) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        alarm.CameraId,
        Time = alarm.Time.UtcTicks,
        alarm.Kind,
        alarm.Topic,
        ReceivedAt = alarm.ReceivedAt?.UtcTicks,
        alarm.SourceToken,
        alarm.EventId,
        alarm.State
    })));

    internal void RemoveStaleEventBuffers(Guid id)
    {
        var camera = new DirectoryInfo(CameraFolder(id));
        if (!camera.Exists || ArchiveStorage.IsLink(camera)) return;
        foreach (var session in camera.EnumerateDirectories())
        {
            if (!Guid.TryParseExact(session.Name, "N", out _) || ArchiveStorage.IsLink(session)) continue;
            var marker = new FileInfo(Path.Combine(session.FullName, EventBufferMarker));
            if (!marker.Exists || ArchiveStorage.IsLink(marker)) continue;
            try
            {
                using (File.Open(marker.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                RemoveEventSession(session.FullName);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static void RemoveEventSession(string session)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(session)) File.Delete(file);
            Directory.Delete(session);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
