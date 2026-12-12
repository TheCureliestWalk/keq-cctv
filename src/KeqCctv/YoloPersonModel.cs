using System.Buffers;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;

namespace KeqCctv;

internal readonly struct DetectionLetterbox
{
    private readonly VideoFrameArea source;
    private readonly VideoFrameArea resized;
    private readonly int width, height;

    public DetectionLetterbox(VideoFrameArea source, int width, int height)
    {
        this.source = source;
        this.width = width;
        this.height = height;
        var scale = Math.Min((double)width / source.Width, (double)height / source.Height);
        var imageWidth = Math.Max(1, (int)Math.Round(source.Width * scale));
        var imageHeight = Math.Max(1, (int)Math.Round(source.Height * scale));
        resized = new VideoFrameArea((width - imageWidth) / 2, (height - imageHeight) / 2, imageWidth, imageHeight);
    }

    public void Prepare(ReadOnlySpan<byte> bgr, Span<float> input)
    {
        input.Fill(114f / 255);
        DetectionImage.ResizeRgb(bgr, source, input, width, height, resized);
    }

    public DetectionBox? Unpad(float x1, float y1, float x2, float y2) => DetectionImage.Project(source,
        ((double)x1 - resized.X) / resized.Width, ((double)y1 - resized.Y) / resized.Height,
        ((double)x2 - resized.X) / resized.Width, ((double)y2 - resized.Y) / resized.Height);
}

internal sealed class YoloPersonModel : IObjectDetectionModel
{
    private const int RawChannels = 84;
    private const int MaximumDetections = 300;
    private static readonly string[] CocoNames =
    [
        "person", "bicycle", "car", "motorcycle", "airplane", "bus", "train", "truck", "boat", "traffic light",
        "fire hydrant", "stop sign", "parking meter", "bench", "bird", "cat", "dog", "horse", "sheep", "cow",
        "elephant", "bear", "zebra", "giraffe", "backpack", "umbrella", "handbag", "tie", "suitcase", "frisbee",
        "skis", "snowboard", "sports ball", "kite", "baseball bat", "baseball glove", "skateboard", "surfboard",
        "tennis racket", "bottle", "wine glass", "cup", "fork", "knife", "spoon", "bowl", "banana", "apple",
        "sandwich", "orange", "broccoli", "carrot", "hot dog", "pizza", "donut", "cake", "chair", "couch",
        "potted plant", "bed", "dining table", "toilet", "tv", "laptop", "mouse", "remote", "keyboard", "cell phone",
        "microwave", "oven", "toaster", "sink", "refrigerator", "book", "clock", "vase", "scissors", "teddy bear",
        "hair drier", "toothbrush"
    ];
    private readonly InferenceSession session;
    private readonly long[] inputShape;
    private readonly int inputLength;
    private readonly string[] inputNames, outputNames;
    private readonly string[]? customLabels;

    public YoloPersonModel(string modelPath)
    {
        InferenceSession? opened = null;
        try
        {
            session = opened = DetectionModels.OpenSession(modelPath, "YOLO26n");
            if (session.InputMetadata.Count != 1 || session.OutputMetadata.Count != 1)
                throw new InvalidDataException("Use a YOLO26n detection export with one image input and one detection output.");

            var image = session.InputMetadata.Single();
            var detection = session.OutputMetadata.Single();
            var dimensions = image.Value.Dimensions;
            if (!image.Value.IsTensor || image.Value.ElementType != typeof(float) ||
                dimensions.Length != 4 || dimensions[0] is 0 or > 1 || dimensions[1] != 3)
                throw new InvalidDataException("The model must accept a float32 RGB image with shape [1, 3, height, width].");
            if (!detection.Value.IsTensor || detection.Value.ElementType != typeof(float))
                throw IncompatibleOutput();

            var metadata = session.ModelMetadata.CustomMetadataMap;
            if (metadata.TryGetValue("keq_classes", out var classes)) customLabels = ParseCustomLabels(classes);
            if (metadata.TryGetValue("task", out var task) && task != "detect" ||
                customLabels is null && metadata.TryGetValue("names", out var names) &&
                    !Regex.IsMatch(names, "(?:^|[,{])\\s*['\"]?0['\"]?\\s*:\\s*['\"]person['\"]", RegexOptions.IgnoreCase))
                throw new InvalidDataException("Use a YOLO26n detection model with person as class 0.");
            var size = metadata.TryGetValue("imgsz", out var sizeText)
                ? Regex.Match(sizeText, @"^\s*[\[(]\s*(\d+)\s*,\s*(\d+)\s*[\])]\s*$") : Match.Empty;
            var height = ImageSize(dimensions[2], size.Groups[1].Value);
            var width = ImageSize(dimensions[3], size.Groups[2].Value);
            inputShape = [1, 3, height, width];
            inputNames = [image.Key];
            outputNames = [detection.Key];
            inputLength = 3 * width * height;
            if (!IsOutputShape(Array.ConvertAll(detection.Value.Dimensions, value => (long)value), allowDynamic: true))
                throw IncompatibleOutput();
            _ = Run(default, default, CancellationToken.None, 0.25, validateOnly: true);
        }
        catch (Exception error)
        {
            opened?.Dispose();
            if (error is OnnxRuntimeException or ArgumentException or NotSupportedException)
                throw new InvalidDataException("The file could not run as a compatible YOLO26n ONNX detection model.", error);
            throw;
        }
    }

    private static int ImageSize(int dimension, string metadata)
    {
        var size = dimension > 0 ? dimension : int.TryParse(metadata, out var parsed) ? parsed : 640;
        if (size is < 1 or > 4096) throw new InvalidDataException("The model image dimensions must be between 1 and 4096 pixels.");
        return size;
    }

