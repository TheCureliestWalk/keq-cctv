using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace KeqCctv;

internal sealed record RecorderDay(IReadOnlyList<Clip> Tracks, string? Error = null);

internal sealed class Recorder : IDisposable
{
    private static readonly Regex ItemKey = new(@"^items\[(\d+)\]\.(\w+)$", RegexOptions.IgnoreCase);
    private static readonly string[] TimeFormats = ["yyyy-M-d H:mm:ss", "yyyy-M-d HH:mm:ss", "yyyy-MM-dd HH:mm:ss"];
    private readonly Uri endpoint;
    private readonly HttpClient http;
    private readonly TimeSpan offset;
    private readonly AccessKey? credentials;
    private readonly DeviceAccess? access;
    private readonly AccessTestRun? test;

    public Recorder(Uri endpoint, string username, string password, TimeSpan offset, HttpMessageHandler? transport = null,
        DeviceAccess? access = null, AccessTestRun? test = null)
    {
        this.endpoint = endpoint;
        this.offset = offset;
        credentials = AccessKey.Create(endpoint, username, password);
        this.access = access;
        this.test = test;
        var auth = new CredentialCache();
        auth.Add(new Uri(endpoint.GetLeftPart(UriPartial.Authority)), "Digest", new NetworkCredential(username, password));
        http = new HttpClient(transport ?? new HttpClientHandler
        {
            Credentials = credentials is null ? null : auth, UseProxy = false, AllowAutoRedirect = false
        })
        {
            Timeout = TimeSpan.FromSeconds(7),
            MaxResponseContentBufferSize = 1_048_576
        };
    }

    public static Recorder? For(Camera camera, int offsetMinutes, AccessTestRun? test = null, DeviceAccess? access = null)
    {
        var endpoint = Endpoint(camera);
        return endpoint is not null
            ? new Recorder(endpoint, camera.Username, camera.Password, TimeSpan.FromMinutes(Math.Clamp(offsetMinutes, -840, 840)),
                access: access, test: test)
            : null;
    }

    internal static Uri? Endpoint(Camera camera)
    {
        var onvif = DeviceAddress.Parse(camera.Onvif, "http", "https");
        var stream = DeviceAddress.Parse(camera.Stream, "rtsp", "rtsps");
        if (stream is null) return null;
        if (onvif is null && string.Equals(stream.Host, DefaultRecorder.Host, StringComparison.OrdinalIgnoreCase))
            onvif = new Uri(Onvif.DeviceUrl(DefaultRecorder.Host));
        return onvif is not null && onvif.Host.Equals(stream.Host, StringComparison.OrdinalIgnoreCase) ? onvif : null;
    }

    public static int? Channel(Camera camera)
    {
        var uri = DeviceAddress.Parse(camera.Stream, "rtsp", "rtsps");
        if (uri is null) return null;
        if (AdvertisedChannel(uri, uri.Host) is int advertised) return advertised;
        if (camera.RecorderChannel is >= 1 and <= 256 && uri.Host.Equals(DefaultRecorder.Host, StringComparison.OrdinalIgnoreCase)
            && !uri.AbsolutePath.Equals("/cam/realmonitor", StringComparison.OrdinalIgnoreCase))
            return camera.RecorderChannel;
        return null;
    }

    public static int? AdvertisedChannel(Uri stream, string host)
    {
        if (!stream.Host.Equals(host, StringComparison.OrdinalIgnoreCase) ||
            !stream.AbsolutePath.Equals("/cam/realmonitor", StringComparison.OrdinalIgnoreCase)) return null;
        foreach (var part in stream.Query.TrimStart('?').Split('&'))
        {
            var pair = part.Split('=', 2);
            if (pair.Length == 2 && pair[0].Equals("channel", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id is >= 1 and <= 256)
                return id;
        }
        return null;
    }

    public static string[] ReplayUrls(Camera camera, int channel, DateTimeOffset from, DateTimeOffset to, int offsetMinutes)
    {
        var live = new Uri(DeviceAddress.Stream(camera));
        var start = from.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var end = to.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var shift = TimeSpan.FromMinutes(Math.Clamp(offsetMinutes, -840, 840));
        string Old(DateTimeOffset time, TimeSpan zone) =>
            time.ToOffset(zone).ToString("yyyy_MM_dd_HH_mm_ss", CultureInfo.InvariantCulture);
        string Build(string path, string query) => new UriBuilder(live) { Path = path, Query = query }.Uri.AbsoluteUri;
        return [
            Build("/rtsp/playback", FormattableString.Invariant($"channel={channel}&subtype=0&starttime={start}&endtime={end}")),
            Build("/cam/playback", FormattableString.Invariant($"channel={channel}&starttime={Old(from, shift)}&endtime={Old(to, shift)}"))
        ];
    }

    public async Task<IReadOnlyList<Clip>> Index(int channel, DateTimeOffset from, DateTimeOffset to, CancellationToken token)
    {
        if (channel is < 1 or > 256 || to <= from) throw new ArgumentOutOfRangeException(nameof(channel));
        var created = Values(await Get("factory.create", null, token));
        if (!created.TryGetValue("result", out var finder) || finder.Length is 0 or > 32 || !finder.All(char.IsAsciiDigit))
            throw new IOException("The recorder did not create a recording search.");
        try
        {
            var start = FormatLocal(from);
            var end = FormatLocal(to.AddTicks(-1));
            var response = await Get("findFile", finder, token,
                ("condition.Channel", channel.ToString(CultureInfo.InvariantCulture)),
                ("condition.StartTime", start), ("condition.EndTime", end), ("condition.Types[0]", "dav"));
            if (!response.Trim().Equals("OK", StringComparison.OrdinalIgnoreCase) &&
                !response.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
                throw new IOException("The recorder rejected the recording search.");

            var clips = new HashSet<Clip>();
            for (var page = 0; page < 125; page++)
            {
                var body = Values(await Get("findNextFile", finder, token, ("count", "80")));
                if (!body.TryGetValue("found", out var countText) ||
                    !int.TryParse(countText, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count > 80)
                    throw new IOException("The recorder returned an invalid recording index.");
                if (count == 0) return clips.OrderBy(c => c.Start).ToArray();
                foreach (var clip in ParsePage(body, channel, from, to, offset)) clips.Add(clip);
            }
            throw new IOException("The recorder returned too many entries for this date.");
        }
        finally
        {
            await Release("close", finder);
            await Release("destroy", finder);
        }
    }

    private string FormatLocal(DateTimeOffset instant) =>
        instant.ToOffset(offset).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private async Task Release(string action, string finder)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await Get(action, finder, cleanup.Token); }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException) { }
    }

