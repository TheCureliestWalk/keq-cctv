using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KeqCctv;

public partial class MainWindow
{
    internal void SmokeTest(string? preview)
    {
        render.Stop();
        loading = true;
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        Check(WelcomePanel.Visibility == Visibility.Visible && Wall.Visibility == Visibility.Hidden,
            "first launch offers recorder setup");
        TestRecorderDialog();
        TestAiTools();
        TestTileImagePresets();
        TestTileZoom();
        TestPersonTrailOverlay();
        TestDetectionArea();
        var diagnostics = new DiagnosticsForm(this, settings, ffmpeg);
        var columnHeaders = Descendants(diagnostics).OfType<DataGrid>().Single().Columns.Select(column => column.Header).ToHashSet();
        Check(columnHeaders.IsSupersetOf(["Network", "Login protection", "RTSP access", "Video", "NVR index",
                "NVR replay", "ONVIF subscription", "ONVIF delivery"]),
            "recorder diagnostics shows login protection and separate connection results");
        diagnostics.Close();
        var preferences = new SettingsForm(this, settings);
        Check(Descendants(preferences).OfType<TextBox>().Any(box => box.Text == settings.Storage.LimitGiB.ToString()) &&
              Descendants(preferences).OfType<TextBox>().Any(box => box.Text == settings.RecorderOffsetMinutes.ToString()),
            "settings includes the archive limit and recorder UTC offset");
        Check(Descendants(preferences).OfType<TextBox>().Any(box => box.IsReadOnly) &&
              Descendants(preferences).OfType<TextBox>().Any(box => box.Text == "3") && AiToggle.IsChecked == false,
            "AI detection starts off and settings expose the model and three FPS default");
        preferences.Close();
        TestPersonTrackingPreferences();
        TestDetectionSettings();
        var originalSettings = settings;
        settings = settings with { AiModel = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.onnx") };
        var openedAiSetup = false;
        var closeSetup = Dispatcher.InvokeAsync(() =>
        {
            if (Application.Current.Windows.OfType<SettingsForm>().FirstOrDefault(form => form.IsVisible) is not { } setup) return;
            openedAiSetup = true;
            setup.Close();
        }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        AiToggle.IsChecked = true;
        AiToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        closeSetup.Abort();
        settings = originalSettings;
        Check(openedAiSetup && AiToggle.IsChecked == false,
            "enabling AI with a missing model opens setup and cancellation keeps detection off");

        string[] names = ["Front entrance", "Driveway", "Workshop", "Back gate", "Side yard", "Garage"];
        var sample = names.Select((name, index) => new Camera(Guid.NewGuid(), name,
            DefaultRecorder.StreamUrl(index + 1, false), "", "", "", "", false, 0)).ToArray();
        settings = settings with { Cameras = sample.ToList() };
        RefreshCameraList();
        Check(Wall.Children.Count == 4 && NextButton.IsEnabled && !PreviousButton.IsEnabled, "four-camera wall and pagination");
        Click(NextButton);
        Check(tiles.ContainsKey(sample[4].Id) && PreviousButton.IsEnabled && !NextButton.IsEnabled, "next page shows remaining cameras");
        ToggleCameraFocus(sample[5]);
        Check(Wall.Children.Count == 1 && tiles.ContainsKey(sample[5].Id), "focus opens the clicked camera on page two");
        ToggleCameraFocus(sample[5]);
        Check(Wall.Children.Count == 4 && tiles.ContainsKey(sample[4].Id) && PreviousButton.IsEnabled,
            "leaving focus restores the previous four-camera page");
        Click(NineView);
        Check(Wall.Children.Count == 9 && tiles.Count == 6 && !NextButton.IsEnabled, "nine-tile view shows all configured cameras");
        ToggleCameraFocus(sample[3]);
        ToggleCameraFocus(sample[3]);
        Check(Wall.Children.Count == 9 && tiles.Count == 6, "leaving focus restores the nine-camera layout");
        ToggleCameraFocus(sample[3]);
        Click(SingleView);
        ToggleCameraFocus(sample[3]);
        Check(Wall.Children.Count == 1 && tiles.ContainsKey(sample[3].Id), "the one-camera toolbar selection clears the saved layout");
        Click(QuadView);
        CameraSearch.Text = "Workshop";
        Check(CameraList.Items.Count == 1 && tiles.Count == 4, "camera search filters the list without resetting the wall");
        CameraList.SelectedIndex = 0;
        Check(EditButton.IsEnabled && tiles[sample[2].Id].Root.BorderBrush == Theme("Accent"), "camera selection highlights the tile");
        CameraSearch.Clear();
        Click(SingleView);
        Check(Wall.Children.Count == 1 && tiles.ContainsKey(sample[2].Id), "one-camera layout follows the selected camera");
        Click(QuadView);

        var at = DayStart.AddHours(9).AddMinutes(5);
        var colors = ArrayPool<byte>.Shared.Rent(MediaEngine.Stride * MediaEngine.Height);
        Array.Fill<byte>(colors, 38);
        var timestamp = Stopwatch.GetTimestamp();
        using (var frame = new Frame(colors, timestamp))
        {
            var tile = tiles[sample[0].Id];
            var other = tiles[sample[1].Id];
            var capture = (MenuItem)tile.Root.ContextMenu!.Items[0];
            Check((string)capture.Header == "Capture" && capture.Icon is not null && !capture.IsEnabled,
                "camera context menu has an icon and disables capture until a frame arrives");
            tile.SetLiveFrame("Live", frame, timestamp);
            other.SetLiveFrame("Live", frame, timestamp);
            Check(tile.ShowingVideo, "camera tile renders a decoded BGR frame");
            Check(HasTileStatus(tile, "Live", "Online"), "fresh live frames display green Live");
            tile.SetLiveFrame("Live", null, timestamp + Stopwatch.Frequency - 1);
            Check(HasTileStatus(tile, "Live", "Online"), "a gap under one second stays green");
            tile.SetLiveFrame("Live", null, timestamp + Stopwatch.Frequency);
            Check(HasTileStatus(tile, "Jitter 1 s", "Danger") && HasTileStatus(other, "Live", "Online"),
                "a frame gap turns only its own camera red");
            Check(capture.IsEnabled && tile.Snapshot() is { IsFrozen: true }, "a displayed frame can be captured");
            var snapshot = tile.Snapshot()!;
            var later = timestamp + 3 * Stopwatch.Frequency;
            tile.SetLiveFrame("Connecting", null, later);
            Check(HasTileStatus(tile, "Jitter 3 s", "Danger") && !tile.ShowingVideo && !capture.IsEnabled,
                "the jitter timer continues during reconnect and a cleared frame cannot be captured");
            var replacement = ArrayPool<byte>.Shared.Rent(MediaEngine.Stride * MediaEngine.Height);
            Array.Fill<byte>(replacement, 93);
            using var fresh = new Frame(replacement, later);
            tile.SetLiveFrame("Live", fresh, later);
            Check(HasTileStatus(tile, "Live", "Online"), "a fresh live frame clears the jitter timer");
            TestSnapshot(snapshot);
            tile.SetStatus("No signal", true);
            Check(!tile.ShowingVideo && tile.Snapshot() is null, "a cleared camera tile cannot capture a stale frame");
        }

        alarms = [new Alarm(sample[0].Id, at, "Person", "Sample"),
            new Alarm(sample[1].Id, at.AddMinutes(-9), "Motion", "Sample", Sources: AlarmSource.Camera | AlarmSource.Ai),
            new Alarm(sample[2].Id, at.AddMinutes(-22), "Motion", "Sample")];
        var eventPlayer = new EventClipPlayer(this, alarms[0], sample[0].Name, "ffmpeg.exe", archive);
        var eventControls = Descendants(eventPlayer).ToArray();
        Check(eventControls.OfType<Button>().Any(button => Equals(button.Content, "Play")) &&
              eventControls.OfType<Slider>().Any() && eventControls.OfType<ComboBox>().Single().Items.Cast<string>()
                  .SequenceEqual(new[] { "1×", "0.5×", "0.25×" }),
            "single-camera event player has play, seeking and slow speed controls");
        eventPlayer.Close();
        TestCrossingPlayback();
        RefreshEvents();
        Click(PlaybackButton);
        CheckEventAutomationNames();
        Click(LiveButton);
        Click(PlaybackButton);
        PlaybackSource.SelectedIndex = 1;
        CheckEventAutomationNames();
        PlaybackSource.SelectedIndex = 0;
        Click(LiveButton);
        Click(MotionEvents);
        Check(EventList.Items.Count == 2, "motion filter shows motion events");
        Click(PersonEvents);
        Check(EventList.Items.Count == 1 && !JumpButton.IsEnabled, "person filter updates the event list");
        EventList.SelectedIndex = 0;
        Click(JumpButton);
        Check(TimelinePanel.Visibility == Visibility.Visible && Timeline.Value == 32700 && clock.Now == at,
            "jumping to an event seeks all tracks");
        Day.ApplyTemplate();
        var calendar = (Button)Day.Template.FindName("PART_Button", Day);
        Click(calendar);
        Check(Day.IsDropDownOpen, "playback date control opens the calendar");
        Day.IsDropDownOpen = false;
        Click(PlayButton);
        Check(clock.Playing && (string)PlayButton.Content == "Pause", "play starts the shared clock");
        Click(PlayButton);
        Check(!clock.Playing, "pause stops the shared clock");

        clips = sample.ToDictionary(camera => camera.Id, camera =>
        {
            var row = Array.IndexOf(sample, camera);
            return (IReadOnlyList<Clip>)new Clip[]
            {
                new("sample", DayStart.AddHours(1 + row), DayStart.AddHours(4 + row)),
                new("sample", DayStart.AddHours(7 + row * .45), DayStart.AddHours(12 + row * .4)),
                new("sample", DayStart.AddHours(15 + row * .5), DayStart.AddHours(18 + row * .5))
            };
        });
        var nvr = new Clip("", DayStart.AddHours(8), DayStart.AddHours(10), 1);
        nvrTracks[sample[0].Id] = new RecorderDay([nvr]);
        Check(PlaybackClip(sample[0].Id, at) == nvr, "NVR footage takes precedence over overlapping PC footage");
        unavailableReplay.Add((sample[0].Id, nvr));
        Check(PlaybackClip(sample[0].Id, at)?.NvrChannel is null && PlaybackClip(sample[0].Id, at) is not null,
            "an unavailable NVR stream falls back to a PC recording");
        unavailableReplay.Clear();
        PlaybackSource.SelectedIndex = 1;
        Check(localPlaybackOnly && !RecorderRefresh.IsEnabled && PlaybackClip(sample[0].Id, at)?.NvrChannel is null,
            "PC archive mode excludes NVR recordings");
        PlaybackSource.SelectedIndex = 0;
        nvrTracks[sample[0].Id] = new RecorderDay([nvr]);
        UpdateLayout();
        PaintCoverage();
        Check(CoverageNames.Children.Count == 4 && Coverage.Children.Count >= 6, "each visible camera has an archive coverage lane");
        SeekCoverage(Coverage.ActualWidth * .5);
        Check(clock.Now == DayStart + (DayEnd - DayStart) / 2, "clicking archive coverage seeks the shared timeline");
        Click(EventsButton);
        Check(EventsPanel.Visibility == Visibility.Collapsed && EventsColumn.Width.Value == 0, "events pane collapses to give the wall more room");
        Click(EventsButton);
        Check(EventsPanel.Visibility == Visibility.Visible, "events pane can be reopened");
        Click(AllEvents);
        EventList.SelectedIndex = 0;
        JumpToEvent();
        foreach (var item in tiles.Values) item.Reset("Awaiting sample footage");
        CameraSummary.Text = "6 sample cameras";
        EventStatus.Text = "Sample motion and person events.";
        Status.Text = "Sample playback with test cameras and events.";
        EngineStatus.Text = "Preview";
        if (preview is not null) CapturePreview(preview);
        Width = 980;
        Height = 680;
        eventsOpen = null;
        UpdateLayout();
        UpdateEventsPane();
        UpdateLayout();
        Check(EventsPanel.Visibility == Visibility.Collapsed && Wall.ActualWidth > 480 && TimelinePanel.ActualHeight > 0,
            "compact window preserves the wall and timeline");
        Click(LiveButton);
        Check(TimelinePanel.Visibility == Visibility.Collapsed, "live mode hides playback controls");
    }

    private void CheckEventAutomationNames()
    {
        Check(TimelinePanel.Visibility == Visibility.Visible && EventList.Items.Count == 3,
            "Playback opens with legacy and corroborated events in the Events pane");
        foreach (EventRow row in EventList.Items)
        {
            EventList.ScrollIntoView(row);
            EventList.UpdateLayout();
            var container = EventList.ItemContainerGenerator.ContainerFromItem(row) as ListBoxItem;
            Check(container is not null && new FrameworkElementAutomationPeer(container).GetName() ==
                  $"{row.Kind}, {row.Camera}, {row.Time}", "event item exposes a readable WPF automation name");
        }
    }

    private void TestCrossingPlayback()
    {
        if (ffmpeg is not { } engine) return;
        var scratch = Directory.CreateTempSubdirectory("KeqCctv-CrossingPlayback-");
        try
        {
            var isolated = new Archive(scratch.FullName);
            var crossing = new Alarm(Guid.NewGuid(), DateTimeOffset.UtcNow, "Entered", "car", EventId: "fixture-crossing");
            var bounds = EventWindows.Bounds(crossing.Time);
            var session = Directory.CreateDirectory(isolated.NewSession(crossing.CameraId)).FullName;
            using (var media = MediaEngine.Start(engine, ["-v", "error", "-f", "lavfi", "-i",
                "color=blue:size=160x90:rate=10", "-vf", "drawbox=c=red:t=fill:enable='gte(t,10)'",
                "-t", "20", "-c:v", "mpeg4", "-f", "matroska",
                Path.Combine(session, Archive.EventStageName)]))
            {
                if (!media.WaitForExit(5_000)) { media.Kill(); throw new IOException("Test clip generation timed out."); }
                Check(media.ExitCode == 0, "FFmpeg generated a twenty-second crossing clip");
            }
            isolated.PublishEventClip(new EventWindow(crossing.CameraId, bounds.Start, bounds.End, [crossing]),
                session, [bounds]);
            isolated.AddDetectionSample(crossing.CameraId, bounds.Start, [new DetectionBox(.25, .25, .5, .5,
                Score: .9, TrackId: 7)]);
            var output = Path.Combine(scratch.FullName, "annotated.mp4");
            using (var exportTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                Check(Task.Run(async () =>
                {
                    var token = exportTimeout.Token;
                    var clip = await isolated.ReadEventClipAsync(crossing, token);
                    var overlays = isolated.ReadDetectionTimeline(crossing.CameraId, bounds.Start, bounds.End, token);
                    await AnnotatedExport.Write(engine, clip, overlays, output, token);
                    var green = false;
                    await MediaEngine.DecodeTimed(engine, ["-i", output], (pixels, frame, _) =>
                    {
                        if (frame == 0)
                            for (var i = 1; i < MediaEngine.Stride * MediaEngine.Height; i += 3)
                                if (pixels[i] > 100 && pixels[i] > pixels[i - 1] && pixels[i] > pixels[i + 1])
                                { green = true; break; }
                        return ValueTask.FromResult(false);
                    }, token);
                    return green;
                }).GetAwaiter().GetResult(), "annotated MP4 contains visible detection boxes");
            }
            Check(Task.Run(async () =>
            {
                var clip = await isolated.ReadEventClipAsync(crossing);
                var before = await ReadEventThumbnail(isolated, crossing.Time.AddMilliseconds(-60), clip, engine, default);
                var after = await ReadEventThumbnail(isolated, crossing.Time.AddMilliseconds(-40), clip, engine, default);
                return IsColor(before, 0) && IsColor(after, 2);

                static bool IsColor(System.Windows.Media.Imaging.BitmapSource? thumbnail, int channel)
                {
                    if (thumbnail is null) return false;
                    var pixel = new byte[3];
                    thumbnail.CopyPixels(new Int32Rect(80, 45, 1, 1), pixel, 3, 0);
                    return pixel[channel] > 150 && pixel[2 - channel] < 60;
                }
            }).GetAwaiter().GetResult(), "event thumbnail selects the recorded frame nearest the event time");
            var player = new EventClipPlayer(this, crossing, "Fixture", engine, isolated);
            var controls = Descendants(player).ToArray();
            var slider = controls.OfType<Slider>().Single();
            var play = controls.OfType<Button>().Single(button => Equals(button.Content, "Play"));
            var speed = controls.OfType<ComboBox>().Single();
            var surface = controls.OfType<TileVideoSurface>().Single();
            Exception? failure = null;
            player.Loaded += async (_, _) =>
            {
                try
                {
                    await WaitFor(() => surface.Source is not null && slider.Value > 0);
                    Check(slider.Maximum == 20, "crossing playback spans ten seconds before and after the event");
                    var frameBounds = surface.FrameBounds;
                    var overlayPixel = ReadVisualPixel(surface, surface.RenderSize,
                        (int)(frameBounds.Left + frameBounds.Width / 4), (int)(frameBounds.Top + frameBounds.Height / 2));
                    Check(overlayPixel.G > 90 && overlayPixel.G > overlayPixel.B,
                        "the event player draws the saved detection box over its recording");
                    play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(Equals(play.Content, "Play"), "crossing playback pauses");
                    slider.Value = 12;
                    await Task.Delay(250);
                    await WaitFor(() => surface.Source is not null);
                    Check(Math.Abs(slider.Value - 12) < .01, "crossing playback seeks while paused");
                    speed.SelectedIndex = 2;
                    play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitFor(() => slider.Value > 12);
                    Check(Equals(play.Content, "Pause") && slider.Value < 13, "crossing playback resumes at quarter speed");
                }
                catch (Exception error) { failure = error; }
                finally { player.Close(); }
            };
            player.ShowDialog();
            Check(player.DecoderCompletion.Wait(TimeSpan.FromSeconds(5)), "closing crossing playback releases the decoder");
            if (failure is not null) throw new InvalidOperationException("Crossing playback smoke test failed.", failure);
        }
        finally { scratch.Delete(recursive: true); }

        static async Task WaitFor(Func<bool> ready)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!ready()) await Task.Delay(30, timeout.Token);
        }
    }

