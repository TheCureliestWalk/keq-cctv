using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace KeqCctv;

internal class Form : Window
{
    protected readonly StackPanel Fields = new() { Margin = new Thickness(20, 8, 20, 14) };
    protected readonly TextBlock Feedback = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel actions = new() { Margin = new Thickness(16, 10, 16, 12) };
    protected Brush Theme(string key) => (Brush)FindResource(key);

    protected Form(Window owner, string title)
    {
        Owner = owner;
        Title = title;
        Width = 600;
        MinWidth = 440;
        MaxHeight = Math.Max(390, SystemParameters.WorkArea.Height - 44);
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Theme("Canvas");
        Foreground = Theme("Text");
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13;
        ShowInTaskbar = false;

        var page = new DockPanel();
        var titleBar = new Border { Background = Theme("Panel"), Padding = new Thickness(20, 15, 20, 13),
            BorderBrush = Theme("Line"), BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new TextBlock { Text = title, FontSize = 23, FontWeight = FontWeights.SemiBold } };
        DockPanel.SetDock(titleBar, Dock.Top);
        page.Children.Add(titleBar);
        var footer = new Border { Background = Theme("Panel"), BorderBrush = Theme("Line"),
            BorderThickness = new Thickness(0, 1, 0, 0), Child = actions };
        DockPanel.SetDock(footer, Dock.Bottom);
        page.Children.Add(footer);
        page.Children.Add(new ScrollViewer { Content = Fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = page;
    }

    protected void Section(string title)
    {
        var heading = new TextBlock { Text = title, Foreground = Theme("Accent"),
            FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 3) };
        Fields.Children.Add(heading);
    }

    protected T Label<T>(string title, T control) where T : FrameworkElement
    {
        var label = new Label { Content = title, Target = control, Foreground = Theme("Mut"),
            Padding = new Thickness(0), Margin = new Thickness(0, 6, 0, 4) };
        control.Margin = new Thickness(0, 0, 0, 2);
        System.Windows.Automation.AutomationProperties.SetLabeledBy(control, label);
        Fields.Children.Add(label);
        Fields.Children.Add(control);
        return control;
    }

    protected TextBox Field(string title, string value = "") => Label(title, new TextBox { Text = value });

    protected Button Action(string title, Action perform, bool isDefault = false)
    {
        var button = new Button
        {
            Content = title, Margin = new Thickness(0, 6, 7, 0),
            HorizontalAlignment = HorizontalAlignment.Left, IsDefault = isDefault
        };
        if (isDefault) button.Style = (Style)FindResource("Primary");
        button.Click += (_, _) => perform();
        return button;
    }

    protected void Footer(string title, Action perform)
    {
        Feedback.Foreground = Theme("Mut");
        Feedback.Margin = new Thickness(3, 0, 3, 3);
        actions.Children.Add(Feedback);
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(new Button { Content = "Cancel", IsCancel = true, Style = (Style)FindResource("Quiet"),
            Margin = new Thickness(0, 6, 7, 0) });
        var apply = Action(title, perform, true);
        apply.Margin = new Thickness(0, 6, 0, 0);
        row.Children.Add(apply);
        actions.Children.Add(row);
    }
}

internal sealed class CameraForm : Form
{
    private readonly TextBox name, url, address, username, source, delay;
    private readonly PasswordBox password;
    private readonly CheckBox record;
    private readonly ComboBox profiles;
    private readonly Button discover;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Guid id;
    private readonly bool existing;
    private readonly Camera? previous;
    private bool probing;
    private int? recorderChannel;
    private IReadOnlyList<DeviceProfile> found = [];
    private Uri? media;
    private string testedHost = "";
    public Camera? Result { get; private set; }

