using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KeqCctv;

internal sealed class TileVideoSurface : FrameworkElement
{
    private const int TrailOpacitySteps = 32;
    private static readonly long TrailLifetime = Stopwatch.Frequency * 5;
    private static readonly long DirectionWindow = Stopwatch.Frequency * 3 / 2;
    private static readonly Pen[][] TrailPens =
    [
        CreateTrailPens(66, 213, 255),
        CreateTrailPens(255, 153, 77),
        CreateTrailPens(187, 140, 255),
        CreateTrailPens(66, 238, 155),
        CreateTrailPens(255, 103, 161),
        CreateTrailPens(250, 224, 100),
        CreateTrailPens(129, 166, 255),
    ];
    private static readonly Point Center = new(.5, .5);
    private static readonly Typeface LabelFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private readonly Pen detectionPen;
    private readonly Brush labelBrush;
    private BitmapSource? source;
    private IReadOnlyList<DetectionBox> boxes = [];
    private IReadOnlyList<PersonTrail> trails = [];
    private long trailTimestamp;
    private double zoom = 1;
    private Point frameAnchor = Center;
    private Point viewportAnchor = Center;
    private Point? panPointer;
    private bool panning;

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
            if (value is null)
            {
                EndPan();
                boxes = [];
                trails = [];
                trailTimestamp = 0;
            }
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
            return new Rect(
                ClampOffset(viewportAnchor.X * RenderSize.Width - frameAnchor.X * width, width, RenderSize.Width),
                ClampOffset(viewportAnchor.Y * RenderSize.Height - frameAnchor.Y * height, height, RenderSize.Height),
                width, height);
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
            EndPan();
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

    private static double ClampOffset(double offset, double extent, double view) =>
        Math.Clamp(offset, Math.Min(0, view - extent), Math.Max(0, view - extent));

    internal bool BeginPan(Point point)
    {
        if (zoom <= 1 || !FrameBounds.Contains(point)) return false;
        panPointer = point;
        return true;
    }

    internal bool UpdatePan(Point point)
    {
        if (panPointer is not { } last) return false;
        var delta = point - last;
        if (!panning && Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return false;

        panning = true;
        panPointer = point;
        var bounds = FrameBounds;
        if (bounds.IsEmpty) return true;
        var left = bounds.Width > RenderSize.Width
            ? ClampOffset(bounds.Left + delta.X, bounds.Width, RenderSize.Width) : bounds.Left;
        var top = bounds.Height > RenderSize.Height
            ? ClampOffset(bounds.Top + delta.Y, bounds.Height, RenderSize.Height) : bounds.Top;
        frameAnchor = Center;
        viewportAnchor = new Point((left + bounds.Width / 2) / RenderSize.Width,
            (top + bounds.Height / 2) / RenderSize.Height);
        InvalidateVisual();
        return true;
    }

    internal bool EndPan()
    {
        var moved = panning;
        panning = false;
        panPointer = null;
        if (moved) ClearValue(CursorProperty);
        if (IsMouseCaptured) ReleaseMouseCapture();
        return moved;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.ClickCount == 1 && BeginPan(e.GetPosition(this)) && !CaptureMouse()) EndPan();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (panPointer is null) return;
        if (e.LeftButton != MouseButtonState.Pressed) { EndPan(); return; }
        if (!UpdatePan(e.GetPosition(this))) return;
        if (Cursor != Cursors.SizeAll) Cursor = Cursors.SizeAll;
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (panPointer.HasValue && EndPan()) e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (!IsMouseCaptured) EndPan();
    }

    public void SetDetections(IReadOnlyList<DetectionBox> detections)
    {
        if (ReferenceEquals(boxes, detections)) return;
        if (boxes.Count == 0 && detections.Count == 0) return;
        boxes = detections;
        InvalidateVisual();
    }

    public void SetTrails(IReadOnlyList<PersonTrail> trails, long timestamp)
    {
        if (source is null || (this.trails.Count == 0 && trails.Count == 0)) return;
        if (ReferenceEquals(this.trails, trails) && timestamp == trailTimestamp) return;
        this.trails = trails;
        trailTimestamp = timestamp;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var bounds = FrameBounds;
        if (bounds.IsEmpty) return;
        drawingContext.DrawImage(source!, bounds);
        if (trails.Count > 0) DrawTrails(drawingContext, bounds);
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

    private void DrawTrails(DrawingContext drawingContext, Rect bounds)
    {
        var cutoff = trailTimestamp - TrailLifetime;
        drawingContext.PushClip(new RectangleGeometry(bounds));
        foreach (var trail in trails)
        {
            var points = trail.Points;
            if (points.Count < 2 || points[^1].Timestamp <= cutoff) continue;

            var pens = TrailPens[(int)(unchecked((ulong)(trail.Id - 1)) % (ulong)TrailPens.Length)];
            for (var i = 1; i < points.Count; i++)
            {
                var right = points[i];
                if (right.BreakBefore || right.Timestamp <= cutoff) continue;
                var left = points[i - 1];
                var start = Project(left, bounds);
                var end = Project(right, bounds);
                if (start == end) continue;
                if (left.Timestamp < cutoff)
                {
                    var fraction = (cutoff - left.Timestamp) / (double)(right.Timestamp - left.Timestamp);
                    start += (end - start) * fraction;
                }
                var startAge = trailTimestamp - Math.Max(left.Timestamp, cutoff);
                var endAge = trailTimestamp - right.Timestamp;
                drawingContext.DrawLine(pens[OpacityStep((startAge + endAge) * .5)], start, end);
            }

            DrawDirection(drawingContext, bounds, points, pens);
        }
        drawingContext.Pop();
    }

    private void DrawDirection(DrawingContext drawingContext, Rect bounds, IReadOnlyList<TrailPoint> points, Pen[] pens)
    {
        var latest = points[^1];
        var age = trailTimestamp - latest.Timestamp;
        if (age > DirectionWindow) return;

        var tip = Project(latest, bounds);
        var minimumMovement = bounds.Width * .008;
        for (var i = points.Count - 2; i >= 0; i--)
        {
            var previous = points[i];
            if (points[i + 1].BreakBefore || latest.Timestamp - previous.Timestamp > DirectionWindow) break;
            var direction = tip - Project(previous, bounds);
            if (direction.LengthSquared < minimumMovement * minimumMovement) continue;

            direction.Normalize();
            var basePoint = tip - direction * 8;
            var wing = new Vector(-direction.Y, direction.X) * 4;
            var pen = pens[OpacityStep(age)];
            drawingContext.DrawLine(pen, tip, basePoint + wing);
            drawingContext.DrawLine(pen, tip, basePoint - wing);
            break;
        }
    }

    private static Point Project(TrailPoint point, Rect bounds) =>
        new(bounds.Left + bounds.Width * point.X, bounds.Top + bounds.Height * point.Y);

    private static int OpacityStep(double age) =>
        Math.Clamp((int)Math.Round(TrailOpacitySteps * (1 - age / TrailLifetime)), 1, TrailOpacitySteps) - 1;

    private static Pen[] CreateTrailPens(byte red, byte green, byte blue)
    {
        var pens = new Pen[TrailOpacitySteps];
        for (var i = 0; i < pens.Length; i++)
        {
            var alpha = (byte)(240 * (i + 1) / TrailOpacitySteps);
            var brush = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
            var pen = new Pen(brush, 2.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            pen.Freeze();
            pens[i] = pen;
        }
        return pens;
    }
}
