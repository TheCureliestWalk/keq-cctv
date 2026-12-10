using System.IO;
using Microsoft.ML.OnnxRuntime;

namespace KeqCctv;

internal enum DetectionModelKind { Yolo26n, RfDetr }

internal interface IObjectDetectionModel : IDisposable
{
    IReadOnlyList<DetectionBox> Detect(ReadOnlySpan<byte> bgr, VideoFrameArea source, CancellationToken token,
        double confidence = 0.25);
}

internal static class DetectionModels
{
    public static IObjectDetectionModel Open(DetectionModelKind kind, string modelPath) => kind switch
    {
        DetectionModelKind.Yolo26n => new YoloPersonModel(modelPath),
        DetectionModelKind.RfDetr => new RfDetrModel(modelPath),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown detection model.")
    };

    internal static InferenceSession OpenSession(string modelPath, string modelName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(modelPath) || !Path.GetExtension(modelPath).Equals(".onnx", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Choose a local {modelName} .onnx model.");
            var fullPath = Path.GetFullPath(modelPath);
            if (new Uri(fullPath).IsUnc || !File.Exists(fullPath))
                throw new InvalidDataException("The selected local ONNX model is unavailable.");
            using var options = new SessionOptions
            {
                IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 4, 1, 4),
                InterOpNumThreads = 1,
                LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
            };
            options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
            // Open from bytes so the selected model must be self-contained.
            return new InferenceSession(File.ReadAllBytes(fullPath), options);
        }
        catch (Exception error) when (error is OnnxRuntimeException or ArgumentException or NotSupportedException or FormatException)
        {
            throw new InvalidDataException($"The file could not run as a compatible {modelName} ONNX detection model.", error);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            throw new InvalidDataException("The selected local ONNX model could not be read.", error);
        }
        catch (Exception error) when (error is DllNotFoundException or TypeInitializationException or BadImageFormatException)
        {
            throw new InvalidDataException("The installed ONNX Runtime could not start.", error);
        }
    }
}

internal readonly record struct DetectionBox(double X, double Y, double Width, double Height,
    int ClassId = 0, double Score = 0, string Label = "person", long? TrackId = null);

internal static class DetectionImage
{
    private const float ByteScale = 1f / 255;

    public static void ResizeRgb(ReadOnlySpan<byte> bgr, VideoFrameArea source, Span<float> rgb,
        int width, int height, VideoFrameArea destination)
    {
        int plane = width * height;
        double xStep = (double)source.Width / destination.Width;
        double yStep = (double)source.Height / destination.Height;
        for (var y = 0; y < destination.Height; y++)
        {
            var sourceY = Math.Clamp((y + 0.5) * yStep - 0.5, 0, source.Height - 1);
            var y0 = (int)sourceY;
            var y1 = Math.Min(y0 + 1, source.Height - 1);
            var row0 = (source.Y + y0) * MediaEngine.Stride + source.X * 3;
            var row1 = (source.Y + y1) * MediaEngine.Stride + source.X * 3;
            var yBlend = (float)(sourceY - y0);
            var output = (destination.Y + y) * width + destination.X;
            for (var x = 0; x < destination.Width; x++, output++)
            {
                var sourceX = Math.Clamp((x + 0.5) * xStep - 0.5, 0, source.Width - 1);
                var x0 = (int)sourceX;
                var x1 = Math.Min(x0 + 1, source.Width - 1);
                var xBlend = (float)(sourceX - x0);
                var offset0 = x0 * 3;
                var offset1 = x1 * 3;
                rgb[output] = Blend(bgr, row0, row1, offset0 + 2, offset1 + 2, xBlend, yBlend);
                rgb[plane + output] = Blend(bgr, row0, row1, offset0 + 1, offset1 + 1, xBlend, yBlend);
                rgb[plane * 2 + output] = Blend(bgr, row0, row1, offset0, offset1, xBlend, yBlend);
            }
        }
    }

    private static float Blend(ReadOnlySpan<byte> bgr, int row0, int row1, int x0, int x1, float x, float y)
    {
        var upper = bgr[row0 + x0] + (bgr[row0 + x1] - bgr[row0 + x0]) * x;
        var lower = bgr[row1 + x0] + (bgr[row1 + x1] - bgr[row1 + x0]) * x;
        return (upper + (lower - upper) * y) * ByteScale;
    }

    public static DetectionBox? Project(VideoFrameArea source, double x1, double y1, double x2, double y2)
    {
        if (!double.IsFinite(x1) || !double.IsFinite(y1) || !double.IsFinite(x2) || !double.IsFinite(y2)) return null;
        var startX = Math.Clamp(x1, 0, 1);
        var startY = Math.Clamp(y1, 0, 1);
        var endX = Math.Clamp(x2, 0, 1);
        var endY = Math.Clamp(y2, 0, 1);
        if (startX >= endX || startY >= endY) return null;
        return new DetectionBox((source.X + startX * source.Width) / MediaEngine.Width,
            (source.Y + startY * source.Height) / MediaEngine.Height,
            (endX - startX) * source.Width / MediaEngine.Width,
            (endY - startY) * source.Height / MediaEngine.Height);
    }
}