    public CameraForm(Window owner, Camera? camera, string? recorderPassword = null, string suggestedSource = "")
        : base(owner, recorderPassword is not null ? "Connect recorder" : camera is null ? "Add camera" : "Edit camera")
    {
        existing = camera is not null;
        previous = camera;
        recorderChannel = camera?.RecorderChannel;
        id = camera?.Id ?? Guid.NewGuid();
        Section("Video source");
        ComboBox? channel = null;
        ComboBox? quality = null;
        if (recorderPassword is not null)
        {
            channel = Label("Recorder _channel", new ComboBox
            {
                ItemsSource = Enumerable.Range(1, DefaultRecorder.ChannelCount), SelectedIndex = 0
            });
            quality = Label("_Stream quality", new ComboBox
            {
                ItemsSource = new[] { "Main stream", "Sub stream" }, SelectedIndex = 0
            });
        }
        name = Field("_Camera name", camera?.Name ?? "");
        url = Field("_RTSP URL", camera?.Stream ?? "");
        url.ToolTip = "Use the separate username and password fields.";
        Section("Connection");
        address = Field("_ONVIF host or device service URL (optional)",
            camera?.Onvif ?? (recorderPassword is null ? "" : DefaultRecorder.Host));
        username = Field("_Username", camera?.Username ?? (recorderPassword is null ? "" : DefaultRecorder.Username));
        password = Label("_Password", new PasswordBox { Password = camera?.Password ?? recorderPassword ?? "" });
        discover = Action("Inspect ONVIF device", () => _ = Discover());
        Fields.Children.Add(discover);
        profiles = Label("ONVIF _stream profile", new ComboBox { DisplayMemberPath = "Name", IsEnabled = false });
        profiles.SelectionChanged += (_, _) => { if (profiles.SelectedItem is DeviceProfile result) _ = SelectProfile(result); };
        source = Field("ONVIF event source _token (optional)", camera?.SourceToken ?? "");
        source.ToolTip = "Use the channel's event source token when one recorder serves several cameras.";
        if (source.Text.Length == 0 && suggestedSource.Length > 0)
            Fields.Children.Add(Action("Use detected source token", () => source.Text = suggestedSource));
        Section("Recording and alignment");
        record = new CheckBox { Content = "_Record locally while Keq CCTV is running", IsChecked = camera?.Record ?? false,
            Foreground = Foreground, Margin = new Thickness(0, 3, 0, 4) };
        Fields.Children.Add(record);
        delay = Field("Additional live delay in _ms (0-2000)", (camera?.DelayMs ?? 0).ToString(CultureInfo.InvariantCulture));

        if (channel is not null && quality is not null)
        {
            var generatedName = "";
            channel.SelectionChanged += (_, _) => ApplyPreset();
            quality.SelectionChanged += (_, _) => ApplyPreset();
            ApplyPreset();

            void ApplyPreset()
            {
                if (channel.SelectedItem is not int selectedChannel) return;
                recorderChannel = selectedChannel;
                var nextName = $"Channel {selectedChannel}";
                if (string.IsNullOrWhiteSpace(name.Text) || name.Text == generatedName) name.Text = nextName;
                generatedName = nextName;
                url.Text = DefaultRecorder.StreamUrl(selectedChannel, quality.SelectedIndex == 1);
                source.Clear();
            }
        }
        Footer("Save camera", Save);
        if (recorderPassword is not null)
        {
            Feedback.Text = recorderPassword.Length == 0
                ? "Enter the password and choose a channel. For events, inspect the device and choose its ONVIF profile."
                : "Choose a channel. For events, inspect the device and choose its ONVIF profile.";
            Loaded += (_, _) =>
            {
                if (password.Password.Length != 0) channel?.Focus();
            };
        }
        var storedPassword = camera?.Password ?? recorderPassword;
        address.TextChanged += InvalidateConnection;
        username.TextChanged += InvalidateConnection;
        password.PasswordChanged += (_, _) => ClearProfiles();
        Closed += (_, _) => lifetime.Cancel();

        void InvalidateConnection(object sender, TextChangedEventArgs args)
        {
            if (!string.IsNullOrEmpty(storedPassword) && password.Password == storedPassword) password.Clear();
            ClearProfiles();
        }
    }

    private void ClearProfiles()
    {
        media = null;
        profiles.ItemsSource = null;
        profiles.IsEnabled = false;
    }

    private void SetConnectionEnabled(bool enabled)
    {
        address.IsEnabled = username.IsEnabled = password.IsEnabled = enabled;
        discover.IsEnabled = enabled;
    }

    private async Task Discover()
    {
        if (probing) return;
        probing = true;
        SetConnectionEnabled(false);
        ClearProfiles();
        Feedback.Text = "Reading device capabilities…";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            if (string.IsNullOrWhiteSpace(address.Text)) throw new ArgumentException("Enter the recorder or camera host first.");
            testedHost = Onvif.DeviceUrl(address.Text.Trim());
            var proposed = AccessKey.Create(new Uri(testedHost), username.Text.Trim(), password.Password);
            var original = previous is null ? null : AccessKey.Onvif(previous);
            if (original is not null && proposed is not null && original != proposed && original.Host == proposed.Host &&
                DeviceAccess.Shared.Status(original) is not null)
                throw new ArgumentException("Save the changed credentials, then click Test recorder.");
            using var client = new Onvif(testedHost, username.Text.Trim(), password.Password);
            var device = await client.Inspect(timeout.Token);
            media = device.Media;
            found = media is null ? [] : await client.Profiles(media, timeout.Token);
            profiles.ItemsSource = found;
            profiles.IsEnabled = found.Count > 0;
            Feedback.Text = $"{device.Model} · {found.Count} stream profiles · " +
                (device.Events is null ? "events not advertised" : "events advertised") +
                (device.Replay ? " · replay service advertised" : "");
        }
        catch (Exception e) when (e is IOException or HttpRequestException or ArgumentException or OperationCanceledException or System.Xml.XmlException)
        { Feedback.Text = Friendly(e); }
        finally { probing = false; SetConnectionEnabled(true); }
    }

