using System.Diagnostics;
using System.IO;

namespace KeqCctv;

internal sealed record StoragePolicy(int LimitGiB = 50, int KeepDays = 0, bool EndBasedRetentionConfirmed = false)
{
    public const long GiB = 1L << 30;
    public long Limit => Math.Clamp(LimitGiB, 1, 20_000) * GiB;
    public const long Reserve = 2 * GiB;
}

internal sealed record StorageStatus(long Used, long? Free, long Limit, string? Error = null)
{
    public long WriteHeadroom => Error is null && Free is { } free
        ? Math.Max(0, Math.Min(Limit - Used, free - StoragePolicy.Reserve)) : 0;

    public string? Block(long requested = 0)
    {
        if (Error is not null) return Error;
        if (requested < 0 || Used >= Limit || requested > Limit - Used) return "PC archive limit reached";
        if (Free is null) return "PC free space could not be checked";
        if (Free <= StoragePolicy.Reserve || requested > Free - StoragePolicy.Reserve) return "PC disk space low";
        return null;
    }

    public string Usage => FormattableString.Invariant($"PC archive {Used / (double)StoragePolicy.GiB:F1} / {Limit / (double)StoragePolicy.GiB:F0} GiB");
}

internal sealed record RetentionPreview(int Count, long Bytes);

internal sealed class ArchiveStorage(string root, StoragePolicy policy)
{
    private static readonly object PinGate = new();
    private static readonly Dictionary<string, int> ActiveFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly object gate = new();
    private long lastScan;
    private long lastPrune;
    private StorageStatus snapshot = new(0, null, policy.Limit);

    public StorageStatus Latest => Volatile.Read(ref snapshot);

    internal StorageStatus InspectEventBuffer()
    {
        lock (gate)
            return Inspect(refresh: lastScan == 0 || Stopwatch.GetElapsedTime(lastScan).TotalSeconds >= 1, prune: true);
    }

