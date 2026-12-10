using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;

namespace KeqCctv;

internal static class CameraSnapshot
{
    public static string Save(BitmapSource frame, string documents, string cameraName, DateTimeOffset takenAt)
    {
        if (!Path.IsPathFullyQualified(documents)) throw new IOException("Windows Documents is unavailable.");

        var invalid = Path.GetInvalidFileNameChars();
        var folderName = string.Concat(cameraName.Select(character => invalid.Contains(character) ? '_' : character))
            .Trim().TrimEnd('.', ' ');
        if (folderName.Length == 0) folderName = "Camera";
        if (Regex.IsMatch(folderName, @"^(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[1-9¹²³])(?: *\.|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            folderName = "_" + folderName;

        var folder = Directory.CreateDirectory(Path.Combine(documents, "KeqCCTV", folderName)).FullName;
        var name = takenAt.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
        var pending = Path.Combine(folder, $"{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(frame));
                png.Save(output);
            }

            for (var number = 1; ; number++)
            {
                var suffix = number == 1 ? "" : "_" + number.ToString(CultureInfo.InvariantCulture);
                var target = Path.Combine(folder, name + suffix + ".png");
                try
                {
                    File.Move(pending, target);
                    return target;
                }
                catch (IOException) when (File.Exists(target)) { }
            }
        }
        finally { File.Delete(pending); }
    }
}
