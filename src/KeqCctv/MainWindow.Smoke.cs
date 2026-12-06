using System.Buffers;
using System.IO;
using System.Windows;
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
        preferences.Close();

        string[] names = ["Front entrance", "Driveway", "Workshop", "Back gate", "Side yard", "Garage"];
        var sample = names.Select((name, index) => new Camera(Guid.NewGuid(), name,
            DefaultRecorder.StreamUrl(index + 1, false), "", "", "", "", false, 0)).ToArray();
        settings = settings with { Cameras = sample.ToList() };
        RefreshCameraList();
        Check(Wall.Children.Count == 4 && NextButton.IsEnabled && !PreviousButton.IsEnabled, "four-camera wall and pagination");
        Click(NextButton);
        Check(tiles.ContainsKey(sample[4].Id) && PreviousButton.IsEnabled && !NextButton.IsEnabled, "next page shows remaining cameras");
        Click(NineView);
        Check(Wall.Children.Count == 9 && tiles.Count == 6 && !NextButton.IsEnabled, "nine-tile view shows all configured cameras");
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
        using (var frame = new Frame(colors, 0))
        {
            var tile = tiles[sample[0].Id];
            tile.SetStatus("Live", false);
            tile.Show(frame);
            Check(tile.ShowingVideo, "camera tile renders a decoded BGR frame");
            tile.SetStatus("No signal", true);
            Check(!tile.ShowingVideo, "camera tile clears a stale frame when the stream goes offline");
        }

        alarms = [new Alarm(sample[0].Id, at, "Person", "Sample"), new Alarm(sample[1].Id, at.AddMinutes(-9), "Motion", "Sample"),
            new Alarm(sample[2].Id, at.AddMinutes(-22), "Motion", "Sample")];
        RefreshEvents();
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
