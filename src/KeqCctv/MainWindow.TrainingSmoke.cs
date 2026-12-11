using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KeqCctv;

public partial class MainWindow
{
    private void TestAiTools()
    {
        var camera = new Camera(Guid.NewGuid(), "Fixture camera", "", "", "", "", "", false, 0);
        var page = new CameraAiForm(this, [camera]);
        page.Loaded += (_, _) =>
        {
            var controls = Descendants(page).OfType<CheckBox>().ToArray();
            var detect = controls.Single(box => AutomationProperties.GetName(box).EndsWith("AI detection", StringComparison.Ordinal));
            var track = controls.Single(box => AutomationProperties.GetName(box).EndsWith("object tracking", StringComparison.Ordinal));
            track.IsChecked = false;
            detect.IsChecked = false;
            Button(page, "Save").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        };
        Check(page.ShowDialog() == true && page.Cameras.Single() is { AiDetection: false, AiTracking: false },
            "the AI Cameras page edits detection and tracking independently per camera");

        var scratch = Directory.CreateTempSubdirectory("KeqCctv-TrainingUi-");
        try
        {
            var dataset = new TrainingDataset(scratch.FullName);
            var pixels = new byte[64 * 36 * 3];
            var frame = BitmapSource.Create(64, 36, 96, 96, PixelFormats.Bgr24, null, pixels, 64 * 3);
            var studio = new TrainingStudio(this, dataset, [camera], camera.Id, _ => frame);
            Button(studio, "Capture live frame").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Button(studio, "Mark reviewed").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Check(dataset.List().Single() is { Camera: "Fixture camera", Reviewed: true } image &&
                  File.Exists(dataset.ImagePath(image.Id)) && dataset.ReadBoxes(image.Id).Length == 0,
                "Training Studio captures a PNG and persists a reviewed negative sample");
            var modelChoice = Descendants(studio).OfType<ComboBox>().Single(box => Equals(box.SelectedItem, "yolo26n.pt"));
            Check(modelChoice.Items.Contains("yolo26s.pt"), "Training Studio defaults to YOLO26n and offers a second base model");
            studio.Close();

            if (Environment.GetEnvironmentVariable("KEQCCTV_SMOKE_TRAINED_MODEL") is { Length: > 0 } trained)
            {
                using var detector = DetectionModels.Open(DetectionModelKind.Yolo26n, trained);
                var area = new VideoFrameArea(0, 0, MediaEngine.Width, MediaEngine.Height);
                var detections = detector.Detect(new byte[MediaEngine.Stride * MediaEngine.Height], area, default, .05);
                Check(detections.All(box => box.Label == "forklift"), "the custom YOLO26 ONNX model runs in Keq CCTV");
            }
        }
        finally { scratch.Delete(recursive: true); }

        static Button Button(DependencyObject window, string label) => Descendants(window).OfType<Button>()
            .Single(button => Equals(button.Content, label));
    }
}