    public IDisposable? Pin(string file)
    {
        var full = Path.GetFullPath(file);
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;

        lock (PinGate)
        {
            var info = new FileInfo(full);
            if (!info.Exists || IsLink(info)) return null;
            FileStream handle;
            try { handle = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
            ActiveFiles[full] = ActiveFiles.GetValueOrDefault(full) + 1;
            return new RecordingLease(full, handle);
        }
    }

    private sealed class RecordingLease(string file, FileStream handle) : IDisposable
    {
        private bool returned;

        public void Dispose()
        {
            lock (PinGate)
            {
                if (returned) return;
                returned = true;
                handle.Dispose();
                var count = ActiveFiles[file] - 1;
                if (count == 0) ActiveFiles.Remove(file);
                else ActiveFiles[file] = count;
            }
        }
    }

    public StorageStatus Inspect(bool refresh = false, bool prune = false)
    {
        lock (gate)
        {
            if (!refresh && lastScan != 0 && Stopwatch.GetElapsedTime(lastScan).TotalSeconds < 8) return snapshot;
            lastScan = Stopwatch.GetTimestamp();
            var clean = prune && policy.KeepDays > 0 && policy.EndBasedRetentionConfirmed &&
                (lastPrune == 0 || Stopwatch.GetElapsedTime(lastPrune).TotalMinutes >= 10);
            if (clean) lastPrune = lastScan;
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!);
                var used = Measure(clean ? Cutoff(policy.KeepDays) : null);
                Volatile.Write(ref snapshot, new StorageStatus(used, drive.AvailableFreeSpace, policy.Limit));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Volatile.Write(ref snapshot, new StorageStatus(snapshot.Used, null, policy.Limit, "PC archive unavailable"));
            }
            return snapshot;
        }
    }

    public RetentionPreview PreviewRetention(int days)
    {
        if (days <= 0) return new(0, 0);
        var count = 0;
        long bytes = 0;
        var cutoff = Cutoff(days);
        foreach (var session in Sessions())
        foreach (var file in Expired(session, cutoff))
        {
            lock (PinGate)
            {
                if (!file.Exists || IsLink(file) || ActiveFiles.ContainsKey(file.FullName)) continue;
                bytes += file.Length;
                count++;
            }
        }
        foreach (var file in DetectionFiles())
        {
            if (!Archive.TryDetectionHour(file, out var start) || start.AddHours(1) >= cutoff) continue;
            bytes += file.Length;
            count++;
        }
        return new(count, bytes);
    }

    private static DateTimeOffset Cutoff(int days) =>
        DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days, 1, 3650));

    private long Measure(DateTimeOffset? expireBefore)
    {
        long used = 0;
        foreach (var session in Sessions())
        {
            if (expireBefore is { } cutoff)
            {
                foreach (var file in Expired(session, cutoff))
                {
                    lock (PinGate)
                    {
                        file.Refresh();
                        if (!file.Exists || IsLink(file) || ActiveFiles.ContainsKey(file.FullName)) continue;
                        try
                        {
                            if (file.Name == Archive.EventMediaName)
                                using (File.Create(Path.Combine(session.FullName, Archive.EventExpiredMarker))) { }
                            file.Delete();
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    }
                }
            }
            foreach (var file in session.EnumerateFiles().Where(f => !IsLink(f)))
            {
                try { used += file.Length; }
                catch (FileNotFoundException) { }
            }
        }
        foreach (var file in DetectionFiles())
        {
            if (expireBefore is { } cutoff && Archive.TryDetectionHour(file, out var start) && start.AddHours(1) < cutoff)
            {
                try { file.Delete(); continue; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            if (file.Exists) used += file.Length;
        }
        return used;
    }

    private IEnumerable<FileInfo> DetectionFiles()
    {
        var folder = new DirectoryInfo(root);
        if (!folder.Exists || IsLink(folder)) yield break;
        foreach (var camera in Folders(folder))
        {
            var detection = new DirectoryInfo(Path.Combine(camera.FullName, "detection"));
            if (!detection.Exists || IsLink(detection)) continue;
            foreach (var file in detection.EnumerateFiles("*.jsonl"))
                if (!IsLink(file) && Archive.TryDetectionHour(file, out _)) yield return file;
        }
    }

    private IEnumerable<DirectoryInfo> Sessions()
    {
        var folder = new DirectoryInfo(root);
        if (!folder.Exists) yield break;
        if (IsLink(folder)) throw new IOException("Archive folder is a link.");
        foreach (var camera in Folders(folder))
        foreach (var session in Folders(camera))
            yield return session;
    }

    private static IEnumerable<FileInfo> Expired(DirectoryInfo session, DateTimeOffset cutoff)
    {
        if (File.Exists(Path.Combine(session.FullName, "import.json")) ||
            File.Exists(Path.Combine(session.FullName, Archive.EventBufferMarker))) yield break;
        if (Archive.ReadEventManifest(session.FullName) is { } events)
        {
            if (events.Coverage.End < cutoff) yield return new FileInfo(Path.Combine(session.FullName, Archive.EventMediaName));
            yield break;
        }
        var epoch = new FileInfo(Path.Combine(session.FullName, "epoch"));
        var index = new FileInfo(Path.Combine(session.FullName, "index.csv"));
        if (!epoch.Exists || !index.Exists || IsLink(epoch) || IsLink(index)) yield break;
        foreach (var clip in Archive.ReadClosed(session.FullName).Where(c => c.End < cutoff))
            yield return new FileInfo(clip.File);
    }

    private static IEnumerable<DirectoryInfo> Folders(DirectoryInfo parent) =>
        parent.EnumerateDirectories().Where(d => Guid.TryParseExact(d.Name, "N", out _) && !IsLink(d));

    internal static bool IsLink(FileSystemInfo item) => (item.Attributes & FileAttributes.ReparsePoint) != 0;
}
