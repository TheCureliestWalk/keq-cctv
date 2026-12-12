using System.Buffers;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;

namespace KeqCctv;

internal sealed class RfDetrModel : IObjectDetectionModel
{
    private const int ImageSize = 384;
    private const int InputLength = 3 * ImageSize * ImageSize;
    private const int CocoSlots = 91;
    private const int MaximumDetections = 300;
    private const string ModelName = "RF-DETR Nano";
    private static readonly int[] CocoCategoryIds =
    [
        1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 14, 15, 16, 17, 18, 19, 20, 21,
        22, 23, 24, 25, 27, 28, 31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44,
        46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 59, 60, 61, 62, 63, 64, 65,
        67, 70, 72, 73, 74, 75, 76, 77, 78, 79, 80, 81, 82, 84, 85, 86, 87, 88, 89, 90
    ];
    private static readonly long[] InputShape = [1, 3, ImageSize, ImageSize];
    private static readonly string[] InputNames = ["input"];
    private static readonly string[] OutputNames = ["dets", "labels"];
    private readonly InferenceSession session;

    public RfDetrModel(string modelPath)
    {
        session = DetectionModels.OpenSession(modelPath, ModelName);
        try
        {
            if (session.InputMetadata.Count != 1 || !session.InputMetadata.TryGetValue(InputNames[0], out var image) ||
                !IsFloatTensor(image) || image.Dimensions is not [1 or < 0, 3, ImageSize, ImageSize])
                throw new InvalidDataException("RF-DETR Nano requires a float32 RGB input named input with shape [1, 3, 384, 384].");

            if (session.OutputMetadata.Count != 2 ||
                !session.OutputMetadata.TryGetValue(OutputNames[0], out var boxes) || !IsFloatTensor(boxes) ||
                !session.OutputMetadata.TryGetValue(OutputNames[1], out var logits) || !IsFloatTensor(logits) ||
                !IsOutputShape(Array.ConvertAll(boxes.Dimensions, Convert.ToInt64),
                    Array.ConvertAll(logits.Dimensions, Convert.ToInt64), allowDynamic: true))
                throw IncompatibleOutput();

            if (session.ModelMetadata.CustomMetadataMap.TryGetValue("rfdetr_inference", out var metadata))
                ValidateMetadata(metadata);
            _ = Run(default, default, CancellationToken.None, 0.25, validateOnly: true);
        }
        catch (Exception error)
        {
            session.Dispose();
            if (error is OnnxRuntimeException or ArgumentException or NotSupportedException)
                throw new InvalidDataException("The file could not run as a compatible RF-DETR Nano ONNX detection model.", error);
            throw;
        }
    }

    private static bool IsFloatTensor(NodeMetadata node) => node.IsTensor && node.ElementType == typeof(float);

    private static bool IsOutputShape(ReadOnlySpan<long> boxes, ReadOnlySpan<long> logits, bool allowDynamic = false) =>
        boxes.Length == 3 && logits.Length == 3 &&
        (boxes[0] == 1 || allowDynamic && boxes[0] < 0) && (logits[0] == 1 || allowDynamic && logits[0] < 0) &&
        (boxes[2] == 4 || allowDynamic && boxes[2] < 0) && (logits[2] == CocoSlots || allowDynamic && logits[2] < 0) &&
        (boxes[1] > 0 && boxes[1] == logits[1] || allowDynamic && (boxes[1] < 0 || logits[1] < 0));

    private static InvalidDataException IncompatibleOutput() =>
        new("Use an RF-DETR Nano COCO detection export with float32 outputs dets [1, N, 4] and labels [1, N, 91].");

