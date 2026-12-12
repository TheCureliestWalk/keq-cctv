using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KeqCctv;

public partial class MainWindow
{
    private void TestPersonTrackingPreferences()
    {
        Check(PersonTrackingToggle.IsChecked == false, "Person Tracking starts off");
        var form = new SettingsForm(this, settings);
        Check(Descendants(form).OfType<ComboBox>().Single(box => box.Items.Contains("ByteTrack")) is
                { SelectedItem: "ByteTrack" } methods && methods.Items.Cast<string>().SequenceEqual(["SORT", "Deep SORT", "ByteTrack"]),
            "Tracking Method lists all three trackers and defaults to ByteTrack");
        form.Close();
        var session = detectionWork;
        PersonTrackingToggle.IsChecked = true;
        PersonTrackingToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(settings.PersonTracking && AiToggle.IsChecked == false && ReferenceEquals(detectionWork, session) &&
            Equals(PersonTrackingToggle.ToolTip, "Requires AI Detection."),
            "turning on trails remembers the preference and keeps AI detection independent");
        Check(Save(settings with { TrailMethod = TrackingMethod.Sort }, detectionOnly: true) &&
            tracking.Method == TrackingMethod.Sort && ReferenceEquals(detectionWork, session),
            "changing Tracking Method replaces only the trail preference");
        PersonTrackingToggle.IsChecked = false;
        PersonTrackingToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(!settings.PersonTracking && !tracking.Enabled, "the Person Tracking toggle disables walking trails");
    }

    private void TestDetectionArea()
    {
        var pixels = new byte[MediaEngine.Stride * MediaEngine.Height];
        var image = BitmapSource.Create(MediaEngine.Width, MediaEngine.Height, 96, 96, PixelFormats.Bgr24,
            null, pixels, MediaEngine.Stride);
        var crop = new DetectionRegion(.25, .25, .5, .5);
        var wire = new TripwireLine(.3, .5, .7, .5);
        var form = new DetectionAreaForm(this, "Doorway", image, crop, wire);
        var controls = Descendants(form).ToArray();
        Check(form.Crop == crop && form.Tripwire == wire &&
            controls.OfType<Button>().Any(button => Equals(button.Content, "Draw detection area")) &&
            controls.OfType<Button>().Any(button => Equals(button.Content, "Draw tripwire")),
            "detection area editor shows the saved crop and tripwire tools");
        controls.OfType<CheckBox>().Single().IsChecked = true;
        Check(form.Tripwire?.Reverse == true, "detection area editor can reverse the Entered direction");
        controls.OfType<Button>().Single(button => Equals(button.Content, "Clear area"))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(form.Crop is null && form.Tripwire?.Reverse == true, "clearing a crop preserves its tripwire");
        form.Close();

        var feed = new DetectionFeed(wire, .5);
        var camera = Guid.NewGuid();
        var time = DateTimeOffset.UtcNow;
        var stamp = Stopwatch.GetTimestamp();
        var area = new VideoFrameArea(0, 0, MediaEngine.Width, MediaEngine.Height);
        var first = new DetectionBox(.4, .35, .2, .1, 2, .9, "car");
        var second = first with { Y = .45 };
        var before = new DetectionSample([first], time, 3, area, stamp, crop, 1);
        var after = before with { Boxes = [second], AcquiredTimestamp = stamp + Stopwatch.Frequency / 3 };
        var byteTrack = new TrackingPreference(true, TrackingMethod.ByteTrack);
        var sort = new TrackingPreference(true, TrackingMethod.Sort);
        Check(!feed.Add(camera, before, EventHistory.AiPersonTopic, byteTrack).Any(),
            "a car on the approach side creates no Person or crossing event");
        var crossing = feed.Add(camera, after, EventHistory.AiPersonTopic, sort).Single();
        Check(crossing.CameraId == camera && crossing.DisplayKind == "Car entered" && crossing.EventId.Length > 0 &&
            feed.Match(after.AcquiredTimestamp)?.Boxes.Single() is { ClassId: 2, Score: .9 },
            "a car crossing the crop produces a labeled event even when the walking trail method changes");
        Check(!feed.Add(camera, before with { AcquiredTimestamp = stamp + Stopwatch.Frequency, Connection = 2 },
                EventHistory.AiPersonTopic).Any(),
            "the first frame after reconnect cannot report a crossing from an earlier connection");
        var reconnectedAt = stamp + Stopwatch.Frequency;
        Check(feed.Match(reconnectedAt - 1) is null &&
              feed.Match(reconnectedAt)?.Motion.Single() == default(DetectionMotion) &&
              feed.Match(reconnectedAt + 2 * Stopwatch.Frequency) is null,
            "live overlays exclude future and stale samples and discard velocity on reconnect");

        var personFeed = new DetectionFeed(null, .5);
        var walking = before with { Boxes = [first with { Label = "person", ClassId = 0 }] };
        var nextStep = walking with
        {
            Boxes = [first with { Label = "person", ClassId = 0, X = .43 }],
            AcquiredTimestamp = stamp + Stopwatch.Frequency / 3
        };
        _ = personFeed.Add(camera, walking, EventHistory.AiPersonTopic, byteTrack).ToArray();
        _ = personFeed.Add(camera, nextStep, EventHistory.AiPersonTopic, byteTrack).ToArray();
        Check(personFeed.Match(nextStep.AcquiredTimestamp)?.Trails.Single().Points is { Count: 2 } points &&
            Math.Abs(points[1].X - .515) < .001, "the live trail uses full-camera coordinates after inference on a crop");
        var switched = nextStep with { AcquiredTimestamp = stamp + 2 * Stopwatch.Frequency / 3 };
        _ = personFeed.Add(camera, switched, EventHistory.AiPersonTopic, sort).ToArray();
        Check(personFeed.Match(switched.AcquiredTimestamp)?.Trails.Single().Points.Count == 1,
            "switching the trail method starts a fresh trail");
    }

