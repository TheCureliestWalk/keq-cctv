using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace KeqCctv;

internal sealed class TrainingStudio : Form
{
    private readonly TrainingDataset dataset;
    private readonly Func<Guid, BitmapSource?> captureFrame;
    private readonly ComboBox cameras, captures, labels, checkpoint, imageSize, device, models;
    private readonly TextBox python, epochs;
    private readonly Button train, cancelTraining, review, remove, capture;
    private readonly Image picture = new();
    private readonly Canvas canvas = new() { Background = Brushes.Transparent, ClipToBounds = true };
    private readonly List<TrainingBox> boxes = [];
    private readonly Rectangle preview = new() { Stroke = Brushes.DeepSkyBlue, StrokeThickness = 2, IsHitTestVisible = false };
    private Point? anchor;
    private TrainingImage? selected;
    private CancellationTokenSource? training;
    private bool loadingImages;
    public string? TrainedModel { get; private set; }

    public TrainingStudio(Window owner, TrainingDataset dataset, IReadOnlyList<Camera> sources, Guid? active,
        Func<Guid, BitmapSource?> captureFrame) : base(owner, "Training Studio")
    {
        this.dataset = dataset;
        this.captureFrame = captureFrame;
        Width = 920;
        var options = dataset.ReadOptions();
        Section("Capture and annotate");
        cameras = Label("Live camera", new ComboBox { ItemsSource = sources, DisplayMemberPath = nameof(Camera.Name),
            SelectedItem = sources.FirstOrDefault(camera => camera.Id == active) ?? sources.FirstOrDefault() });
        capture = Action("Capture live frame", () => RunEdit(Capture));
        Fields.Children.Add(capture);
        captures = Label("Captured image", new ComboBox { DisplayMemberPath = nameof(TrainingImage.Caption) });
        labels = Label("Class for next box", new ComboBox { IsEditable = true, ItemsSource = new[] { "person", "car" }, Text = "person" });
        Fields.Children.Add(new TextBlock { Text = "Enter a class name, then drag a box around the object. Mark the image reviewed after labeling every object. Review an empty image for a negative sample.", TextWrapping = TextWrapping.Wrap });
        var frame = new Grid { Width = 640, Height = 360, Children = { picture, canvas } };
        Fields.Children.Add(new Viewbox { Height = 340, Stretch = Stretch.Uniform, Child = frame, Margin = new Thickness(0, 6, 0, 4) });
        canvas.MouseLeftButtonDown += BeginBox;
        canvas.MouseMove += DragBox;
        canvas.MouseLeftButtonUp += FinishBox;
        canvas.LostMouseCapture += (_, _) => { anchor = null; canvas.Children.Remove(preview); };
        remove = Action("Remove last box", () => RunEdit(() =>
        {
            if (boxes.Count == 0) return;
            ChangeBoxes(boxes.Take(boxes.Count - 1).ToArray());
        }));
        review = Action("Mark reviewed", () => RunEdit(() =>
        {
            if (selected is not { } image) return;
            dataset.SaveBoxes(image.Id, boxes, reviewed: true);
            RefreshImages(image.Id);
            Feedback.Text = boxes.Count == 0 ? "Reviewed negative sample saved." : "Reviewed annotations saved.";
        }));
        Fields.Children.Add(new WrapPanel { Children = { remove, review } });
        captures.SelectionChanged += (_, _) => { if (!loadingImages) RunEdit(LoadImage); };

        Section("Train a detector");
        python = Field("Python executable with Ultralytics, PyTorch and ONNX", options.Python);
        Fields.Children.Add(Action("Choose Python executable", () =>
        {
            var picker = new OpenFileDialog { Filter = "Python executable|python.exe", CheckFileExists = true };
            if (picker.ShowDialog(this) == true) python.Text = picker.FileName;
        }));
        checkpoint = Choice("Base detector", new[] { "yolo26n.pt", "yolo26s.pt" }, options.Checkpoint);
        epochs = Field("Epochs (1–300)", options.Epochs.ToString());
        imageSize = Choice("Training image size", new[] { "416", "640" }, options.ImageSize.ToString());
        device = Choice("Device", new[] { "CPU", "NVIDIA GPU 0" }, options.Device == "0" ? "NVIDIA GPU 0" : "CPU");
        train = Action("Start training", StartTraining);
        cancelTraining = Action("Cancel training", () => training?.Cancel());
        cancelTraining.IsEnabled = false;
        Fields.Children.Add(new WrapPanel { Children = { train, cancelTraining } });
        models = Label("Trained model", new ComboBox());
        Footer("Use selected model", SelectTrainedModel);
        RefreshModels();
        RefreshImages(null);

        ComboBox Choice(string label, string[] values, string selectedValue) => Label(label, new ComboBox
        {
            ItemsSource = values, SelectedIndex = Math.Max(0, Array.IndexOf(values, selectedValue))
        });
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (training is not null)
        {
            training.Cancel();
            e.Cancel = true;
            Feedback.Text = "Stopping the training process…";
        }
        base.OnClosing(e);
    }

