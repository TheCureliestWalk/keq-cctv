using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace KeqCctv;

internal sealed record TrainingBox(string Label, double X, double Y, double Width, double Height)
{
    public bool IsValid => !string.IsNullOrWhiteSpace(Label) && Label.Length <= 48 && !Label.Any(char.IsControl) &&
        X >= 0 && Y >= 0 && Width > 0 && Height > 0 && X + Width <= 1.000000001 && Y + Height <= 1.000000001;

    public string ToYolo(int classId) => FormattableString.Invariant(
        $"{classId} {X + Width / 2:0.########} {Y + Height / 2:0.########} {Width:0.########} {Height:0.########}");
}

internal sealed record TrainingImage(Guid Id, string Camera, DateTimeOffset CapturedAt, bool Reviewed)
{
    public string Caption => $"{CapturedAt.ToLocalTime():dd MMM HH:mm:ss}  {Camera}  {(Reviewed ? "Reviewed" : "Draft")}";
}

internal sealed record TrainingOptions(string Python = "", string Checkpoint = "yolo26n.pt", int Epochs = 25,
    int ImageSize = 640, string Device = "cpu");

internal sealed class TrainingDataset
{
    private readonly string root;
    private string Database => Path.Combine(root, "training.db");
    private string Images => Path.Combine(root, "images");
    public string ModelDirectory => Path.Combine(root, "models");

    public TrainingDataset(string root)
    {
        this.root = root;
        Directory.CreateDirectory(Images);
        using var db = ConfigStore.Open(Database);
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS training_images (
                id TEXT PRIMARY KEY, camera TEXT NOT NULL, captured_at TEXT NOT NULL,
                reviewed INTEGER NOT NULL DEFAULT 0, boxes TEXT NOT NULL DEFAULT '[]'
            );
            """;
        command.ExecuteNonQuery();
    }

    public string ImagePath(Guid id) => Path.Combine(Images, id.ToString("N") + ".png");

    public TrainingImage Capture(string camera, Action<Stream> encode)
    {
        var image = new TrainingImage(Guid.NewGuid(), camera, DateTimeOffset.UtcNow, false);
        var file = ImagePath(image.Id);
        try
        {
            using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write)) encode(output);
            using var db = ConfigStore.Open(Database);
            using var command = db.CreateCommand();
            command.CommandText = "INSERT INTO training_images (id,camera,captured_at) VALUES ($id,$camera,$time)";
            command.Parameters.AddWithValue("$id", image.Id);
            command.Parameters.AddWithValue("$camera", image.Camera);
            command.Parameters.AddWithValue("$time", image.CapturedAt.ToString("O"));
            command.ExecuteNonQuery();
            return image;
        }
        catch
        {
            File.Delete(file);
            throw;
        }
    }

    public List<TrainingImage> List()
    {
        using var db = ConfigStore.Open(Database);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT id,camera,captured_at,reviewed FROM training_images ORDER BY captured_at DESC,id";
        using var reader = command.ExecuteReader();
        var result = new List<TrainingImage>();
        while (reader.Read())
            result.Add(new TrainingImage(reader.GetGuid(0), reader.GetString(1), DateTimeOffset.Parse(reader.GetString(2),
                CultureInfo.InvariantCulture), reader.GetBoolean(3)));
        return result;
    }

    public TrainingBox[] ReadBoxes(Guid id)
    {
        using var db = ConfigStore.Open(Database);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT boxes FROM training_images WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar() is string boxes ? ParseBoxes(boxes) : [];
    }

    public void SaveBoxes(Guid id, IReadOnlyList<TrainingBox> boxes, bool reviewed)
    {
        if (boxes.Any(box => !box.IsValid)) throw new InvalidDataException("Each box needs a valid class and image bounds.");
        using var db = ConfigStore.Open(Database);
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE training_images SET boxes=$boxes,reviewed=$reviewed WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$boxes", JsonSerializer.Serialize(boxes));
        command.Parameters.AddWithValue("$reviewed", reviewed ? 1 : 0);
        if (command.ExecuteNonQuery() != 1) throw new IOException("The training image is missing.");
    }

    public TrainingOptions ReadOptions()
    {
        using var db = ConfigStore.Open(Database);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key='trainer'";
        return command.ExecuteScalar() is string value ? JsonSerializer.Deserialize<TrainingOptions>(value) ?? new() : new();
    }

    public void SaveOptions(TrainingOptions options)
    {
        using var db = ConfigStore.Open(Database);
        using var command = db.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO settings (key,value) VALUES ('trainer',$value)";
        command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(options));
        command.ExecuteNonQuery();
    }

    public string Export(string destination, CancellationToken token)
    {
        var samples = List().Where(image => image.Reviewed).Select(image => (image.Id, Boxes: ReadBoxes(image.Id))).ToArray();
        var names = samples.SelectMany(sample => sample.Boxes.Select(box => box.Label))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (names.Length == 0) throw new InvalidDataException("Review and label images before training.");
        var classes = names.Select((name, index) => (name, index)).ToDictionary(item => item.name, item => item.index);
        var membership = samples.Select(sample => sample.Boxes.Select(box => classes[box.Label]).Distinct().ToArray()).ToArray();
        var remaining = classes.Values.Select(id => membership.Count(set => set.Contains(id))).ToArray();
        var validation = new HashSet<int>();
        var covered = new HashSet<int>();
        for (var id = 0; id < names.Length; id++)
        {
            if (covered.Contains(id)) continue;
            var candidate = Array.FindIndex(membership, set => set.Contains(id) && set.All(member => remaining[member] > 1));
            if (candidate < 0) throw new InvalidDataException($"Add more reviewed images of '{names[id]}' for separate training and validation.");
            AddValidation(candidate);
        }
        for (var i = 0; i < samples.Length && validation.Count < samples.Length / 5; i++)
            if (!validation.Contains(i) && membership[i].All(id => remaining[id] > 1)) AddValidation(i);

        foreach (var part in new[] { "train", "val" })
        {
            Directory.CreateDirectory(Path.Combine(destination, "images", part));
            Directory.CreateDirectory(Path.Combine(destination, "labels", part));
        }
        for (var i = 0; i < samples.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var (id, boxes) = samples[i];
            var part = validation.Contains(i) ? "val" : "train";
            var name = id.ToString("N");
            File.Copy(ImagePath(id), Path.Combine(destination, "images", part, name + ".png"));
            File.WriteAllLines(Path.Combine(destination, "labels", part, name + ".txt"),
                boxes.Select(box => box.ToYolo(classes[box.Label])));
        }
        var config = Path.Combine(destination, "dataset.yaml");
        File.WriteAllText(config, JsonSerializer.Serialize(new { path = destination, train = "images/train", val = "images/val", names }));
        return config;

        void AddValidation(int index)
        {
            validation.Add(index);
            foreach (var member in membership[index])
            {
                remaining[member]--;
                covered.Add(member);
            }
        }
    }

    private static TrainingBox[] ParseBoxes(string value) => JsonSerializer.Deserialize<TrainingBox[]>(value) ?? [];
}
