using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KeqCctv;

internal sealed record Clip(string File, DateTimeOffset Start, DateTimeOffset End, int? NvrChannel = null);
internal sealed class ArchiveCapacityException(string reason) : IOException(reason);
[Flags]
internal enum AlarmSource { None = 0, Camera = 1, Ai = 2 }

internal sealed record Alarm(Guid CameraId, DateTimeOffset Time, string Kind, string Topic,
    DateTimeOffset? ReceivedAt = null, string SourceToken = "", string EventId = "", string State = "Active",
    AlarmSource Sources = AlarmSource.None)
{
    [JsonIgnore]
    public Alarm Identity => Sources == AlarmSource.None ? this : this with { Sources = AlarmSource.None };
    [JsonIgnore]
    public AlarmSource ReportedSources => Sources != AlarmSource.None ? Sources
        : Topic is EventHistory.AiPersonTopic or EventHistory.RfDetrPersonTopic || Kind is "Entered" or "Exited"
            ? AlarmSource.Ai : AlarmSource.Camera;

    public string DisplayTime => Time.ToLocalTime().ToString("dd MMM  HH:mm:ss");
    public string DisplayKind => Kind is "Entered" or "Exited"
        ? $"{(Topic.Length == 0 ? "Object" : char.ToUpperInvariant(Topic[0]) + Topic[1..])} {Kind.ToLowerInvariant()}" : Kind;

    public override string ToString() => $"{DisplayKind} at {Time:O}";
}

internal sealed partial class Archive(string root, StoragePolicy? policy = null)
{
    private readonly object gate = new();
    private readonly object importGate = new();
    private static readonly Regex SegmentName = new(@"^track-[0-9]+[.]mkv$");
    private readonly ConcurrentDictionary<string, SegmentSnapshot> known = new(StringComparer.OrdinalIgnoreCase);
    private sealed record SegmentSnapshot(long Bytes, DateTime Modified, DateTime EpochWritten, Clip[] Tracks);
    public ArchiveStorage Storage { get; } = new(root, policy ?? new StoragePolicy());

    public string NewSession(Guid camera) => Path.Combine(root, camera.ToString("N"), Guid.NewGuid().ToString("N"));
    private string CameraFolder(Guid id) => Path.Combine(root, id.ToString("N"));

    public void AddImport(Guid id, string filename, DateTimeOffset start, double seconds)
    {
        lock (importGate)
        {
            if (!double.IsFinite(seconds) || seconds <= 0) throw new ArgumentOutOfRangeException(nameof(seconds));
            var end = start.ToUniversalTime().AddSeconds(seconds);
            var original = new FileInfo(filename);
            var reason = Storage.Inspect(refresh: true).Block(original.Length);
            if (reason is not null) throw new ArchiveCapacityException(reason);
            var folder = NewSession(id);
            Directory.CreateDirectory(folder);
            var target = Path.Combine(folder, "import" + Path.GetExtension(filename));
            var manifest = Path.Combine(folder, "import.json");
            var payload = Path.Combine(folder, "import.media.partial");
            var metadata = manifest + ".partial";
            try
            {
                File.Copy(filename, payload);
                var data = JsonSerializer.SerializeToUtf8Bytes(new Clip(Path.GetFileName(target), start.ToUniversalTime(), end));
                using (var file = new FileStream(metadata, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(data);
                    file.Flush(flushToDisk: true);
                }
                File.Move(payload, target);
                // The manifest is the commit marker. Readers ignore every incomplete import.
                File.Move(metadata, manifest);
            }
            catch
            {
                try
                {
                    foreach (var file in new[] { payload, metadata, target }) File.Delete(file);
                    Directory.Delete(folder);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                throw;
            }
        }
    }

    public IReadOnlyList<Clip> Read(Guid id, DateTimeOffset? from = null, DateTimeOffset? to = null, CancellationToken token = default)
    {
        var folder = new DirectoryInfo(CameraFolder(id));
        var clips = new List<Clip>();
        if (!folder.Exists || ArchiveStorage.IsLink(folder)) return clips;
        if (known.Count > 2048) known.Clear();

        foreach (var session in folder.EnumerateDirectories())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (ArchiveStorage.IsLink(session)) continue;
                if (File.Exists(Path.Combine(session.FullName, EventBufferMarker))) continue;
                var import = Path.Combine(session.FullName, "import.json");
                if (File.Exists(import))
                {
                    var clip = JsonSerializer.Deserialize<Clip>(File.ReadAllText(import));
                    if (clip is not null && clip.NvrChannel is null && Path.GetFileName(clip.File) == clip.File)
                        Add(clip with { File = Path.Combine(session.FullName, clip.File) });
                    continue;
                }
                var index = new FileInfo(Path.Combine(session.FullName, "index.csv"));
                var epoch = new FileInfo(Path.Combine(session.FullName, "epoch"));
                if (!index.Exists || !epoch.Exists || ArchiveStorage.IsLink(index) || ArchiveStorage.IsLink(epoch)) continue;
                if (!known.TryGetValue(session.FullName, out var snapshot) || snapshot.Bytes != index.Length ||
                    snapshot.Modified != index.LastWriteTimeUtc || snapshot.EpochWritten != epoch.LastWriteTimeUtc)
                {
                    snapshot = new SegmentSnapshot(index.Length, index.LastWriteTimeUtc, epoch.LastWriteTimeUtc,
                        ReadClosed(session.FullName, token).ToArray());
                    known[session.FullName] = snapshot;
                }
                foreach (var clip in snapshot.Tracks) Add(clip);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
                                      or ArgumentOutOfRangeException) { }
        }
        return clips.OrderBy(c => c.Start).ToArray();

        void Add(Clip clip)
        {
            if (clip.End <= clip.Start || from is { } lower && clip.End <= lower || to is { } upper && clip.Start >= upper) return;
            var media = new FileInfo(clip.File);
            if (media.Exists && !ArchiveStorage.IsLink(media)) clips.Add(clip);
        }
    }

