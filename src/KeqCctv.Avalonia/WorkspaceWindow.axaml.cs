using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;

namespace KeqCctv.Desktop;

public sealed partial class WorkspaceWindow : Window
{
    private const int DisplayHoldMs = 125;
    private sealed record EventEntry(Alarm Alarm, string Camera);
    private sealed record TileState(Camera Camera, CameraTile View);
    private sealed record TrackDay(IReadOnlyList<Clip> Local, IReadOnlyList<Clip> Remote, string? Error);

    private readonly bool demo;
    private readonly Settings settings;
    private readonly Archive archive;
    private readonly string? engine;
    private readonly PlaybackClock clock = new();
    private readonly RecordingCoverage coverage = new();
    private readonly DispatcherTimer render = new() { Interval = TimeSpan.FromMilliseconds(65) };
    private readonly DispatcherTimer seek = new() { Interval = TimeSpan.FromMilliseconds(175) };
    private readonly List<TileState> tiles = [];
    private readonly Dictionary<Guid, Capture> live = [];
    private readonly Dictionary<Guid, (Clip Clip, Replay Decoder)> replays = [];
    private readonly HashSet<(Guid, Clip)> failedReplays = [];
    private readonly Dictionary<Guid, TrackDay> recordings = [];
    private readonly List<Task> stoppingReplays = [];
    private CancellationTokenSource? search;
    private Task stoppingLive = Task.CompletedTask;
    private Guid? active;
    private int? layoutBeforeFocus;
    private readonly string liveStatus;
    private int layout = 4, page, generation;
    private bool playback, updating, stopping, closed, wantsPlayback;
    private bool? eventsOpen;
    private long playRequestedAt;
    private DateTimeOffset lastHeader;

    public WorkspaceWindow() : this(true, false) { }