    private void Capture()
    {
        if (cameras.SelectedItem is not Camera camera || captureFrame(camera.Id) is not { } bitmap)
        {
            Feedback.Text = "Select a camera visible on the live wall that is displaying video.";
            return;
        }
        var image = dataset.Capture(camera.Name, output =>
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            encoder.Save(output);
        });
        RefreshImages(image.Id);
        Feedback.Text = "Frame captured. Choose a class and draw its boxes.";
    }

    private void RefreshImages(Guid? id)
    {
        var images = dataset.List();
        loadingImages = true;
        captures.ItemsSource = images;
        captures.SelectedItem = images.FirstOrDefault(image => image.Id == id) ?? images.FirstOrDefault();
        loadingImages = false;
        LoadImage();
    }

    private void LoadImage()
    {
        selected = null;
        picture.Source = null;
        boxes.Clear();
        if (captures.SelectedItem is TrainingImage image)
        {
            using var input = File.OpenRead(dataset.ImagePath(image.Id));
            var bitmap = BitmapFrame.Create(input, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            picture.Source = bitmap;
            if (canvas.Parent is Grid frame)
            {
                frame.Width = bitmap.PixelWidth;
                frame.Height = bitmap.PixelHeight;
            }
            selected = image;
            boxes.AddRange(dataset.ReadBoxes(image.Id));
        }
        DrawBoxes();
    }

    private void BeginBox(object sender, MouseButtonEventArgs e)
    {
        if (selected is null || training is not null) return;
        anchor = e.GetPosition(canvas);
        canvas.Children.Add(preview);
        SetRect(preview, new Rect(anchor.Value, anchor.Value));
        canvas.CaptureMouse();
    }

    private void DragBox(object sender, MouseEventArgs e)
    {
        if (anchor is { } start) SetRect(preview, new Rect(start, Clamp(e.GetPosition(canvas))));
    }

    private void FinishBox(object sender, MouseButtonEventArgs e)
    {
        if (anchor is not { } start) return;
        var bounds = new Rect(start, Clamp(e.GetPosition(canvas)));
        anchor = null;
        canvas.ReleaseMouseCapture();
        canvas.Children.Remove(preview);
        if (bounds.Width < 3 || bounds.Height < 3) return;
        var box = new TrainingBox(labels.Text.Trim().ToLowerInvariant(), bounds.X / canvas.ActualWidth,
            bounds.Y / canvas.ActualHeight, bounds.Width / canvas.ActualWidth, bounds.Height / canvas.ActualHeight);
        RunEdit(() => ChangeBoxes(boxes.Append(box).ToArray()));
    }

    private Point Clamp(Point point) => new(Math.Clamp(point.X, 0, canvas.ActualWidth), Math.Clamp(point.Y, 0, canvas.ActualHeight));

    private void ChangeBoxes(TrainingBox[] next)
    {
        if (selected is not { } image) return;
        dataset.SaveBoxes(image.Id, next, reviewed: false);
        RefreshImages(image.Id);
        Feedback.Text = "Draft saved. Mark the image reviewed to include it in training.";
    }

    private void DrawBoxes()
    {
        canvas.Children.Clear();
        foreach (var box in boxes)
        {
            var bounds = new Rect(box.X * picture.Source.Width, box.Y * picture.Source.Height,
                box.Width * picture.Source.Width, box.Height * picture.Source.Height);
            var outline = new Rectangle { Stroke = Brushes.LawnGreen, StrokeThickness = 2, IsHitTestVisible = false };
            SetRect(outline, bounds);
            var label = new TextBlock { Text = box.Label, Foreground = Brushes.Black, Background = Brushes.LawnGreen,
                IsHitTestVisible = false };
            Canvas.SetLeft(label, bounds.X);
            Canvas.SetTop(label, bounds.Y);
            canvas.Children.Add(outline);
            canvas.Children.Add(label);
        }
        var current = labels.Text;
        labels.ItemsSource = boxes.Select(box => box.Label).Append("person").Append("car").Distinct().ToArray();
        labels.Text = current;
        remove.IsEnabled = selected is not null && boxes.Count > 0 && training is null;
        review.IsEnabled = selected is not null && training is null;
    }

    private static void SetRect(Rectangle rect, Rect bounds)
    {
        Canvas.SetLeft(rect, bounds.X);
        Canvas.SetTop(rect, bounds.Y);
        rect.Width = bounds.Width;
        rect.Height = bounds.Height;
    }

    private async void StartTraining()
    {
        if (training is not null) return;
        if (!int.TryParse(epochs.Text, out var count) || count is < 1 or > 300)
        {
            Feedback.Text = "Enter an epoch count from 1 to 300.";
            return;
        }
        var options = new TrainingOptions(python.Text.Trim(), (string)checkpoint.SelectedItem, count,
            int.Parse((string)imageSize.SelectedItem, System.Globalization.CultureInfo.InvariantCulture),
            device.SelectedIndex == 1 ? "0" : "cpu");
        using var lifetime = new CancellationTokenSource();
        training = lifetime;
        capture.IsEnabled = review.IsEnabled = remove.IsEnabled = train.IsEnabled = false;
        cancelTraining.IsEnabled = true;
        Feedback.Text = "Preparing the training and validation dataset…";
        try
        {
            dataset.SaveOptions(options);
            var model = await Task.Run(() => DetectorTraining.Run(dataset, options, message =>
                _ = Dispatcher.InvokeAsync(() => { if (training == lifetime) Feedback.Text = message; }), lifetime.Token));
            RefreshModels(model);
            Feedback.Text = "Training finished. Select Use selected model to activate the detector.";
        }
        catch (OperationCanceledException) { Feedback.Text = "Training canceled."; }
        catch (Exception error) when (IsTrainingError(error)) { Feedback.Text = error.Message; }
        finally
        {
            training = null;
            capture.IsEnabled = train.IsEnabled = true;
            cancelTraining.IsEnabled = false;
            DrawBoxes();
        }
    }

    private void RefreshModels(string? selectedPath = null)
    {
        var files = Directory.Exists(dataset.ModelDirectory)
            ? Directory.GetFiles(dataset.ModelDirectory, "*.onnx").OrderByDescending(File.GetLastWriteTimeUtc).ToArray() : [];
        models.ItemsSource = files;
        models.SelectedItem = selectedPath ?? files.FirstOrDefault();
    }

    private void SelectTrainedModel()
    {
        if (training is not null) return;
        if (models.SelectedItem is not string model) { Feedback.Text = "Train or select a model first."; return; }
        TrainedModel = model;
        DialogResult = true;
    }

    private void RunEdit(Action action)
    {
        try { action(); }
        catch (Exception error) when (IsTrainingError(error)) { Feedback.Text = error.Message; }
    }

    private static bool IsTrainingError(Exception error) => error is IOException or UnauthorizedAccessException or
        InvalidDataException or SqliteException or Win32Exception or System.Text.Json.JsonException or NotSupportedException;
}
