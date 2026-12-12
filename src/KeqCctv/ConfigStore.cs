using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace KeqCctv;

internal static class ConfigStore
{
    private const string ProtectedPrefix = "dpapi:";
    static ConfigStore() => SQLitePCL.Batteries_V2.Init();

    private const string Schema = """
CREATE TABLE IF NOT EXISTS cameras (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    stream TEXT NOT NULL,
    onvif TEXT NOT NULL,
    username TEXT NOT NULL,
    password TEXT NOT NULL,
    source_token TEXT NOT NULL,
    record INTEGER NOT NULL,
    delay_ms INTEGER NOT NULL,
    recorder_channel INTEGER,
    main_stream TEXT NOT NULL,
    sub_stream TEXT NOT NULL,
    ordinal INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS settings (
    key TEXT PRIMARY KEY,
    value TEXT NOT NULL
);
""";

    public static Settings Load(string database)
    {
        using var connection = Open(database);
        var cameras = new List<Camera>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id, name, stream, onvif, username, password, source_token, record, delay_ms, recorder_channel, main_stream, sub_stream FROM cameras ORDER BY ordinal, id";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cameras.Add(new Camera(reader.GetGuid(0), reader.GetString(1), Unprotect(reader.GetString(2)),
                    Unprotect(reader.GetString(3)), Unprotect(reader.GetString(4)), Unprotect(reader.GetString(5)), reader.GetString(6),
                    reader.GetInt32(7) != 0, reader.GetInt32(8), reader.IsDBNull(9) ? null : reader.GetInt32(9),
                    Unprotect(reader.GetString(10)), Unprotect(reader.GetString(11))));
            }
        }
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT key, value FROM settings";
            using var reader = command.ExecuteReader();
            while (reader.Read()) values[reader.GetString(0)] = reader.GetString(1);
        }
        for (var i = 0; i < cameras.Count; i++)
        {
            var camera = cameras[i] with
            {
                AiDetection = BoolValue(values, CameraAiKey(cameras[i]), true),
                AiTracking = BoolValue(values, CameraTrackingKey(cameras[i]), true)
            };
            cameras[i] = camera;
            if (!values.TryGetValue(DoorwayKey(camera), out var text)) continue;
            try
            {
                if (JsonSerializer.Deserialize<Doorway>(text) is { } doorway)
                    cameras[i] = camera with
                    {
                        DetectionCrop = doorway.Crop is { IsValid: true } ? doorway.Crop : null,
                        Tripwire = doorway.Line is { IsValid: true } ? doorway.Line : null
                    };
            }
            catch (JsonException) { }
        }
        return new Settings(
            Value(values, "ffmpeg", ""),
            Value(values, "archive", Path.Combine(Settings.Home, "Recordings")),
            cameras,
            new StoragePolicy(
                IntValue(values, "limit_gib", 50),
                IntValue(values, "keep_days", 0),
                BoolValue(values, "retention_confirmed", false)),
            IntValue(values, "recorder_offset", 420),
            BoolValue(values, "ai_enabled", false),
            Value(values, "ai_model", ""),
            IntValue(values, "ai_fps", 3),
            DoubleValue(values, "ai_confidence", 0.5),
            Value(values, "ai_detector", "") == nameof(DetectionModelKind.RfDetr)
                ? DetectionModelKind.RfDetr : DetectionModelKind.Yolo26n,
            Value(values, "rfdetr_model", ""),
            BoolValue(values, "person_tracking", false),
            Value(values, "tracking_method", "") switch
            {
                nameof(TrackingMethod.Sort) => TrackingMethod.Sort,
                nameof(TrackingMethod.DeepSort) => TrackingMethod.DeepSort,
                _ => TrackingMethod.ByteTrack
            });
    }

    public static void Save(string database, Settings settings)
    {
        var directory = Path.GetDirectoryName(database);
        if (directory is not null) Directory.CreateDirectory(directory);
        using var connection = Open(database);
        using var transaction = connection.BeginTransaction();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM cameras; DELETE FROM settings;";
            command.ExecuteNonQuery();
            foreach (var camera in settings.Cameras)
            {
                command.CommandText = "INSERT INTO cameras (id, name, stream, onvif, username, password, source_token, record, delay_ms, recorder_channel, main_stream, sub_stream, ordinal) VALUES ($id, $name, $stream, $onvif, $username, $password, $token, $record, $delay, $channel, $main, $sub, $ordinal);";
                command.Parameters.AddWithValue("$id", camera.Id);
                command.Parameters.AddWithValue("$name", camera.Name);
                command.Parameters.AddWithValue("$stream", Protect(camera.Stream));
                command.Parameters.AddWithValue("$onvif", Protect(camera.Onvif));
                command.Parameters.AddWithValue("$username", Protect(camera.Username));
                command.Parameters.AddWithValue("$password", Protect(camera.Password));
                command.Parameters.AddWithValue("$token", camera.SourceToken);
                command.Parameters.AddWithValue("$record", (int)(camera.Record ? 1 : 0));
                command.Parameters.AddWithValue("$delay", camera.DelayMs);
                command.Parameters.AddWithValue("$channel", (object?)camera.RecorderChannel ?? DBNull.Value);
                command.Parameters.AddWithValue("$main", Protect(camera.MainStream));
                command.Parameters.AddWithValue("$sub", Protect(camera.SubStream));
                command.Parameters.AddWithValue("$ordinal", settings.Cameras.IndexOf(camera));
                command.ExecuteNonQuery();
                command.Parameters.Clear();
            }
            var quota = settings.Storage;
            Add(setting: "ffmpeg", value: settings.Ffmpeg);
            Add(setting: "archive", value: settings.Archive);
            Add(setting: "limit_gib", value: quota.LimitGiB);
            Add(setting: "keep_days", value: quota.KeepDays);
            Add(setting: "retention_confirmed", value: quota.EndBasedRetentionConfirmed ? 1 : 0);
            Add(setting: "recorder_offset", value: settings.RecorderOffsetMinutes);
            Add(setting: "ai_enabled", value: settings.AiEnabled ? 1 : 0);
            Add(setting: "ai_model", value: settings.AiModel);
            Add(setting: "ai_fps", value: settings.AiFramesPerSecond);
            Add(setting: "ai_confidence", value: settings.AiConfidence.ToString("0.0#", CultureInfo.InvariantCulture));
            Add(setting: "ai_detector", value: settings.AiDetector.ToString());
            Add(setting: "rfdetr_model", value: settings.RfDetrModel);
            Add(setting: "person_tracking", value: settings.PersonTracking ? 1 : 0);
            Add(setting: "tracking_method", value: settings.TrailMethod.ToString());
            foreach (var camera in settings.Cameras)
            {
                if (!camera.AiDetection) Add(CameraAiKey(camera), 0);
                if (!camera.AiTracking) Add(CameraTrackingKey(camera), 0);
                if (camera.DetectionCrop is not null || camera.Tripwire is not null)
                    Add(DoorwayKey(camera), JsonSerializer.Serialize(new Doorway(camera.DetectionCrop, camera.Tripwire)));
            }
            transaction.Commit();

            void Add(string setting, object? value)
            {
                command.CommandText = "INSERT INTO settings (key, value) VALUES ($key, $value);";
                command.Parameters.AddWithValue("$key", setting);
                command.Parameters.AddWithValue("$value", value);
                command.ExecuteNonQuery();
                command.Parameters.Clear();
            }
        }
    }

    public static SqliteConnection Open(string database)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA secure_delete = ON;" + Schema;
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private sealed record Doorway(DetectionRegion? Crop, TripwireLine? Line);
    private static string Protect(string value) => value.Length == 0 ? value :
        ProtectedPrefix + Convert.ToBase64String(Settings.Protect(Encoding.UTF8.GetBytes(value), encrypt: true));

    private static string Unprotect(string value)
    {
        if (!value.StartsWith(ProtectedPrefix, StringComparison.Ordinal)) return value;
        try
        {
            var bytes = Convert.FromBase64String(value[ProtectedPrefix.Length..]);
            return Encoding.UTF8.GetString(Settings.Protect(bytes, encrypt: false));
        }
        catch (FormatException error)
        {
            throw new InvalidDataException("A protected camera setting is invalid.", error);
        }
    }

    private static string DoorwayKey(Camera camera) => $"doorway:{camera.Id:N}";
    private static string CameraAiKey(Camera camera) => $"camera_ai:{camera.Id:N}";
    private static string CameraTrackingKey(Camera camera) => $"camera_tracking:{camera.Id:N}";

    private static string Value(Dictionary<string, string> values, string key, string fallback) =>
        values.TryGetValue(key, out var value) ? value : fallback;

    private static int IntValue(Dictionary<string, string> values, string key, int fallback) =>
        values.TryGetValue(key, out var value) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed : fallback;

    private static bool BoolValue(Dictionary<string, string> values, string key, bool fallback) =>
        IntValue(values, key, fallback ? 1 : 0) != 0;

    private static double DoubleValue(Dictionary<string, string> values, string key, double fallback) =>
        values.TryGetValue(key, out var value) && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed : fallback;
}