    internal WorkspaceWindow(bool demo, bool recorderAvailable)
    {
        this.demo = demo;
        InitializeComponent();
        string? startupError = null;
        try { settings = demo ? DemoSettings() : recorderAvailable ? Settings.Load() : Settings.Defaults; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or
            Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        {
            settings = Settings.Defaults;
            startupError = "Keq CCTV could not open its saved configuration.";
        }
        archive = new Archive(settings.Archive, settings.Storage);
        engine = !demo && recorderAvailable ? MediaEngine.Locate(settings.Ffmpeg) : null;
        PlaybackDate.SelectedDate = DateTimeOffset.Now;
        liveStatus = startupError ?? (demo ? "Demo workspace · simulated cameras" : !recorderAvailable
            ? "Keq CCTV is open elsewhere. Close that window and reopen this workspace to connect to the recorder."
            : settings.Cameras.Count == 0 ? "Add cameras in Keq CCTV’s recorder setup, then reopen this workspace."
            : engine is null ? "Select FFmpeg in Keq CCTV Settings, then reopen this workspace." : "Live monitoring workspace");
        StatusText.Text = liveStatus;

        var legend = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 9,
            Margin = new Thickness(9, 0, 0, 0), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        legend.Children.Add(new TextBlock { Text = "NVR", FontSize = 11, Foreground = Brush.Parse("#A9A7FF") });
        legend.Children.Add(new TextBlock { Text = "PC", FontSize = 11, Foreground = Brush.Parse("#72E0CE") });
        Grid.SetColumn(legend, 1);
        CoverageGrid.Children.Add(coverage);
        CoverageGrid.Children.Add(legend);
        coverage.Seek += fraction => SeekAt(DayStart + (DayEnd - DayStart) * fraction);

        Cameras.ItemTemplate = new FuncDataTemplate<Camera>((camera, _) => new TextBlock
            { Text = camera?.Name, TextTrimming = TextTrimming.CharacterEllipsis });
        EventList.ItemTemplate = new FuncDataTemplate<EventEntry>((entry, _) =>
        {
            var stack = new StackPanel { Spacing = 3 };
            if (entry is null) return stack;
            stack.Children.Add(new TextBlock { Text = entry.Alarm.DisplayKind, FontWeight = FontWeight.SemiBold });
            stack.Children.Add(new TextBlock { Text = entry.Camera, Classes = { "caption" } });
            stack.Children.Add(new TextBlock { Text = entry.Alarm.DisplayTime, Classes = { "caption", "data" } });
            return stack;
        });
        Search.TextChanged += (_, _) => RefreshCameraList();
        Cameras.SelectionChanged += (_, _) =>
        {
            if (!updating && Cameras.SelectedItem is Camera camera) Select(camera);
        };
        OneTile.Click += (_, _) => SetLayout(1);
        FourTiles.Click += (_, _) => SetLayout(4);
        NineTiles.Click += (_, _) => SetLayout(9);
        PreviousPage.Click += (_, _) => MovePage(-1);
        NextPage.Click += (_, _) => MovePage(1);
        EventsToggle.Click += (_, _) => { eventsOpen = !EventRail.IsVisible; SetEventRail(); };
        SizeChanged += (_, _) => SetEventRail();
        LiveMode.Click += (_, _) => SetMode(false);
        PlaybackMode.Click += (_, _) => SetMode(true);
        PlayPause.Click += (_, _) => TogglePlayback();
        Back.Click += (_, _) => SeekAt(clock.Now.AddSeconds(-15));
        Forward.Click += (_, _) => SeekAt(clock.Now.AddSeconds(15));
        Timeline.ValueChanged += (_, _) =>
        {
            if (updating || !playback) return;
            clock.Set(DayStart.AddSeconds(Timeline.Value), false);
            playRequestedAt = Stopwatch.GetTimestamp();
            seek.Stop();
            seek.Start();
        };
        seek.Tick += (_, _) => { seek.Stop(); SeekAt(clock.Now); };
        PlaybackDate.SelectedDateChanged += (_, _) =>
        {
            if (updating || !playback) return;
            SeekAt(DayStart);
            RestartIndex();
        };
        Source.SelectionChanged += (_, _) => { if (playback) { StopReplays(); RestartIndex(); } };
        EventList.SelectionChanged += (_, _) => JumpEvent.IsEnabled = EventList.SelectedItem is EventEntry;
        EventList.DoubleTapped += (_, _) => JumpToEvent();
        EventList.KeyDown += (_, e) => { if (e.Key == Key.Enter) JumpToEvent(); };
        JumpEvent.Click += (_, _) => JumpToEvent();
        render.Tick += (_, _) => RenderWorkspace();
        Closing += async (_, e) =>
        {
            if (closed) return;
            e.Cancel = true;
            if (stopping) return;
            stopping = true;
            render.Stop();
            seek.Stop();
            CancelIndex();
            StopLive();
            StopReplays();
            try { await Task.WhenAll(stoppingLive, Task.WhenAll(stoppingReplays)); }
            finally
            {
                foreach (var tile in tiles) tile.View.Dispose();
                closed = true;
                Close();
            }
        };
        Opened += (_, _) =>
        {
            RebuildWall();
            SetEventRail();
            RenderWorkspace();
            render.Start();
            _ = LoadEvents();
        };
        active = settings.Cameras.FirstOrDefault()?.Id;
        RefreshCameraList();
    }

    private DateTimeOffset DayStart => LocalDay((PlaybackDate.SelectedDate ?? DateTimeOffset.Now).Date);
    private DateTimeOffset DayEnd => LocalDay(DayStart.Date.AddDays(1));
    private static DateTimeOffset LocalDay(DateTime date) => new(date, TimeZoneInfo.Local.GetUtcOffset(date));
    private int PageCount => Math.Max(1, (settings.Cameras.Count + layout - 1) / layout);
    private bool LocalOnly => Source.SelectedIndex == 1;

    private void RefreshCameraList()
    {
        updating = true;
        var cameras = settings.Cameras.Where(camera => camera.Name.Contains(Search.Text?.Trim() ?? "", StringComparison.CurrentCultureIgnoreCase)).ToArray();
        Cameras.ItemsSource = cameras;
        Cameras.SelectedItem = cameras.FirstOrDefault(camera => camera.Id == active);
        updating = false;
    }

    private void Select(Camera camera)
    {
        active = camera.Id;
        var next = settings.Cameras.IndexOf(camera) / layout;
        if (page != next) { page = next; RebuildWall(); }
        else foreach (var tile in tiles) tile.View.SetSelected(tile.Camera.Id == active);
        RefreshCameraList();
    }

    private void ChangeLayout(int count)
    {
        if (count == layout) return;
        var first = settings.Cameras.FindIndex(camera => camera.Id == active);
        layout = count;
        page = Math.Max(0, first) / layout;
        RebuildWall();
    }

    private void SetLayout(int count)
    {
        layoutBeforeFocus = null;
        ChangeLayout(count);
    }

    private void ToggleFocus(Camera camera)
    {
        Select(camera);
        if (layoutBeforeFocus is int previous)
        {
            layoutBeforeFocus = null;
            ChangeLayout(previous);
        }
        else if (layout != 1)
        {
            layoutBeforeFocus = layout;
            ChangeLayout(1);
        }
    }

    private void MovePage(int delta)
    {
        page = Math.Clamp(page + delta, 0, PageCount - 1);
        active = settings.Cameras.Skip(page * layout).FirstOrDefault()?.Id;
        RefreshCameraList();
        RebuildWall();
    }

    private void SetEventRail()
    {
        EventRail.IsVisible = eventsOpen ?? Bounds.Width >= 1100;
        Workspace.ColumnDefinitions[2].Width = new GridLength(EventRail.IsVisible ? 246 : 0);
        EventsToggle.Classes.Set("active", EventRail.IsVisible);
    }

    private void RebuildWall()
    {
        StopLive();
        StopReplays();
        foreach (var item in Wall.Children.OfType<CameraTile>()) item.Dispose();
        tiles.Clear();
        Wall.Children.Clear();
        Wall.Columns = Wall.Rows = layout == 9 ? 3 : layout == 4 ? 2 : 1;
        OneTile.Classes.Set("active", layout == 1);
        FourTiles.Classes.Set("active", layout == 4);
        NineTiles.Classes.Set("active", layout == 9);
        var visible = settings.Cameras.Skip(page * layout).Take(layout).ToArray();
        CameraCount.Text = $"{visible.Length} of {settings.Cameras.Count} cameras";
        PageText.Text = $"{page + 1}/{PageCount}";
        PreviousPage.IsEnabled = page > 0;
        NextPage.IsEnabled = page < PageCount - 1;
        foreach (var camera in visible)
        {
            var view = new CameraTile(camera.Name, playback ? "Checking recordings" : "Connecting…");
            view.SetSelected(camera.Id == active);
            view.PointerPressed += (_, _) => Select(camera);
            view.DoubleTapped += (_, _) => ToggleFocus(camera);
            tiles.Add(new TileState(camera, view));
            Wall.Children.Add(view);
        }
        for (var i = visible.Length; i < layout; i++)
            Wall.Children.Add(new CameraTile("", settings.Cameras.Count == 0 ? "No cameras connected" : "Unassigned"));
        if (playback)
        {
            RestartIndex();
            if (demo) PaintDemo();
        }
        else _ = StartVisibleCameras();
    }

    private async Task StartVisibleCameras()
    {
        var version = generation;
        await stoppingLive;
        if (version != generation || stopping || playback) return;
        if (demo) { PaintDemo(); return; }
        if (engine is not { } ffmpeg) return;
        foreach (var tile in tiles)
            live.Add(tile.Camera.Id, new Capture(tile.Camera with { Record = false }, ffmpeg, archive));
    }

    private void StopLive()
    {
        generation++;
        if (live.Count == 0) return;
        stoppingLive = Task.WhenAll(live.Values.Select(capture => capture.Stop()).Append(stoppingLive));
        live.Clear();
    }

    private void StopReplays()
    {
        foreach (var state in replays.Values) DisposeReplay(state.Decoder);
        replays.Clear();
    }

    private void DisposeReplay(Replay decoder)
    {
        decoder.Dispose();
        stoppingReplays.RemoveAll(task => task.IsCompleted);
        stoppingReplays.Add(decoder.Completion);
    }

    private void SetMode(bool value, DateTimeOffset? desired = null)
    {
        if (value == playback && desired is null) return;
        playback = value;
        wantsPlayback = false;
        PlaybackPanel.IsVisible = value;
        WallTitle.Text = value ? "Synchronized playback" : "Camera wall";
        LiveMode.Classes.Set("active", !value);
        PlaybackMode.Classes.Set("active", value);
        if (value)
        {
            var position = desired ?? (demo ? DemoPosition : DateTimeOffset.Now.AddMinutes(-5));
            updating = true;
            PlaybackDate.SelectedDate = position.ToLocalTime();
            updating = false;
            SeekAt(position);
        }
        else
        {
            seek.Stop();
            CancelIndex();
            StatusText.Text = liveStatus;
        }
        RebuildWall();
    }

    private void SeekAt(DateTimeOffset position)
    {
        var bounded = position < DayStart ? DayStart : position >= DayEnd ? DayEnd.AddMilliseconds(-125) : position;
        StopReplays();
        foreach (var tile in tiles) tile.View.Clear();
        clock.Set(bounded, false);
        playRequestedAt = Stopwatch.GetTimestamp();
        UpdatePosition(bounded);
        if (demo) PaintDemo();
    }

    private void TogglePlayback()
    {
        wantsPlayback = !wantsPlayback;
        if (!wantsPlayback) clock.Set(clock.Now, false);
        else playRequestedAt = Stopwatch.GetTimestamp();
        PlayPause.Content = wantsPlayback ? "Pause" : "Play";
    }

    private void CancelIndex()
    {
        var previous = search;
        search = null;
        if (previous is not null) _ = previous.CancelAsync();
    }

    private void RestartIndex()
    {
        CancelIndex();
        recordings.Clear();
        failedReplays.Clear();
        RefreshCoverage();
        var request = new CancellationTokenSource();
        search = request;
        _ = LoadIndex(request);
    }

    private async Task LoadIndex(CancellationTokenSource request)
    {
        var first = DayStart;
        var last = DayEnd;
        var localOnly = LocalOnly;
        var cameras = tiles.Select(tile => tile.Camera).ToArray();
        var token = request.Token;
        using var concurrency = new SemaphoreSlim(2);
        try
        {
            if (!demo && cameras.Length > 0) StatusText.Text = "Checking recordings…";
            await Task.WhenAll(cameras.Select(async camera =>
            {
                await concurrency.WaitAsync(token);
                try
                {
                    TrackDay result;
                    if (demo) result = DemoTrack(camera, first, localOnly);
                    else
                    {
                        IReadOnlyList<Clip> local = [], remote = [];
                        string? problem = null;
                        try { local = await Task.Run(() => archive.Read(camera.Id, first, last, token), token); }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        { problem = "PC archive unavailable"; }
                        if (!localOnly && Recorder.Channel(camera) is int channel)
                        {
                            using var device = Recorder.For(camera, settings.RecorderOffsetMinutes);
                            if (device is not null)
                            {
                                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                                timeout.CancelAfter(TimeSpan.FromSeconds(16));
                                try { remote = await device.Index(channel, first, last, timeout.Token); }
                                catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException)
                                { problem = token.IsCancellationRequested ? null : "NVR recordings unavailable"; }
                            }
                        }
                        result = new TrackDay(local, remote, problem);
                    }
                    if (ReferenceEquals(search, request) && !stopping)
                    {
                        recordings[camera.Id] = result;
                        RefreshCoverage();
                    }
                }
                finally { concurrency.Release(); }
            }));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(search, request))
            {
                search = null;
                if (!demo && cameras.Length > 0)
                    StatusText.Text = recordings.Values.FirstOrDefault(day => day.Error is not null)?.Error ?? "Recording index ready.";
            }
            request.Dispose();
        }
    }

    private void RenderWorkspace()
    {
        var now = DateTimeOffset.Now;
        if (now.Second != lastHeader.Second || now - lastHeader >= TimeSpan.FromSeconds(1))
        {
            ClockText.Text = now.ToString("dd MMM  HH:mm:ss", CultureInfo.InvariantCulture);
            lastHeader = now;
        }
        if (!playback)
        {
            var cutoff = Stopwatch.GetTimestamp();
            foreach (var tile in tiles)
            {
                if (!live.TryGetValue(tile.Camera.Id, out var capture)) continue;
                var delay = Stopwatch.Frequency * (DisplayHoldMs + (long)tile.Camera.DelayMs) / 1000;
                using var frame = capture.Frames.Take(cutoff - delay);
                if (frame is not null) tile.View.Show(frame);
                if (frame is null && !capture.Status.StartsWith("Live", StringComparison.Ordinal)) tile.View.Clear();
                tile.View.SetStatus(capture.Status);
            }
            return;
        }
        if (seek.IsEnabled) return;
        var position = clock.Now;
        if (position >= DayEnd)
        {
            wantsPlayback = false;
            SeekAt(DayEnd);
            position = clock.Now;
        }
        UpdatePosition(position);
        if (!demo) foreach (var tile in tiles) RenderReplay(tile, position);
        var waiting = search is not null || replays.Values.Any(state => !state.Decoder.HasFrame && !state.Decoder.Failed);
        if (wantsPlayback && !clock.Playing && (!waiting || Stopwatch.GetElapsedTime(playRequestedAt).TotalSeconds >= 9))
            clock.Set(position, true);
    }

    private void RenderReplay(TileState tile, DateTimeOffset position)
    {
        var id = tile.Camera.Id;
        replays.TryGetValue(id, out var playing);
        if (playing.Decoder is { Failed: true } && playing.Clip.NvrChannel is not null)
            failedReplays.Add((id, playing.Clip));
        recordings.TryGetValue(id, out var tracks);
        var clip = tracks is null ? null : Archive.Find(tracks.Remote, position);
        if ((clip is null || failedReplays.Contains((id, clip))) && tracks is not null) clip = Archive.Find(tracks.Local, position);
        if (clip != playing.Clip && replays.Remove(id, out var previous))
        {
            DisposeReplay(previous.Decoder);
            tile.View.Clear();
            playing = default;
        }
        if (clip is null || engine is not { } ffmpeg)
        {
            tile.View.SetStatus(engine is null ? "FFmpeg required" : tracks is null && search is not null
                ? "Checking recordings" : tracks?.Error ?? "No footage at this time");
            return;
        }
        if (playing.Decoder is null)
        {
            if (!stoppingLive.IsCompleted) return;
            var lease = clip.NvrChannel is null ? archive.Storage.Pin(clip.File) : null;
            if (clip.NvrChannel is null && lease is null) { tile.View.SetStatus("PC recording unavailable"); return; }
            playing = (clip, new Replay(ffmpeg, clip, position.ToUniversalTime(), clock, tile.Camera,
                settings.RecorderOffsetMinutes, lease, detectionArchive: archive, detectionCamera: id));
            replays[id] = playing;
        }
        using var frame = playing.Decoder.Frames.Take(long.MaxValue);
        if (frame is not null) tile.View.Show(frame);
        tile.View.SetStatus(playing.Decoder.Status);
    }

    private void UpdatePosition(DateTimeOffset position)
    {
        updating = true;
        Timeline.Maximum = (DayEnd - DayStart).TotalSeconds - .125;
        Timeline.Value = Math.Clamp((position - DayStart).TotalSeconds, 0, Timeline.Maximum);
        updating = false;
        PositionText.Text = position.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        coverage.SetPosition(position);
        PlayPause.Content = wantsPlayback ? "Pause" : "Play";
    }

    private void RefreshCoverage() => coverage.Update(DayStart, DayEnd, tiles.Select(tile =>
        recordings.TryGetValue(tile.Camera.Id, out var day) ? (day.Remote, day.Local) : ([], [])).ToArray());

    private async Task LoadEvents()
    {
        try
        {
            var cameraNames = settings.Cameras.ToDictionary(camera => camera.Id, camera => camera.Name);
            var alarms = demo ? DemoEvents() : settings.Cameras.Count == 0 ? [] : await Task.Run(archive.ReadAlarms);
            if (stopping) return;
            var events = alarms.OrderByDescending(alarm => alarm.Time).Take(200)
                .Select(alarm => new EventEntry(alarm, cameraNames.GetValueOrDefault(alarm.CameraId, "Removed camera"))).ToArray();
            EventList.ItemsSource = events;
            EventCount.Text = events.Length == 0 ? "No archived events" : $"{events.Length} archived events";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { EventCount.Text = "Event archive unavailable"; }
    }

    private void JumpToEvent()
    {
        if (EventList.SelectedItem is not EventEntry entry) return;
        if (settings.Cameras.Find(camera => camera.Id == entry.Alarm.CameraId) is { } camera) Select(camera);
        SetMode(true, entry.Alarm.Time);
    }
}