    private async Task<string> Get(string action, string? finder, CancellationToken token,
        params (string Key, string Value)[] fields)
    {
        var query = new List<(string Key, string Value)> { ("action", action) };
        if (finder is not null) query.Add(("object", finder));
        query.AddRange(fields);
        var url = new UriBuilder(endpoint)
        {
            Path = "/cgi-bin/mediaFileFind.cgi",
            Query = string.Join("&", query.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"))
        }.Uri;
        using var lease = await (access ?? DeviceAccess.Shared).Open(credentials, AccessProtocol.Index, token, test)
            .ConfigureAwait(false);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await lease.Start(ct => http.SendAsync(request, ct)).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(lease.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (DeviceAccessException.FromResponse(response.StatusCode, body) is { } failure)
                    throw new DeviceAccessException(failure == AccessFailure.Rejected && request.Headers.Authorization is null &&
                        response.Headers.WwwAuthenticate.Count > 0 ? AccessFailure.MethodUnavailable : failure);
                throw new IOException($"Recorder recording search returned HTTP {(int)response.StatusCode}.");
            }
            if (request.Headers.Authorization is not null) lease.Accepted();
            else lease.AnonymousResponse();
            return body;
        }
        catch (DeviceAccessException e) { lease.Reject(e.Failure); throw; }
        catch (OperationCanceledException) when (lease.BlockedDuringOperation() is { } blocked) { throw blocked; }
    }

    internal static Dictionary<string, string> Values(string response)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var reader = new StringReader(response);
        while (reader.ReadLine() is { } line)
        {
            var split = line.IndexOf('=');
            if (split > 0) result[line[..split].Trim()] = line[(split + 1)..].Trim();
        }
        return result;
    }

    internal static IEnumerable<Clip> ParsePage(IReadOnlyDictionary<string, string> values, int channel,
        DateTimeOffset from, DateTimeOffset to, TimeSpan offset)
    {
        var groups = values.Select(pair => (Pair: pair, Match: ItemKey.Match(pair.Key)))
            .Where(item => item.Match.Success)
            .GroupBy(item => item.Match.Groups[1].Value);
        foreach (var group in groups)
        {
            var item = group.ToDictionary(g => g.Match.Groups[2].Value, g => g.Pair.Value, StringComparer.OrdinalIgnoreCase);
            // Dahua accepts one-based channels in search requests and returns zero-based channel indices.
            if (item.TryGetValue("Channel", out var reported) &&
                (!int.TryParse(reported, NumberStyles.None, CultureInfo.InvariantCulture, out var reportedChannel) ||
                 reportedChannel != channel - 1)) continue;
            if (item.TryGetValue("Type", out var type) && type.Equals("jpg", StringComparison.OrdinalIgnoreCase)) continue;
            if (!item.TryGetValue("StartTime", out var start) || !item.TryGetValue("EndTime", out var end) ||
                !DateTime.TryParseExact(start, TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var a) ||
                !DateTime.TryParseExact(end, TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var b) || b <= a) continue;
            if (a.Year < 1970 || b.Year > 9998) continue;
            var first = new DateTimeOffset(a, offset);
            var last = new DateTimeOffset(b, offset);
            if (last <= from || first >= to) continue;
            yield return new Clip("", first < from ? from : first, last > to ? to : last, channel);
        }
    }

    public void Dispose() => http.Dispose();
}
