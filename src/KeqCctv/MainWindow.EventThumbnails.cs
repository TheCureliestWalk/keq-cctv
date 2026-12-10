using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KeqCctv;

public partial class MainWindow
{
    private static readonly SemaphoreSlim thumbnailDecoders = new(2);
    private sealed record EventThumbnail(string File, BitmapSource Bitmap);

    private void EventThumbnail_Loaded(object sender, RoutedEventArgs e) => StartEventThumbnail((Image)sender);

    private void EventThumbnail_Unloaded(object sender, RoutedEventArgs e) => StopEventThumbnail((Image)sender);

    private void EventThumbnail_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is Image { IsLoaded: true } image) StartEventThumbnail(image);
    }

    private static void StopEventThumbnail(Image image)
    {
        if (image.Tag is CancellationTokenSource running) running.Cancel();
        image.Tag = null;
        image.Source = null;
        AutomationProperties.SetName(image, "Event snapshot unavailable");
    }

    private void StartEventThumbnail(Image image)
    {
        StopEventThumbnail(image);
        if (closing || testSession || image.DataContext is not EventRow { Engine: { } engine } row) return;
        var lifetime = new CancellationTokenSource();
        image.Tag = lifetime;
        _ = UpdateEventThumbnail(image, row, engine, lifetime);
    }

    private static async Task UpdateEventThumbnail(Image image, EventRow row, string engine, CancellationTokenSource lifetime)
    {
        var token = lifetime.Token;
        try
        {
            while (true)
            {
                if (row.Thumbnail is { } thumbnail)
                {
                    var available = await Task.Run(() => File.Exists(thumbnail.File), token);
                    token.ThrowIfCancellationRequested();
                    if (!available)
                    {
                        row.Thumbnail = null;
                        image.Source = null;
                        AutomationProperties.SetName(image, "Event snapshot unavailable");
                        return;
                    }
                    image.Source = thumbnail.Bitmap;
                    AutomationProperties.SetName(image, "Event snapshot");
                    await Task.Delay(TimeSpan.FromSeconds(20), token);
                    continue;
                }

                var clip = await row.Archive.ReadEventClipAsync(row.Alarm, token);
                if (clip.Availability == EventClipAvailability.Pending)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), token);
                    continue;
                }
                if (clip.Coverage is not { } coverage) return;

                await thumbnailDecoders.WaitAsync(token);
                BitmapSource? bitmap;
                try { bitmap = await Task.Run(() => ReadEventThumbnail(row.Archive, row.Alarm.Time, clip, engine, token), token); }
                finally { thumbnailDecoders.Release(); }
                token.ThrowIfCancellationRequested();
                if (bitmap is null) return;
                row.Thumbnail = new EventThumbnail(coverage.File, bitmap);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception) { }
        finally
        {
            if (ReferenceEquals(image.Tag, lifetime)) image.Tag = null;
            lifetime.Dispose();
        }
    }

    private static async Task<BitmapSource?> ReadEventThumbnail(Archive archive, DateTimeOffset eventTime, EventClip clip,
        string engine, CancellationToken token)
    {
        if (clip.Coverage is not { } coverage) return null;
        var closest = clip.AvailableRanges.MinBy(range => eventTime < range.Start ? range.Start - eventTime
            : eventTime > range.End ? eventTime - range.End : TimeSpan.Zero);
        if (closest is null) return null;
        var target = eventTime < closest.Start ? closest.Start : eventTime > closest.End ? closest.End : eventTime;
        var start = target - TimeSpan.FromSeconds(1);
        if (start < closest.Start) start = closest.Start;
        var end = target + TimeSpan.FromSeconds(1);
        if (end > closest.End) end = closest.End;

        using var lease = archive.Storage.Pin(coverage.File);
        if (lease is null) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        const int width = 160;
        const int height = 90;
        const int stride = width * 3;
        const int frameBytes = stride * height;
        using var process = MediaEngine.Start(engine,
            ["-hide_banner", "-nostdin", "-loglevel", "info", "-ss", Seconds(start - coverage.Start), "-i", coverage.File,
             "-t", Seconds(end - start), "-map", "0:v:0", "-an", "-sn", "-dn", "-filter_threads", "1",
             "-vf", $"scale={width}:{height}:force_original_aspect_ratio=decrease,pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,format=bgr24,showinfo",
             "-fps_mode", "passthrough", "-frames:v", "180", "-c:v", "rawvideo", "-threads", "1",
             "-f", "rawvideo", "pipe:1"]);
        using var cancel = timeout.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        });
        using var frames = new MemoryStream();
        var diagnostics = process.StandardError.ReadToEndAsync(timeout.Token);
        await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(frames, timeout.Token),
            diagnostics, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
        if (process.ExitCode != 0 || frames.Length < frameBytes) return null;

        var ordinal = 0L;
        var difference = TimeSpan.MaxValue;
        foreach (var line in diagnostics.Result.Split('\n'))
        {
            if (!MediaEngine.ParsePresentation(line, out var frame, out var time) || frame >= frames.Length / frameBytes)
                continue;
            var distance = (time - (target - start)).Duration();
            if (distance >= difference) continue;
            ordinal = frame;
            difference = distance;
        }

        var pixels = frames.GetBuffer().AsSpan((int)ordinal * frameBytes, frameBytes).ToArray();
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, pixels, stride);
        bitmap.Freeze();
        return bitmap;

        static string Seconds(TimeSpan offset) => FormattableString.Invariant($"{offset.TotalSeconds:0.000000}");
    }
}
