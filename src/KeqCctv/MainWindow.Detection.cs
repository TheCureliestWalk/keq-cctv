using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;

namespace KeqCctv;

public partial class MainWindow
{
    private readonly Dictionary<Guid, TileImagePreset> tileImagePresets = [];
    private readonly Dictionary<Guid, DetectionFeed> detectionFeeds = [];
    private CancellationTokenSource? detectionLifetime;
    private Task detectionWork = Task.CompletedTask;
    private string? detectionError;
    private long detectionSummaryAt;
    private volatile TrackingPreference tracking = new(false, TrackingMethod.ByteTrack);
    private string? personTrackingError;

    private sealed record TrackingPreference(bool Enabled, TrackingMethod Method);

    private void PersonTrackingToggle_Click(object sender, RoutedEventArgs e)
    {
        var enabled = PersonTrackingToggle.IsChecked == true;
        try
        {
            var next = settings with { PersonTracking = enabled };
            if (!testSession) next.Save();
            settings = next;
            ConfigurePersonTracking();
            Status.Text = !enabled ? "Person Tracking is off." : AiToggle.IsChecked == true
                ? "Person Tracking is on." : "Turn on AI Detection to show person trails.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or Microsoft.Data.Sqlite.SqliteException)
        {
            PersonTrackingToggle.IsChecked = settings.PersonTracking;
            Status.Text = "Could not save the Person Tracking setting.";
        }
    }

    private void ConfigurePersonTracking()
    {
        PersonTrackingToggle.IsChecked = settings.PersonTracking;
        var next = new TrackingPreference(settings.PersonTracking, settings.TrailMethod);
        if (tracking == next) return;
        tracking = next;
        personTrackingError = null;
        foreach (var tile in tiles.Values) tile.SetPersonTrails([], 0);
        UpdatePersonTrackingTooltip();
    }

    private void UpdatePersonTrackingTooltip() => PersonTrackingToggle.ToolTip = personTrackingError ??
        (AiToggle.IsChecked == true ? "Show live walking trails for detected people." : "Requires AI Detection.");

    private void EditDetectionArea(Camera camera, Tile tile)
    {
        if (playback || tile.DetectionSnapshot() is not { } image)
        {
            Status.Text = "Open a live camera to draw its detection area.";
            return;
        }
        var dialog = new DetectionAreaForm(this, camera.Name, image, camera.DetectionCrop, camera.Tripwire);
        if (dialog.ShowDialog() != true ||
            (dialog.Crop == camera.DetectionCrop && dialog.Tripwire == camera.Tripwire)) return;
        var cameras = settings.Cameras.Select(current => current.Id == camera.Id
            ? current with { DetectionCrop = dialog.Crop, Tripwire = dialog.Tripwire } : current).ToList();
        if (Save(settings with { Cameras = cameras })) RebuildWall();
    }

    private void AiToggle_Click(object sender, RoutedEventArgs e)
    {
        var enabled = AiToggle.IsChecked == true;
        if (enabled && settings.ResolveAiModel() is null)
        {
            AiToggle.IsChecked = false;
            EditSettings(enableAi: true);
            return;
        }

        try
        {
            var next = settings with { AiEnabled = enabled };
            if (!testSession) next.Save();
            settings = next;
            if (enabled) StartDetection();
            else _ = StopDetection();
            UpdatePersonTrackingTooltip();
            Status.Text = enabled ? "AI Detection is starting." : "AI Detection is off.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or Microsoft.Data.Sqlite.SqliteException)
        {
            AiToggle.IsChecked = settings.AiEnabled;
            Status.Text = "Could not save the AI Detection setting.";
        }
    }

    private void StartDetection(IObjectDetectionModel? preparedModel = null)
    {
        var previous = StopDetection();
        AiToggle.IsChecked = settings.AiEnabled;
        ConfigurePersonTracking();
        UpdatePersonTrackingTooltip();
        if (testSession || !settings.AiEnabled)
        {
            preparedModel?.Dispose();
            return;
        }
        if (ffmpeg is not { } engine)
        {
            preparedModel?.Dispose();
            detectionError = "Choose FFmpeg in Settings to run AI Detection.";
            return;
        }
        var modelPath = settings.ResolveAiModel();
        if (preparedModel is null && modelPath is null)
        {
            AiToggle.IsChecked = false;
            detectionError = "Choose an available ONNX file for the selected Detection Model in Settings.";
            UpdatePersonTrackingTooltip();
            return;
        }

        var kind = settings.AiDetector;
        var targetFps = Math.Clamp(settings.AiFramesPerSecond, 1, 20);
        var confidence = Math.Clamp(settings.AiConfidence, 0.05, 1);
        var sources = new List<(Guid Id, string Url, DetectionRegion? Crop, DetectionFeed Feed)>();
        foreach (var camera in settings.Cameras)
        {
            if (!camera.AiDetection || DeviceAddress.DetectionStream(camera) is not { } stream) continue;
            var crop = camera.DetectionCrop is { IsValid: true } valid ? valid : null;
            var feed = new DetectionFeed(camera.Tripwire, confidence, camera.AiTracking);
            detectionFeeds.Add(camera.Id, feed);
            sources.Add((camera.Id, DeviceAddress.Stream(camera with { Stream = stream }), crop, feed));
        }
        if (sources.Count == 0)
        {
            preparedModel?.Dispose();
            return;
        }

        var lifetime = new CancellationTokenSource();
        detectionLifetime = lifetime;
        var destination = archive;
        detectionWork = RunDetection();

        async Task RunDetection()
        {
            var token = lifetime.Token;
            PersonAppearance? appearance = null;
            TrackingPreference? failedAppearance = null;
            var appearanceGate = new object();
            try
            {
                await previous;
                token.ThrowIfCancellationRequested();
                var workerCount = Math.Min(sources.Count, Math.Clamp(Environment.ProcessorCount / 4, 1, 3));
                var model = preparedModel ?? await Task.Run(() => DetectionModels.Open(kind, modelPath!), token);
                await using var detector = new PersonDetection(model, workerCount);
                preparedModel = null;
                var personTopic = kind == DetectionModelKind.RfDetr ? EventHistory.RfDetrPersonTopic : EventHistory.AiPersonTopic;
                await Task.WhenAll(sources.Select(source => detector.RunCamera(source.Url, engine, targetFps,
                    () => source.Feed.HasTripwire || source.Feed.TrackingEnabled && tracking is { Enabled: true, Method: TrackingMethod.ByteTrack }
                        ? Math.Min(confidence, .10) : confidence, DeviceAccess.Shared, (sample, pixels) =>
                    {
                        if (token.IsCancellationRequested) return;
                        var preference = tracking;
                        var embeddings = source.Feed.TrackingEnabled ? ReadAppearance(preference, sample, pixels) : null;
                        var trailsEnabled = source.Feed.TrackingEnabled && preference.Enabled &&
                            (preference.Method != TrackingMethod.DeepSort || embeddings is not null);
                        foreach (var alarm in source.Feed.Add(source.Id, sample, personTopic,
                                     trailsEnabled ? preference : null, embeddings, destination))
                            _ = Dispatcher.InvokeAsync(() =>
                            {
                                if (!token.IsCancellationRequested) PublishAlarm(alarm, destination);
                            });
                    }, source.Feed.SetStatus, token, source.Crop)));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or Win32Exception)
            {
                if (token.IsCancellationRequested) return;
                detectionError = error is InvalidDataException ? error.Message : "Could not start AI Detection.";
                Status.Text = detectionError;
            }
            finally
            {
                appearance?.Dispose();
                preparedModel?.Dispose();
            }

            float[]?[]? ReadAppearance(TrackingPreference preference, DetectionSample sample, ReadOnlySpan<byte> pixels)
            {
                if (!preference.Enabled || preference.Method != TrackingMethod.DeepSort) return null;
                lock (appearanceGate)
                    return ReferenceEquals(failedAppearance, preference) ? null : EncodeAppearance(preference, sample, pixels);
            }

            float[]?[]? EncodeAppearance(TrackingPreference preference, DetectionSample sample, ReadOnlySpan<byte> pixels)
            {
                try
                {
                    appearance ??= PersonAppearance.Open(Path.Combine(Settings.AiModelDirectory, "deep-sort-reid.onnx"));
                    var features = new float[]?[sample.Boxes.Count];
                    for (var index = 0; index < sample.Boxes.Count; index++)
                    {
                        var box = sample.Boxes[index];
                        if (box.Label == "person" && box.Score >= confidence)
                            features[index] = appearance.Describe(pixels, sample.SourceArea, box, token);
                    }
                    return features;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                    Microsoft.ML.OnnxRuntime.OnnxRuntimeException)
                {
                    failedAppearance = preference;
                    appearance?.Dispose();
                    appearance = null;
                    _ = Dispatcher.InvokeAsync(() =>
                    {
                        if (token.IsCancellationRequested || !ReferenceEquals(tracking, preference)) return;
                        personTrackingError = error is InvalidDataException ? error.Message :
                            "Deep SORT could not read or run the local appearance model.";
                        UpdatePersonTrackingTooltip();
                        Status.Text = personTrackingError;
                    });
                    return null;
                }
            }
        }
    }

    private Task StopDetection()
    {
        var lifetime = detectionLifetime;
        detectionLifetime = null;
        detectionError = null;
        personTrackingError = null;
        detectionSummaryAt = 0;
        detectionFeeds.Clear();
        foreach (var tile in tiles.Values)
        {
            tile.SetDetections([]);
            tile.SetPersonTrails([], 0);
            tile.SetAiStatus(null);
        }
        if (lifetime is null) return detectionWork;
        lifetime.Cancel();
        detectionWork = DisposeAfter(detectionWork, lifetime);
        return detectionWork;

        static async Task DisposeAfter(Task work, CancellationTokenSource lifetime)
        {
            try { await work; }
            finally { lifetime.Dispose(); }
        }
    }

    private void UpdateDetectionSummary()
    {
        if (detectionSummaryAt != 0 && Stopwatch.GetElapsedTime(detectionSummaryAt) < TimeSpan.FromSeconds(1)) return;
        detectionSummaryAt = Stopwatch.GetTimestamp();
        AiToggle.ToolTip = !settings.AiEnabled ? "Enable AI detection" : detectionError ??
            string.Join(Environment.NewLine, settings.Cameras.Select(camera =>
                $"{camera.Name} · {DetectionStatus(camera.Id) ?? "Target rate reached"}"));
    }

    private string? DetectionStatus(Guid id)
    {
        if (detectionError is not null) return "AI unavailable";
        if (!detectionFeeds.TryGetValue(id, out var feed)) return "AI detection stream unavailable";
        if (feed.Status.Length > 0) return feed.Status;
        var target = Math.Clamp(settings.AiFramesPerSecond, 1, 20);
        return feed.Rate + .05 < target ? FormattableString.Invariant($"AI {feed.Rate:0.0} / {target} FPS") : null;
    }

    private void RenderDetection(Guid id, Tile tile, long displayCutoff, bool hasFreshFrame)
    {
        if (!settings.AiEnabled) return;
        tile.SetAiStatus(DetectionStatus(id));
        if (!tile.ShowingVideo) return;
        if (tile.VideoArea is not { } area || !detectionFeeds.TryGetValue(id, out var feed) ||
            feed.Match(tile.FrameTimestamp) is not { } sample)
        {
            tile.SetDetections([]);
            tile.SetPersonTrails([], displayCutoff);
            return;
        }
        if (hasFreshFrame)
            tile.SetDetections(sample.Project(tile.FrameTimestamp, area));
        tile.SetPersonTrails(ReferenceEquals(sample.Preference, tracking) ? sample.Trails : [], displayCutoff);
    }

    private sealed record OverlaySample(DetectionBox[] Boxes, DetectionMotion[] Motion, long Timestamp,
        TrackingPreference? Preference, IReadOnlyList<PersonTrail> Trails)
    {
        public DetectionBox[] Project(long timestamp, VideoFrameArea area)
        {
            var elapsed = timestamp - Timestamp;
            if (elapsed < 0 || elapsed > DetectionFeed.MaximumBoxAge || Boxes.Length == 0) return [];
            var projected = new DetectionBox[Boxes.Length];
            for (var i = 0; i < projected.Length; i++)
                projected[i] = DetectionGeometry.ToPaddedFrame(Motion.Length == 0 ? Boxes[i] : Motion[i].At(Boxes[i], elapsed), area);
            return projected;
        }
    }

    private sealed class DetectionFeed(TripwireLine? line, double confidence, bool trackingEnabled = true)
    {
        public static readonly long MaximumBoxAge = 3 * Stopwatch.Frequency / 2;
        private static readonly long MaximumTrailAge = 5 * Stopwatch.Frequency;
        private readonly Queue<OverlaySample> samples = [];
        private readonly TripwireTracker? tracker = line is { IsValid: true } ? new TripwireTracker(line, confidence) : null;
        private readonly DetectionTrackIds trackIds = new();
        private readonly Guid session = Guid.NewGuid();
        private string status = "AI connecting";
        private bool personPresent;
        private int connection;
        private long lastPerson;
        private double rate;
        private TrackingPreference? trackPreference;
        private PersonTrailTracker? personTracker;
        public string Status => Volatile.Read(ref status);
        public double Rate => Volatile.Read(ref rate);
        public bool HasTripwire => tracker is not null;
        public bool TrackingEnabled => trackingEnabled;

        public void SetStatus(string value) => Volatile.Write(ref status, value);

        public IEnumerable<Alarm> Add(Guid cameraId, DetectionSample sample, string personTopic,
            TrackingPreference? preference = null, float[]?[]? embeddings = null, Archive? archive = null)
        {
            var boxes = sample.Boxes.Select(box => DetectionGeometry.ToContent(box, sample.SourceArea, sample.Crop)).ToArray();
            var visible = boxes.Where(box => box.Score >= confidence).ToArray();
            var reconnected = connection != sample.Connection;
            if (reconnected)
            {
                connection = sample.Connection;
                tracker?.Reset();
                trackIds.Reset();
            }
            var motion = TrackingEnabled && visible.Length > 0 ? new DetectionMotion[visible.Length] : [];
            if (TrackingEnabled) trackIds.SetIds(visible, sample.AcquiredTimestamp, motion);
            archive?.AddDetectionSample(cameraId, sample.AcquiredAt, visible);
            if (reconnected || !ReferenceEquals(preference, trackPreference))
            {
                trackPreference = preference;
                personTracker = preference is null ? null : new PersonTrailTracker(preference.Method, confidence);
            }
            var trails = personTracker?.Update(boxes.Select((box, index) => new PersonObservation(box, embeddings?[index]))
                .Where(person => person.Box.Label == "person").ToArray(), sample.AcquiredTimestamp) ?? [];
            lock (samples)
            {
                if (reconnected) samples.Clear();
                samples.Enqueue(new OverlaySample(visible, motion, sample.AcquiredTimestamp, preference, trails));
                while (samples.Count > 90) samples.Dequeue();
            }
            Volatile.Write(ref rate, sample.FramesPerSecond);
            if (tracker is not null)
            {
                foreach (var crossing in tracker.Update(boxes, sample.AcquiredTimestamp))
                {
                    var source = FormattableString.Invariant($"{session:N}:{connection}:{crossing.TrackId}");
                    var id = FormattableString.Invariant($"{source}:{sample.AcquiredTimestamp}");
                    yield return new Alarm(cameraId, sample.AcquiredAt, crossing.Direction, crossing.Label,
                        DateTimeOffset.UtcNow, source, id);
                }
            }
            if (sample.AcquiredTimestamp - lastPerson >= 2 * Stopwatch.Frequency) personPresent = false;
            if (!visible.Any(box => box.Label == "person")) yield break;
            lastPerson = sample.AcquiredTimestamp;
            if (personPresent) yield break;
            personPresent = true;
            yield return new Alarm(cameraId, sample.AcquiredAt, "Person", personTopic, DateTimeOffset.UtcNow);
        }

        public OverlaySample? Match(long timestamp)
        {
            lock (samples)
            {
                OverlaySample? match = null;
                foreach (var sample in samples)
                {
                    var age = timestamp - sample.Timestamp;
                    if (age < 0) break;
                    if (age <= (sample.Trails.Count > 0 ? MaximumTrailAge : MaximumBoxAge)) match = sample;
                }
                return match;
            }
        }
    }
}
