using System.Globalization;
using System.IO;
using System.Text.Json;

namespace KeqCctv;

internal sealed record RecordedDetection(DateTimeOffset Time, DetectionBox[] Boxes);

internal sealed class DetectionTimeline(RecordedDetection[] samples)
{
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMilliseconds(1500);
    public IReadOnlyList<RecordedDetection> Samples => samples;

    public IReadOnlyList<DetectionBox> At(DateTimeOffset position, VideoFrameArea area)
    {
        var first = 0;
        var last = samples.Length;
        while (first < last)
        {
            var middle = first + (last - first) / 2;
            if (samples[middle].Time <= position) first = middle + 1;
            else last = middle;
        }
        if (first == 0 || position - samples[first - 1].Time > MaximumAge) return [];
        return samples[first - 1].Boxes.Select(box => DetectionGeometry.ToPaddedFrame(box, area)).ToArray();
    }
}

internal sealed partial class Archive
{
    private readonly object detectionWriteGate = new();
    private readonly HashSet<Guid> visibleRecordingDetections = [];

    public void AddDetectionSample(Guid camera, DateTimeOffset time, IReadOnlyList<DetectionBox> boxes)
    {
        try
        {
            lock (detectionWriteGate)
            {
                if (Storage.Inspect().Block() is not null ||
                    (boxes.Count == 0 && !visibleRecordingDetections.Contains(camera))) return;
                var folder = Path.Combine(CameraFolder(camera), "detection");
                var file = Path.Combine(folder, Bucket(time) + ".jsonl");
                var line = JsonSerializer.Serialize(new RecordedDetection(time, boxes.ToArray()));
                Directory.CreateDirectory(folder);
                using var output = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var writer = new StreamWriter(output);
                writer.WriteLine(line);
                if (boxes.Count != 0) visibleRecordingDetections.Add(camera);
                else visibleRecordingDetections.Remove(camera);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public DetectionTimeline ReadDetectionTimeline(Guid camera, DateTimeOffset from, DateTimeOffset until,
        CancellationToken token)
    {
        if (until <= from || camera == Guid.Empty) return new([]);
        var samples = new List<RecordedDetection>();
        var start = from.ToUniversalTime() - DetectionTimeline.MaximumAge;
        var hour = new DateTimeOffset(start.Year, start.Month, start.Day, start.Hour, 0, 0, TimeSpan.Zero);
        var folder = Path.Combine(CameraFolder(camera), "detection");
        for (var bucket = hour; bucket <= until; bucket = bucket.AddHours(1))
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(folder, Bucket(bucket) + ".jsonl");
            try
            {
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(input);
                while (reader.ReadLine() is { } line)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        if (JsonSerializer.Deserialize<RecordedDetection>(line) is { Boxes: not null } sample &&
                            sample.Time >= start && sample.Time < until) samples.Add(sample);
                    }
                    catch (JsonException) { }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return new(samples.OrderBy(sample => sample.Time).ToArray());
    }

    private static string Bucket(DateTimeOffset time) => time.UtcDateTime.ToString("yyyyMMddHH", CultureInfo.InvariantCulture);

    internal static bool TryDetectionHour(FileInfo file, out DateTimeOffset start) =>
        DateTimeOffset.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "yyyyMMddHH", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out start);
}
