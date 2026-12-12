using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KeqCctv;

public partial class MainWindow
{
    private static void TestPersonTrailOverlay()
    {
        var frame = BitmapSource.Create(4, 2, 96, 96, PixelFormats.Bgr24, null, new byte[24], 12);
        var surface = new TileVideoSurface(Brushes.Lime) { Source = frame };
        var size = new Size(200, 140);
        Layout(size);

        var now = Stopwatch.Frequency * 10;
        var second = Stopwatch.Frequency;
        PersonTrail moving = new(1,
        [
            new(.10, .50, now - second * 6),
            new(.20, .50, now - second * 4),
            new(.40, .50, now - second * 2),
            new(.60, .50, now - second, BreakBefore: true),
            new(.80, .50, now),
        ]);
        PersonTrail stationary = new(2,
        [
            new(.10, .25, now - second * 2),
            new(.20, .25, now - second / 2),
            new(.20, .25, now),
        ]);
        surface.SetTrails([moving, stationary], now);

        var older = Pixel(50, 70);
        var newer = Pixel(130, 70);
        Check(Intensity(older) > 0 && Intensity(older) < Intensity(newer) && Pixel(23, 70) == Colors.Black,
            "walking trail fades with age and clips positions older than five seconds");
        Check(Pixel(100, 70) == Colors.Black, "walking trail skips a tracking gap");
        Check(Pixel(154, 72) != Colors.Black && Pixel(34, 47) == Colors.Black,
            "direction arrow appears at one observation per second and stays hidden when stationary");
        var secondTrack = Pixel(30, 45);
        Check(secondTrack.B < secondTrack.R && newer.B > newer.R,
            "walking trails distinguish separate tracks by color");

        surface.SetTrails([stationary, moving], now);
        Check(Pixel(130, 70) == newer, "walking trail color follows track identity");
        surface.SetDetections([new DetectionBox(.65, .40, .30, .20)]);
        var overlap = Pixel(130, 70);
        Check(overlap.G > 90 && overlap.R == 0 && overlap.B == 0, "person boxes draw above walking trails");
        surface.SetDetections([]);

        Check(surface.ZoomAt(new Point(75, 55), 120), "walking trail tile can zoom");
        Check(Pixel(144, 74) != Colors.Black && Pixel(130, 70) == Colors.Black,
            "walking trail follows video zoom");
        Layout(new Size(240, 180));
        Check(Pixel(173, 93) != Colors.Black, "walking trail follows video resize");

        surface.SetTrails([moving, stationary], now + second * 5);
        Check(Pixel(173, 93) == Colors.Black, "walking trails expire after five seconds");
        surface.SetTrails([moving], now);
        surface.Source = null;
        surface.Source = frame;
        Check(Pixel(173, 93) == Colors.Black, "clearing the video resets walking trails");

        Color Pixel(int x, int y) => ReadVisualPixel(surface, size, x, y);

        static int Intensity(Color color) => Math.Max(color.R, Math.Max(color.G, color.B));

        void Layout(Size nextSize)
        {
            size = nextSize;
            surface.Measure(size);
            surface.Arrange(new Rect(size));
            surface.UpdateLayout();
        }
    }
}