    private async Task SelectProfile(DeviceProfile profile)
    {
        if (media is null || probing) return;
        probing = true;
        profiles.IsEnabled = false;
        SetConnectionEnabled(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var client = new Onvif(testedHost, username.Text.Trim(), password.Password);
            var selected = await client.Stream(media, profile, timeout.Token);
            url.Text = selected.Stream;
            source.Text = selected.SourceToken;
            if (Recorder.AdvertisedChannel(new Uri(selected.Stream), new Uri(testedHost).Host) is int channel)
                recorderChannel = channel;
            if (!existing && string.IsNullOrWhiteSpace(name.Text)) name.Text = selected.Name;
            Feedback.Text = "RTSP URL loaded. Save to start the stream.";
        }
        catch (Exception e) when (e is IOException or HttpRequestException or ArgumentException or OperationCanceledException or System.Xml.XmlException)
        { Feedback.Text = Friendly(e); }
        finally { probing = false; profiles.IsEnabled = media is not null; SetConnectionEnabled(true); }
    }

    private void Save()
    {
        if (probing) return;
        var stream = DeviceAddress.Parse(url.Text.Trim(), "rtsp", "rtsps");
        if (string.IsNullOrWhiteSpace(name.Text) || stream is null)
        { Feedback.Text = "Enter a camera name and a valid RTSP URL."; return; }
        if (!int.TryParse(delay.Text, out var milliseconds) || milliseconds is < 0 or > 2000)
        { Feedback.Text = "Enter a delay from 0 to 2000 milliseconds."; return; }
        try
        {
            var device = string.IsNullOrWhiteSpace(address.Text) ? "" : Onvif.DeviceUrl(address.Text.Trim());
            var selected = new Camera(id, name.Text.Trim(), stream.AbsoluteUri, device, username.Text.Trim(), password.Password,
                source.Text.Trim(), record.IsChecked == true, milliseconds, recorderChannel);
            if (previous is not null && selected.SourceToken == previous.SourceToken &&
                (Recorder.Channel(selected) != Recorder.Channel(previous) || !device.Equals(previous.Onvif, StringComparison.OrdinalIgnoreCase)))
                selected = selected with { SourceToken = "" };
            Result = selected;
            DialogResult = true;
        }
        catch (ArgumentException e) { Feedback.Text = e.Message; }
    }

    private static string Friendly(Exception e) => e switch
    {
        OperationCanceledException => "Device lookup timed out. Check the host and ONVIF service port.",
        HttpRequestException => "Could not reach the ONVIF service. Check the address and network connection.",
        System.Xml.XmlException => "The endpoint returned an unreadable ONVIF response.",
        _ => e.Message
    };
}

internal sealed class SettingsForm : Form
{
    public string Ffmpeg { get; private set; } = "";
    public string Archive { get; private set; } = "";
    public StoragePolicy Quota { get; private set; } = new();
    public int RecorderOffset { get; private set; }

