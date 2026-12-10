namespace KeqCctv;

internal enum TileImagePreset
{
    Default, Grayscale, OtsuThreshold, AdaptiveThreshold, ContrastEnhancement, Sharpen, EdgeDetection
}

internal sealed class TileImageProcessor
{
    private const int Width = MediaEngine.Width;
    private const int Height = MediaEngine.Height;
    private const int Stride = MediaEngine.Stride;
    private readonly byte[] output = new byte[Stride * Height];
    private byte[]? luminance;
    private int[]? integral;

    public byte[] Apply(byte[] bgr, TileImagePreset preset)
    {
        switch (preset)
        {
            case TileImagePreset.Grayscale:
                for (var pixel = 0; pixel < Width * Height; pixel++)
                    WriteGray(pixel, Luminance(bgr, pixel * 3));
                break;
            case TileImagePreset.OtsuThreshold:
                ApplyOtsu(FillLuminance(bgr));
                break;
            case TileImagePreset.AdaptiveThreshold:
                ApplyAdaptive(FillLuminance(bgr));
                break;
            case TileImagePreset.ContrastEnhancement:
                for (var i = 0; i < output.Length; i++)
                    output[i] = ToByte(128 + (bgr[i] - 128) * 3 / 2);
                break;
            case TileImagePreset.Sharpen:
                ApplySharpen(bgr);
                break;
            case TileImagePreset.EdgeDetection:
                ApplySobel(FillLuminance(bgr));
                break;
            default:
                return bgr;
        }
        return output;
    }

    private byte[] FillLuminance(byte[] bgr)
    {
        luminance ??= new byte[Width * Height];
        for (var pixel = 0; pixel < luminance.Length; pixel++)
            luminance[pixel] = Luminance(bgr, pixel * 3);
        return luminance;
    }

    private static byte Luminance(byte[] bgr, int offset) =>
        (byte)((29 * bgr[offset] + 150 * bgr[offset + 1] + 77 * bgr[offset + 2] + 128) >> 8);

    private void WriteGray(int pixel, byte value)
    {
        var offset = pixel * 3;
        output[offset] = output[offset + 1] = output[offset + 2] = value;
    }

    private void ApplyOtsu(byte[] gray)
    {
        Span<int> histogram = stackalloc int[256];
        histogram.Clear();
        var total = 0;
        foreach (var value in gray)
        {
            histogram[value]++;
            total += value;
        }

        var threshold = 0;
        var lowerCount = 0;
        var lowerSum = 0;
        var bestScore = 0d;
        for (var level = 0; level < histogram.Length; level++)
        {
            lowerCount += histogram[level];
            lowerSum += histogram[level] * level;
            if (lowerCount == 0) continue;
            var upperCount = gray.Length - lowerCount;
            if (upperCount == 0) break;
            var difference = lowerSum / (double)lowerCount - (total - lowerSum) / (double)upperCount;
            var score = (double)lowerCount * upperCount * difference * difference;
            if (score <= bestScore) continue;
            bestScore = score;
            threshold = level;
        }

        for (var i = 0; i < gray.Length; i++)
            WriteGray(i, gray[i] > threshold ? (byte)255 : (byte)0);
    }

    private void ApplyAdaptive(byte[] gray)
    {
        const int radius = 7;
        const int rowLength = Width + 1;
        integral ??= new int[rowLength * (Height + 1)];
        for (var y = 0; y < Height; y++)
        {
            var row = (y + 1) * rowLength;
            var sum = 0;
            for (var x = 0; x < Width; x++)
            {
                sum += gray[y * Width + x];
                integral[row + x + 1] = integral[row + x + 1 - rowLength] + sum;
            }
        }

        for (var y = 0; y < Height; y++)
        {
            var top = Math.Max(0, y - radius);
            var bottom = Math.Min(Height, y + radius + 1);
            var topRow = top * rowLength;
            var bottomRow = bottom * rowLength;
            for (var x = 0; x < Width; x++)
            {
                var left = Math.Max(0, x - radius);
                var right = Math.Min(Width, x + radius + 1);
                var sum = integral[bottomRow + right] - integral[bottomRow + left] - integral[topRow + right] + integral[topRow + left];
                var pixel = y * Width + x;
                var area = (bottom - top) * (right - left);
                WriteGray(pixel, (gray[pixel] + 7) * area > sum ? (byte)255 : (byte)0);
            }
        }
    }

    private void ApplySharpen(byte[] bgr)
    {
        Array.Copy(bgr, output, output.Length);
        for (var y = 1; y < Height - 1; y++)
        {
            var end = (y + 1) * Stride - 3;
            for (var i = y * Stride + 3; i < end; i++)
                output[i] = ToByte(5 * bgr[i] - bgr[i - Stride] - bgr[i + Stride] - bgr[i - 3] - bgr[i + 3]);
        }
    }

    private void ApplySobel(byte[] gray)
    {
        Array.Clear(output);
        for (var y = 1; y < Height - 1; y++)
        {
            var end = (y + 1) * Width - 1;
            for (var i = y * Width + 1; i < end; i++)
            {
                var top = i - Width;
                var bottom = i + Width;
                var horizontal = gray[top + 1] + 2 * gray[i + 1] + gray[bottom + 1] - gray[top - 1] - 2 * gray[i - 1] - gray[bottom - 1];
                var vertical = gray[bottom - 1] + 2 * gray[bottom] + gray[bottom + 1] - gray[top - 1] - 2 * gray[top] - gray[top + 1];
                WriteGray(i, ToByte(Math.Abs(horizontal) + Math.Abs(vertical)));
            }
        }
    }

    private static byte ToByte(int value) => (byte)Math.Clamp(value, 0, 255);
}
