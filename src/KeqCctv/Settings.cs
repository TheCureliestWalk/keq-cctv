using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace KeqCctv;

internal sealed record Camera(
    Guid Id, string Name, string Stream, string Onvif, string Username, string Password,
    string SourceToken, bool Record, int DelayMs, int? RecorderChannel = null);

internal sealed record Settings(string Ffmpeg, string Archive, List<Camera> Cameras,
    StoragePolicy? Quota = null, int RecorderOffsetMinutes = 420)
{
    public static string Home => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KeqCctv");
    [System.Text.Json.Serialization.JsonIgnore]
    public StoragePolicy Storage => Quota ?? new StoragePolicy();
    private static string Config => Path.Combine(Home, "settings.dpapi");
    public static Settings Defaults => new("", Path.Combine(Home, "Recordings"), []);

    public static Settings Load()
    {
        return LoadProtected<Settings>(Config) ?? Defaults;
    }

    public void Save() => SaveProtected(Config, this);

    internal static T? LoadProtected<T>(string path) where T : class
    {
        byte[] protectedBytes;
        try { protectedBytes = File.ReadAllBytes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        return JsonSerializer.Deserialize<T>(Protect(protectedBytes, false))
            ?? throw new InvalidDataException("The saved data is empty.");
    }

    internal static void SaveProtected<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, Protect(JsonSerializer.SerializeToUtf8Bytes(value), true));
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }

    private static byte[] Protect(byte[] bytes, bool encrypt)
    {
        var input = new Blob { Length = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) };
        var output = new Blob();
        try
        {
            Marshal.Copy(bytes, 0, input.Data, bytes.Length);
            var ok = encrypt
                ? CryptProtectData(ref input, null, 0, 0, 0, 1, out output)
                : CryptUnprotectData(ref input, 0, 0, 0, 0, 1, out output);
            if (!ok) throw new Win32Exception();
            var result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            Marshal.Copy(new byte[bytes.Length], 0, input.Data, bytes.Length);
            Marshal.FreeHGlobal(input.Data);
            if (output.Data != 0) LocalFree(output.Data);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Length; public nint Data; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description, nint entropy,
        nint reserved, nint prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, nint description, nint entropy,
        nint reserved, nint prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
}

internal static class DeviceAddress
{
    public static Uri? Parse(string text, params string[] schemes) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Host.Length > 0 &&
        schemes.Contains(uri.Scheme) && uri.Fragment.Length == 0 ? uri : null;

    public static string Stream(Camera camera)
    {
        var uri = new Uri(camera.Stream);
        if (uri.UserInfo.Length != 0 || camera.Username.Length == 0) return uri.AbsoluteUri;
        return new UriBuilder(uri)
        {
            UserName = Uri.EscapeDataString(camera.Username),
            Password = Uri.EscapeDataString(camera.Password)
        }.Uri.AbsoluteUri;
    }
}
internal static class DefaultRecorder
{
    public const string Host = "192.168.1.199";
    public const string Username = "admin";
    public const int ChannelCount = 8;

    public static string StreamUrl(int channel, bool useSubStream)
    {
        if (channel is < 1 or > ChannelCount) throw new ArgumentOutOfRangeException(nameof(channel));
        var subtype = useSubStream ? 1 : 0;
        return FormattableString.Invariant($"rtsp://{Host}:554/cam/realmonitor?channel={channel}&subtype={subtype}");
    }

    public static bool IsDefaultEndpoint(string onvif) =>
        string.Equals(onvif, Onvif.DeviceUrl(Host), StringComparison.OrdinalIgnoreCase);

    public static string SavedPassword(IEnumerable<Camera> cameras)
    {
        var endpoint = Onvif.DeviceUrl(Host);
        return cameras.FirstOrDefault(camera =>
            camera.Onvif.Equals(endpoint, StringComparison.Ordinal) &&
            camera.Username.Equals(Username, StringComparison.Ordinal) &&
            camera.Password.Length > 0)?.Password ?? "";
    }
}
