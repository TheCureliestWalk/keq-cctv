using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Channels;
using Microsoft.ML.OnnxRuntime;

namespace KeqCctv;

internal readonly record struct DetectionSample(IReadOnlyList<DetectionBox> Boxes, DateTimeOffset AcquiredAt,
    double FramesPerSecond, VideoFrameArea SourceArea, long AcquiredTimestamp, DetectionRegion? Crop = null,
    int Connection = 0);

internal delegate void DetectionFrameHandler(DetectionSample sample, ReadOnlySpan<byte> pixels);

internal sealed class PersonDetection : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly IObjectDetectionModel model;
    private readonly CancellationTokenSource stop = new();
    private readonly Channel<CameraWorker> ready;
    private readonly HashSet<Task> cameras = [];
    private readonly Task inference;
    private Task? disposal;

    public PersonDetection(IObjectDetectionModel model, int workerCount = 1)
    {
        this.model = model ?? throw new ArgumentNullException(nameof(model));
        workerCount = Math.Clamp(workerCount, 1, 3);
        ready = Channel.CreateUnbounded<CameraWorker>(new() { SingleReader = workerCount == 1 });
        inference = Task.WhenAll(Enumerable.Range(0, workerCount).Select(_ => Task.Run(Infer)));
    }

    public Task RunCamera(string authenticatedSubstreamUrl, string ffmpeg, int targetFps, Func<double> confidence,
        DeviceAccess access, DetectionFrameHandler onSample, Action<string> onStatus, CancellationToken token,
        DetectionRegion? crop = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(targetFps, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(targetFps, 20);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposal is not null, this);
            var task = Task.Run(() => DecodeCamera(authenticatedSubstreamUrl, ffmpeg, targetFps, confidence, access,
                onSample, onStatus, token, crop));
            cameras.Add(task);
            _ = task.ContinueWith(completed =>
            {
                lock (gate) cameras.Remove(completed);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return task;
        }
    }

    private async Task DecodeCamera(string url, string ffmpeg, int targetFps, Func<double> confidence, DeviceAccess access,
        DetectionFrameHandler onSample, Action<string> onStatus, CancellationToken token, DetectionRegion? crop)
    {
        using var active = CancellationTokenSource.CreateLinkedTokenSource(token, stop.Token);
        var camera = new CameraWorker(active.Token, confidence, onSample, crop);
        string[] args = ["-filter_threads", "1", "-rtsp_transport", "tcp", "-timeout", "7000000", "-threads", "2", "-i", url];
        if (!(Uri.TryCreate(url, UriKind.Absolute, out var source) && source.Scheme is "rtsp" or "rtsps"))
        {
            onStatus("The AI stream URL is invalid.");
            return;
        }

        try
        {
            var connectionNumber = 0;
            while (!active.IsCancellationRequested)
            {
                var connection = new CameraConnection(++connectionNumber);
                Volatile.Write(ref camera.Connection, connection);
                VideoFrameArea? area = null;
                string? status = null;
                try
                {
                    var decode = MediaEngine.DecodeRemote(ffmpeg, url, args, null, (pixels, _, _) =>
                    {
                        if (area is not { } sourceArea)
                        {
                            if (status != "Waiting for AI stream frame dimensions.")
                                onStatus(status = "Waiting for AI stream frame dimensions.");
                            return ValueTask.FromResult(false);
                        }
                        if (status != "") onStatus(status = "");
                        var frame = new SampleFrame(pixels, sourceArea, DateTimeOffset.UtcNow,
                            Stopwatch.GetTimestamp(), connection);
                        return ValueTask.FromResult(Queue(camera, frame));
                    }, active.Token, access: access, videoArea: value => area = value, sampleFps: targetFps, crop: crop);
                    if (await Task.WhenAny(decode, camera.InferenceFailed.Task).ConfigureAwait(false) != decode)
                        await active.CancelAsync().ConfigureAwait(false);
                    await decode.ConfigureAwait(false);
                    if (!active.IsCancellationRequested) onStatus("AI stream ended. Retrying.");
                }
                catch (DeviceAccessException error) { onStatus(error.Message); return; }
                catch (MediaException error) when (error.TimingUnavailable)
                {
                    onStatus("The selected FFmpeg build cannot sample AI stream frames.");
                    return;
                }
                catch (Win32Exception)
                {
                    onStatus("FFmpeg could not start for AI detection.");
                    return;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    onStatus(error is MediaException ? $"AI stream: {error.Message}. Retrying." :
                        "AI stream connection failed. Retrying.");
                }
                finally { DropPending(camera); }

                await Task.Delay(TimeSpan.FromSeconds(4), active.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (active.IsCancellationRequested) { }
        finally
        {
            if (camera.InferenceFailed.Task.IsCompleted && !token.IsCancellationRequested && !stop.IsCancellationRequested)
                onStatus("The ONNX model could not process an AI stream frame.");
        }
    }

    private bool Queue(CameraWorker camera, SampleFrame frame)
    {
        lock (gate)
        {
            if (camera.Token.IsCancellationRequested || disposal is not null) return false;
            Return(camera.Pending);
            camera.Pending = frame;
            if (!camera.Scheduled)
            {
                // A camera has one scheduled or active call and replaces its waiting frame.
                camera.Scheduled = true;
                ready.Writer.TryWrite(camera);
            }
            return true;
        }
    }

    private void DropPending(CameraWorker camera)
    {
        Volatile.Write(ref camera.Connection, null);
        lock (gate)
        {
            Return(camera.Pending);
            camera.Pending = null;
        }
    }

    private async Task Infer()
    {
        try
        {
            await foreach (var camera in ready.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false))
            {
                SampleFrame? frame;
                lock (gate)
                {
                    frame = camera.Pending;
                    camera.Pending = null;
                }
                try
                {
                    if (frame is null || camera.Token.IsCancellationRequested || camera.InferenceFailed.Task.IsCompleted) continue;
                    var boxes = model.Detect(frame.Pixels, frame.Area, camera.Token, camera.Confidence);
                    if (camera.Token.IsCancellationRequested || Volatile.Read(ref camera.Connection) != frame.Connection) continue;
                    camera.OnSample(new DetectionSample(boxes, frame.AcquiredAt, frame.Connection.MeasureRate(),
                        frame.Area, frame.AcquiredTimestamp, camera.Crop, frame.Connection.Number), frame.Pixels);
                }
                catch (OperationCanceledException) when (camera.Token.IsCancellationRequested) { }
                catch (Exception error) when (error is OnnxRuntimeException or InvalidDataException)
                {
                    if (!camera.Token.IsCancellationRequested) camera.InferenceFailed.TrySetResult();
                }
                finally
                {
                    Return(frame);
                    lock (gate)
                    {
                        if (camera.Pending is not null && disposal is null && !camera.Token.IsCancellationRequested)
                            ready.Writer.TryWrite(camera);
                        else camera.Scheduled = false;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private static void Return(SampleFrame? frame)
    {
        if (frame is not null) ArrayPool<byte>.Shared.Return(frame.Pixels);
    }

    public ValueTask DisposeAsync()
    {
        lock (gate) return new ValueTask(disposal ??= Task.Run(DisposeCore));
    }

    private async Task DisposeCore()
    {
        Task[] active;
        lock (gate) active = [.. cameras, inference];
        await stop.CancelAsync().ConfigureAwait(false);
        try { await Task.WhenAll(active).ConfigureAwait(false); }
        finally
        {
            while (ready.Reader.TryRead(out var camera)) Return(camera.Pending);
            model.Dispose();
            stop.Dispose();
        }
    }

    private sealed class CameraWorker(CancellationToken token, Func<double> confidence, DetectionFrameHandler onSample,
        DetectionRegion? crop)
    {
        public CancellationToken Token { get; } = token;
        public double Confidence => Math.Clamp(confidence(), 0.05, 1);
        public DetectionFrameHandler OnSample { get; } = onSample;
        public DetectionRegion? Crop { get; } = crop;
        public TaskCompletionSource InferenceFailed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CameraConnection? Connection;
        public bool Scheduled;
        public SampleFrame? Pending;
    }

    private sealed record SampleFrame(byte[] Pixels, VideoFrameArea Area, DateTimeOffset AcquiredAt,
        long AcquiredTimestamp, CameraConnection Connection);

    private sealed class CameraConnection(int number)
    {
        private readonly Queue<long> completions = [];
        public int Number { get; } = number;

        public double MeasureRate()
        {
            var now = Stopwatch.GetTimestamp();
            completions.Enqueue(now);
            while (completions.Count > 2 && Stopwatch.GetElapsedTime(completions.Peek(), now).TotalSeconds > 3)
                completions.Dequeue();
            var interval = Stopwatch.GetElapsedTime(completions.Peek(), now).TotalSeconds;
            return interval > 0 ? (completions.Count - 1) / interval : 0;
        }
    }
}
