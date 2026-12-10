using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;

namespace KeqCctv;

public partial class MainWindow
{
    private readonly Dictionary<Guid, RecorderDay> nvrTracks = [];
    private readonly HashSet<(Guid Id, Clip Clip)> unavailableReplay = [];
    private CancellationTokenSource? nvrLookup;
    private DateTimeOffset? indexedDay;
    private long indexStarted;
    private bool localPlaybackOnly;
    private bool testSession;
    private long storageCheck;
    private bool checkingStorage;

    private long playbackWait;
    private bool WantsPlayback => playbackWait != 0 || clock.Playing;

    private void RequestPlayback(DateTimeOffset position, bool run)
    {
        playbackWait = run && !testSession ? Stopwatch.GetTimestamp() : 0;
        clock.Set(position, run && testSession);
    }

    private void ResumeWhenReady()
    {
        if (playbackWait == 0) return;
        var expired = Stopwatch.GetElapsedTime(playbackWait).TotalSeconds >= 9;
        if (!expired && (nvrLookup is not null && players.Count == 0 ||
                players.Values.Any(state => !state.Player.HasFrame && !state.Player.Failed))) return;
        playbackWait = 0;
        clock.Set(clock.Now, true);
    }

    private void UpdateLiveCaptures()
    {
        if (testSession || ffmpeg is null) return;
        foreach (var camera in settings.Cameras.Where(camera => !camera.Record))
        {
            if (playback)
            {
                if (captures.Remove(camera.Id, out var capture)) _ = capture.Stop();
            }
            else if (!captures.ContainsKey(camera.Id))
                captures[camera.Id] = new Capture(camera, ffmpeg, archive);
        }
    }

    private void CancelRecorderIndex()
    {
        var previous = nvrLookup;
        nvrLookup = null;
        indexedDay = null;
        if (previous is not null) _ = previous.CancelAsync();
        nvrTracks.Clear();
        unavailableReplay.Clear();
    }

    private void RefreshRecorderIndex(bool force = false)
    {
        if (!playback || testSession || localPlaybackOnly) return;
        var day = DayStart;
        if (!force && indexedDay == day && (nvrLookup is not null ||
                Stopwatch.GetElapsedTime(indexStarted).TotalSeconds < 90)) return;
        if (indexedDay != day || force)
        {
            CancelRecorderIndex();
            PaintCoverage();
        }

        var candidates = settings.Cameras
            .Where(c => Recorder.Channel(c) is not null)
            .OrderByDescending(c => tiles.ContainsKey(c.Id))
            .ToArray();
        indexedDay = day;
        indexStarted = Stopwatch.GetTimestamp();
        if (candidates.Length == 0)
        {
            RecorderStatus.Text = "PC archive only";
            return;
        }

        var lookup = new CancellationTokenSource();
        nvrLookup = lookup;
        RecorderStatus.Text = "Checking NVR recordings…";
        _ = IndexByCamera(candidates, day, DayEnd, settings.RecorderOffsetMinutes, lookup);
    }

