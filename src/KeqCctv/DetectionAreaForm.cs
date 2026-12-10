using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace KeqCctv;

internal sealed class DetectionAreaForm : Form
{
    private readonly Canvas overlay;
    private readonly Brush accent;
    private readonly Brush online;
    private readonly CheckBox reverse;
    private Point? start;
    private Point current;
    private bool drawingLine;
    public DetectionRegion? Crop { get; private set; }
    public TripwireLine? Tripwire { get; private set; }

    public DetectionAreaForm(Window owner, string name, BitmapSource image, DetectionRegion? crop, TripwireLine? tripwire)
        : base(owner, $"Detection Area and Tripwire · {name}")
    {
        Width = 760;
        Crop = crop;
        Tripwire = tripwire;
        accent = Theme("Accent");
        online = Theme("Online");
        var controls = new WrapPanel();
        controls.Children.Add(Action("Draw detection area", () => SetTool(false)));
        controls.Children.Add(Action("Draw tripwire", () => SetTool(true)));
        controls.Children.Add(Action("Clear area", () => { Crop = null; Paint(); }));
        controls.Children.Add(Action("Clear tripwire", () => { Tripwire = null; Paint(); }));
        Fields.Children.Add(controls);
        reverse = new CheckBox { Content = "Reverse Entered and Exited", IsChecked = tripwire?.Reverse == true,
            Foreground = Theme("Text"), Margin = new Thickness(0, 8, 0, 8) };
        reverse.Checked += (_, _) => SetReverse();
        reverse.Unchecked += (_, _) => SetReverse();
        Fields.Children.Add(reverse);

        overlay = new Canvas { Background = Brushes.Transparent, ClipToBounds = true, Cursor = Cursors.Cross };
        var scene = new Grid { Width = image.PixelWidth, Height = image.PixelHeight };
        scene.Children.Add(new Image { Source = image, Stretch = Stretch.Fill });
        scene.Children.Add(overlay);
        Fields.Children.Add(new Viewbox { MaxHeight = 420, Stretch = Stretch.Uniform, Child = scene });
        overlay.SizeChanged += (_, _) => Paint();
        overlay.MouseLeftButtonDown += (_, e) =>
        {
            start = current = Location(e);
            overlay.CaptureMouse();
        };
        overlay.MouseMove += (_, e) =>
        {
            if (start is null) return;
            current = Location(e);
            Paint();
        };
        overlay.MouseLeftButtonUp += (_, e) =>
        {
            if (start is not { } anchor) return;
            current = Location(e);
            start = null;
            overlay.ReleaseMouseCapture();
            if (drawingLine)
            {
                var line = NewLine(anchor);
                if (line.IsValid) Tripwire = line;
            }
            else
            {
                var region = NewCrop(anchor);
                if (region.IsValid) Crop = region;
            }
            Paint();
        };
        overlay.LostMouseCapture += (_, _) => { start = null; Paint(); };
        Footer("Save detection area", () => DialogResult = true);
        SetTool(crop is not null && tripwire is not null);
    }

    private void SetTool(bool line)
    {
        drawingLine = line;
        Feedback.Text = line ? "Drag across the threshold. The arrow points in the Entered direction."
            : "Drag a box around the doorway and approach. This area uses the Main stream.";
    }

    private void SetReverse()
    {
        if (Tripwire is { } line) Tripwire = line with { Reverse = reverse.IsChecked == true };
        Paint();
    }

    private Point Location(MouseEventArgs e)
    {
        var point = e.GetPosition(overlay);
        return new Point(Math.Clamp(point.X / overlay.ActualWidth, 0, 1), Math.Clamp(point.Y / overlay.ActualHeight, 0, 1));
    }

    private TripwireLine NewLine(Point anchor) =>
        new(anchor.X, anchor.Y, current.X, current.Y, reverse.IsChecked == true);

    private DetectionRegion NewCrop(Point anchor) => new(Math.Min(anchor.X, current.X), Math.Min(anchor.Y, current.Y),
        Math.Abs(anchor.X - current.X), Math.Abs(anchor.Y - current.Y));

    private void Paint()
    {
        overlay.Children.Clear();
        if (overlay.ActualWidth <= 0 || overlay.ActualHeight <= 0) return;
        var crop = !drawingLine && start is { } cropStart ? NewCrop(cropStart) : Crop;
        if (crop is { } region)
        {
            var outline = new Rectangle { Width = region.Width * overlay.ActualWidth,
                Height = region.Height * overlay.ActualHeight, Stroke = accent, StrokeThickness = 2,
                StrokeDashArray = new DoubleCollection { 4, 3 }, IsHitTestVisible = false };
            Canvas.SetLeft(outline, region.X * overlay.ActualWidth);
            Canvas.SetTop(outline, region.Y * overlay.ActualHeight);
            overlay.Children.Add(outline);
        }

        var wire = drawingLine && start is { } lineStart ? NewLine(lineStart) : Tripwire;
        if (wire is not { IsValid: true }) return;
        var a = new Point(wire.StartX * overlay.ActualWidth, wire.StartY * overlay.ActualHeight);
        var b = new Point(wire.EndX * overlay.ActualWidth, wire.EndY * overlay.ActualHeight);
        var normal = new Vector(a.Y - b.Y, b.X - a.X);
        normal.Normalize();
        if (wire.Reverse) normal *= -1;
        var mid = a + (b - a) / 2;
        var tip = mid + normal * 23;
        var side = new Vector(-normal.Y, normal.X);
        PaintLine(a, b);
        PaintLine(mid, tip);
        PaintLine(tip, tip - normal * 8 + side * 4);
        PaintLine(tip, tip - normal * 8 - side * 4);
    }

    private void PaintLine(Point a, Point b) => overlay.Children.Add(new Line { X1 = a.X, Y1 = a.Y, X2 = b.X, Y2 = b.Y,
        Stroke = online, StrokeThickness = 2, IsHitTestVisible = false });
}
