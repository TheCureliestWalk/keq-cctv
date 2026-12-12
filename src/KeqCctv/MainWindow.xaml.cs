using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace KeqCctv;

public partial class MainWindow : Window
{
    private Settings settings = Settings.Defaults;
    private Archive archive;
    private string? ffmpeg;
    private readonly PlaybackClock clock = new();
    private readonly Dictionary<Guid, Capture> captures = [];
    private readonly Dictionary<Guid, (Clip Clip, Replay Player)> players = [];
    private readonly Dictionary<Guid, Tile> tiles = [];
    private readonly ConcurrentDictionary<Guid, string> listeners = new();
    private IReadOnlyDictionary<Guid, IReadOnlyList<Clip>> clips = new Dictionary<Guid, IReadOnlyList<Clip>>();
    private List<Alarm> alarms = [];
    private readonly EventHistory eventHistory = new();
    private Alarm? playbackEvent;
    private DateTimeOffset? localArchiveDay;
    private DateTimeOffset? requestedArchiveDay;
    private CancellationTokenSource? localArchiveRequest;
    private readonly ConcurrentDictionary<Guid, string> resolvedEventSources = new();
    private CancellationTokenSource eventLifetime = new();
    private readonly DispatcherTimer render;
    private readonly DispatcherTimer seek;
    private bool playback, updating, ready, loading, importing, closing, stopped;
    private int layout = 4, page;
    private (int Layout, int Page)? layoutBeforeFocus;
    private string? eventFilter;
    private bool? eventsOpen;
    private Line? playhead;
    private long lastRefresh;
    private string? configNote;

    public MainWindow() : this(false) { }

