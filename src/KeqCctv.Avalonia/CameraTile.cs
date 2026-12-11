using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using System.Globalization;

namespace KeqCctv.Desktop;

internal sealed class CameraTile : Border, IDisposable
{
    private static readonly IBrush Surface = Brush.Parse("#141F29");
    private static readonly IBrush Edge = Brush.Parse("#30404D");
    private static readonly IBrush Active = Brush.Parse("#72E0CE");
    private static readonly IBrush Muted = Brush.Parse("#A8BACA");
    private readonly Image image = new() { Stretch = Stretch.Uniform };
    private readonly DetectionOverlay overlay = new() { IsHitTestVisible = false };
    private readonly TextBlock placeholder = new() { Foreground = Muted, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
        Margin = new Thickness(12) };
    private readonly TextBlock status = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private WriteableBitmap? bitmap;

    public CameraTile(string name, string initialStatus)
    {
        Margin = new Thickness(2);
        BorderThickness = new Thickness(1);
        BorderBrush = Edge;
        CornerRadius = new CornerRadius(6);
        ClipToBounds = true;
        Focusable = true;
        Avalonia.Automation.AutomationProperties.SetName(this, name);
        var frame = new Grid { Background = Brush.Parse("#070D13"), Children = { image, overlay, placeholder } };
        var title = new TextBlock { Text = name, FontSize = 13, FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 5,
            Background = Surface, Margin = new Thickness(0), Children = { title, status } };
        Grid.SetColumn(status, 1);
        var content = new Grid { RowDefinitions = new RowDefinitions("*,34"), Children = { frame,
            new Border { Background = Surface, Padding = new Thickness(10, 0), Child = footer } } };
        Grid.SetRow(content.Children[1], 1);
        Child = content;
        SetStatus(initialStatus);
    }

    public void SetSelected(bool selected) => BorderBrush = selected ? Active : Edge;

    public void SetStatus(string value)
    {
        status.Text = value;
        status.Foreground = value == "Live" ? Active : Muted;
        placeholder.Text = value;
        placeholder.IsVisible = image.Source is null;
    }

    public unsafe void Show(Frame frame)
    {
        bitmap ??= new WriteableBitmap(new PixelSize(MediaEngine.Width, MediaEngine.Height), new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (var target = bitmap.Lock())
        fixed (byte* origin = frame.Pixels)
        {
            for (var y = 0; y < MediaEngine.Height; y++)
            {
                var input = origin + y * MediaEngine.Stride;
                var output = (uint*)((byte*)target.Address + y * target.RowBytes);
                for (var x = 0; x < MediaEngine.Width; x++, input += 3)
                    output[x] = 0xff000000u | (uint)(input[2] << 16 | input[1] << 8 | input[0]);
            }
        }
        image.Source = bitmap;
        image.InvalidateVisual();
        overlay.SetBoxes(frame.RecordedDetections ?? []);
        placeholder.IsVisible = false;
    }

    public void Clear()
    {
        image.Source = null;
        overlay.SetBoxes([]);
        placeholder.IsVisible = true;
    }

    public void Dispose()
    {
        Clear();
        bitmap?.Dispose();
        bitmap = null;
    }

    private sealed class DetectionOverlay : Control
    {
        private static readonly Pen Outline = new(Active, 1.5);
        private static readonly Typeface Caption = new("Segoe UI");
        private IReadOnlyList<DetectionBox> boxes = [];

        public void SetBoxes(IReadOnlyList<DetectionBox> value)
        {
            if (ReferenceEquals(boxes, value) || boxes.Count == 0 && value.Count == 0) return;
            boxes = value;
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            if (boxes.Count == 0 || Bounds.Width <= 0 || Bounds.Height <= 0) return;
            var scale = Math.Min(Bounds.Width / MediaEngine.Width, Bounds.Height / MediaEngine.Height);
            var width = MediaEngine.Width * scale;
            var height = MediaEngine.Height * scale;
            var left = (Bounds.Width - width) / 2;
            var top = (Bounds.Height - height) / 2;
            foreach (var box in boxes)
            {
                var rect = new Rect(left + box.X * width, top + box.Y * height, box.Width * width, box.Height * height);
                context.DrawRectangle(null, Outline, rect);
                var label = box.TrackId is long id ? $"{box.Label} #{id}" : box.Label;
                var text = new FormattedText(label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Caption, 11, Active);
                var point = new Point(rect.X, Math.Max(top, rect.Y - text.Height));
                context.FillRectangle(Surface, new Rect(point, new Size(text.Width + 4, text.Height)));
                context.DrawText(text, point + new Vector(2, 0));
            }
        }
    }
}
