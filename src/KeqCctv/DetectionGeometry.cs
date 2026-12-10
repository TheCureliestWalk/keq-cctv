namespace KeqCctv;

internal sealed record DetectionRegion(double X, double Y, double Width, double Height)
{
    public bool IsValid => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Width) &&
        double.IsFinite(Height) && X >= 0 && Y >= 0 && Width >= .02 && Height >= .02 &&
        X + Width <= 1 && Y + Height <= 1;
}

internal sealed record TripwireLine(double StartX, double StartY, double EndX, double EndY, bool Reverse = false)
{
    public bool IsValid => IsCoordinate(StartX) && IsCoordinate(StartY) && IsCoordinate(EndX) && IsCoordinate(EndY) &&
        (Math.Abs(EndX - StartX) >= .02 || Math.Abs(EndY - StartY) >= .02);

    private static bool IsCoordinate(double value) => double.IsFinite(value) && value is >= 0 and <= 1;
}

internal static class DetectionGeometry
{
    public static DetectionBox ToContent(DetectionBox box, VideoFrameArea area, DetectionRegion? crop)
    {
        var x = Math.Clamp((box.X * MediaEngine.Width - area.X) / area.Width, 0, 1);
        var y = Math.Clamp((box.Y * MediaEngine.Height - area.Y) / area.Height, 0, 1);
        var right = Math.Clamp(((box.X + box.Width) * MediaEngine.Width - area.X) / area.Width, x, 1);
        var bottom = Math.Clamp(((box.Y + box.Height) * MediaEngine.Height - area.Y) / area.Height, y, 1);
        return box with
        {
            X = (crop?.X ?? 0) + x * (crop?.Width ?? 1),
            Y = (crop?.Y ?? 0) + y * (crop?.Height ?? 1),
            Width = (right - x) * (crop?.Width ?? 1),
            Height = (bottom - y) * (crop?.Height ?? 1)
        };
    }

    public static DetectionBox ToPaddedFrame(DetectionBox box, VideoFrameArea area) => box with
    {
        X = (area.X + box.X * area.Width) / MediaEngine.Width,
        Y = (area.Y + box.Y * area.Height) / MediaEngine.Height,
        Width = box.Width * area.Width / MediaEngine.Width,
        Height = box.Height * area.Height / MediaEngine.Height
    };
}