    private static void ValidateMetadata(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var metadata = document.RootElement;
            if (metadata.GetProperty("task").GetString() != "detect" || metadata.GetProperty("format").GetString() != "onnx" ||
                metadata.TryGetProperty("variant", out var variant) && variant.GetString() is not (null or "rfdetr-nano") ||
                metadata.GetProperty("num_classes").GetInt32() != CocoSlots - 1)
                throw IncompatibleMetadata();

            var mapping = metadata.GetProperty("class_id_to_name");
            if (mapping.EnumerateObject().Count() != CocoCategoryIds.Length) throw IncompatibleMetadata();
            for (var classId = 0; classId < CocoCategoryIds.Length; classId++)
            {
                var slot = CocoCategoryIds[classId].ToString(CultureInfo.InvariantCulture);
                if (!mapping.TryGetProperty(slot, out var label) || label.GetString() != YoloPersonModel.ClassName(classId))
                    throw IncompatibleMetadata();
            }
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw IncompatibleMetadata(error);
        }
    }

    private static InvalidDataException IncompatibleMetadata(Exception? error = null) =>
        new("The RF-DETR model metadata must identify an RF-DETR Nano object detector with official sparse COCO classes.", error);

    public IReadOnlyList<DetectionBox> Detect(ReadOnlySpan<byte> bgr, VideoFrameArea source, CancellationToken token,
        double confidence = 0.25) => Run(bgr, source, token, confidence);

    private IReadOnlyList<DetectionBox> Run(ReadOnlySpan<byte> bgr, VideoFrameArea source, CancellationToken token,
        double confidence, bool validateOnly = false)
    {
        token.ThrowIfCancellationRequested();
        var buffer = ArrayPool<float>.Shared.Rent(InputLength);
        try
        {
            var input = buffer.AsMemory(0, InputLength);
            if (validateOnly)
                input.Span.Clear();
            else
                Prepare(bgr, source, ImageSize, ImageSize, input.Span);

            using var options = new RunOptions();
            using var cancellation = token.Register(() => options.Terminate = true);
            using var tensor = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, input, InputShape);
            using var outputs = session.Run(options, InputNames, [tensor], OutputNames);
            var boxes = outputs[0];
            var logits = outputs[1];
            if (!IsOutputShape(boxes.GetTensorTypeAndShape().Shape, logits.GetTensorTypeAndShape().Shape))
                throw IncompatibleOutput();
            return validateOnly ? Array.Empty<DetectionBox>() :
                ReadBoxes(boxes.GetTensorDataAsSpan<float>(), logits.GetTensorDataAsSpan<float>(), source, confidence);
        }
        finally { ArrayPool<float>.Shared.Return(buffer); }
    }

    internal static void Prepare(ReadOnlySpan<byte> bgr, VideoFrameArea source, int width, int height, Span<float> rgb)
    {
        DetectionImage.ResizeRgb(bgr, source, rgb, width, height, new VideoFrameArea(0, 0, width, height));
        var plane = width * height;
        for (var i = 0; i < plane; i++)
        {
            rgb[i] = (rgb[i] - 0.485f) / 0.229f;
            rgb[plane + i] = (rgb[plane + i] - 0.456f) / 0.224f;
            rgb[2 * plane + i] = (rgb[2 * plane + i] - 0.406f) / 0.225f;
        }
    }

    internal static IReadOnlyList<DetectionBox> ReadBoxes(ReadOnlySpan<float> coordinates, ReadOnlySpan<float> logits,
        VideoFrameArea source, double confidence)
    {
        if (coordinates.Length % 4 != 0 || logits.Length % CocoSlots != 0 || coordinates.Length / 4 != logits.Length / CocoSlots)
            throw IncompatibleOutput();

        var threshold = Math.Clamp(confidence, 0.05, 1);
        var boxes = new List<DetectionBox>();
        for (var query = 0; query < coordinates.Length / 4; query++)
        {
            var offset = query * 4;
            var x = coordinates[offset];
            var y = coordinates[offset + 1];
            var halfWidth = coordinates[offset + 2] / 2d;
            var halfHeight = coordinates[offset + 3] / 2d;
            if (DetectionImage.Project(source, x - halfWidth, y - halfHeight, x + halfWidth, y + halfHeight) is not { } box)
                continue;

            // Sparse COCO has no dedicated final background slot. Skip IDs absent from its label map.
            for (var classId = 0; classId < CocoCategoryIds.Length; classId++)
            {
                var logit = logits[query * CocoSlots + CocoCategoryIds[classId]];
                if (!float.IsFinite(logit)) continue;
                var score = 1 / (1 + Math.Exp(-Math.Clamp(logit, -88f, 88f)));
                if (score >= threshold)
                    boxes.Add(box with { ClassId = classId, Score = score, Label = YoloPersonModel.ClassName(classId) });
            }
        }

        boxes.Sort((a, b) => b.Score.CompareTo(a.Score));
        if (boxes.Count > MaximumDetections) boxes.RemoveRange(MaximumDetections, boxes.Count - MaximumDetections);
        return boxes;
    }

    public void Dispose() => session.Dispose();
}