    private async Task IndexByCamera(Camera[] cameras, DateTimeOffset from, DateTimeOffset to, int offset, CancellationTokenSource request)
    {
        using var limit = new SemaphoreSlim(2);
        try
        {
            await Task.WhenAll(cameras.Select(async camera =>
            {
                await limit.WaitAsync(request.Token);
                try
                {
                    using var device = Recorder.For(camera, offset);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(16));
                    RecorderDay result;
                    try
                    {
                        result = device is null
                            ? new RecorderDay([], "Recorder host mismatch")
                            : new RecorderDay(await device.Index(Recorder.Channel(camera)!.Value, from, to, timeout.Token));
                    }
                    catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException)
                    {
                        if (request.IsCancellationRequested) return;
                        result = new RecorderDay([], e is IOException ? e.Message : "NVR index unavailable");
                    }
                    if (!ReferenceEquals(nvrLookup, request)) return;
                    nvrTracks[camera.Id] = result;
                    PaintCoverage();
                }
                finally { limit.Release(); }
            }));
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(nvrLookup, request))
            {
                nvrLookup = null;
                var successful = nvrTracks.Values.Count(r => r.Error is null);
                RecorderStatus.Text = successful > 0
                    ? $"NVR index ready for {successful} of {cameras.Length} channels"
                    : nvrTracks.Values.FirstOrDefault(r => r.Error is not null)?.Error ?? "No NVR recordings available";
            }
            request.Dispose();
        }
    }

    private Clip? PlaybackClip(Guid camera, DateTimeOffset position)
    {
        if (!localPlaybackOnly && nvrTracks.TryGetValue(camera, out var day) &&
            RecorderLogin(settings.Cameras.First(c => c.Id == camera)) is null &&
            Archive.Find(day.Tracks, position) is { } remote && !unavailableReplay.Contains((camera, remote)))
            return remote;
        return clips.TryGetValue(camera, out var local) ? Archive.Find(local, position) : null;
    }

    private static string? RecorderLogin(Camera camera)
    {
        if (DeviceAddress.Parse(camera.Stream, "rtsp", "rtsps") is null) return null;
        var key = AccessKey.Rtsp(new Uri(DeviceAddress.Stream(camera)));
        return DeviceAccess.Shared.Status(key)?.Failure is { } failure ? new DeviceAccessException(failure).Message : null;
    }

    private void PlaybackSource_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!ready) return;
        localPlaybackOnly = PlaybackSource.SelectedIndex == 1;
        RecorderRefresh.IsEnabled = !localPlaybackOnly;
        CancelRecorderIndex();
        RecorderStatus.Text = localPlaybackOnly ? "PC archive selected" : "";
        StopPlayers();
        PaintCoverage();
        RefreshRecorderIndex();
    }

    private void RefreshRecorder_Click(object sender, RoutedEventArgs e) => RefreshRecorderIndex(force: true);

    private void TestRecorder_Click(object sender, RoutedEventArgs e)
    {
        if (settings.Cameras.Count == 0)
        {
            Status.Text = "Add a camera before testing the recorder.";
            return;
        }

        var access = DeviceAccess.Shared;
        var previous = access.AcceptedReplacements;
        var cameras = settings.Cameras.ToList();
        var tested = cameras.Where(camera => DeviceAddress.Parse(camera.Stream, "rtsp", "rtsps") is not null)
            .Select(camera => AccessKey.Rtsp(new Uri(DeviceAddress.Stream(camera)))).ToHashSet();
        foreach (var camera in settings.Cameras)
        foreach (var sub in new[] { false, true })
        {
            if (DeviceAddress.CameraStream(camera, sub) is not { } stream) continue;
            var paired = camera with { Stream = stream, Onvif = "", SourceToken = "", RecorderChannel = null };
            var key = AccessKey.Rtsp(new Uri(DeviceAddress.Stream(paired)));
            if (access.Status(key)?.Failure == AccessFailure.NeedsTest && tested.Add(key))
                cameras.Add(paired with { Id = Guid.NewGuid(), Name = $"{camera.Name} ({(sub ? "Sub" : "Main")})" });
        }
        new DiagnosticsForm(this, settings with { Cameras = cameras }, ffmpeg).ShowDialog();
        if (access.AcceptedReplacements != previous)
        {
            RestartInputs();
            lastRefresh = 0;
        }
    }

    private async Task RefreshStorage()
    {
        if (testSession || checkingStorage || storageCheck != 0 && Stopwatch.GetElapsedTime(storageCheck).TotalSeconds < 30) return;
        storageCheck = Stopwatch.GetTimestamp();
        checkingStorage = true;
        var active = archive;
        try
        {
            var summary = await Task.Run(() => active.Storage.Inspect(prune: true));
            if (ReferenceEquals(active, archive))
            {
                var warning = summary.Block();
                LocalStorageLabel.Text = warning ?? summary.Usage;
                LocalStorageLabel.Foreground = Theme(warning is null ? "Mut" : "Accent");
                LocalStorageLabel.ToolTip = summary.Usage;
            }
        }
        finally { checkingStorage = false; }
    }
}