    public SettingsForm(Window owner, Settings settings) : base(owner, "Settings")
    {
        Section("Video engine");
        var ffmpeg = Field("_FFmpeg executable (optional if on PATH)", settings.Ffmpeg);
        Fields.Children.Add(Action("Browse for FFmpeg", () =>
        {
            var picker = new OpenFileDialog { Filter = "FFmpeg executable|ffmpeg.exe", CheckFileExists = true };
            if (picker.ShowDialog(this) == true) ffmpeg.Text = picker.FileName;
        }));
        Section("Local recordings");
        var archive = Field("_Archive folder", settings.Archive);
        Fields.Children.Add(Action("Choose archive folder", () =>
        {
            var picker = new OpenFolderDialog();
            if (picker.ShowDialog(this) == true) archive.Text = picker.FolderName;
        }));
        var max = Field("_Archive limit in GiB (1–20000)", settings.Storage.LimitGiB.ToString(CultureInfo.InvariantCulture));
        var retention = Field("Automatic _deletion after days (0 keeps recordings)", settings.Storage.KeepDays.ToString(CultureInfo.InvariantCulture));
        var usage = new TextBlock { Text = "Reading archive usage…", Foreground = Theme("Mut"), Margin = new Thickness(0, 8, 0, 0) };
        Fields.Children.Add(usage);
        async Task Measure()
        {
            var location = archive.Text.Trim();
            if (!Path.IsPathFullyQualified(location)) return;
            var budget = await Task.Run(() => new ArchiveStorage(location, settings.Storage).Inspect());
            usage.Text = budget.Usage + (budget.Free is long free
                ? FormattableString.Invariant($" · {free / (double)StoragePolicy.GiB:F1} GiB free · 2 GiB reserved")
                : " · Free space unavailable");
        }
        Fields.Children.Add(Action("Check archive space", () => _ = Measure()));
        Loaded += (_, _) => _ = Measure();
        if (settings.Storage.KeepDays > 0 && !settings.Storage.EndBasedRetentionConfirmed)
            Fields.Children.Add(new TextBlock { Text = "Confirm the new recording-end date rule to resume automatic deletion.",
                TextWrapping = TextWrapping.Wrap, Foreground = Theme("Accent"), Margin = new Thickness(0, 6, 0, 0) });
        Section("Recorder playback");
        var clock = Field("Recorder _UTC offset in minutes (for example 420 for +07:00)",
            settings.RecorderOffsetMinutes.ToString(CultureInfo.InvariantCulture));
        var checkingRetention = false;
        Footer("Save settings", async () =>
        {
            if (checkingRetention) return;
            var engine = ffmpeg.Text.Trim();
            var location = archive.Text.Trim();
            if (engine.Length > 0 && (!Path.IsPathFullyQualified(engine) ||
                !string.Equals(Path.GetFileName(engine), "ffmpeg.exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(engine)))
            { Feedback.Text = "Choose an existing ffmpeg.exe."; return; }
            if (!Path.IsPathFullyQualified(location))
            { Feedback.Text = "Choose an absolute archive folder."; return; }
            try { Directory.CreateDirectory(location); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { Feedback.Text = "The archive folder could not be opened."; return; }
            if (!int.TryParse(max.Text, out var limit) || limit is < 1 or > 20000)
            { Feedback.Text = "Enter an archive limit between 1 and 20,000 GiB."; return; }
            if (!int.TryParse(retention.Text, out var days) || days is < 0 or > 3650)
            { Feedback.Text = "Enter 0 to keep recordings, or 1 to 3650 days."; return; }
            if (!int.TryParse(clock.Text, out var offset) || offset is < -840 or > 840)
            { Feedback.Text = "Enter a UTC offset between -840 and 840 minutes."; return; }
            if (days > 0 && (days != settings.Storage.KeepDays || !settings.Storage.EndBasedRetentionConfirmed ||
                !location.Equals(settings.Archive, StringComparison.OrdinalIgnoreCase)))
            {
                RetentionPreview pending;
                checkingRetention = true;
                Feedback.Text = "Calculating recordings past the retention date…";
                try
                {
                    pending = await Task.Run(() => new ArchiveStorage(location, new StoragePolicy(limit)).PreviewRetention(days));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    Feedback.Text = "Retention preview failed. Check the archive folder.";
                    return;
                }
                finally { checkingRetention = false; }
                if (!IsVisible) return;
                var size = FormattableString.Invariant($"{pending.Bytes / (double)(1 << 20):F1} MiB");
                if (MessageBox.Show(this,
                    $"Delete closed Keq CCTV recordings whose recording end is more than {days} days old? " +
                    $"Currently eligible: {pending.Count} segments ({size}). Imported clips and active playback are kept.",
                    "Enable automatic deletion", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                    MessageBoxResult.No) != MessageBoxResult.Yes)
                {
                    Feedback.Text = "The retention change was not applied.";
                    return;
                }
            }
            Quota = new StoragePolicy(limit, days, days > 0);
            RecorderOffset = offset;
            Ffmpeg = engine; Archive = location; DialogResult = true;
        });
    }
}

internal sealed class ImportForm : Form
{
    public string Video { get; private set; } = "";
    public DateTimeOffset Start { get; private set; }

    public ImportForm(Window owner, string camera, DateTimeOffset at) : base(owner, $"Import clip · {camera}")
    {
        Section("Recording");
        var path = Field("_Video file");
        Fields.Children.Add(Action("Browse for video", () =>
        {
            var picker = new OpenFileDialog
            {
                Filter = "Video files|*.mp4;*.mkv;*.avi;*.mov;*.dav;*.ts;*.asf|All files|*.*",
                CheckFileExists = true
            };
            if (picker.ShowDialog(this) == true) path.Text = picker.FileName;
        }));
        const string format = "yyyy-MM-dd HH:mm:ss zzz";
        var start = Field("_Clip start time and UTC offset", at.ToLocalTime().ToString(format));
        Footer("Import clip", () =>
        {
            if (!File.Exists(path.Text.Trim()) || !Path.IsPathFullyQualified(path.Text.Trim()))
            { Feedback.Text = "Choose an existing video file."; return; }
            if (!DateTimeOffset.TryParseExact(start.Text.Trim(), format, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var timestamp))
            { Feedback.Text = "Use the date, time and UTC offset shown above."; return; }
            Video = path.Text.Trim(); Start = timestamp; DialogResult = true;
        });
    }
}
