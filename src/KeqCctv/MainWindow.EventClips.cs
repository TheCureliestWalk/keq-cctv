using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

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
        if (closing || !ReferenceEquals(destination, archive) || !eventHistory.Accept(alarm, DateTimeOffset.UtcNow)) return false;
        alarms.Insert(0, alarm);
        if (alarms.Count > 2000) alarms.RemoveAt(alarms.Count - 1);
        if (eventRecorders.TryGetValue(alarm.CameraId, out var recorder)) recorder.Enqueue(alarm);
        RefreshEvents();
        _ = Task.Run(() =>
        {
            try { destination.AddAlarm(alarm); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { _ = Dispatcher.BeginInvoke(() => Status.Text = "An event could not be saved to the archive."); }
        });
        return true;
    }

    private void OpenEventClip(EventRow row)
    {
        if (ffmpeg is not { } engine)
        {
            Status.Text = "Select ffmpeg.exe in Settings before opening an event clip.";
            return;
        }
        if (eventClipPlayer is { } existing && existing.Alarm == row.Alarm)
        {
            existing.Activate();
            return;
        }
        eventClipPlayer?.Close();
        var player = new EventClipPlayer(this, row.Alarm, row.Camera, engine, archive);
        eventClipPlayer = player;
        player.Closed += (_, _) => { if (ReferenceEquals(eventClipPlayer, player)) eventClipPlayer = null; };
        player.Show();
    }

    private sealed class EventClipPlayer : Window
    {
        private readonly string engine;
        private readonly Archive archive;
        private readonly Tile tile;
        private readonly PlaybackClock clock = new();
        private readonly CancellationTokenSource lifetime = new();
        private readonly DispatcherTimer render = new() { Interval = TimeSpan.FromMilliseconds(65) };
        private readonly DispatcherTimer seek = new() { Interval = TimeSpan.FromMilliseconds(155) };
        private readonly List<Task> stoppedReplays = [];
        private readonly Button play = new() { Content = "Play", MinWidth = 62, IsEnabled = false };
        private readonly Slider progress = new() { VerticalAlignment = VerticalAlignment.Center, SmallChange = .25, LargeChange = 2,
            IsMoveToPointEnabled = true, IsEnabled = false };
        private readonly ComboBox rates = new() { Width = 70, ItemsSource = new[] { "1×", "0.5×", "0.25×" }, SelectedIndex = 0, IsEnabled = false };
        private readonly TextBlock timestamp = new() { VerticalAlignment = VerticalAlignment.Center, MinWidth = 92 };
        private readonly TextBlock information = new() { TextWrapping = TextWrapping.Wrap };
        private EventClip? clip;
        private IDisposable? lease;
        private Replay? replay;
        private bool playRequested, updating, closed;
        private double Rate => rates.SelectedIndex switch { 1 => .5, 2 => .25, _ => 1 };
        public Alarm Alarm { get; }
        public Task DecoderCompletion { get; private set; } = Task.CompletedTask;

        public EventClipPlayer(MainWindow owner, Alarm alarm, string camera, string engine, Archive archive)
        {
            Alarm = alarm;
            this.engine = engine;
            this.archive = archive;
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
            DockPanel.SetDock(timestamp, Dock.Right);
            progress.Margin = new Thickness(10, 0, 10, 0);
            System.Windows.Automation.AutomationProperties.SetName(progress, "Event clip position");
            System.Windows.Automation.AutomationProperties.SetName(rates, "Event playback speed");
            controls.Children.Add(play);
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
                if (result.Coverage is not { } coverage)
                {
                    var message = result.Availability == EventClipAvailability.Expired
                        ? "This event’s recording has expired." : "No local recording is available for this event.";
                    tile.Reset(message);
                    information.Text = "Use Jump to event on the camera wall to check recorder footage.";
                    return;
                }

                lease = archive.Storage.Pin(coverage.File);
                if (lease is null)
                {
                    tile.Reset("Could not open the event recording.");
                    return;
                }
                clip = result;
                information.Text = result.Availability == EventClipAvailability.Partial
                    ? "Partial recording. Missing footage appears as a gap during playback." : "";
                progress.Maximum = (result.WindowEnd - result.WindowStart).TotalSeconds;
                progress.IsEnabled = play.IsEnabled = rates.IsEnabled = true;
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
            if (seek.IsEnabled || clip is not { Coverage: { } coverage } current) return;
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

            if (!current.AvailableRanges.Any(range => range.Start <= position && position < range.End))
            {
                StopReplay();
                tile.SetStatus("Recording gap", true);
                if (playRequested && !clock.Playing) clock.Set(position, true, Rate);
                return;
            }
            if (replay is null)
            {
                clock.Set(position, false, Rate);
                tile.Reset("Loading recording…");
                replay = new Replay(engine, coverage, position, clock);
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
            if (tile.ShowingVideo) tile.SetStatus("Event playback", false);
            if (playRequested && !clock.Playing && replay.HasFrame) clock.Set(position, true, Rate);
        }

        private void StopReplay()
        {
            if (replay is not { } previous) return;
            replay = null;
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
