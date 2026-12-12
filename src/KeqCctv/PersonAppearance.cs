using System.Buffers;
using System.IO;
using Microsoft.ML.OnnxRuntime;

namespace KeqCctv;

internal sealed class PersonAppearance : IDisposable
{
    private const int Width = 128;
    private const int Height = 256;
    private const int PlaneSize = Width * Height;
    private const int InputSize = 3 * PlaneSize;
    private const int EmbeddingSize = 256;
    private static readonly long[] InputShape = [1, 3, Height, Width];
    private static readonly string[] InputNames = ["data"];
    private readonly InferenceSession session;
    private readonly string[] outputNames;

    private PersonAppearance(InferenceSession session, string outputName)
    {
        this.session = session;
        outputNames = [outputName];
    }

    public static PersonAppearance Open(string path)
    {
        InferenceSession? opened = null;
        try
        {
            opened = DetectionModels.OpenSession(path, "Deep SORT appearance");
            if (opened.InputMetadata.Count != 1 ||
                !opened.InputMetadata.TryGetValue(InputNames[0], out var input) ||
                !input.IsTensor || input.ElementType != typeof(float) ||
                !input.Dimensions.AsSpan().SequenceEqual([1, 3, Height, Width]) ||
                opened.OutputMetadata.Count != 1)
                throw new InvalidDataException("The model has incompatible input or output tensors.");
            var output = opened.OutputMetadata.Single();
            if (output.Key is not ("reid_embedding" or "reid_embedding/sink_port_0") ||
                !output.Value.IsTensor || output.Value.ElementType != typeof(float) ||
                !output.Value.Dimensions.AsSpan().SequenceEqual([1, EmbeddingSize]))
                throw new InvalidDataException("The model has an incompatible appearance output tensor.");

            var appearance = new PersonAppearance(opened, output.Key);
            var sample = new float[InputSize];
            for (var i = 0; i < sample.Length; i++) sample[i] = (i + i / Width + 64 * (i / PlaneSize)) % 256;
            if (appearance.Encode(sample, CancellationToken.None) is null)
                throw new InvalidDataException("The model did not produce a valid appearance embedding.");
            opened = null;
            return appearance;
        }
        catch (Exception error) when (error is InvalidDataException or OnnxRuntimeException)
        {
            throw new InvalidDataException("Deep SORT could not load its appearance model. " +
                $"Convert the Intel OpenVINO person-reidentification-retail-0287 FP32 IR to ONNX and place it at {path}.", error);
        }
        finally
        {
            opened?.Dispose();
        }
    }

    public float[]? Describe(ReadOnlySpan<byte> bgr, VideoFrameArea area, DetectionBox paddedBox, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (bgr.Length < MediaEngine.Stride * MediaEngine.Height || area.Width <= 0 || area.Height <= 0 ||
            area.X < 0 || area.Y < 0 || area.Width > MediaEngine.Width - area.X ||
            area.Height > MediaEngine.Height - area.Y || !double.IsFinite(paddedBox.X) ||
            !double.IsFinite(paddedBox.Y) || !double.IsFinite(paddedBox.Width) || !double.IsFinite(paddedBox.Height))
            return null;

        var maxX = area.X + area.Width;
        var maxY = area.Y + area.Height;
        var left = PixelBoundary(paddedBox.X, MediaEngine.Width, area.X, maxX);
        var top = PixelBoundary(paddedBox.Y, MediaEngine.Height, area.Y, maxY);
        var right = PixelBoundary(paddedBox.X + paddedBox.Width, MediaEngine.Width, area.X, maxX);
        var bottom = PixelBoundary(paddedBox.Y + paddedBox.Height, MediaEngine.Height, area.Y, maxY);
        if (right <= left || bottom <= top) return null;

        var crop = new VideoFrameArea(left, top, right - left, bottom - top);
        var buffer = ArrayPool<float>.Shared.Rent(InputSize);
        try
        {
            var pixels = buffer.AsSpan(0, InputSize);
            DetectionImage.ResizeRgb(bgr, crop, pixels, Width, Height, new VideoFrameArea(0, 0, Width, Height));
            // The OpenVINO model consumes planar BGR in the original pixel range.
            for (var i = 0; i < PlaneSize; i++)
            {
                var red = pixels[i];
                pixels[i] = pixels[2 * PlaneSize + i] * 255f;
                pixels[PlaneSize + i] *= 255f;
                pixels[2 * PlaneSize + i] = red * 255f;
            }
            return Encode(buffer.AsMemory(0, InputSize), token);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static int PixelBoundary(double coordinate, int frameSize, int start, int end) =>
        (int)Math.Round(Math.Clamp(coordinate * frameSize, start, end));

    private float[]? Encode(Memory<float> input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var options = new RunOptions();
        using var cancellation = token.Register(() => options.Terminate = true);
        using var tensor = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, input, InputShape);
        try
        {
            using var outputs = session.Run(options, InputNames, [tensor], outputNames);
            token.ThrowIfCancellationRequested();
            var embedding = outputs.Single().GetTensorDataAsSpan<float>();
            double squaredNorm = 0;
            foreach (var value in embedding) squaredNorm += (double)value * value;
            if (embedding.Length != EmbeddingSize || !double.IsFinite(squaredNorm) || squaredNorm <= 0)
                return null;

            var normalized = new float[EmbeddingSize];
            var norm = Math.Sqrt(squaredNorm);
            for (var i = 0; i < normalized.Length; i++) normalized[i] = (float)(embedding[i] / norm);
            return normalized;
        }
        catch (OnnxRuntimeException error) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException("Deep SORT appearance inference was canceled.", error, token);
        }
    }

    public void Dispose() => session.Dispose();
}