    internal MainWindow(bool smokeTest)
    {
        testSession = smokeTest;
        InitializeComponent();
        RecorderButton.ToolTip = $"{DefaultRecorder.Host} / {DefaultRecorder.Username}";
        try { if (!smokeTest) settings = Settings.Load(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or
            System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException)
        { configNote = "The saved settings could not be opened. Check the Windows account and configuration file."; }
        archive = new Archive(settings.Archive, settings.Storage);
        try { if (!smokeTest) alarms = archive.ReadAlarms().ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { configNote ??= "The archive event log could not be opened."; }
        eventHistory.Load(alarms, DateTimeOffset.UtcNow);
        render = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(65) };
        render.Tick += (_, _) => Render();
        seek = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        seek.Tick += (_, _) =>
        {
            seek.Stop();
            if (playback) SeekTo(DayStart + TimeSpan.FromSeconds(Timeline.Value), WantsPlayback);
        };
        Closing += OnClosing;
        ready = true;
        Day.SelectedDate = DateTime.Today;
        RefreshCameraList();
        RestartInputs();
        RefreshEvents();
        render.Start();
    }

    private Brush Theme(string key) => (Brush)FindResource(key);
    private DateTime SelectedDay => Day.SelectedDate?.Date ?? DateTime.Today;
    private DateTimeOffset DayStart => new(SelectedDay, TimeZoneInfo.Local.GetUtcOffset(SelectedDay));
    private DateTimeOffset DayEnd
    {
        get
        {
            var next = SelectedDay.AddDays(1);
            return new DateTimeOffset(next, TimeZoneInfo.Local.GetUtcOffset(next));
        }
    }
    private int Pages => Math.Max(1, (settings.Cameras.Count + layout - 1) / layout);

    private void RestartInputs(IObjectDetectionModel? preparedModel = null)
    {
        _ = StopInputs();
        listeners.Clear();
        resolvedEventSources.Clear();
        CancelRecorderIndex();
        CancelLocalIndex();
        storageCheck = 0;
        _ = RefreshStorage();
        var claimed = new ConcurrentDictionary<(string Endpoint, string Source), Guid>();
        var enabledChannels = new HashSet<(string Endpoint, int Channel)>();
        var currentArchive = archive;
        var currentToken = eventLifetime.Token;
        ffmpeg = MediaEngine.Locate(settings.Ffmpeg);
        EngineStatus.Text = ffmpeg is null ? "Video engine unavailable" : "Video engine ready";
        EngineStatus.Foreground = Theme(ffmpeg is null ? "Accent" : "Online");
        StartEventRecorders();
        StartDetection(preparedModel);
        foreach (var camera in settings.Cameras)
        {
            if (ffmpeg is not null && (!playback || camera.Record)) captures[camera.Id] = new Capture(camera, ffmpeg, currentArchive);
            if (camera.Onvif.Length == 0) continue;
            if (Recorder.Channel(camera) is int channel && !enabledChannels.Add((camera.Onvif, channel)))
                listeners[camera.Id] = "Events assigned to another view of this channel";
            else
                _ = Task.Run(() => Watch(camera, currentArchive, claimed, currentToken));
        }
        Status.Text = configNote ?? (ffmpeg is null
            ? "FFmpeg is required for video. Select ffmpeg.exe in Settings."
            : settings.Cameras.Count == 0 ? "Connect your recorder or add an RTSP camera."
            : "Live feeds align to arrival time. Adjust individual camera delay in Edit.");
    }

    private Task StopInputs()
    {
        var old = eventLifetime;
        eventLifetime = new CancellationTokenSource();
        var closing = new List<Task> { old.CancelAsync().ContinueWith(_ => old.Dispose(), TaskScheduler.Default) };
        closing.Add(StopDetection());
        closing.AddRange(eventRecorders.Values.Select(recorder => recorder.Stop()));
        eventRecorders.Clear();
        StopPlayers();
        closing.AddRange(captures.Values.Select(c => c.Stop()));
        captures.Clear();
        return Task.WhenAll(closing);
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (stopped) return;
        e.Cancel = true;
        if (closing) return;
        closing = true;
        render.Stop();
        seek.Stop();
        CancelRecorderIndex();
        CancelLocalIndex();
        try { await StopInputs(); }
        finally { stopped = true; _ = Dispatcher.InvokeAsync(Close, DispatcherPriority.Normal); }
    }

    private async Task Watch(Camera camera, Archive destination,
        ConcurrentDictionary<(string Endpoint, string Source), Guid> claims, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                listeners[camera.Id] = "Connecting";
                using var client = new Onvif(camera.Onvif, camera.Username, camera.Password);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var device = await client.Inspect(timeout.Token, includeModel: false);
                if (device.Events is null)
                {
                    listeners[camera.Id] = "Events not advertised";
                    return;
                }
                using var mapping = CancellationTokenSource.CreateLinkedTokenSource(token);
                mapping.CancelAfter(TimeSpan.FromSeconds(18));
                var source = await client.EventSource(device, camera, mapping.Token);
                if (source is null)
                {
                    listeners[camera.Id] = "Channel events need an ONVIF profile";
                    return;
                }
                if (source.Length > 0 && claims.GetOrAdd((camera.Onvif, source), camera.Id) != camera.Id)
                {
                    listeners[camera.Id] = "Event source already assigned";
                    return;
                }
                if (source.Length != 0 && !token.IsCancellationRequested) resolvedEventSources[camera.Id] = source;
                await client.Watch(device.Events, source,
                    status => { if (!token.IsCancellationRequested) listeners[camera.Id] = status; },
                    notice =>
                    {
                        var alarm = new Alarm(camera.Id, notice.Time, notice.Kind, notice.Topic, notice.ReceivedAt,
                            notice.SourceToken, notice.EventId, notice.State);
                        _ = Dispatcher.InvokeAsync(() =>
                        {
                            if (!token.IsCancellationRequested && PublishAlarm(alarm, destination))
                                listeners[camera.Id] = "Event received";
                        });
                    }, token);
            }
            catch (DeviceAccessException e)
            {
                if (!token.IsCancellationRequested) listeners[camera.Id] = e.Message;
                return;
            }
            catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException or System.Xml.XmlException)
            {
                if (token.IsCancellationRequested) return;
                listeners[camera.Id] = "ONVIF unavailable";
            }
            try { await Task.Delay(TimeSpan.FromSeconds(8), token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private void RefreshCameraList(Guid? select = null, bool rebuild = true)
    {
        var selected = select ?? (CameraList.SelectedItem as Camera)?.Id;
        var filter = CameraSearch.Text.Trim();
        updating = true;
        CameraList.ItemsSource = settings.Cameras.Where(c => c.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        CameraList.SelectedItem = ((IEnumerable<Camera>)CameraList.ItemsSource).FirstOrDefault(c => c.Id == selected);
        updating = false;
        if (rebuild) RebuildWall();
        else Highlight();
        CameraEmpty.Text = filter.Length == 0 ? "Connected cameras will appear here." : "No matching cameras.";
        CameraEmpty.Visibility = CameraList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RebuildWall()
    {
        seek.Stop();
        StopPlayers();
        tiles.Clear();
        Wall.Children.Clear();
        page = Math.Clamp(page, 0, Pages - 1);
        Wall.Columns = layout == 1 ? 1 : layout == 4 ? 2 : 3;
        PageLabel.Text = $"{page + 1} / {Pages}";
        PreviousButton.IsEnabled = page > 0;
        NextButton.IsEnabled = page + 1 < Pages;
        SingleView.Style = ModeStyle(layout == 1);
        QuadView.Style = ModeStyle(layout == 4);
        NineView.Style = ModeStyle(layout == 9);
        WelcomePanel.Visibility = settings.Cameras.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Wall.Visibility = settings.Cameras.Count == 0 ? Visibility.Hidden : Visibility.Visible;
        var cameras = settings.Cameras.Skip(page * layout).Take(layout).ToArray();
        for (var i = 0; i < layout; i++)
        {
            var camera = i < cameras.Length ? cameras[i] : null;
            var tile = new Tile(camera?.Name, camera is null ? "Unassigned" : "Waiting for video");
            Wall.Children.Add(tile.Root);
            if (camera is not null)
            {
                tiles[camera.Id] = tile;
                tile.Root.MouseLeftButtonDown += (_, e) =>
                {
                    if (e.ClickCount == 2)
                    {
                        ToggleCameraFocus(camera);
                        e.Handled = true;
                    }
                    else if (e.ClickCount == 1) SelectCameraTile(camera);
                };
                tile.AddCaptureMenu(async () => await CaptureCameraAsync(camera, tile),
                    tileImagePresets.GetValueOrDefault(camera.Id), preset => tileImagePresets[camera.Id] = preset);
                var doorway = new MenuItem { Header = "Detection Area and Tripwire…" };
                doorway.Click += (_, _) => EditDetectionArea(camera, tile);
                tile.Root.ContextMenu.Items.Add(doorway);
            }
        }
        Highlight();
        PaintCoverage();
    }

    private void Highlight()
    {
        var active = (CameraList.SelectedItem as Camera)?.Id;
        EditButton.IsEnabled = RemoveButton.IsEnabled = ImportButton.IsEnabled = active.HasValue;
        foreach (var tile in tiles) tile.Value.Root.BorderBrush = tile.Key == active ? Theme("Accent") : Theme("Line");
    }

    private void Render()
    {
        _ = RefreshStorage();
        HeaderClock.Text = DateTime.Now.ToString("dd MMM  HH:mm", CultureInfo.InvariantCulture);
        var online = captures.Values.Count(c => c.Status.StartsWith("Live", StringComparison.Ordinal));
        CameraSummary.Text = settings.Cameras.Count == 0 ? "No cameras configured" :
            playback ? $"{settings.Cameras.Count} camera channels" : $"{online} online  /  {settings.Cameras.Count} configured";
        var listening = listeners.Values.Count(s => s is "Listening" or "Event received");
        var selected = CameraList.SelectedItem as Camera;
        var eventStatus = selected is not null && listeners.TryGetValue(selected.Id, out var status)
            ? $"{selected.Name} · {status}" : listeners.Count == 0 ? "Add an ONVIF source for device events."
            : $"{listening} / {listeners.Count} sources listening";
        if (selected is not null && eventRecorders.TryGetValue(selected.Id, out var recorder))
            eventStatus += $"\n{recorder.Status}";
        EventStatus.Text = eventStatus;
        UpdateDetectionSummary();

        var now = Stopwatch.GetTimestamp();
        foreach (var (id, capture) in captures)
        {
            var camera = settings.Cameras.First(c => c.Id == id);
            var cutoff = Capture.DisplayCutoff(now, camera.DelayMs);
            using var current = capture.Frames.Take(cutoff);
            if (playback || !tiles.TryGetValue(id, out var tile)) continue;
            tile.SetLiveFrame(capture.Status, current, cutoff);
            RenderDetection(id, tile, cutoff, current is not null);
        }
        if (!playback)
        {
            if (ffmpeg is null)
                foreach (var tile in tiles.Values) tile.SetStatus("FFmpeg required", true);
            return;
        }

        RefreshRecorderIndex();
        if (lastRefresh == 0 || Stopwatch.GetElapsedTime(lastRefresh).TotalSeconds >= 4)
            _ = RefreshArchive();
        if (seek.IsEnabled) return;
        var position = clock.Now;
        if (position >= DayEnd)
        {
            SeekTo(DayEnd.AddMilliseconds(-125), false);
            position = clock.Now;
        }
        UpdateTimeline(position);
        foreach (var (id, tile) in tiles)
        {
            if (players.TryGetValue(id, out var running) && running.Clip.NvrChannel is not null && running.Player.Failed)
            {
                unavailableReplay.Add((id, running.Clip));
                Status.Text = running.Player.AccessError ?? "NVR video could not be opened. Using PC footage where available.";
            }
            var clip = PlaybackClip(id, position);
            if (clip is null || ffmpeg is null)
            {
                if (players.Remove(id, out var old)) old.Player.Dispose();
                var camera = settings.Cameras.First(c => c.Id == id);
                var access = localPlaybackOnly ? null : RecorderLogin(camera);
                var problem = access ?? (!localPlaybackOnly && nvrTracks.TryGetValue(id, out var day) ? day.Error : null);
                tile.SetStatus(ffmpeg is null ? "FFmpeg required" :
                    (nvrLookup is not null && !nvrTracks.ContainsKey(id) || loading && clips.Count == 0)
                    ? "Checking recordings" : problem ?? "No recording at this time", true);
                continue;
            }
            if (!players.TryGetValue(id, out var state) || state.Clip != clip)
            {
                if (players.Remove(id, out var old)) old.Player.Dispose();
                tile.Reset("Loading recording…");
                var camera = settings.Cameras.First(c => c.Id == id);
                var lease = clip.NvrChannel is null ? archive.Storage.Pin(clip.File) : null;
                if (clip.NvrChannel is null && lease is null)
                {
                    tile.SetStatus("PC clip unavailable", true);
                    continue;
                }
                state = (clip, new Replay(ffmpeg, clip, position.ToUniversalTime(), clock, camera,
                    settings.RecorderOffsetMinutes, lease, detectionArchive: archive, detectionCamera: id));
                players[id] = state;
            }
            if (state.Player.Failed || !state.Player.HasFrame)
            {
                tile.SetStatus(state.Player.Status, true);
                continue;
            }
            using var frame = state.Player.Frames.Take(long.MaxValue);
            var label = clip.NvrChannel is not null ? "NVR · approx." :
                state.Player.HasMediaTimestamps ? "PC playback" : "PC · approx.";
            tile.SetStatus(label, false);
            if (frame is not null) tile.Show(frame);
        }
        ResumeWhenReady();
        UpdateEventPlaybackStatus();
    }

    private void CancelLocalIndex()
    {
        var previous = localArchiveRequest;
        localArchiveRequest = null;
        requestedArchiveDay = null;
        loading = false;
        if (previous is not null) _ = previous.CancelAsync();
    }

    private async Task RefreshArchive()
    {
        var from = DayStart;
        if (testSession || loading && requestedArchiveDay == from) return;
        CancelLocalIndex();
        loading = true;
        requestedArchiveDay = from;
        var to = DayEnd;
        var request = new CancellationTokenSource();
        localArchiveRequest = request;
        lastRefresh = Stopwatch.GetTimestamp();
        var source = archive;
        var cameras = settings.Cameras.ToArray();
        try
        {
            var result = await Task.Run(() => cameras.ToDictionary(c => c.Id,
                c => source.Read(c.Id, from, to, request.Token)), request.Token);
            if (ReferenceEquals(source, archive) && ReferenceEquals(localArchiveRequest, request) && DayStart == from)
            {
                clips = result;
                localArchiveDay = from;
                PaintCoverage();
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (ReferenceEquals(localArchiveRequest, request)) Status.Text = "The PC archive could not be read.";
        }
        finally
        {
            if (ReferenceEquals(localArchiveRequest, request))
            {
                localArchiveRequest = null;
                loading = false;
            }
            request.Dispose();
        }
    }

    private void UpdateEventPlaybackStatus()
    {
        if (playbackEvent is not { } alarm || loading || nvrLookup is not null || localArchiveDay != DayStart) return;
        var camera = settings.Cameras.FirstOrDefault(c => c.Id == alarm.CameraId);
        if (camera is null) Status.Text = "This event belongs to a camera that was removed.";
        else if (PlaybackClip(camera.Id, alarm.Time) is null)
        {
            var inaccessible = !localPlaybackOnly && nvrTracks.TryGetValue(camera.Id, out var day) && day.Error is not null;
            Status.Text = inaccessible ? $"NVR recordings for {camera.Name} are unavailable at the event time." :
                $"No recording found for {camera.Name} at the event time.";
        }
        else Status.Text = $"Event playback · {camera.Name} · {alarm.DisplayTime}";
        playbackEvent = null;
    }

    private void PaintCoverage()
    {
        if (!ready || !playback || Coverage.ActualWidth <= 0) return;
        Coverage.Children.Clear();
        CoverageNames.Children.Clear();
        const int laneHeight = 12;
        var width = Coverage.ActualWidth;
        var first = DayStart;
        var last = DayEnd;
        var span = last - first;
        var visible = settings.Cameras.Where(camera => tiles.ContainsKey(camera.Id)).ToArray();
        var height = laneHeight * Math.Max(visible.Length, 1);
        Coverage.Height = height;

        var lines = new GeometryGroup();
        for (var i = 1; i < 4; i++)
            lines.Children.Add(new LineGeometry(new Point(width * i / 4, 0), new Point(width * i / 4, height)));
        Coverage.Children.Add(new System.Windows.Shapes.Path { Data = lines, Stroke = Theme("Line"), StrokeThickness = 1, IsHitTestVisible = false });
        QuarterOne.Text = (first + span / 4).ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        QuarterTwo.Text = (first + span / 2).ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        QuarterThree.Text = (first + span * .75).ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

        for (var index = 0; index < visible.Length; index++)
        {
            var camera = visible[index];
            CoverageNames.Children.Add(new TextBlock { Text = camera.Name, ToolTip = camera.Name, FontSize = 10,
                Height = laneHeight, Foreground = Theme("Mut"), TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 5, 0) });
            void DrawTrack(IReadOnlyList<Clip> track, string brush, int top, int barHeight)
            {
                var runs = new GeometryGroup { FillRule = FillRule.Nonzero };
                foreach (var segment in track)
                {
                    if (segment.End <= first || segment.Start >= last) continue;
                    var left = Math.Clamp((segment.Start - first) / span, 0, 1) * width;
                    var right = Math.Clamp((segment.End - first) / span, 0, 1) * width;
                    runs.Children.Add(new RectangleGeometry(new Rect(left, index * laneHeight + top,
                        Math.Min(width - left, Math.Max(1, right - left)), barHeight)));
                }
                runs.Freeze();
                Coverage.Children.Add(new System.Windows.Shapes.Path { Data = runs, Fill = Theme(brush), IsHitTestVisible = false });
            }

            var remote = !localPlaybackOnly && nvrTracks.TryGetValue(camera.Id, out var day) ? day.Tracks : [];
            if (clips.TryGetValue(camera.Id, out var local)) DrawTrack(local, "Online", remote.Count > 0 ? 7 : 3, remote.Count > 0 ? 3 : 6);
            if (remote.Count > 0) DrawTrack(remote, "Motion", 2, 4);
        }
        playhead = new Line { Stroke = Theme("Accent"), StrokeThickness = 1.5, Y2 = height, IsHitTestVisible = false };
        Coverage.Children.Add(playhead);
        MovePlayhead(clock.Now);
    }

    private void MovePlayhead(DateTimeOffset position)
    {
        if (playhead is null) return;
        var fraction = Math.Clamp((position - DayStart) / (DayEnd - DayStart), 0, 1);
        playhead.X1 = playhead.X2 = fraction * Coverage.ActualWidth;
    }

    private void Coverage_Click(object sender, MouseButtonEventArgs e)
    {
        if (!playback || Coverage.ActualWidth <= 0) return;
        SeekCoverage(e.GetPosition(Coverage).X);
        e.Handled = true;
    }

    private void SeekCoverage(double x)
    {
        var fraction = Math.Clamp(x / Coverage.ActualWidth, 0, 1);
        var target = DayStart + (DayEnd - DayStart) * fraction;
        SeekTo(target >= DayEnd ? DayEnd.AddMilliseconds(-125) : target, WantsPlayback);
    }

    private void UpdateTimeline(DateTimeOffset position)
    {
        updating = true;
        Timeline.Maximum = (DayEnd - DayStart).TotalSeconds - .125;
        Timeline.Value = Math.Clamp((position - DayStart).TotalSeconds, 0, Timeline.Maximum);
        PositionLabel.Text = position.ToLocalTime().ToString("HH:mm:ss  zzz", CultureInfo.InvariantCulture);
        PlayButton.Content = WantsPlayback ? "Pause" : "Play";
        MovePlayhead(position);
        updating = false;
    }

    private void StopPlayers()
    {
        foreach (var player in players.Values) player.Player.Dispose();
        players.Clear();
    }

    private void SeekTo(DateTimeOffset position, bool run)
    {
        seek.Stop();
        playbackEvent = null;
        updating = true;
        Day.SelectedDate = position.LocalDateTime.Date;
        updating = false;
        if (localArchiveDay != DayStart && !testSession)
        {
            clips = new Dictionary<Guid, IReadOnlyList<Clip>>();
            lastRefresh = 0;
            _ = RefreshArchive();
        }
        StopPlayers();
        foreach (var tile in tiles.Values) tile.Reset("Loading recording…");
        RequestPlayback(position.ToUniversalTime(), run);
        UpdateTimeline(position);
        RefreshRecorderIndex();
        PaintCoverage();
    }

    private void SetMode(bool showPlayback, DateTimeOffset? position = null)
    {
        if (playback == showPlayback && position is null) return;
        playback = showPlayback;
        UpdateLiveCaptures();
        LiveButton.Style = ModeStyle(!playback);
        PlaybackButton.Style = ModeStyle(playback);
        TimelinePanel.Visibility = playback ? Visibility.Visible : Visibility.Collapsed;
        WallTitle.Text = playback ? "Synchronized playback" : "Camera wall";
        RebuildWall();
        if (playback)
        {
            SeekTo(position ?? DateTimeOffset.Now.AddMinutes(-5), false);
            _ = RefreshArchive();
            Status.Text = "Playback uses local time. Blue tracks are on the NVR. Green tracks are on the PC.";
        }
        else
        {
            RequestPlayback(clock.Now, false);
            CancelRecorderIndex();
            CancelLocalIndex();
            playbackEvent = null;
            Status.Text = ffmpeg is null ? "Select ffmpeg.exe in Settings."
                : "Live feeds align to arrival time. Adjust individual camera delay in Edit.";
        }
    }

    private void RefreshEvents()
    {
        if (!ready || EventList is null) return;
        var chosen = (EventList.SelectedItem as EventRow)?.Alarm.Identity;
        var previous = EventList.ItemsSource as EventRow[] ?? [];
        var rows = previous.Where(row => ReferenceEquals(row.Archive, archive) && row.Engine == ffmpeg)
            .GroupBy(row => row.Alarm.Identity).ToDictionary(group => group.Key, group => group.First());
        var list = alarms.Where(a => eventFilter is null || a.Kind == eventFilter).OrderByDescending(a => a.Time).Take(200)
            .Select(a =>
            {
                var camera = settings.Cameras.FirstOrDefault(c => c.Id == a.CameraId)?.Name ?? "Removed camera";
                if (!rows.TryGetValue(a.Identity, out var row)) return new EventRow(a, camera, archive, ffmpeg);
                return row.Alarm == a && row.Camera == camera ? row : row with { Alarm = a, Camera = camera };
            })
            .ToArray();
        if (!previous.SequenceEqual(list, ReferenceEqualityComparer.Instance))
        {
            EventList.ItemsSource = list;
            EventList.SelectedItem = list.FirstOrDefault(row => row.Alarm.Identity == chosen);
        }
        EventCount.Text = list.Length.ToString(CultureInfo.InvariantCulture);
        EventEmpty.Text = eventFilter is null ? "No events received yet." : $"No {eventFilter.ToLowerInvariant()} events.";
        EventEmpty.Visibility = list.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool Save(Settings next, IObjectDetectionModel? preparedModel = null, bool detectionOnly = false)
    {
        try
        {
            if (!testSession) next.Save();
            var archiveChanged = !next.Archive.Equals(settings.Archive, StringComparison.OrdinalIgnoreCase);
            var quotaChanged = next.Storage != settings.Storage;
            var detectionChanged = preparedModel is not null || next.AiEnabled != settings.AiEnabled ||
                !ReferenceEquals(next.Cameras, settings.Cameras) ||
                next.AiEnabled && detectionError is not null ||
                next.AiDetector != settings.AiDetector || next.AiFramesPerSecond != settings.AiFramesPerSecond ||
                next.AiConfidence != settings.AiConfidence ||
                !string.Equals(next.ResolveAiModel(), settings.ResolveAiModel(), StringComparison.OrdinalIgnoreCase);
            settings = next;
            ConfigurePersonTracking();
            configNote = null;
            if (archiveChanged || quotaChanged)
                archive = new Archive(settings.Archive, settings.Storage);
            if (archiveChanged)
            {
                localArchiveDay = null;
                clips = new Dictionary<Guid, IReadOnlyList<Clip>>();
                try { alarms = archive.ReadAlarms().ToList(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { alarms = []; }
            }
            if (archiveChanged) eventHistory.Load(alarms, DateTimeOffset.UtcNow);
            if (!detectionOnly) RestartInputs(preparedModel);
            else if (detectionChanged) StartDetection(preparedModel);
            preparedModel = null;
            RefreshEvents();
            lastRefresh = 0;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or Microsoft.Data.Sqlite.SqliteException)
        { Status.Text = "Could not save settings to this Windows account."; return false; }
        finally { preparedModel?.Dispose(); }
    }

    private void CameraDialog(Camera? old, string? recorderPassword = null)
    {
        var suggestedSource = old is not null && resolvedEventSources.TryGetValue(old.Id, out var mapped) ? mapped : "";
        var dialog = new CameraForm(this, old, recorderPassword, suggestedSource);
        if (dialog.ShowDialog() != true || dialog.Result is not { } camera) return;
        var cameras = settings.Cameras.ToList();
        if (old is null) cameras.Add(camera);
        else cameras[cameras.IndexOf(old)] = camera;
        if (old is not null)
        {
            try
            {
                var access = DeviceAccess.Shared;
                access.RequireTestAfterEdit(AccessKey.Rtsp(new Uri(DeviceAddress.Stream(old))),
                    AccessKey.Rtsp(new Uri(DeviceAddress.Stream(camera))));
                foreach (var sub in new[] { false, true })
                    if (DeviceAddress.CameraStream(old, sub) is { } previousStream &&
                        DeviceAddress.CameraStream(camera, sub) is { } nextStream)
                        access.RequireTestAfterEdit(
                            AccessKey.Rtsp(new Uri(DeviceAddress.Stream(old with { Stream = previousStream }))),
                            AccessKey.Rtsp(new Uri(DeviceAddress.Stream(camera with { Stream = nextStream }))));
                access.RequireTestAfterEdit(AccessKey.Onvif(old), AccessKey.Onvif(camera));
                access.RequireTestAfterEdit(AccessKey.Index(old), AccessKey.Index(camera));
            }
            catch (DeviceAccessException e) { Status.Text = e.Message; return; }
        }
        if (!Save(settings with { Cameras = cameras })) return;
        page = cameras.IndexOf(camera) / layout;
        CameraSearch.Clear();
        RefreshCameraList(camera.Id);
    }

    private void ConnectRecorder_Click(object sender, RoutedEventArgs e) =>
        CameraDialog(null, DefaultRecorder.SavedPassword(settings.Cameras));

    private void Add_Click(object sender, RoutedEventArgs e) => CameraDialog(null);
    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (CameraList.SelectedItem is Camera c) CameraDialog(c);
        else Status.Text = "Select a camera to edit.";
    }
    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (CameraList.SelectedItem is not Camera c) { Status.Text = "Select a camera to remove."; return; }
        if (MessageBox.Show(this, $"Remove {c.Name} from the wall? Its video files will be kept.",
                "Remove camera", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (Save(settings with { Cameras = settings.Cameras.Where(x => x.Id != c.Id).ToList() })) RefreshCameraList();
    }
    private void CameraSearch_Changed(object sender, TextChangedEventArgs e) { if (ready) RefreshCameraList(rebuild: false); }
    private void Camera_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || updating || CameraList.SelectedItem is not Camera camera) { if (ready && !updating) Highlight(); return; }
        var target = settings.Cameras.IndexOf(camera) / layout;
        if (target != page) { page = target; RebuildWall(); } else Highlight();
    }
    private void Settings_Click(object sender, RoutedEventArgs e) => EditSettings();

    private void EditSettings(bool enableAi = false)
    {
        var dialog = new SettingsForm(this, settings, requireAiModel: enableAi);
        if (dialog.ShowDialog() != true) return;
        var detectionOnly = dialog.Ffmpeg == settings.Ffmpeg && dialog.Archive == settings.Archive &&
            dialog.Quota == settings.Storage && dialog.RecorderOffset == settings.RecorderOffsetMinutes;
        if (Save(settings with { Ffmpeg = dialog.Ffmpeg, Archive = dialog.Archive,
                Quota = dialog.Quota, RecorderOffsetMinutes = dialog.RecorderOffset, AiModel = dialog.AiModel,
                AiFramesPerSecond = dialog.AiFramesPerSecond, AiConfidence = dialog.AiConfidence,
                AiEnabled = enableAi || settings.AiEnabled, AiDetector = dialog.AiDetector, RfDetrModel = dialog.RfDetrModel,
                TrailMethod = dialog.TrailMethod },
                dialog.PreparedModel, detectionOnly) && !detectionOnly) RebuildWall();
    }
    private void Layout_Click(object sender, RoutedEventArgs e)
    {
        var first = CameraList.SelectedItem is Camera camera && tiles.ContainsKey(camera.Id)
            ? settings.Cameras.IndexOf(camera) : page * layout;
        layoutBeforeFocus = null;
        layout = int.Parse((string)((Button)sender).Tag, CultureInfo.InvariantCulture);
        page = first / layout;
        RebuildWall();
    }

    private void SelectCameraTile(Camera camera)
    {
        if (!CameraList.Items.Contains(camera)) CameraSearch.Clear();
        CameraList.SelectedItem = camera;
    }

    private void ToggleCameraFocus(Camera camera)
    {
        if (layoutBeforeFocus is { } previous)
        {
            (layout, page) = previous;
            layoutBeforeFocus = null;
        }
        else
        {
            if (layout == 1) return;
            SelectCameraTile(camera);
            layoutBeforeFocus = (layout, page);
            layout = 1;
            page = settings.Cameras.IndexOf(camera);
        }
        RebuildWall();
    }

    private async Task CaptureCameraAsync(Camera camera, Tile tile)
    {
        var takenAt = DateTimeOffset.Now;
        if (tile.Snapshot() is not { } frame) return;
        try
        {
            var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments,
                Environment.SpecialFolderOption.DoNotVerify);
            var path = await Task.Run(() => CameraSnapshot.Save(frame, documents, camera.Name, takenAt));
            Status.Text = $"Snapshot saved to {path}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Status.Text = "Could not save the snapshot to Documents. Check folder access and free space.";
        }
    }

    private void Previous_Click(object sender, RoutedEventArgs e) { if (page > 0) { page--; RebuildWall(); } }
    private void Next_Click(object sender, RoutedEventArgs e) { if (page + 1 < Pages) { page++; RebuildWall(); } }
    private void Live_Click(object sender, RoutedEventArgs e) => SetMode(false);
    private void Playback_Click(object sender, RoutedEventArgs e) => SetMode(true);
    private void Back_Click(object sender, RoutedEventArgs e) => SeekTo(clock.Now.AddSeconds(-15), WantsPlayback);
    private void Forward_Click(object sender, RoutedEventArgs e) => SeekTo(clock.Now.AddSeconds(15), WantsPlayback);
    private void Play_Click(object sender, RoutedEventArgs e)
    {
        RequestPlayback(clock.Now, !WantsPlayback);
        UpdateTimeline(clock.Now);
    }
    private void Day_Changed(object sender, SelectionChangedEventArgs e)
    { if (ready && !updating && playback) SeekTo(DayStart, false); }
    private void Timeline_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!ready || updating || !playback) return;
        var preview = DayStart + TimeSpan.FromSeconds(Timeline.Value);
        PositionLabel.Text = preview.ToLocalTime().ToString("HH:mm:ss  zzz", CultureInfo.InvariantCulture);
        MovePlayhead(preview);
        seek.Stop();
        seek.Start();
    }
    private void Coverage_Changed(object sender, SizeChangedEventArgs e) { if (ready) PaintCoverage(); }
    private Style ModeStyle(bool selected) => (Style)FindResource(selected ? "Active" : "Quiet");

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ready) UpdateEventsPane();
    }

