using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace KeqCctv;

internal sealed record DeviceProfile(string Name, string Token, string SourceToken);
internal sealed record DeviceDetails(string Model, Uri? Media, Uri? Events, bool Replay, bool Recording, string Firmware = "");
internal sealed record StreamProfile(string Name, string Stream, string SourceToken);
internal sealed record Notice(DateTimeOffset Time, string Kind, string Topic,
    DateTimeOffset? ReceivedAt = null, string SourceToken = "", string EventId = "", string State = "Active");

internal sealed class Onvif : IDisposable
{
    private static readonly XNamespace Soap = "http://www.w3.org/2003/05/soap-envelope";
    private static readonly XNamespace Address = "http://www.w3.org/2005/08/addressing";
    private static readonly XNamespace Security =
        "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";
    private static readonly XNamespace Utility =
        "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd";
    private static readonly XNamespace Device = "http://www.onvif.org/ver10/device/wsdl";
    private static readonly XNamespace Media = "http://www.onvif.org/ver10/media/wsdl";
    private static readonly XNamespace Events = "http://www.onvif.org/ver10/events/wsdl";
    private static readonly XNamespace Schema = "http://www.onvif.org/ver10/schema";
    private static readonly XNamespace Notification = "http://docs.oasis-open.org/wsn/b-2";
    private const string UsernameProfile =
        "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-username-token-profile-1.0";
    private const string SoapMessageSecurity =
        "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-soap-message-security-1.0";
    private readonly HttpClient client;
    private readonly HttpClient anonymous;
    private readonly Uri endpoint;
    private readonly string username;
    private readonly string password;
    private readonly AccessKey? credentials;
    private readonly DeviceAccess? access;
    private readonly AccessTestRun? test;
    private readonly HashSet<(Uri Endpoint, string Action)> soapLogins = [];
    private TimeSpan deviceOffset;

