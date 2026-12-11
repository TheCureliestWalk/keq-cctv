using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace KeqCctv;

public partial class MainWindow
{
    private readonly Dictionary<Guid, EventRecorder> eventRecorders = [];
    private EventClipPlayer? eventClipPlayer;

    private void StartEventRecorders()
    {
        if (testSession || ffmpeg is not { } engine) return;
        foreach (var camera in settings.Cameras)
        {
            if (string.IsNullOrWhiteSpace(camera.Onvif) && DeviceAddress.DetectionStream(camera) is null) continue;
            if (DeviceAddress.CameraStream(camera, sub: false) is not { } stream) continue;
            eventRecorders.Add(camera.Id, new EventRecorder(camera with { Stream = stream }, engine, archive));
        }
    }

    private bool PublishAlarm(Alarm alarm, Archive destination)
    {
        if (closing || !ReferenceEquals(destination, archive)) return false;
        alarm = alarm with { Sources = alarm.ReportedSources };
        var accepted = eventHistory.Accept(alarm, DateTimeOffset.UtcNow, out var corroborated);
        if (accepted)
        {
            alarms.Insert(0, alarm);
            if (alarms.Count > 2000) alarms.RemoveAt(alarms.Count - 1);
            if (eventRecorders.TryGetValue(alarm.CameraId, out var recorder)) recorder.Enqueue(alarm);
        }
        else
        {
            if (corroborated is null) return false;
            var index = alarms.FindIndex(entry => entry.Identity == corroborated.Identity);
            if (index < 0) return false;
            alarms[index] = alarm = corroborated;
        }
        RefreshEvents();
        _ = Task.Run(() =>
        {
            try { destination.AddAlarm(alarm); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { _ = Dispatcher.BeginInvoke(() => Status.Text = "An event could not be saved to the archive."); }
        });
        return accepted;
    }

    private void OpenEventClip(EventRow row)
    {
        if (ffmpeg is not { } engine)
        {
            Status.Text = "Select ffmpeg.exe in Settings before opening an event clip.";
            return;
        }
        if (eventClipPlayer is { } existing && existing.Alarm.Identity == row.Alarm.Identity)
        {
            existing.Activate();
            return;
        }
        eventClipPlayer?.Close();
        var recorderCamera = localPlaybackOnly ? null : settings.Cameras.Find(camera => camera.Id == row.Alarm.CameraId);
        var player = new EventClipPlayer(this, row.Alarm, row.Camera, engine, archive, recorderCamera);
        eventClipPlayer = player;
        player.Closed += (_, _) => { if (ReferenceEquals(eventClipPlayer, player)) eventClipPlayer = null; };
        player.Show();
    }

    private sealed class EventClipPlayer : Window
    {
        private readonly string engine;
        private readonly Archive archive;
        private readonly Camera? recorderCamera;
        private readonly int recorderOffset;
        private readonly Tile tile;
        private readonly PlaybackClock clock = new();
        private readonly CancellationTokenSource lifetime = new();
        private readonly DispatcherTimer render = new() { Interval = TimeSpan.FromMilliseconds(65) };
        private readonly DispatcherTimer seek = new() { Interval = TimeSpan.FromMilliseconds(155) };
        private readonly List<Task> stoppedReplays = [];
        private readonly Button play = new() { Content = "Play", MinWidth = 62, IsEnabled = false };
        private readonly Button export = new() { Content = "Export annotated clip", IsEnabled = false };
        private readonly Slider progress = new() { VerticalAlignment = VerticalAlignment.Center, SmallChange = .25, LargeChange = 2,
            IsMoveToPointEnabled = true, IsEnabled = false };
        private readonly ComboBox rates = new() { Width = 70, ItemsSource = new[] { "1×", "0.5×", "0.25×" }, SelectedIndex = 0, IsEnabled = false };
        private readonly TextBlock timestamp = new() { VerticalAlignment = VerticalAlignment.Center, MinWidth = 92 };
        private readonly TextBlock information = new() { TextWrapping = TextWrapping.Wrap };
        private EventClip? clip;
        private IReadOnlyList<Clip> recorderClips = [];
        private IDisposable? lease;
        private Replay? replay;
        private Clip? replayClip;
        private bool playRequested, updating, closed;
        private double Rate => rates.SelectedIndex switch { 1 => .5, 2 => .25, _ => 1 };
        public Alarm Alarm { get; }
        public Task DecoderCompletion { get; private set; } = Task.CompletedTask;

        public EventClipPlayer(MainWindow owner, Alarm alarm, string camera, string engine, Archive archive,
            Camera? recorderCamera = null)
        {
            Alarm = alarm;
            this.engine = engine;
            this.archive = archive;
            this.recorderCamera = recorderCamera;
            recorderOffset = owner.settings.RecorderOffsetMinutes;
            Owner = owner;
            Title = $"{camera} event clip";
            Width = 850;
            Height = 610;
            MinWidth = 480;
            MinHeight = 360;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = owner.Theme("Canvas");
            Foreground = owner.Theme("Text");

            var body = new DockPanel { Margin = new Thickness(14) };
            var header = new TextBlock { Text = $"{camera} · {alarm.DisplayKind} · {alarm.Time.ToLocalTime():dd MMM HH:mm:ss}",
                FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(3, 0, 3, 9) };
            DockPanel.SetDock(header, Dock.Top);
            body.Children.Add(header);

            var footer = new StackPanel { Margin = new Thickness(3, 9, 3, 0) };
            var controls = new DockPanel { Margin = new Thickness(0, 0, 0, 7) };
            DockPanel.SetDock(play, Dock.Left);
            DockPanel.SetDock(rates, Dock.Right);
            DockPanel.SetDock(export, Dock.Right);
            DockPanel.SetDock(timestamp, Dock.Right);
            progress.Margin = new Thickness(10, 0, 10, 0);
            System.Windows.Automation.AutomationProperties.SetName(progress, "Event clip position");
            System.Windows.Automation.AutomationProperties.SetName(rates, "Event playback speed");
            controls.Children.Add(play);
            controls.Children.Add(export);
            controls.Children.Add(rates);
            controls.Children.Add(timestamp);
            controls.Children.Add(progress);
            footer.Children.Add(controls);
            information.Foreground = owner.Theme("Mut");
            footer.Children.Add(information);
            DockPanel.SetDock(footer, Dock.Bottom);
            body.Children.Add(footer);

            tile = new Tile(camera, "Checking event recording…");
            body.Children.Add(tile.Root);
            Content = body;

            play.Click += (_, _) => TogglePlayback();
            export.Click += async (_, _) => await ExportClip();
            rates.SelectionChanged += (_, _) => clock.Set(clock.Now, clock.Playing, Rate);
            progress.ValueChanged += (_, _) =>
            {
                if (updating || clip is null) return;
                clock.Set(clock.Now, false, Rate);
                seek.Stop();
                seek.Start();
            };
            seek.Tick += (_, _) =>
            {
                seek.Stop();
                if (clip is { } current) Reposition(current.WindowStart.AddSeconds(progress.Value));
            };
            render.Tick += (_, _) => RenderClip();
            Loaded += async (_, _) => await LoadClip();
            Closed += (_, _) => Release();
        }

        private async Task LoadClip()
        {
            try
            {
                var token = lifetime.Token;
                EventClip result;
                while ((result = await archive.ReadEventClipAsync(Alarm, token)).Availability == EventClipAvailability.Pending)
                {
                    information.Text = "Recording is being prepared. Playback will start when it is ready.";
                    await Task.Delay(TimeSpan.FromSeconds(2), token);
                }
                if (closed) return;
                if (result.Coverage is { } coverage) lease = archive.Storage.Pin(coverage.File);
                if (lease is null)
                {
                    if (recorderCamera is { } camera && Recorder.Channel(camera) is int channel)
                    {
                        await LoadRecorderClips(camera, channel, result, token);
                        if (closed || recorderClips.Count == 0) return;
                        result = result with { Coverage = null };
                    }
                    else
                    {
                        tile.Reset(result.Availability == EventClipAvailability.Expired
                            ? "This event’s recording has expired." : result.Coverage is null
                                ? "No local recording is available for this event." : "Could not open the event recording.");
                        information.Text = "";
                        return;
                    }
                }

                clip = result;
                information.Text = lease is null ? "Playing footage from the NVR."
                    : result.Availability == EventClipAvailability.Partial
                        ? "Partial recording. Missing footage appears as a gap during playback." : "";
                progress.Maximum = (result.WindowEnd - result.WindowStart).TotalSeconds;
                progress.IsEnabled = play.IsEnabled = rates.IsEnabled = true;
                export.IsEnabled = lease is not null;
                playRequested = true;
                UpdateControlLabel();
                Reposition(result.WindowStart);
                render.Start();
            }
            catch (OperationCanceledException) when (closed) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (!closed) tile.Reset("Could not read the event recording.");
            }
        }

        private async Task LoadRecorderClips(Camera camera, int channel, EventClip window, CancellationToken token)
        {
            using var device = Recorder.For(camera, recorderOffset);
            if (device is null)
            {
                tile.Reset("The camera is not configured for NVR playback.");
                information.Text = "";
                return;
            }
            tile.Reset("Checking NVR recordings…");
            information.Text = "";
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(16));
            try
            {
                recorderClips = await device.Index(channel, window.WindowStart, window.WindowEnd, timeout.Token);
                if (!closed && recorderClips.Count == 0) tile.Reset("No NVR footage covers this event.");
            }
            catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException)
            {
                if (!closed) tile.Reset(error is IOException ? error.Message : "Could not load recordings from the NVR.");
            }
        }

        private async Task ExportClip()
        {
            if (clip is not { Coverage: { } media } current) return;
            var dialog = new SaveFileDialog { Filter = "MP4 video|*.mp4", DefaultExt = ".mp4",
                FileName = $"Event-{Alarm.Time.LocalDateTime:yyyy-MM-dd_HH-mm-ss}.mp4" };
            if (dialog.ShowDialog(this) != true) return;
            using var exportLease = archive.Storage.Pin(media.File);
            if (exportLease is null) return;
            export.IsEnabled = false;
            var token = lifetime.Token;
            try
            {
                var timeline = await Task.Run(() => archive.ReadDetectionTimeline(Alarm.CameraId,
                    current.WindowStart, current.WindowEnd, token), token);
                await AnnotatedExport.Write(engine, current, timeline, dialog.FileName, token);
                information.Text = "Annotated clip saved.";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                System.ComponentModel.Win32Exception)
            { information.Text = "Could not export the annotated clip. Check FFmpeg and the destination."; }
            finally { if (!closed) export.IsEnabled = true; }
        }

        private void Reposition(DateTimeOffset position)
        {
            StopReplay();
            clock.Set(position, false, Rate);
            tile.Reset("Loading recording…");
            RenderClip();
        }

        private void TogglePlayback()
        {
            if (clip is not { } current) return;
            playRequested = !playRequested;
            if (!playRequested) clock.Set(clock.Now, false, Rate);
            else if (clock.Now >= current.WindowEnd) Reposition(current.WindowStart);
            UpdateControlLabel();
        }

        private void UpdateControlLabel() => play.Content = playRequested ? "Pause" : "Play";

        private void RenderClip()
        {
            if (seek.IsEnabled || clip is not { } current) return;
            var position = clock.Now;
            if (position >= current.WindowEnd)
            {
                position = current.WindowEnd;
                clock.Set(position, false, Rate);
                playRequested = false;
                UpdateControlLabel();
                StopReplay();
            }
            updating = true;
            progress.Value = (position - current.WindowStart).TotalSeconds;
            timestamp.Text = $"{position - current.WindowStart:mm\\:ss} / {current.WindowEnd - current.WindowStart:mm\\:ss}";
            updating = false;
            if (position >= current.WindowEnd) return;

            var coverage = current.Coverage is { } local
                ? current.AvailableRanges.Any(range => range.Start <= position && position < range.End) ? local : null
                : Archive.Find(recorderClips, position);
            if (coverage is null)
            {
                if (replay is not null && current.Coverage is null) tile.Reset("Recording gap");
                StopReplay();
                tile.SetStatus("Recording gap", true);
                if (playRequested && !clock.Playing) clock.Set(position, true, Rate);
                return;
            }
            if (replay is null || replayClip != coverage)
            {
                StopReplay();
                clock.Set(position, false, Rate);
                tile.Reset("Loading recording…");
                replayClip = coverage;
                replay = new Replay(engine, coverage, position, clock, recorderCamera, recorderOffset, detectionArchive: archive,
                    detectionCamera: Alarm.CameraId);
            }
            if (replay.Failed)
            {
                tile.SetStatus(replay.Status, true);
                clock.Set(position, false, Rate);
                playRequested = false;
                UpdateControlLabel();
                return;
            }
            using var frame = replay.Frames.Take(long.MaxValue);
            if (frame is not null) tile.Show(frame);
            if (tile.ShowingVideo) tile.SetStatus(coverage.NvrChannel is null ? "Event playback" : "NVR playback", false);
            if (playRequested && !clock.Playing && replay.HasFrame) clock.Set(position, true, Rate);
        }

        private void StopReplay()
        {
            if (replay is not { } previous) return;
            replay = null;
            replayClip = null;
            previous.Dispose();
            stoppedReplays.RemoveAll(task => task.IsCompleted);
            stoppedReplays.Add(previous.Completion);
        }

        private void Release()
        {
            closed = true;
            lifetime.Cancel();
            lifetime.Dispose();
            render.Stop();
            seek.Stop();
            StopReplay();
            DecoderCompletion = Task.WhenAll(stoppedReplays);
            if (lease is { } held)
                _ = DecoderCompletion.ContinueWith(_ => held.Dispose(), TaskScheduler.Default);
        }
    }
}
