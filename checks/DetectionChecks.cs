using System.Diagnostics;
using KeqCctv;

internal static class DetectionChecks
{
    public static void Run(Action<bool, string> check)
    {
        var area = new VideoFrameArea(80, 0, 480, 360);
        var letterbox = new DetectionLetterbox(area, 640, 640);
        float[] endToEnd = [160, 200, 480, 440, 0.8f, 0, 160, 200, 480, 440, 0.9f, 1,
            0, 0, 640, 79, 0.9f, 0, 160, 200, 480, 440, 0.1f, 0];
        var boxes = YoloPersonModel.ReadBoxes(endToEnd, [1, 4, 6], letterbox);
        check(boxes.Count == 2 && boxes[0] == new DetectionBox(0.3125, 0.25, 0.375, 0.5, 1, 0.9f, "bicycle") &&
            boxes[1] == new DetectionBox(0.3125, 0.25, 0.375, 0.5, 0, 0.8f),
            "YOLO end-to-end retains object classes, skips padding and low confidence, and maps boxes into the display frame");

        const int anchors = 4;
        var raw = new float[84 * anchors];
        raw[0] = raw[1] = raw[2] = raw[3] = 320;
        raw[anchors] = raw[anchors + 1] = raw[anchors + 2] = raw[anchors + 3] = 320;
        raw[2 * anchors] = raw[2 * anchors + 1] = raw[2 * anchors + 2] = raw[2 * anchors + 3] = 320;
        raw[3 * anchors] = raw[3 * anchors + 1] = raw[3 * anchors + 2] = raw[3 * anchors + 3] = 240;
        raw[4 * anchors] = 0.9f;
        raw[4 * anchors + 1] = 0.8f;
        raw[4 * anchors + 2] = 0.6f;
        raw[5 * anchors + 2] = 0.7f;
        raw[6 * anchors + 2] = 0.95f;
        raw[4 * anchors + 3] = 0.1f;
        boxes = YoloPersonModel.ReadBoxes(raw, [1, 84, anchors], letterbox);
        check(boxes.Count == 2 && boxes[0] == new DetectionBox(0.3125, 0.25, 0.375, 0.5, 2, 0.95f, "car") &&
            boxes[1] == new DetectionBox(0.3125, 0.25, 0.375, 0.5, 0, 0.9f),
            "YOLO raw output reads both box coordinates and the best COCO class score and suppresses same-class overlap");

        var frame = new byte[MediaEngine.Stride * MediaEngine.Height];
        for (var offset = 0; offset < frame.Length; offset += 3)
        {
            frame[offset] = 32;
            frame[offset + 1] = 64;
            frame[offset + 2] = 128;
        }
        var rgb = new float[3 * 640 * 640];
        letterbox.Prepare(frame, rgb);
        const int plane = 640 * 640;
        check(Math.Abs(rgb[0] - 114f / 255) < 1e-6 &&
            Math.Abs(rgb[plane / 2] - 128f / 255) < 1e-6 &&
            Math.Abs(rgb[plane + plane / 2] - 64f / 255) < 1e-6 &&
            Math.Abs(rgb[2 * plane + plane / 2] - 32f / 255) < 1e-6,
            "YOLO input uses 114 letterbox padding and normalized planar RGB");

        check(MediaEngine.ParseVideoArea("[Parsed_showinfo_2 @ 000001] n:   1 pts: 9000 pts_time:0.1 fmt:yuv420p sar:1/1 s:480x360 i:P",
                out var frameIndex, out var parsedArea) && frameIndex == 1 && parsedArea == area,
            "video geometry uses the FFmpeg frame index and preserves pillarbox dimensions");

        CheckRfDetr(check);
        CheckTrackIds(check);
        CheckTraining(check);
    }