    private void TestRecorderDialog()
    {
        var dialog = new CameraForm(this, null, "");
        string? problem = null;
        dialog.Loaded += (_, _) => dialog.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                var items = Descendants(dialog).ToArray();
                var channel = items.OfType<ComboBox>().Single(c => c.Items.Count == 8);
                var quality = items.OfType<ComboBox>().Single(c => c.Items.Count == 2);
                var fields = items.OfType<TextBox>().ToArray();
                Check(fields.Any(f => f.Text == DefaultRecorder.Host) &&
                      fields.Any(f => f.Text == DefaultRecorder.Username) &&
                      items.OfType<PasswordBox>().Single().Password.Length == 0,
                    "recorder dialog opens with the correct defaults and waits for the password");
                channel.SelectedIndex = 5;
                quality.SelectedIndex = 1;
                Check(fields.Any(f => f.Text == "Channel 6") &&
                      fields.Any(f => f.Text == DefaultRecorder.StreamUrl(6, true)),
                    "channel and stream selectors update the recorder URL");
                var address = fields.Single(f => f.Text.StartsWith("rtsp://", StringComparison.Ordinal));
                var valid = address.Text;
                address.Text = "https://recorder.invalid";
                var save = items.OfType<Button>().Single(b => Equals(b.Content, "Save camera"));
                save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(dialog.IsVisible && dialog.Result is null, "invalid stream URI leaves the setup form open");
                address.Text = valid;
                save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            catch (Exception e) { problem = e.Message; }
            finally { if (dialog.IsVisible) dialog.Close(); }
        });
        Check(dialog.ShowDialog() == true && dialog.Result?.Stream == DefaultRecorder.StreamUrl(6, true),
            problem ?? "valid recorder setup produces a camera entry");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        yield return parent;
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
            foreach (var element in Descendants(child)) yield return element;
    }

    private bool HasTileStatus(Tile tile, string label, string brush) =>
        Descendants(tile.Root).OfType<TextBlock>().Any(text => text.Text == label && text.Foreground == Theme(brush));

    private static void TestSnapshot(BitmapSource frame)
    {
        var documents = Directory.CreateTempSubdirectory("KeqCctv-Snapshot-");
        try
        {
            var time = new DateTimeOffset(2026, 12, 7, 18, 4, 9, TimeSpan.FromHours(7));
            var path = CameraSnapshot.Save(frame, documents.FullName, "Front/door:1", time);
            var duplicate = CameraSnapshot.Save(frame, documents.FullName, "Front/door:1", time);
            var reserved = CameraSnapshot.Save(frame, documents.FullName, "CON.txt", time);
            Check(Path.GetRelativePath(documents.FullName, path) == @"KeqCCTV\Front_door_1\2026-12-07_18-04-09.png" &&
                  Path.GetFileName(duplicate) == "2026-12-07_18-04-09_2.png" && File.Exists(duplicate) &&
                  Path.GetFileName(Path.GetDirectoryName(reserved)) == "_CON.txt",
                "snapshots use a Windows-safe camera folder, local 24-hour timestamp, and collision suffix");
            using var stream = File.OpenRead(path);
            var png = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            var bgr = new FormatConvertedBitmap(png, PixelFormats.Bgr24, null, 0);
            var pixel = new byte[3];
            bgr.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 3, 0);
            Check(bgr.PixelWidth == 640 && bgr.PixelHeight == 360 && pixel.SequenceEqual(new byte[] { 38, 38, 38 }),
                "PNG stores the displayed frame at capture time even after a replacement frame arrives");
        }
        finally { documents.Delete(recursive: true); }
    }

    private void CapturePreview(string filename)
    {
        UpdateLayout();
        var body = (FrameworkElement)Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(body.ActualWidth), (int)Math.Ceiling(body.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(body);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(filename);
        encoder.Save(file);
    }

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }
}