    public Onvif(string address, string username, string password, HttpMessageHandler? transport = null,
        DeviceAccess? access = null, AccessTestRun? test = null)
    {
        endpoint = DeviceAddress.Parse(address, "http", "https")
            ?? throw new ArgumentException("Enter an HTTP or HTTPS ONVIF device service address.");
        this.username = username;
        this.password = password;
        credentials = AccessKey.Create(endpoint, username, password);
        this.access = access;
        this.test = test;
        var cache = new CredentialCache();
        cache.Add(new Uri(endpoint.GetLeftPart(UriPartial.Authority)), "Digest", new NetworkCredential(username, password));
        client = new HttpClient(transport ?? new HttpClientHandler
        {
            AllowAutoRedirect = false, UseProxy = false, Credentials = credentials is null ? null : cache
        }) { Timeout = TimeSpan.FromSeconds(35) };
        anonymous = transport is not null ? client : new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseProxy = false
        }) { Timeout = TimeSpan.FromSeconds(35) };
    }

    public static string DeviceUrl(string host)
    {
        var input = host.Contains("://", StringComparison.Ordinal) ? host : "http://" + host;
        var url = DeviceAddress.Parse(input, "http", "https")
            ?? throw new ArgumentException("Enter a host or a full ONVIF device service address.");
        if (url.UserInfo.Length != 0) throw new ArgumentException("Enter credentials in the separate fields.");
        return url.AbsolutePath == "/"
            ? new UriBuilder(url) { Path = "/onvif/device_service" }.Uri.AbsoluteUri : url.AbsoluteUri;
    }

    public async Task<DeviceDetails> Inspect(CancellationToken token, bool includeModel = true)
    {
        await AlignClock(token);
        var capability = await Send(endpoint, Device.NamespaceName + "/GetCapabilities",
            new XElement(Device + "GetCapabilities", new XElement(Device + "Category", "All")), token);
        string model = "ONVIF device";
        string firmware = "";
        if (includeModel)
        {
            try
            {
                var info = await Send(endpoint, Device.NamespaceName + "/GetDeviceInformation",
                    new XElement(Device + "GetDeviceInformation"), token);
                var label = string.Join(" ", new[] { Value(info, "Manufacturer"), Value(info, "Model") }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
                if (label.Length > 0) model = label;
                var version = Value(info, "FirmwareVersion").Trim();
                if (version.Length <= 100 && version.All(c => char.IsAsciiLetterOrDigit(c) || ". _-+".Contains(c)))
                    firmware = version;
            }
            catch (IOException e) when (e is not DeviceAccessException || e is DeviceAccessException { Failure: AccessFailure.Permission }) { }
        }
        return new DeviceDetails(model, Service(capability, "Media"), Service(capability, "Events"),
            Service(capability, "Replay") is not null, Service(capability, "Recording") is not null, firmware);
    }

    public async Task<IReadOnlyList<DeviceProfile>> Profiles(Uri media, CancellationToken token)
    {
        var response = await Send(media, Media.NamespaceName + "/GetProfiles", new XElement(Media + "GetProfiles"), token);
        return response.Descendants().Where(x => x.Name.LocalName == "Profiles")
            .Select(x => new DeviceProfile(Value(x, "Name"), (string?)x.Attribute("token") ?? "",
                Value(x, "SourceToken"))).Where(p => p.Token.Length > 0).ToArray();
    }

    public async Task<StreamProfile> Stream(Uri media, DeviceProfile profile, CancellationToken token)
    {
        var response = await Send(media, Media.NamespaceName + "/GetStreamUri", new XElement(Media + "GetStreamUri",
            new XElement(Media + "StreamSetup", new XElement(Schema + "Stream", "RTP-Unicast"),
                new XElement(Schema + "Transport", new XElement(Schema + "Protocol", "RTSP"))),
            new XElement(Media + "ProfileToken", profile.Token)), token);
        var stream = DeviceAddress.Parse(Value(response, "Uri"), "rtsp", "rtsps")
            ?? throw new IOException("The device did not return an RTSP URI.");
        if (stream.IsLoopback || stream.Host == "0.0.0.0" || stream.Host == "[::]")
            stream = new UriBuilder(stream) { Host = endpoint.Host }.Uri;
        return new StreamProfile(profile.Name, stream.AbsoluteUri, profile.SourceToken);
    }

    public async Task<string?> EventSource(DeviceDetails device, Camera camera, CancellationToken token)
    {
        if (camera.SourceToken.Length != 0) return camera.SourceToken;
        if (Recorder.Channel(camera) is not int target)
            return DefaultRecorder.IsDefaultEndpoint(camera.Onvif) ? null : "";
        if (device.Media is null) return null;

        var profiles = await Profiles(device.Media, token);
        var channels = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        foreach (var profile in profiles.Where(p => p.SourceToken.Length != 0).Take(32))
        {
            try
            {
                var result = await Stream(device.Media, profile, token);
                if (Recorder.AdvertisedChannel(new Uri(result.Stream), endpoint.Host) is not int channel) continue;
                if (!channels.TryGetValue(profile.SourceToken, out var values))
                    channels[profile.SourceToken] = values = [];
                values.Add(channel);
            }
            catch (Exception e) when (e is HttpRequestException ||
                e is IOException and not DeviceAccessException or DeviceAccessException { Failure: AccessFailure.Permission }) { }
        }
        var matches = channels.Where(pair => pair.Value.SetEquals([target])).Select(pair => pair.Key).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public async Task Watch(Uri service, string sourceToken, Action<string> status, Action<Notice> receive,
        CancellationToken token)
    {
        var result = await Send(service, Events.NamespaceName + "/EventPortType/CreatePullPointSubscriptionRequest",
            new XElement(Events + "CreatePullPointSubscription",
                new XElement(Events + "InitialTerminationTime", "PT5M")), token);
        var reference = result.Descendants().FirstOrDefault(x => x.Name.LocalName == "SubscriptionReference")
            ?? throw new IOException("The device returned no subscription.");
        var destination = LocalUri(Value(reference, "Address")) ?? throw new IOException("Invalid subscription address.");
        var parameters = reference.Descendants().FirstOrDefault(e => e.Name.LocalName == "ReferenceParameters")?
            .Elements().Select(x =>
            {
                var parameter = new XElement(x);
                parameter.SetAttributeValue(Address + "IsReferenceParameter", "true");
                return parameter;
            }).ToArray() ?? [];
        try
        {
            status("Listening");
            var renewAt = RenewAt(result);
            while (!token.IsCancellationRequested)
            {
                if (DateTimeOffset.UtcNow >= renewAt)
                {
                    var renewal = await Send(destination, "http://docs.oasis-open.org/wsn/bw-2/SubscriptionManager/RenewRequest",
                        new XElement(Notification + "Renew", new XElement(Notification + "TerminationTime", "PT5M")),
                        token, parameters);
                    renewAt = RenewAt(renewal);
                }
                var response = await Send(destination, Events.NamespaceName + "/PullPointSubscription/PullMessagesRequest",
                    new XElement(Events + "PullMessages", new XElement(Events + "Timeout", "PT15S"),
                        new XElement(Events + "MessageLimit", 64)), token, parameters);
                foreach (var alarm in Parse(response, sourceToken)) receive(alarm);
            }
        }
        finally
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await Send(destination, "http://docs.oasis-open.org/wsn/bw-2/SubscriptionManager/UnsubscribeRequest",
                    new XElement(Notification + "Unsubscribe"), timeout.Token, parameters);
            }
            catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException or XmlException) { }
        }
    }

    private static DateTimeOffset RenewAt(XContainer message)
    {
        var options = DateTimeStyles.AssumeUniversal;
        var seconds = DateTimeOffset.TryParse(Value(message, "CurrentTime"), CultureInfo.InvariantCulture, options, out var current) &&
                      DateTimeOffset.TryParse(Value(message, "TerminationTime"), CultureInfo.InvariantCulture, options, out var end)
            ? Math.Clamp((end - current).TotalSeconds * 0.60, 5, 180) : 120;
        return DateTimeOffset.UtcNow.AddSeconds(seconds);
    }

    internal static IEnumerable<Notice> Parse(XContainer response, string sourceToken)
    {
        foreach (var item in response.Descendants().Where(x => x.Name.LocalName == "NotificationMessage"))
        {
            var topic = Value(item, "Topic").Trim();
            var message = item.Descendants().FirstOrDefault(x => x.Attribute("UtcTime") is not null ||
                x.Name == Schema + "Message");
            if (message is null || (string?)message.Attribute("PropertyOperation") is "Initialized" or "Deleted") continue;
            var source = message.Elements().FirstOrDefault(x => x.Name.LocalName == "Source");
            if (sourceToken.Length > 0 && source?.Descendants().Any(x =>
                    string.Equals((string?)x.Attribute("Value"), sourceToken, StringComparison.Ordinal)) != true)
                continue;
            var data = message.Elements().FirstOrDefault(x => x.Name.LocalName == "Data")?.Descendants()
                .Select(x => ((string?)x.Attribute("Name") ?? "", (string?)x.Attribute("Value") ?? ""))
                .Where(x => x.Item1.Length > 0).ToArray() ?? [];
            if (data.Any(x => ActiveField(x.Item1) && (x.Item2.Equals("false", StringComparison.OrdinalIgnoreCase) ||
                    x.Item2.Equals("off", StringComparison.OrdinalIgnoreCase) || x.Item2 == "0"))) continue;
            var kind = ContainsAny(topic, "human", "person", "people") ||
                       data.Any(x => ContainsAny(x.Item1, "human", "person") && ActiveField(x.Item1) ||
                                     ContainsAny(x.Item1, "class", "type") &&
                                     ContainsAny(x.Item2, "human", "person", "people"))
                ? "Person" : ContainsAny(topic, "motion", "cellmotion") ? "Motion" : "";
            if (kind.Length == 0) continue;
            var received = DateTimeOffset.UtcNow;
            var time = DateTimeOffset.TryParse((string?)message.Attribute("UtcTime"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var value) && value.Year is >= 1970 and <= 9998 ? value : received;
            var actualSource = sourceToken.Length != 0 ? sourceToken : source?.Descendants()
                .Where(field => ((string?)field.Attribute("Name")) is "VideoSourceToken" or "SourceToken" or "VideoSourceConfigurationToken")
                .Select(field => (string?)field.Attribute("Value")).FirstOrDefault() ?? "";
            var id = (string?)message.Attribute("EventId") ?? data.FirstOrDefault(field =>
                field.Item1.Equals("EventId", StringComparison.OrdinalIgnoreCase) ||
                field.Item1.Equals("MessageId", StringComparison.OrdinalIgnoreCase)).Item2 ??
                item.Elements().FirstOrDefault(field => field.Name.LocalName == "MessageID")?.Value ?? "";
            yield return new Notice(time.ToUniversalTime(), kind, topic, received,
                actualSource.Length <= 256 ? actualSource : "", id.Length <= 256 ? id : "");
        }
    }

    private static bool ActiveField(string field) =>
        ContainsAny(field, "state", "motion", "active", "alarm", "detected", "logical");

    private static bool ContainsAny(string text, params string[] values) =>
        values.Any(value => text.Contains(value, StringComparison.OrdinalIgnoreCase));

    private Uri? Service(XContainer container, string name)
    {
        var service = container.Descendants().FirstOrDefault(x => x.Name.LocalName == name);
        return service is null ? null : LocalUri((string?)service.Attribute("XAddr") ?? Value(service, "XAddr"));
    }

    private Uri? LocalUri(string value)
    {
        var uri = DeviceAddress.Parse(value, "http", "https");
        if (uri is null || uri.UserInfo.Length > 0) return null;
        // Use the explicitly entered host. Never send a device password to an advertised third-party origin.
        if (uri.IsLoopback || uri.Host == "0.0.0.0" || uri.Host == "[::]")
            uri = new UriBuilder(uri) { Host = endpoint.Host }.Uri;
        if (!uri.Host.Equals(endpoint.Host, StringComparison.OrdinalIgnoreCase) ||
            endpoint.Scheme == "https" && uri.Scheme != "https") return null;
        return uri;
    }

    private async Task AlignClock(CancellationToken token)
    {
        var status = (access ?? DeviceAccess.Shared).Status(credentials)?.Failure;
        if (status is { } failure && (failure != AccessFailure.NeedsTest || test is null))
            throw new DeviceAccessException(failure);
        try
        {
            var result = await Send(endpoint, Device.NamespaceName + "/GetSystemDateAndTime",
                new XElement(Device + "GetSystemDateAndTime"), token, authenticate: false);
            var utc = result.Descendants().FirstOrDefault(x => x.Name.LocalName == "UTCDateTime");
            if (utc is null) return;
            int Number(string name) => int.Parse(Value(utc, name), CultureInfo.InvariantCulture);
            deviceOffset = new DateTimeOffset(Number("Year"), Number("Month"), Number("Day"),
                Number("Hour"), Number("Minute"), Number("Second"), TimeSpan.Zero) - DateTimeOffset.UtcNow;
        }
        catch (Exception e) when (e is IOException or FormatException or ArgumentOutOfRangeException or OverflowException) { }
    }

    private async Task<XDocument> Send(Uri uri, string action, XElement body, CancellationToken token,
        XElement[]? reference = null, bool authenticate = true)
    {
        if (!authenticate) return await SendCore(uri, action, body, token, reference, false).ConfigureAwait(false);
        using var lease = await (access ?? DeviceAccess.Shared).Open(credentials, AccessProtocol.Onvif, token, test)
            .ConfigureAwait(false);
        try
        {
            var xml = await SendCore(uri, action, body, lease.Token, reference, true, lease).ConfigureAwait(false);
            return xml;
        }
        catch (DeviceAccessException e) { lease.Reject(e.Failure); throw; }
        catch (OperationCanceledException) when (lease.BlockedDuringOperation() is { } blocked) { throw blocked; }
    }

    private async Task<XDocument> SendCore(Uri uri, string action, XElement body, CancellationToken token,
        XElement[]? reference, bool authenticate, DeviceAccess.Lease? lease = null, bool soap = false)
    {
        var method = (uri, action);
        var soapCredentials = authenticate && credentials is not null && (soap || soapLogins.Contains(method));
        using var request = Request(uri, action, body, reference, soapCredentials);
        using var response = authenticate
            ? await lease!.Start(ct => (soapCredentials ? anonymous : client)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)).ConfigureAwait(false)
            : await anonymous.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!authenticate && !response.IsSuccessStatusCode)
            throw new IOException($"ONVIF clock returned HTTP {(int)response.StatusCode}.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            Async = true, DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 4_000_000
        });
        XDocument? xml = null;
        try { xml = await XDocument.LoadAsync(reader, LoadOptions.None, timeout.Token).ConfigureAwait(false); }
        catch (XmlException) when (!response.IsSuccessStatusCode) { }
        var fault = xml?.Descendants(Soap + "Fault").FirstOrDefault();
        if (authenticate)
        {
            var details = fault is null ? "" : string.Join(" ", fault.Descendants()
                .Where(x => x.Name == Soap + "Value" || x.Name == Soap + "Text").Select(x => x.Value));
            var sentCredentials = soapCredentials || request.Headers.Authorization is not null;
            var denied = DeviceAccessException.FromResponse(response.StatusCode, details);
            var soapChallenge = fault is not null && (details.Contains("NotAuthorized", StringComparison.OrdinalIgnoreCase) ||
                details.Contains("InvalidSecurity", StringComparison.OrdinalIgnoreCase) || denied == AccessFailure.Rejected);
            if (credentials is not null && !sentCredentials && response.Headers.WwwAuthenticate.Count == 0 &&
                (soapChallenge || response.StatusCode == HttpStatusCode.Unauthorized) && denied != AccessFailure.Locked)
            {
                // The request was declined before any login was sent. Try WS-Security once for this operation.
                response.Dispose();
                var result = await SendCore(uri, action, body, token, reference, true, lease, soap: true).ConfigureAwait(false);
                soapLogins.Add(method);
                return result;
            }
            if (denied == AccessFailure.Locked)
                throw new DeviceAccessException(AccessFailure.Locked);
            if ((denied == AccessFailure.Rejected && !sentCredentials) ||
                (soapCredentials && response.StatusCode == HttpStatusCode.Unauthorized && response.Headers.WwwAuthenticate.Count > 0))
                throw new DeviceAccessException(AccessFailure.MethodUnavailable);
            if (denied is { } failure)
                throw new DeviceAccessException(failure);
            if (soapChallenge ||
                details.Contains("OperationProhibited", StringComparison.OrdinalIgnoreCase))
                throw new DeviceAccessException(AccessFailure.Permission);
            if (response.IsSuccessStatusCode && fault is null)
            {
                if (sentCredentials) lease!.Accepted();
                else lease!.AnonymousResponse();
            }
        }
        if (!response.IsSuccessStatusCode) throw new IOException($"ONVIF returned HTTP {(int)response.StatusCode}.");
        if (fault is not null) throw new IOException("The device returned an ONVIF fault.");
        return xml!;
    }

    private HttpRequestMessage Request(Uri uri, string action, XElement body, XElement[]? reference, bool soapCredentials)
    {
        var header = new XElement(Soap + "Header", new XElement(Address + "Action", action),
            new XElement(Address + "To", uri.AbsoluteUri),
            new XElement(Address + "MessageID", "urn:uuid:" + Guid.NewGuid()),
            new XElement(Address + "ReplyTo",
                new XElement(Address + "Address", "http://www.w3.org/2005/08/addressing/anonymous")));
        if (reference is not null) header.Add(reference);
        if (soapCredentials && credentials is not null)
        {
            var nonce = RandomNumberGenerator.GetBytes(20);
            var creation = (DateTimeOffset.UtcNow + deviceOffset).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            var digest = Convert.ToBase64String(SHA1.HashData([.. nonce, .. Encoding.UTF8.GetBytes(creation + password)]));
            header.Add(new XElement(Security + "Security", new XElement(Security + "UsernameToken",
                new XElement(Security + "Username", username),
                new XElement(Security + "Password", new XAttribute("Type", UsernameProfile + "#PasswordDigest"), digest),
                new XElement(Security + "Nonce", new XAttribute("EncodingType", SoapMessageSecurity + "#Base64Binary"),
                    Convert.ToBase64String(nonce)), new XElement(Utility + "Created", creation))));
        }
        var document = new XElement(Soap + "Envelope", header, new XElement(Soap + "Body", body));
        var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Content = new StringContent(document.ToString(SaveOptions.DisableFormatting), Encoding.UTF8);
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse($"application/soap+xml; charset=utf-8; action=\"{action}\"");
        return request;
    }

    private static string Value(XContainer container, string name) =>
        container.Descendants().FirstOrDefault(x => x.Name.LocalName == name)?.Value ?? "";

    public void Dispose()
    {
        if (!ReferenceEquals(anonymous, client)) anonymous.Dispose();
        client.Dispose();
    }
}