    private static void CheckTraining(Action<bool, string> check)
    {
        var root = Directory.CreateTempSubdirectory("KeqCctv-TrainingChecks-");
        try
        {
            var database = Path.Combine(root.FullName, "settings.db");
            var ordinary = new Camera(Guid.NewGuid(), "Camera 1", "", "", "", "", "", false, 0);
            var restricted = ordinary with { Id = Guid.NewGuid(), Name = "Camera 2", AiDetection = false, AiTracking = false };
            ConfigStore.Save(database, Settings.Defaults with { Cameras = [ordinary, restricted] });
            var loaded = ConfigStore.Load(database).Cameras;
            check(loaded[0].AiDetection && loaded[0].AiTracking && !loaded[1].AiDetection && !loaded[1].AiTracking,
                "per-camera AI choices round trip through SQLite and older defaults stay enabled");

            var dataset = new TrainingDataset(Path.Combine(root.FullName, "training"));
            var box = new TrainingBox("forklift", .25, .25, .25, .25);
            var draft = dataset.Capture("Camera", output => output.WriteByte(0));
            dataset.SaveBoxes(draft.Id, [box], reviewed: false);
            for (var i = 0; i < 3; i++)
            {
                var image = dataset.Capture("Camera", output => output.WriteByte(0));
                dataset.SaveBoxes(image.Id, i == 2 ? [] : [box], reviewed: true);
            }
            var reopened = new TrainingDataset(Path.Combine(root.FullName, "training"));
            check(reopened.List().Count(image => image.Reviewed) == 3 && reopened.ReadBoxes(draft.Id).SequenceEqual([box]),
                "reviewed positives, negatives and saved drafts survive reopening the dataset");
            var destination = Path.Combine(root.FullName, "export");
            var config = reopened.Export(destination, default);
            var labels = Directory.GetFiles(Path.Combine(destination, "labels"), "*.txt", SearchOption.AllDirectories)
                .Select(File.ReadAllText).ToArray();
            check(File.ReadAllText(config).Contains("forklift", StringComparison.Ordinal) &&
                labels.Length == 3 && labels.Count(label => label.Trim() == "0 0.375 0.375 0.25 0.25") == 2 &&
                labels.Count(string.IsNullOrEmpty) == 1 && Directory.GetFiles(Path.Combine(destination, "images", "val")).Length == 1,
                "YOLO export uses normalized center boxes and separate validation, including negative samples and excluding drafts");
            var names = YoloPersonModel.ParseCustomLabels("[\"forklift\",\"car\"]");
            var letterbox = new DetectionLetterbox(new VideoFrameArea(0, 0, MediaEngine.Width, MediaEngine.Height), 640, 640);
            var detection = YoloPersonModel.ReadBoxes([10, 200, 180, 400, .99f, 0], [1, 1, 6], letterbox, labels: names).Single();
            check(detection.Label == "forklift" && (new Alarm(ordinary.Id, DateTimeOffset.UtcNow, "Entered", detection.Label)).DisplayKind == "Forklift entered",
                "custom class zero preserves its label through inference and the crossing event");
        }
        finally { root.Delete(recursive: true); }
    }

    private static void CheckTrackIds(Action<bool, string> check)
    {
        var tracker = new DetectionTrackIds();
        var tick = Stopwatch.Frequency / 4;
        DetectionBox Person(double x) => new(x, .3, .10, .16, Score: .9);
        DetectionBox Car(double x) => new(x, .3, .10, .16, 2, .9, "car");

        DetectionBox[] first = [Person(.20), Person(.45), Car(.20)];
        tracker.SetIds(first, tick);
        check(first.All(box => box.TrackId is > 0) && first.Select(box => box.TrackId).Distinct().Count() == 3,
            "a camera assigns distinct numeric IDs to people and cars, even when their boxes overlap");

        tracker.SetIds([Person(.29), Person(.36), Car(.20)], 2 * tick);
        DetectionBox[] crossing = [Person(.27), Car(.20), Person(.38)];
        var motion = new DetectionMotion[crossing.Length];
        tracker.SetIds(crossing, 3 * tick, motion);
        check(crossing[0].TrackId == first[1].TrackId && crossing[1].TrackId == first[2].TrackId &&
            crossing[2].TrackId == first[0].TrackId,
            "track IDs follow motion through a same-class crossing and stay separate across classes");
        var predicted = motion[2].At(crossing[2], tick / 2);
        check(Math.Abs(predicted.X - .425) < .00001 && predicted.TrackId == crossing[2].TrackId && crossing[2].X == .38,
            "display prediction follows a stable ID between detections without modifying the confirmed box");
        check(motion[2].At(crossing[2], -tick) == crossing[2] &&
              motion[2].At(crossing[2], Stopwatch.Frequency) == motion[2].At(crossing[2], 2 * Stopwatch.Frequency) &&
              Math.Abs(new DetectionMotion(10, -10).At(crossing[2], tick).X - .9) < .00001 &&
              new DetectionMotion(10, -10).At(crossing[2], tick).Y == 0,
            "display prediction is bounded in time and stays within the video image");

        tracker.SetIds([], 4 * tick);
        DetectionBox[] resumed = [Person(.56), Car(.20)];
        tracker.SetIds(resumed, 5 * tick);
        check(resumed[0].TrackId == first[0].TrackId && resumed[1].TrackId == first[2].TrackId,
            "track IDs survive brief occlusion");

        DetectionBox[] expired = [Person(.56)];
        tracker.SetIds(expired, 12 * tick);
        tracker.Reset();
        DetectionBox[] reconnected = [Person(.56)];
        tracker.SetIds(reconnected, 13 * tick);
        var otherCamera = new DetectionTrackIds();
        DetectionBox[] independent = [Person(.56)];
        otherCamera.SetIds(independent, 13 * tick);
        check(expired[0].TrackId > first[2].TrackId && reconnected[0].TrackId > expired[0].TrackId &&
            independent[0].TrackId == first[0].TrackId,
            "long gaps and reconnects retire tracks while each camera starts its own sequence");
    }

