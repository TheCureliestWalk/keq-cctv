using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KeqCctv;

internal sealed class TileVideoSurface : FrameworkElement
{
    private static readonly Point Center = new(.5, .5);
    private static readonly Typeface LabelFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private readonly Pen detectionPen;
    private readonly Brush labelBrush;
    private BitmapSource? source;
    private IReadOnlyList<DetectionBox> boxes = [];
    private double zoom = 1;
    private Point frameAnchor = Center;
    private Point viewportAnchor = Center;

    public TileVideoSurface(Brush detectionColor)
    {
        ClipToBounds = true;
        detectionPen = new Pen(detectionColor.CloneCurrentValue(), 2);
        if (detectionPen.CanFreeze) detectionPen.Freeze();
        labelBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0x00));
        labelBrush.Freeze();
    }

    public BitmapSource? Source
    {
        get => source;
        set
        {
            if (ReferenceEquals(source, value)) return;
            source = value;
            if (value is null) boxes = [];
            InvalidateVisual();
        }
    }

    public Rect FrameBounds
    {
        get
        {
            if (source is null || RenderSize.Width <= 0 || RenderSize.Height <= 0) return Rect.Empty;
            var fit = Math.Min(RenderSize.Width / source.PixelWidth, RenderSize.Height / source.PixelHeight);
            var width = source.PixelWidth * fit * zoom;
            var height = source.PixelHeight * fit * zoom;
            return new Rect(viewportAnchor.X * RenderSize.Width - frameAnchor.X * width,
                viewportAnchor.Y * RenderSize.Height - frameAnchor.Y * height, width, height);
        }
    }

    public bool ZoomAt(Point point, int delta)
    {
        var bounds = FrameBounds;
        if (bounds.IsEmpty) return false;
        var next = Math.Clamp(zoom * Math.Pow(1.25, delta / 120d), 1, 8);
        if (next == zoom) return false;
        if (next == 1)
        {
            frameAnchor = viewportAnchor = Center;
        }
        else
        {
            var visible = Rect.Intersect(bounds, new Rect(RenderSize));
            var x = Math.Clamp(point.X, visible.Left, visible.Right);
            var y = Math.Clamp(point.Y, visible.Top, visible.Bottom);
            frameAnchor = new Point((x - bounds.Left) / bounds.Width, (y - bounds.Top) / bounds.Height);
            viewportAnchor = new Point(x / RenderSize.Width, y / RenderSize.Height);
        }
        zoom = next;
        InvalidateVisual();
        return true;
    }

    public void SetDetections(IReadOnlyList<DetectionBox> detections)
    {
        if (ReferenceEquals(boxes, detections)) return;
        if (boxes.Count == 0 && detections.Count == 0) return;
        boxes = detections;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var bounds = FrameBounds;
        if (bounds.IsEmpty) return;
        drawingContext.DrawImage(source!, bounds);
        var labelSize = Math.Clamp(bounds.Height * 0.055, 10, 26);
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (var box in boxes)
        {
            var region = new Rect(bounds.Left + bounds.Width * box.X, bounds.Top + bounds.Height * box.Y,
                bounds.Width * box.Width, bounds.Height * box.Height);
            drawingContext.DrawRectangle(null, detectionPen, region);
            var identity = box.TrackId is { } id ? FormattableString.Invariant($" #{id}") : "";
            var text = FormattableString.Invariant($"{box.Label}{identity} {box.Score:P0}");
            var label = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                LabelFace, labelSize, labelBrush, pixelsPerDip);
            drawingContext.DrawText(label, new Point(region.Left, Math.Max(0, region.Top - label.Height)));
        }
    }
}
