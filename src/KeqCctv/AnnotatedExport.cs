using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace KeqCctv;

internal static class AnnotatedExport
{
    internal static async Task Write(string ffmpeg, EventClip clip, DetectionTimeline timeline,
        string target, CancellationToken token)
    {
        var media = clip.Coverage ?? throw new InvalidDataException("No event video is available.");
        var scratch = Directory.CreateTempSubdirectory("KeqCctv-Export-");
        var output = target + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            await File.WriteAllLinesAsync(Path.Combine(scratch.FullName, "boxes.ass"), Script(clip, timeline), token);
            using var process = MediaEngine.Start(ffmpeg, ["-v", "error", "-nostdin", "-protocol_whitelist", "file,crypto,data",
                "-ss", Seconds(clip.WindowStart - media.Start), "-i", media.File,
                "-t", Seconds(clip.WindowEnd - ExportStart(clip)), "-map", "0:v:0", "-map", "0:a:0?",
                "-vf", "ass=boxes.ass", "-c:v", "libx264", "-preset", "fast", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-f", "mp4", output], scratch.FullName);
            var errors = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync(token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill();
                await process.WaitForExitAsync();
                throw;
            }
            _ = await errors;
            if (process.ExitCode != 0 || !File.Exists(output))
                throw new IOException("FFmpeg could not export the video with detection boxes.");
            token.ThrowIfCancellationRequested();
            File.Move(output, target, overwrite: true);
        }
        finally
        {
            File.Delete(output);
            scratch.Delete(recursive: true);
        }
    }

    internal static IEnumerable<string> Script(EventClip clip, DetectionTimeline timeline)
    {
        yield return "[Script Info]\nScriptType: v4.00+\nPlayResX: 1280\nPlayResY: 720\nScaledBorderAndShadow: yes";
        yield return "[V4+ Styles]\nFormat: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding";
        yield return "Style: Default,Segoe UI,22,&H0000FF00,&H0000FF00,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,1,0,7,0,0,0,1";
        yield return "[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text";

        var samples = timeline.Samples;
        for (var i = 0; i < samples.Count; i++)
        {
            var sample = samples[i];
            var expires = sample.Time + DetectionTimeline.MaximumAge;
            if (i + 1 < samples.Count && samples[i + 1].Time < expires) expires = samples[i + 1].Time;
            foreach (var range in clip.AvailableRanges)
            {
                var begin = sample.Time < range.Start ? range.Start : sample.Time;
                var end = expires > range.End ? range.End : expires;
                if (end <= begin) continue;
                var timing = $"{AssTime(begin - ExportStart(clip))},{AssTime(end - ExportStart(clip))}";
                foreach (var box in sample.Boxes)
                {
                    var x = (int)Math.Clamp(box.X * 1280, 0, 1280);
                    var y = (int)Math.Clamp(box.Y * 720, 0, 720);
                    var right = (int)Math.Clamp((box.X + box.Width) * 1280, x, 1280);
                    var bottom = (int)Math.Clamp((box.Y + box.Height) * 720, y, 720);
                    var label = new string(box.Label.Where(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-').ToArray());
                    var identity = box.TrackId is { } id ? $" #{id}" : "";
                    var width = Math.Max(1, right - x);
                    var height = Math.Max(1, bottom - y);
                    var stroke = Math.Min(8, Math.Min(width, height) / 2);
                    // A thin filled ring draws the outline without covering the person.
                    yield return $"Dialogue: 0,{timing},Default,,0,0,0,,{{\\an7\\pos({x},{y})\\bord0\\p1}}" +
                        $"m 0 0 l {width} 0 {width} {height} 0 {height} 0 0 m {stroke} {stroke} " +
                        $"l {stroke} {height - stroke} {width - stroke} {height - stroke} {width - stroke} {stroke} {stroke} {stroke}";
                    yield return $"Dialogue: 1,{timing},Default,,0,0,0,,{{\\an7\\pos({x},{Math.Max(0, y - 24)})}}" +
                        FormattableString.Invariant($"{label}{identity} {box.Score:P0}");
                }
            }
        }
    }

    private static string AssTime(TimeSpan value) => value.ToString(@"h\:mm\:ss\.ff", CultureInfo.InvariantCulture);
    private static string Seconds(TimeSpan value) => Math.Max(0, value.TotalSeconds).ToString("0.000", CultureInfo.InvariantCulture);
    private static DateTimeOffset ExportStart(EventClip clip) =>
        clip.Coverage is { } media && media.Start > clip.WindowStart ? media.Start : clip.WindowStart;
}
