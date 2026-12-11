using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace KeqCctv;

internal static class DetectorTraining
{
    public static async Task<string> Run(TrainingDataset dataset, TrainingOptions options, Action<string> progress,
        CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(options.Python) || !File.Exists(options.Python))
            throw new InvalidDataException("Select the Python executable for an environment with Ultralytics, PyTorch and ONNX installed.");
        var trainer = Path.Combine(AppContext.BaseDirectory, "TrainDetector.py");
        if (!File.Exists(trainer)) throw new FileNotFoundException("The local training script is missing.");
        var scratch = Directory.CreateTempSubdirectory("KeqCctv-Training-");
        try
        {
            var config = dataset.Export(scratch.FullName, token);
            var output = Path.Combine(scratch.FullName, "detector.onnx");
            var start = new ProcessStartInfo(options.Python)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = scratch.FullName,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var value in new[] { "-u", trainer, config, output, options.Checkpoint,
                         options.Epochs.ToString(System.Globalization.CultureInfo.InvariantCulture),
                         options.ImageSize.ToString(System.Globalization.CultureInfo.InvariantCulture), options.Device })
                start.ArgumentList.Add(value);
            start.Environment["OMP_NUM_THREADS"] = "2";
            start.Environment["MKL_NUM_THREADS"] = "2";
            start.Environment["YOLO_AUTOINSTALL"] = "false";
            start.Environment["YOLO_CONFIG_DIR"] = Path.Combine(scratch.FullName, "ultralytics");
            token.ThrowIfCancellationRequested();
            using var process = Process.Start(start) ?? throw new IOException("Could not launch the training process.");
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException) { }
            var lastUpdate = 0L;
            var diagnostic = "";
            process.OutputDataReceived += (_, e) =>
            {
                var now = Environment.TickCount64;
                if (!string.IsNullOrWhiteSpace(e.Data) && now - Interlocked.Read(ref lastUpdate) >= 500)
                {
                    Interlocked.Exchange(ref lastUpdate, now);
                    progress(e.Data);
                }
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data)) diagnostic = e.Data;
            };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            try { await process.WaitForExitAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
                throw;
            }
            if (process.ExitCode != 0 || !File.Exists(output))
                throw new InvalidDataException($"Training failed (exit {process.ExitCode}). {diagnostic}");
            using (DetectionModels.Open(DetectionModelKind.Yolo26n, output)) { }
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(dataset.ModelDirectory);
            var model = Path.Combine(dataset.ModelDirectory, $"{Path.GetFileNameWithoutExtension(options.Checkpoint)}-{Guid.NewGuid():N}.onnx");
            File.Move(output, model);
            return model;
        }
        finally
        {
            try { scratch.Delete(recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
