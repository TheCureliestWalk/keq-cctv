using System.Buffers;
using System.IO;
using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Media.Imaging;

namespace KeqCctv.Desktop;

public sealed partial class WorkspaceWindow
{
    private static DateTimeOffset DemoPosition => LocalDay(DateTime.Today).AddHours(14).AddMinutes(37);

    private static Settings DemoSettings() => Settings.Defaults with
    {
        Cameras = new[] { "Front entrance", "Driveway", "Workshop", "Back gate", "Side yard", "Garage" }
            .Select((name, index) => new Camera(new Guid(index + 1, 0, 0, new byte[8]), name, "", "", "", "", "", false, 0))
            .ToList()
    };

    private Alarm[] DemoEvents() =>
    [
        new(settings.Cameras[0].Id, DemoPosition, "Entered", "person"),
        new(settings.Cameras[1].Id, DemoPosition.AddMinutes(-7), "Motion", "Camera"),
        new(settings.Cameras[3].Id, DemoPosition.AddMinutes(-23), "Exited", "car"),
        new(settings.Cameras[2].Id, DemoPosition.AddHours(-1), "Motion", "Camera"),
        new(settings.Cameras[0].Id, DemoPosition.AddHours(-2), "Person", "AI")
    ];

    private TrackDay DemoTrack(Camera camera, DateTimeOffset first, bool localOnly)
    {
        var index = settings.Cameras.IndexOf(camera);
        return new TrackDay(
            [new Clip("", first.AddHours(11 + index * .3), first.AddHours(18 + index * .2))],
            localOnly ? [] : [new Clip("", first.AddHours(7 + index * .4), first.AddHours(10 + index * .5), index + 1),
                new Clip("", first.AddHours(13 + index * .3), first.AddHours(20 - index * .2), index + 1)], null);
    }

    private void PaintDemo()
    {
        foreach (var tile in tiles)
        {
            var index = settings.Cameras.IndexOf(tile.Camera);
            var data = ArrayPool<byte>.Shared.Rent(MediaEngine.Stride * MediaEngine.Height);
            using var frame = new Frame(data, 0, recordedDetections: playback && index == 0
                ? [new DetectionBox(.39, .29, .22, .46, Score: .91, TrackId: 7)] : null);
            for (var y = 0; y < MediaEngine.Height; y++)
            for (var x = 0; x < MediaEngine.Width; x++)
            {
                var position = y * MediaEngine.Stride + x * 3;
                var signal = (x / 80 + y / 60 + index) % 3;
                var grid = x % 80 < 2 || y % 60 < 2;
                data[position] = (byte)(grid ? 45 : 27 + index * 4 + signal * 6);
                data[position + 1] = (byte)(grid ? 43 : 19 + signal * 7);
                data[position + 2] = (byte)(grid ? 37 : 12 + signal * 5 + index * 2);
            }
            tile.View.Show(frame);
            tile.View.SetStatus(playback ? "Demo recording" : "Demo signal");
        }
    }

    internal async Task<int> CheckDemo(string[] args)
    {
        try
        {
            Require(tiles.Count == 4 && !PlaybackPanel.IsVisible, "Initial four-camera live wall");
            MovePage(1);
            Require(tiles.Count == 2 && PreviousPage.IsEnabled, "Camera wall paging");
            Select(settings.Cameras[0]);
            ChangeLayout(1);
            Require(tiles.Count == 1 && tiles[0].Camera.Name == "Front entrance", "One-camera view keeps selection");
            ChangeLayout(9);
            Require(tiles.Count == 6 && Wall.Children.Count == 9, "Nine-camera view");
            ToggleFocus(settings.Cameras[1]);
            ToggleFocus(settings.Cameras[1]);
            Require(layout == 9, "Double-click restores the previous wall layout");
            ChangeLayout(4);
            EventList.SelectedIndex = 0;
            JumpToEvent();
            Require(PlaybackPanel.IsVisible && clock.Now == DemoPosition, "Event jump seeks the playback clock");
            Require(recordings.Count == 4 && recordings.Values.Any(value => value.Remote.Count > 0), "Remote and local coverage loaded");
            Source.SelectedIndex = 1;
            Require(recordings.Values.All(value => value.Remote.Count == 0 && value.Local.Count > 0), "PC-only playback filter");
            SeekAt(DemoPosition.AddMinutes(2));
            Require(PositionText.Text == "14:39:00", "Playback seek updates displayed time");
            TogglePlayback();
            RenderWorkspace();
            Require(clock.Playing, "Playback starts the shared clock");
            TogglePlayback();
            Source.SelectedIndex = 0;
            const string previewOption = "--preview=";
            if (args.FirstOrDefault(arg => arg.StartsWith(previewOption, StringComparison.Ordinal)) is { } option)
            {
                await Task.Delay(350);
                var width = (int)Bounds.Width;
                var height = (int)Bounds.Height;
                var content = (Avalonia.Controls.Control)Content!;
                content.Measure(new Size(width, height));
                content.Arrange(new Rect(0, 0, width, height));
                using var bitmap = new RenderTargetBitmap(new PixelSize(width, height));
                bitmap.Render(content);
                bitmap.Save(option[previewOption.Length..], PngBitmapEncoderOptions.Default);
            }
            SetMode(false);
            Require(!PlaybackPanel.IsVisible && tiles.Count == 4, "Return to Live");
            Console.WriteLine("PASS Avalonia workspace smoke checks");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }

        static void Require(bool condition, string behavior)
        {
            if (!condition) throw new InvalidOperationException(behavior);
            Console.WriteLine($"PASS {behavior}");
        }
    }
}
