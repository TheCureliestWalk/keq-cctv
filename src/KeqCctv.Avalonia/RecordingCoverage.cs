using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace KeqCctv.Desktop;

internal sealed class RecordingCoverage : Control
{
    private static readonly IBrush Lane = Brush.Parse("#293745");
    private static readonly IBrush Remote = Brush.Parse("#A9A7FF");
    private static readonly IBrush Local = Brush.Parse("#72E0CE");
    private static readonly Pen CursorLine = new(Brushes.White, 1);
    private IReadOnlyList<(IReadOnlyList<Clip> Remote, IReadOnlyList<Clip> Local)> tracks = [];
    private DateTimeOffset start, end, at;
    public event Action<double>? Seek;

    public void Update(DateTimeOffset first, DateTimeOffset last,
        IReadOnlyList<(IReadOnlyList<Clip> Remote, IReadOnlyList<Clip> Local)> rows)
    {
        start = first;
        end = last;
        tracks = rows;
        Height = Math.Max(10, tracks.Count * 7);
        InvalidateVisual();
    }

    public void SetPosition(DateTimeOffset position)
    {
        if (at == position) return;
        at = position;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (end <= start || Bounds.Width <= 0) return;
        for (var i = 0; i < tracks.Count; i++)
        {
            var top = i * 7;
            context.FillRectangle(Lane, new Rect(0, top, Bounds.Width, 5));
            Paint(tracks[i].Remote, Remote, top);
            Paint(tracks[i].Local, Local, top + 3);
        }
        var x = X(at);
        context.DrawLine(CursorLine, new Point(x, 0), new Point(x, Bounds.Height));

        void Paint(IReadOnlyList<Clip> clips, IBrush color, double y)
        {
            foreach (var clip in clips)
            {
                if (clip.Start >= end || clip.End <= start) continue;
                var left = X(clip.Start);
                var width = Math.Min(Bounds.Width - left, Math.Max(1, X(clip.End) - left));
                if (width > 0) context.FillRectangle(color, new Rect(left, y, width, 2));
            }
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Bounds.Width > 0 && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            Seek?.Invoke(Math.Clamp(e.GetPosition(this).X / Bounds.Width, 0, 1));
            e.Handled = true;
        }
    }

    private double X(DateTimeOffset position) => Math.Clamp((position - start) / (end - start), 0, 1) * Bounds.Width;
}