    public IReadOnlyList<DetectionBox> Detect(ReadOnlySpan<byte> bgr, VideoFrameArea source, CancellationToken token,
        double confidence = 0.25) => Run(bgr, source, token, confidence);

    private IReadOnlyList<DetectionBox> Run(ReadOnlySpan<byte> bgr, VideoFrameArea source, CancellationToken token,
        double confidence, bool validateOnly = false)
    {
        token.ThrowIfCancellationRequested();
        var buffer = ArrayPool<float>.Shared.Rent(inputLength);
        try
        {
            var input = buffer.AsMemory(0, inputLength);
            DetectionLetterbox letterbox = default;
            if (validateOnly)
                input.Span.Clear();
            else
            {
                letterbox = new DetectionLetterbox(source, (int)inputShape[3], (int)inputShape[2]);
                letterbox.Prepare(bgr, input.Span);
            }

            using var options = new RunOptions();
            using var cancellation = token.Register(() => options.Terminate = true);
            using var tensor = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, input, inputShape);
            using var outputs = session.Run(options, inputNames, [tensor], outputNames);
            var value = outputs.Single();
            var shape = value.GetTensorTypeAndShape().Shape;
            if (!IsOutputShape(shape) || customLabels is not null && shape[2] != 6) throw IncompatibleOutput();
            return validateOnly ? Array.Empty<DetectionBox>()
                : ReadBoxes(value.GetTensorDataAsSpan<float>(), shape, letterbox, (float)Math.Clamp(confidence, 0.05, 1), customLabels);
        }
        finally { ArrayPool<float>.Shared.Return(buffer); }
    }

    private static bool IsOutputShape(ReadOnlySpan<long> shape, bool allowDynamic = false) =>
        shape.Length == 3 && (shape[0] == 1 || allowDynamic && shape[0] < 0) &&
        (shape[2] == 6 && (shape[1] >= 0 || allowDynamic) ||
            shape[1] == RawChannels && (shape[2] >= 0 || allowDynamic) ||
            allowDynamic && (shape[1] < 0 || shape[2] < 0));

    private static InvalidDataException IncompatibleOutput() =>
        new("The model must return YOLO detection rows [1, N, 6] or raw COCO scores [1, 84, N].");

    internal static string[] ParseCustomLabels(string metadata)
    {
        try
        {
            if (JsonSerializer.Deserialize<string[]>(metadata) is { Length: > 0 } names &&
                names.All(name => !string.IsNullOrWhiteSpace(name) && name.Length <= 48 && !name.Any(char.IsControl)) &&
                names.Distinct(StringComparer.OrdinalIgnoreCase).Count() == names.Length)
                return names.Select(name => name.Trim().ToLowerInvariant()).ToArray();
        }
        catch (JsonException) { }
        throw new InvalidDataException("The trained detector has invalid class names.");
    }

    internal static IReadOnlyList<DetectionBox> ReadBoxes(ReadOnlySpan<float> values, ReadOnlySpan<long> shape,
        DetectionLetterbox letterbox, float confidence = 0.25f, string[]? labels = null)
    {
        if (!IsOutputShape(shape)) throw IncompatibleOutput();
        var boxes = new List<DetectionBox>();
        if (shape[2] == 6)
        {
            for (var offset = 0; offset < values.Length; offset += 6)
            {
                var score = values[offset + 4];
                if (!IsConfident(score, confidence)) continue;
                var classId = (int)values[offset + 5];
                if (labels is not null && (classId < 0 || classId >= labels.Length)) continue;
                if (letterbox.Unpad(values[offset], values[offset + 1], values[offset + 2], values[offset + 3]) is { } box)
                    boxes.Add(new DetectionBox(box.X, box.Y, box.Width, box.Height,
                        classId, score, labels is null ? ClassName(classId) : labels[classId]));
            }
            boxes.Sort((a, b) => b.Score.CompareTo(a.Score));
            return boxes;
        }

        var anchors = (int)shape[2];
        var candidates = new List<(DetectionBox Box, float Score)>(anchors);
        for (var index = 0; index < anchors; index++)
        {
            var best = 0;
            var bestScore = values[4 * anchors + index];
            for (var classId = 1; classId < RawChannels - 4; classId++)
            {
                var classScore = values[(4 + classId) * anchors + index];
                if (classScore > bestScore)
                {
                    best = classId;
                    bestScore = classScore;
                }
            }
            if (!IsConfident(bestScore, confidence)) continue;
            var x = values[index];
            var y = values[anchors + index];
            var halfWidth = values[2 * anchors + index] / 2;
            var halfHeight = values[3 * anchors + index] / 2;
            if (letterbox.Unpad(x - halfWidth, y - halfHeight, x + halfWidth, y + halfHeight) is { } box)
                candidates.Add((new DetectionBox(box.X, box.Y, box.Width, box.Height, best, bestScore, ClassName(best)), bestScore));
        }
        candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
        foreach (var (box, _) in candidates)
        {
            if (boxes.Any(kept => kept.ClassId == box.ClassId && Overlap(kept, box) > 0.5)) continue;
            boxes.Add(box);
            if (boxes.Count == MaximumDetections) break;
        }
        return boxes;
    }

    internal static string ClassName(int classId) =>
        classId >= 0 && classId < CocoNames.Length ? CocoNames[classId] : $"class {classId}";

    private static bool IsConfident(float score, float confidence) => float.IsFinite(score) && score >= confidence;

    private static double Overlap(DetectionBox a, DetectionBox b)
    {
        var width = Math.Max(0, Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X));
        var height = Math.Max(0, Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y));
        var intersection = width * height;
        return intersection / (a.Width * a.Height + b.Width * b.Height - intersection);
    }

    public void Dispose() => session.Dispose();
}