    internal static IEnumerable<Clip> ReadClosed(string session, CancellationToken token = default)
    {
        var epoch = Path.Combine(session, "epoch");
        var index = Path.Combine(session, "index.csv");
        if (!File.Exists(epoch) || !File.Exists(index) ||
            !DateTimeOffset.TryParseExact(File.ReadAllText(epoch), "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var start)) yield break;
        start = start.ToUniversalTime();

        // Read only complete rows in the index snapshot. A crash can leave a partial last row.
        using var stream = new FileStream(index, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var remaining = stream.Length;
        var buffer = new byte[4096];
        var row = new StringBuilder(128);
        var oversized = false;
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            var count = stream.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
            if (count == 0) break;
            remaining -= count;
            for (var i = 0; i < count; i++)
            {
                var character = (char)buffer[i];
                if (character == '\n')
                {
                    if (!oversized && ParseSegment(row.ToString().TrimEnd('\r'), session, start) is { } clip)
                        yield return clip;
                    row.Clear();
                    oversized = false;
                }
                else if (row.Length < 512) row.Append(character);
                else oversized = true;
            }
        }
    }

    private static Clip? ParseSegment(string row, string session, DateTimeOffset start)
    {
        var fields = row.Split(',');
        if (fields.Length != 3 || !SegmentName.IsMatch(fields[0])) return null;
        if (!double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var first) ||
            !double.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var last) ||
            !double.IsFinite(first) || !double.IsFinite(last) || first < -120 ||
            first < (DateTimeOffset.MinValue - start).TotalSeconds ||
            last >= (DateTimeOffset.MaxValue - start).TotalSeconds || last <= first) return null;
        return new Clip(Path.Combine(session, fields[0]), start.AddSeconds(first), start.AddSeconds(last));
    }

    public static Clip? Find(IReadOnlyList<Clip> clips, DateTimeOffset at)
    {
        // Sessions may overlap after a reconnect or after an import.
        for (var i = clips.Count - 1; i >= 0; i--)
            if (clips[i].Start <= at && at < clips[i].End) return clips[i];
        return null;
    }

    public void AddAlarm(Alarm alarm)
    {
        lock (gate)
        {
            Directory.CreateDirectory(root);
            File.AppendAllText(Path.Combine(root, "events.jsonl"),
                JsonSerializer.Serialize(alarm with { Sources = alarm.ReportedSources }) + Environment.NewLine);
        }
    }

    public IReadOnlyList<Alarm> ReadAlarms()
    {
        var path = Path.Combine(root, "events.jsonl");
        lock (gate)
        {
            if (!File.Exists(path)) return [];
            var recent = new LinkedList<Alarm>();
            var byIdentity = new Dictionary<Alarm, LinkedListNode<Alarm>>();
            foreach (var line in File.ReadLines(path))
            {
                try
                {
                    if (JsonSerializer.Deserialize<Alarm>(line) is not { } item) continue;
                    var identity = item.Identity;
                    if (byIdentity.TryGetValue(identity, out var existing))
                    {
                        existing.Value = existing.Value with
                        {
                            Sources = existing.Value.ReportedSources | item.ReportedSources
                        };
                        continue;
                    }
                    byIdentity.Add(identity, recent.AddLast(item));
                    if (recent.Count > 2000 && recent.First is { } oldest)
                    {
                        byIdentity.Remove(oldest.Value.Identity);
                        recent.RemoveFirst();
                    }
                }
                catch (JsonException) { }
            }
            return recent.OrderByDescending(a => a.Time).ToArray();
        }
    }
}
