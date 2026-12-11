using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Microsoft.Data.Sqlite;

namespace KeqCctv;

public partial class MainWindow
{
    private void AiTools_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (Button)sender, Placement = PlacementMode.Bottom };
        var cameras = new MenuItem { Header = "AI Cameras…" };
        cameras.Click += (_, _) => EditAiCameras();
        var training = new MenuItem { Header = "Training Studio…" };
        training.Click += (_, _) => OpenTrainingStudio();
        menu.Items.Add(cameras);
        menu.Items.Add(training);
        menu.IsOpen = true;
    }

    private void EditAiCameras()
    {
        var dialog = new CameraAiForm(this, settings.Cameras);
        if (dialog.ShowDialog() == true && !dialog.Cameras.SequenceEqual(settings.Cameras) &&
            Save(settings with { Cameras = dialog.Cameras }, detectionOnly: true))
            Status.Text = "Camera AI settings saved.";
    }

    private async void OpenTrainingStudio()
    {
        try
        {
            var dataset = new TrainingDataset(Path.Combine(Settings.Home, "Training"));
            var dialog = new TrainingStudio(this, dataset, settings.Cameras,
                (CameraList.SelectedItem as Camera)?.Id,
                id => !playback && tiles.TryGetValue(id, out var tile) ? tile.DetectionSnapshot() : null);
            if (dialog.ShowDialog() == true && dialog.TrainedModel is { } output)
            {
                var model = await Task.Run(() => DetectionModels.Open(DetectionModelKind.Yolo26n, output));
                if (closing) model.Dispose();
                else if (Save(settings with { AiModel = output, AiDetector = DetectionModelKind.Yolo26n },
                             model, detectionOnly: true))
                    Status.Text = "Trained YOLO detector selected.";
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException or Win32Exception
            or InvalidDataException or System.Text.Json.JsonException)
        {
            Status.Text = error is InvalidDataException ? error.Message : "Could not open the local training workspace.";
        }
    }
}

internal sealed class CameraAiForm : Form
{
    public List<Camera> Cameras { get; private set; }

    public CameraAiForm(Window owner, List<Camera> cameras) : base(owner, "AI Cameras")
    {
        Cameras = cameras;
        Fields.Children.Add(new TextBlock { Text = "Choose where AI runs. Tracking adds object IDs and, when enabled, person trails. Tripwire uses its own crossing tracker.", TextWrapping = TextWrapping.Wrap });
        if (cameras.Count == 0) Fields.Children.Add(new TextBlock { Text = "Add a camera to configure its AI." });
        var choices = new List<(Camera Camera, CheckBox Detect, CheckBox Track)>();
        foreach (var camera in cameras)
        {
            Section(camera.Name);
            var detect = new CheckBox { Content = "AI detection", IsChecked = camera.AiDetection };
            var track = new CheckBox { Content = "Object tracking", IsChecked = camera.AiTracking, IsEnabled = camera.AiDetection };
            detect.Checked += (_, _) => track.IsEnabled = true;
            detect.Unchecked += (_, _) => track.IsEnabled = false;
            System.Windows.Automation.AutomationProperties.SetName(detect, $"{camera.Name} AI detection");
            System.Windows.Automation.AutomationProperties.SetName(track, $"{camera.Name} object tracking");
            Fields.Children.Add(detect);
            Fields.Children.Add(track);
            choices.Add((camera, detect, track));
        }
        Footer("Save", () =>
        {
            Cameras = choices.Select(choice => choice.Camera with
            {
                AiDetection = choice.Detect.IsChecked == true,
                AiTracking = choice.Track.IsChecked == true
            }).ToList();
            DialogResult = true;
        });
    }
}