    private void TestDetectionSettings()
    {
        var modelDirectory = Environment.GetEnvironmentVariable("KEQCCTV_SMOKE_MODELS");
        if (string.IsNullOrWhiteSpace(modelDirectory)) return;
        var scratch = Directory.CreateTempSubdirectory("KeqCctv-ModelSmoke-");
        try
        {
            var seed = settings with { Archive = scratch.FullName, AiEnabled = true,
                AiModel = Path.Combine(modelDirectory, "yolo26n.onnx"),
                RfDetrModel = Path.Combine(modelDirectory, "rfdetr-nano.onnx") };
            var rfDetr = Switch(seed, 1);
            Check(rfDetr.AiDetector == DetectionModelKind.RfDetr, "settings stages RF-DETR before switching");
            var yolo = Switch(seed with { AiDetector = DetectionModelKind.RfDetr }, 0);
            Check(yolo.AiDetector == DetectionModelKind.Yolo26n, "settings stages YOLO26n when switching back");
            var wrong = Switch(seed with { RfDetrModel = seed.AiModel }, 1, "RF-DETR");
            var missing = Switch(seed with { RfDetrModel = Path.Combine(scratch.FullName, "missing.onnx") },
                1, "available ONNX file");
            Check(wrong.PreparedModel is null && missing.PreparedModel is null,
                "settings rejects incompatible and missing models without accepting a switch");
        }
        finally { scratch.Delete(recursive: true); }

        SettingsForm Switch(Settings seed, int selected, string? expectedError = null)
        {
            var form = new SettingsForm(this, seed);
            var elements = Descendants(form).ToArray();
            var detector = elements.OfType<ComboBox>().Single(box => box.Items.Contains("YOLO26n"));
            Check(detector.Items.Cast<string>().SequenceEqual(["YOLO26n", "RF-DETR"]),
                "settings lists the two supported detection models");
            var path = elements.OfType<TextBox>().Single(box => box.IsReadOnly);
            var save = elements.OfType<Button>().Single(button => Equals(button.Content, "Save settings"));
            var observedError = false;
            string? failure = null;
            form.Loaded += (_, _) => _ = Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    detector.SelectedIndex = selected;
                    Check(path.Text == (selected == 0 ? seed.AiModel : seed.RfDetrModel),
                        "detection model picker shows the selected model's saved path");
                    save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    for (var attempt = 0; form.IsVisible && attempt < 250; attempt++)
                    {
                        if (expectedError is not null && elements.OfType<TextBlock>()
                            .Any(label => label.Text.Contains(expectedError, StringComparison.Ordinal)))
                        {
                            observedError = true;
                            break;
                        }
                        await Task.Delay(40);
                    }
                }
                catch (Exception error) { failure = error.Message; }
                finally { if (form.IsVisible) form.Close(); }
            });
            var result = form.ShowDialog();
            using var prepared = form.PreparedModel;
            Check(expectedError is null ? result == true && prepared is not null : result != true && observedError,
                failure ?? "the settings dialog completed model validation");
            return form;
        }
    }

    private static void TestTileImagePresets()
    {
        var first = new Tile("First camera", "Waiting");
        var second = new Tile("Second camera", "Waiting");
        first.AddCaptureMenu(() => Task.CompletedTask);
        second.AddCaptureMenu(() => Task.CompletedTask);
        var menu = first.Root.ContextMenu!.Items.OfType<MenuItem>().SingleOrDefault(item => Equals(item.Header, "Image Processing"));
        Check(menu is not null, "camera menu offers Image Processing");
        var presets = menu!.Items.OfType<MenuItem>().ToDictionary(item => (string)item.Header);
        Check(presets.Keys.ToHashSet().SetEquals(["Default", "Grayscale", "Otsu Threshold", "Adaptive Threshold",
            "Contrast Enhancement", "Sharpen", "Edge Detection"]), "camera menu offers all six presets and Default");

        var pixels = ArrayPool<byte>.Shared.Rent(MediaEngine.Stride * MediaEngine.Height);
        for (var i = 0; i < MediaEngine.Stride * MediaEngine.Height; i += 3)
        {
            pixels[i] = 40;
            pixels[i + 1] = 80;
            pixels[i + 2] = 200;
        }
        using var frame = new Frame(pixels, 0);
        first.Show(frame);
        second.Show(frame);
        Check(ReadTileColor(first) == Color.FromRgb(200, 80, 40), "camera initially displays source color");
        presets["Grayscale"].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var gray = ReadTileColor(first);
        Check(gray.R == gray.G && gray.G == gray.B && gray.G is > 80 and < 140,
            "choosing Grayscale immediately processes the displayed frame");
        Check(ReadTileColor(second) == Color.FromRgb(200, 80, 40), "image processing applies to one camera");
        var captured = new byte[3];
        first.Snapshot()!.CopyPixels(new Int32Rect(0, 0, 1, 1), captured, 3, 0);
        Check(captured.SequenceEqual(new byte[] { 40, 80, 200 }), "image processing preserves source pixels for capture");
        presets["Default"].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check(ReadTileColor(first) == Color.FromRgb(200, 80, 40), "choosing Default immediately restores source color");
        TestTileImageFilters();
    }

    private static void TestTileImageFilters()
    {
        var split = MediaEngine.Width / 2;
        var pixels = new byte[MediaEngine.Stride * MediaEngine.Height];
        for (var y = 0; y < MediaEngine.Height; y++)
        {
            Array.Fill<byte>(pixels, 70, y * MediaEngine.Stride, split * 3);
            Array.Fill<byte>(pixels, 150, y * MediaEngine.Stride + split * 3, split * 3);
        }
        var processor = new TileImageProcessor();
        var otsu = processor.Apply(pixels, TileImagePreset.OtsuThreshold);
        Check(Level(otsu, 100) == 0 && Level(otsu, 500) == 255, "Otsu splits dark and bright regions at a global threshold");
        var adaptive = processor.Apply(pixels, TileImagePreset.AdaptiveThreshold);
        Check(Level(adaptive, 100) == 255 && Level(adaptive, split - 1) == 0 && Level(adaptive, split) == 255,
            "adaptive threshold responds to nearby contrast");
        var contrast = processor.Apply(pixels, TileImagePreset.ContrastEnhancement);
        Check(Level(contrast, 100) < 70 && Level(contrast, 500) > 150, "contrast enhancement makes dark and bright regions more distinct");
        var sharpened = processor.Apply(pixels, TileImagePreset.Sharpen);
        Check(Level(sharpened, 100) == 70 && Level(sharpened, split - 1) < 70 && Level(sharpened, split) > 150,
            "sharpen amplifies the transition between otherwise flat regions");
        var edges = processor.Apply(pixels, TileImagePreset.EdgeDetection);
        Check(Level(edges, 100) == 0 && Level(edges, 500) == 0 && Level(edges, split) > 0,
            "edge detection isolates the boundary between flat regions");

        static byte Level(byte[] bgr, int x) => bgr[100 * MediaEngine.Stride + x * 3];
    }

    private static Color ReadTileColor(Tile tile)
    {
        var size = new Size(160, 112);
        tile.Root.Measure(size);
        tile.Root.Arrange(new Rect(size));
        return ReadVisualPixel(tile.Root, size, 80, 40);
    }

    private static void TestTileZoom()
    {
        var sample = new byte[MediaEngine.Stride * MediaEngine.Height];
        var frame = BitmapSource.Create(MediaEngine.Width, MediaEngine.Height, 96, 96, PixelFormats.Bgr24,
            null, sample, MediaEngine.Stride);
        var surface = new TileVideoSurface(Brushes.Lime) { Source = frame };
        var second = new TileVideoSurface(Brushes.Lime) { Source = frame };
        var empty = new TileVideoSurface(Brushes.Lime);
        var host = new Border { Child = surface, Padding = new Thickness(10), Background = Brushes.White };
        var viewport = new Size(320, 180);
        var hostSize = new Size(340, 200);
        Layout(host, hostSize);
        Layout(second, viewport);
        Layout(empty, viewport);

        var anchor = new Point(96, 72);
        var original = surface.FrameBounds;
        Check(!empty.ZoomAt(anchor, 120) && !surface.ZoomAt(anchor, -120),
            "wheel zoom requires video and stops at original fit");
        surface.SetDetections([new DetectionBox(.25, .25, .5, .5)]);
        Check(IsBoxPixel(ReadVisualPixel(host, hostSize, 90, 100)), "person box projects into the fitted video frame");
        Check(surface.ZoomAt(anchor, 120), "wheel up magnifies the hovered tile");
        var magnified = surface.FrameBounds;
        Check(magnified.Width > original.Width && second.FrameBounds == original &&
            Math.Abs((anchor.X - original.Left) / original.Width - (anchor.X - magnified.Left) / magnified.Width) < .00001 &&
            Math.Abs((anchor.Y - original.Top) / original.Height - (anchor.Y - magnified.Top) / magnified.Height) < .00001,
            "zoom preserves the video point under the cursor and leaves other tiles at fit");
        Check(IsBoxPixel(ReadVisualPixel(host, hostSize, 86, 100)) && ReadVisualPixel(host, hostSize, 5, 100) == Colors.White,
            "person box follows zoom and video stays inside the viewport");

        var resizedHost = new Size(420, 245);
        Layout(host, resizedHost);
        Check(IsBoxPixel(ReadVisualPixel(host, resizedHost, 105, 120)), "person box follows the video on resize");
        surface.SetDetections([]);
        Check(!IsBoxPixel(ReadVisualPixel(host, resizedHost, 105, 120)), "clearing detections removes rendered boxes");
        Layout(host, hostSize);
        Check(surface.ZoomAt(anchor, -120) && surface.FrameBounds == original && !surface.ZoomAt(anchor, -120),
            "wheel down returns to centered original fit");

        Check(!surface.BeginPan(anchor), "fit-to-tile video does not start a pan");
        surface.ZoomAt(anchor, 120);
        var beforePan = surface.FrameBounds;
        Check(surface.BeginPan(anchor) && !surface.UpdatePan(anchor) && !surface.EndPan() &&
            surface.FrameBounds == beforePan, "a click on zoomed video does not start a drag");
        surface.SetDetections([new DetectionBox(.25, .25, .5, .5)]);
        var stamp = Stopwatch.GetTimestamp();
        surface.SetTrails([new PersonTrail(1, [new TrailPoint(.45, .72, stamp - Stopwatch.Frequency / 3),
            new TrailPoint(.65, .72, stamp)])], stamp);
        Check(surface.BeginPan(anchor) && surface.UpdatePan(anchor + new Vector(20, 10)) &&
            Math.Abs(surface.FrameBounds.Left - beforePan.Left - 20) < .001 &&
            Math.Abs(surface.FrameBounds.Top - beforePan.Top - 10) < .001 && second.FrameBounds == original,
            "left-button drag pans only the zoomed tile");
        var pannedTrail = ReadVisualPixel(host, hostSize, 226, 164);
        Check(IsBoxPixel(ReadVisualPixel(host, hostSize, 106, 100)) && pannedTrail.B > 90 && pannedTrail.G > 90,
            "detection boxes and walking trails pan with the video");
        surface.UpdatePan(new Point(10000, 10000));
        Check(surface.FrameBounds.TopLeft == new Point(0, 0), "pan stops at the top and left video edges");
        surface.UpdatePan(new Point(-10000, -10000));
        Check(surface.FrameBounds.BottomRight == new Point(viewport.Width, viewport.Height),
            "pan stops at the bottom and right video edges");
        Check(surface.EndPan() && !surface.UpdatePan(anchor) && surface.ZoomAt(anchor, -120) &&
            surface.FrameBounds == original, "releasing the drag stops panning and fit restores the centered frame");

        static void Layout(FrameworkElement element, Size size)
        {
            element.Measure(size);
            element.Arrange(new Rect(size));
            element.UpdateLayout();
        }

        static bool IsBoxPixel(Color pixel) => pixel.G > 90 && pixel.R == 0 && pixel.B == 0;
    }

    private static Color ReadVisualPixel(UIElement visual, Size size, int x, int y)
    {
        visual.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);
    }
}