    private static void CheckRfDetr(Action<bool, string> check)
    {
        var area = new VideoFrameArea(80, 30, 480, 300);
        float[] coordinates = [0.5f, 0.5f, 0.5f, 0.5f, 0.0625f, 0.25f, 0.25f, 0.5f,
            0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f];
        var logits = new float[4 * 91];
        Array.Fill(logits, -10f);
        logits[0] = 20f;
        logits[1] = 2f;
        logits[91 + 3] = 1f;
        logits[2 * 91 + 90] = 3f;
        logits[3 * 91 + 1] = 0.2f;
        logits[3 * 91 + 12] = 15f;
        var boxes = RfDetrModel.ReadBoxes(coordinates, logits, area, 0.7);
        check(boxes.Count == 3 && boxes[0].ClassId == 79 && boxes[0].Label == "toothbrush" &&
            boxes[1].ClassId == 0 && boxes[1].Label == "person" &&
            Math.Abs(boxes[1].Score - 0.88079708) < 1e-6 && boxes[2].ClassId == 2 && boxes[2].Label == "car" &&
            Math.Abs(boxes[2].Score - 0.73105858) < 1e-6,
            "RF-DETR applies sigmoid, maps sparse COCO classes, and discards unused slots and low scores");
        check(boxes.Count == 3 && boxes[1].X == 0.3125 && Math.Abs(boxes[1].Y - 105d / 360) < 1e-8 &&
            boxes[1].Width == 0.375 && Math.Abs(boxes[1].Height - 150d / 360) < 1e-8 &&
            boxes[2].X == 0.125 && boxes[2].Width == 0.140625,
            "RF-DETR maps center-format boxes through the source area and clips against its edges");

        var frame = new byte[MediaEngine.Stride * MediaEngine.Height];
        var offset = area.Y * MediaEngine.Stride + area.X * 3;
        frame[offset] = 32;
        frame[offset + 1] = 64;
        frame[offset + 2] = 128;
        frame[offset + 3] = 64;
        frame[offset + 4] = 128;
        frame[offset + 5] = 255;
        Span<float> rgb = stackalloc float[3];
        RfDetrModel.Prepare(frame, new VideoFrameArea(area.X, area.Y, 2, 1), 1, 1, rgb);
        check(Math.Abs(rgb[0] - (191.5f / 255 - 0.485f) / 0.229f) < 1e-6 &&
            Math.Abs(rgb[1] - (96f / 255 - 0.456f) / 0.224f) < 1e-6 &&
            Math.Abs(rgb[2] - (48f / 255 - 0.406f) / 0.225f) < 1e-6,
            "RF-DETR resizes the source area using half-pixel bilinear sampling and ImageNet RGB normalization");
    }
}