    private void EventsToggle_Click(object sender, RoutedEventArgs e)
    {
        eventsOpen = EventsPanel.Visibility != Visibility.Visible;
        UpdateEventsPane();
    }

    private void UpdateEventsPane()
    {
        var show = eventsOpen ?? ActualWidth >= 1120;
        EventsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        EventsGutter.Width = new GridLength(show ? 16 : 0);
        EventsColumn.Width = new GridLength(show ? 252 : 0);
        EventsButton.Style = ModeStyle(show);
    }

    private void EventFilter_Click(object sender, RoutedEventArgs e)
    {
        var selected = (Button)sender;
        eventFilter = (string)selected.Tag == "All" ? null : (string)selected.Tag;
        foreach (var control in new[] { AllEvents, MotionEvents, PersonEvents })
            control.Style = ModeStyle(control == selected);
        RefreshEvents();
    }

    private void EventSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (JumpButton is not null) JumpButton.IsEnabled = EventList.SelectedItem is EventRow;
    }

    private void EventList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || EventList.SelectedItem is not EventRow row) return;
        OpenEventClip(row);
        e.Handled = true;
    }
    private void Event_Click(object sender, RoutedEventArgs e) => JumpToEvent();
    private void Event_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(EventList, source) is ListBoxItem { Content: EventRow row })
            OpenEventClip(row);
    }
    private void JumpToEvent()
    {
        if (EventList.SelectedItem is not EventRow row) { Status.Text = "Select an event to jump to its time."; return; }
        var camera = settings.Cameras.FirstOrDefault(c => c.Id == row.Alarm.CameraId);
        if (camera is not null)
        {
            CameraSearch.Clear();
            CameraList.SelectedItem = camera;
        }
        SetMode(true, row.Alarm.Time.ToLocalTime());
        playbackEvent = row.Alarm;
        UpdateEventPlaybackStatus();
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        if (importing) return;
        if (CameraList.SelectedItem is not Camera camera) { Status.Text = "Select the camera that recorded the clip."; return; }
        if (ffmpeg is not { } engine) { Status.Text = "Select ffmpeg.exe in Settings before importing."; return; }
        var form = new ImportForm(this, camera.Name, clock.Now);
        if (form.ShowDialog() != true) return;
        importing = true;
        var source = archive;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            Status.Text = "Importing recording…";
            var duration = await MediaEngine.Duration(engine, form.Video, timeout.Token);
            await Task.Run(() => source.AddImport(camera.Id, form.Video, form.Start, duration));
            if (ReferenceEquals(source, archive))
            {
                SeekTo(form.Start, false);
                lastRefresh = 0;
                await RefreshArchive();
                Status.Text = "Clip imported into the shared timeline.";
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException
            or ArgumentOutOfRangeException or Win32Exception)
        { Status.Text = error is FileNotFoundException or ArchiveCapacityException ? error.Message : "The clip could not be imported."; }
        finally { importing = false; }
    }

    private sealed record EventRow(Alarm Alarm, string Camera, Archive Archive, string? Engine)
    {
        public EventThumbnail? Thumbnail { get; set; }
        public string Kind => Alarm.DisplayKind;
        public string Time => Alarm.DisplayTime;
        public Visibility CameraSource => Alarm.ReportedSources.HasFlag(AlarmSource.Camera)
            ? Visibility.Visible : Visibility.Collapsed;
        public Visibility AiSource => Alarm.ReportedSources.HasFlag(AlarmSource.Ai)
            ? Visibility.Visible : Visibility.Collapsed;
        public string Details =>
            $"{Alarm.Topic}\nSource: {(string.IsNullOrEmpty(Alarm.SourceToken) ? "Unavailable" : Alarm.SourceToken)}" +
            (Alarm.ReceivedAt is { } seen ? $"\nReceived: {seen.ToLocalTime():dd MMM HH:mm:ss.fff}" : "");

        public override string ToString() => $"{Kind}, {Camera}, {Time}";
    }

    private sealed class Tile
    {
        public Border Root { get; }
        private readonly TileVideoSurface video;
        private readonly TextBlock message = new() { TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
            FontSize = 12, Margin = new Thickness(6, 8, 6, 0) };
        private readonly TextBlock status = new() { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly TextBlock aiStatus = new() { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly Border aiCaption;
        private readonly Ellipse stateLight = new() { Width = 6, Height = 6, Margin = new Thickness(0, 0, 6, 0) };
        private readonly StackPanel placeholder;
        private readonly Brush idle = (Brush)Application.Current.FindResource("Mut");
        private readonly Brush running = (Brush)Application.Current.FindResource("Online");
        private readonly Brush danger = (Brush)Application.Current.FindResource("Danger");
        private MenuItem? captureItem;
        private WriteableBitmap? bitmap;
        private WriteableBitmap? processedBitmap;
        private TileImageProcessor? imageProcessor;
        private byte[]? retainedPixels;
        private TileImagePreset imagePreset;
        private long? lastLiveFrame;
        private VideoFrameArea? videoArea;
        private IReadOnlyList<PersonTrail>? trailSource;
        private IReadOnlyList<PersonTrail> projectedTrails = [];
        private VideoFrameArea? trailArea;
        public VideoFrameArea? VideoArea => videoArea;
        public long FrameTimestamp { get; private set; }

        public Tile(string? name, string initialStatus)
        {
            var app = Application.Current;
            Root = new Border { Background = (Brush)app.FindResource("Field"), BorderBrush = (Brush)app.FindResource("Line"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Margin = new Thickness(3), ClipToBounds = true };
            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition());
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            video = new TileVideoSurface(running);
            grid.Children.Add(video);
            Root.MouseWheel += (_, e) =>
            {
                if (video.ZoomAt(e.GetPosition(video), e.Delta)) e.Handled = true;
            };
            message.Foreground = idle;
            message.Text = initialStatus;
            placeholder = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            placeholder.Children.Add(new System.Windows.Shapes.Path { Data = (Geometry)app.FindResource("IconCamera"),
                Stroke = idle, StrokeThickness = 1.2, Width = 19, Height = 16, Stretch = Stretch.Uniform,
                Opacity = .68, HorizontalAlignment = HorizontalAlignment.Center });
            placeholder.Children.Add(message);
            grid.Children.Add(placeholder);
            aiStatus.Foreground = (Brush)app.FindResource("Text");
            aiCaption = new Border
            {
                Background = (Brush)app.FindResource("Panel"),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 3, 6, 3),
                Margin = new Thickness(6),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
                Child = aiStatus
            };
            grid.Children.Add(aiCaption);
            if (name is not null)
            {
                var edge = new Border { Background = (Brush)app.FindResource("Panel"), BorderBrush = (Brush)app.FindResource("Line"),
                    BorderThickness = new Thickness(0, 1, 0, 0), CornerRadius = new CornerRadius(0, 0, 7, 7) };
                var bar = new DockPanel { Margin = new Thickness(10, 6, 10, 6) };
                var signal = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
                    MaxWidth = 110, Margin = new Thickness(8, 0, 0, 0) };
                stateLight.Fill = idle;
                status.Foreground = idle;
                signal.Children.Add(stateLight);
                signal.Children.Add(status);
                DockPanel.SetDock(signal, Dock.Right);
                bar.Children.Add(signal);
                bar.Children.Add(new TextBlock { Text = name, Foreground = (Brush)app.FindResource("Text"),
                    FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = name });
                edge.Child = bar;
                Grid.SetRow(edge, 1);
                grid.Children.Add(edge);
            }
            Root.Child = grid;
        }

        public void AddCaptureMenu(Func<Task> capture, TileImagePreset preset = TileImagePreset.Default,
            Action<TileImagePreset>? presetChanged = null)
        {
            var app = Application.Current;
            captureItem = new MenuItem
            {
                Header = "Capture",
                Icon = new System.Windows.Shapes.Path
                {
                    Data = (Geometry)app.FindResource("IconCamera"),
                    Style = (Style)app.FindResource("Glyph")
                },
                IsEnabled = ShowingVideo
            };
            captureItem.Click += async (_, _) => await capture();

            imagePreset = preset;
            var processing = new MenuItem { Header = "Image Processing" };
            AddPreset("Default", TileImagePreset.Default);
            AddPreset("Grayscale", TileImagePreset.Grayscale);
            AddPreset("Otsu Threshold", TileImagePreset.OtsuThreshold);
            AddPreset("Adaptive Threshold", TileImagePreset.AdaptiveThreshold);
            AddPreset("Contrast Enhancement", TileImagePreset.ContrastEnhancement);
            AddPreset("Sharpen", TileImagePreset.Sharpen);
            AddPreset("Edge Detection", TileImagePreset.EdgeDetection);
            Root.ContextMenu = new ContextMenu { Items = { captureItem, processing } };

            void AddPreset(string label, TileImagePreset choice)
            {
                var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = choice == imagePreset };
                item.Click += (_, _) =>
                {
                    foreach (MenuItem option in processing.Items) option.IsChecked = ReferenceEquals(option, item);
                    if (choice == imagePreset) return;
                    imagePreset = choice;
                    presetChanged?.Invoke(choice);
                    RefreshImagePreset();
                };
                processing.Items.Add(item);
            }
        }

        public void SetDetections(IReadOnlyList<DetectionBox> boxes) => video.SetDetections(boxes);

        public void SetPersonTrails(IReadOnlyList<PersonTrail> paths, long timestamp)
        {
            if (!ReferenceEquals(paths, trailSource) || videoArea != trailArea)
            {
                trailSource = paths;
                trailArea = videoArea;
                projectedTrails = paths.Count > 0 && videoArea is { } area
                    ? paths.Select(path => path with
                    {
                        Points = path.Points.Select(point => point with
                        {
                            X = (area.X + point.X * area.Width) / MediaEngine.Width,
                            Y = (area.Y + point.Y * area.Height) / MediaEngine.Height
                        }).ToArray()
                    }).ToArray()
                    : [];
            }
            video.SetTrails(projectedTrails, timestamp);
        }

        public void SetAiStatus(string? text)
        {
            aiStatus.Text = text ?? "";
            aiCaption.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        public void SetLiveFrame(string feedStatus, Frame? frame, long cutoff)
        {
            var live = feedStatus.StartsWith("Live", StringComparison.Ordinal);
            if (!live) SetStatus(feedStatus, true);
            else if (frame is not null)
            {
                Show(frame);
                lastLiveFrame = frame.Timestamp;
            }

            if (lastLiveFrame is not { } latest) return;
            var seconds = (cutoff - latest) / Stopwatch.Frequency;
            if (seconds >= 1)
            {
                status.Text = $"Jitter {seconds} s";
                status.Foreground = stateLight.Fill = danger;
            }
            else if (live) SetStatus("Live", false);
            status.ToolTip = feedStatus;
        }

        public void SetStatus(string text, bool empty)
        {
            if (empty)
            {
                if (ShowingVideo || message.Text != text) Reset(text);
                return;
            }
            status.Text = text;
            status.Foreground = stateLight.Fill = running;
        }

        public void Reset(string text)
        {
            video.Source = null;
            if (captureItem is not null) captureItem.IsEnabled = false;
            message.Text = text;
            status.Text = "";
            status.ToolTip = null;
            status.Foreground = stateLight.Fill = idle;
            placeholder.Visibility = Visibility.Visible;
        }

        public void Show(Frame frame)
        {
            if (frame.RecordedDetections is { } recorded) video.SetDetections(recorded);
            FrameTimestamp = frame.Timestamp;
            videoArea = frame.VideoArea;
            bitmap ??= new WriteableBitmap(MediaEngine.Width, MediaEngine.Height, 96, 96, PixelFormats.Bgr24, null);
            bitmap.WritePixels(new Int32Rect(0, 0, MediaEngine.Width, MediaEngine.Height), frame.Pixels, MediaEngine.Stride, 0);
            if (imagePreset == TileImagePreset.Default) video.Source = bitmap;
            else ShowProcessed(frame.Pixels);
            if (captureItem is not null) captureItem.IsEnabled = true;
            placeholder.Visibility = Visibility.Collapsed;
        }

        private void RefreshImagePreset()
        {
            if (!ShowingVideo || bitmap is null) return;
            if (imagePreset == TileImagePreset.Default)
            {
                video.Source = bitmap;
                return;
            }
            retainedPixels ??= new byte[MediaEngine.Stride * MediaEngine.Height];
            bitmap.CopyPixels(retainedPixels, MediaEngine.Stride, 0);
            ShowProcessed(retainedPixels);
        }

        private void ShowProcessed(byte[] pixels)
        {
            processedBitmap ??= new WriteableBitmap(MediaEngine.Width, MediaEngine.Height, 96, 96, PixelFormats.Bgr24, null);
            imageProcessor ??= new TileImageProcessor();
            processedBitmap.WritePixels(new Int32Rect(0, 0, MediaEngine.Width, MediaEngine.Height),
                imageProcessor.Apply(pixels, imagePreset), MediaEngine.Stride, 0);
            video.Source = processedBitmap;
        }

        public BitmapSource? Snapshot()
        {
            if (!ShowingVideo || bitmap is null) return null;
            var copy = bitmap.Clone();
            copy.Freeze();
            return copy;
        }

        public BitmapSource? DetectionSnapshot()
        {
            if (!ShowingVideo || bitmap is null || videoArea is not { Width: > 0, Height: > 0 } area) return null;
            var image = new CroppedBitmap(bitmap, new Int32Rect(area.X, area.Y, area.Width, area.Height));
            var pixels = new byte[area.Width * area.Height * 3];
            image.CopyPixels(pixels, area.Width * 3, 0);
            var copy = BitmapSource.Create(area.Width, area.Height, 96, 96, PixelFormats.Bgr24, null, pixels, area.Width * 3);
            copy.Freeze();
            return copy;
        }

        public bool ShowingVideo => video.Source is not null;
    }
}
