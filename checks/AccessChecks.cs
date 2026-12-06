using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using KeqCctv;

internal static class AccessChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        var host = new Uri("http://nvr.fixture/onvif/device_service");
        var rejected = AccessKey.Create(host, "wrong-user", "fixture-password")!;
        var other = AccessKey.Create(host, "viewer", "fixture-password")!;
        var camera = new Camera(Guid.NewGuid(), "Fixture", "rtsp://wrong-user:fixture-password@NVR.FIXTURE:554/cam/realmonitor",
            host.AbsoluteUri, "wrong-user", "fixture-password", "", false, 0);
        check(AccessKey.Rtsp(new Uri(DeviceAddress.Stream(camera))) == rejected,
            "RTSP user info and ONVIF fields identify the same NVR credentials");
        var saved = new Dictionary<string, AccessRecord>();
        var guard = new DeviceAccess(saved, state => saved = new(state));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var count = 0;
        using (var lead = await guard.Open(rejected, AccessProtocol.Rtsp, token))
        {
            count++;
            var followers = Enumerable.Range(0, 6).Select(async i =>
            {
                try
                {
                    using var lease = await guard.Open(rejected, (AccessProtocol)(i % 3), token);
                    Interlocked.Increment(ref count);
                    return false;
                }
                catch (DeviceAccessException e) { return e.Failure == AccessFailure.Rejected; }
            }).ToArray();
            check(followers.All(f => !f.IsCompleted), "all channels and protocols wait for initial authentication");
            lead.Reject(AccessFailure.Rejected);
            lead.Dispose();
            check((await Task.WhenAll(followers)).All(x => x) && count == 1,
                "six waiting workflows make zero further requests after a rejected login");
        }
        var restarted = new DeviceAccess(saved, state => saved = new(state));
        await Blocked(rejected, new AccessTestRun(), AccessFailure.Rejected);
        restarted.RequireTestAfterEdit(rejected, rejected);
        await Blocked(rejected, new AccessTestRun(), AccessFailure.Rejected);
        restarted.RequireTestAfterEdit(rejected, other);
        await Blocked(other, null, AccessFailure.NeedsTest);
        var test = new AccessTestRun();
        using (await restarted.Open(other, AccessProtocol.Rtsp, token, test)) { }
        await Blocked(other, test, AccessFailure.NeedsTest);
        using (var corrected = await restarted.Open(other, AccessProtocol.Rtsp, token, new AccessTestRun()))
            corrected.Accepted();
        using (await restarted.Open(other, AccessProtocol.Rtsp, token)) { }
        check(restarted.Status(other) is null, "saved changed credentials resume after one successful explicit test");
        await Blocked(rejected, null, AccessFailure.Rejected);

        var wrongPassword = AccessKey.Create(host, "another-viewer", "wrong-password")!;
        using (var invalid = await restarted.Open(wrongPassword, AccessProtocol.Onvif, token))
            invalid.Reject(AccessFailure.Locked);
        await Blocked(wrongPassword, null, AccessFailure.Locked);

        var independent = AccessKey.Create(host, "independent", "fixture-password")!;
        using (await restarted.Open(independent, AccessProtocol.Rtsp, token)) { }
        using (var recovery = await restarted.Open(independent, AccessProtocol.Rtsp, token))
            recovery.Accepted();
        check(restarted.Status(independent) is null, "transient network failures leave the next retry available");
        check(saved.Values.All(x => x.CheckedUtc.Offset == TimeSpan.Zero) &&
            saved.Keys.All(x => x.Length == 64 && !x.Contains("fixture")),
            "persisted authentication state uses opaque credential revisions and UTC timestamps");
        await VerifyWorkflows(check);
        await VerifySoap(check);
        await VerifyDigest(check);

        async Task Blocked(AccessKey key, AccessTestRun? run, AccessFailure expected)
        {
            try
            {
                using var lease = await restarted.Open(key, AccessProtocol.Index, token, run);
                check(false, "a blocked login reached the device");
            }
            catch (DeviceAccessException e) { check(e.Failure == expected, $"connection gate reports {expected}"); }
        }
    }

    private static async Task VerifyWorkflows(Action<bool, string> check)
    {
        var root = Directory.CreateTempSubdirectory("KeqCctv-AuthTest-").FullName;
        const string markerSetting = "KEQ_CCTV_AUTH_FIXTURE_LOG";
        var originalSetting = Environment.GetEnvironmentVariable(markerSetting);
        Environment.SetEnvironmentVariable(markerSetting, root);
        try
        {
            var store = Path.Combine(root, "login-protection.dpapi");
            var guard = new DeviceAccess(save: records => Settings.SaveProtected(store, records));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            var token = timeout.Token;
            var camera = new Camera(Guid.NewGuid(), "Fixture", "rtsp://auth-test.fixture/cam/realmonitor?channel=1",
                "http://auth-test.fixture/onvif/device_service", "viewer", "incorrect-fixture-pass", "", false, 0);
            var ffmpeg = Path.Combine(AppContext.BaseDirectory, "KeqCctv.Checks.exe");
            var archive = new Archive(root);
            var capture = new Capture(camera, ffmpeg, archive, guard);
            try
            {
                var key = AccessKey.Onvif(camera);
                while (guard.Status(key)?.Failure != AccessFailure.Rejected) await Task.Delay(20, token);
                var quarantined = Settings.LoadProtected<Dictionary<string, AccessRecord>>(store);
                check(quarantined?[key!.Revision].Failure == AccessFailure.Rejected,
                    "RTSP rejection is stored with Windows DPAPI");
                var restarted = new DeviceAccess(quarantined);
                var now = DateTimeOffset.UtcNow;
                var clock = new PlaybackClock();
                clock.Set(now, false);
                using var replay = new Replay(ffmpeg, new Clip("", now, now.AddMinutes(1), 1),
                    now, clock, camera, access: restarted);
                await replay.Completion.WaitAsync(token);
                check(replay.Failed && replay.AccessError?.Contains("Login rejected", StringComparison.Ordinal) == true,
                    "NVR replay reports the shared refusal without launching either RTSP variant");
                using var transport = new SoapResponse(HttpStatusCode.OK);
                using var recorder = new Recorder(new Uri(camera.Onvif), camera.Username, camera.Password, TimeSpan.Zero,
                    transport, restarted);
                using var onvif = new Onvif(camera.Onvif, camera.Username, camera.Password, transport, restarted);
                await ExpectFailure(() => recorder.Index(1, now, now.AddMinutes(1), token), AccessFailure.Rejected);
                await ExpectFailure(() => onvif.Inspect(token), AccessFailure.Rejected);
                check(transport.Requests == 0, "recording search and ONVIF make zero requests after a saved rejection");
                var result = await RecorderDiagnostics.Test(camera, new Settings(ffmpeg, root, [camera]), ffmpeg,
                    token, new AccessTestRun(), restarted);
                var csv = RecorderDiagnostics.Csv([result], "test");
                check(result.Login?.Failure == AccessFailure.Rejected && result.FirstFrameMs.Count == 0 &&
                    csv.Contains("Login rejected", StringComparison.Ordinal) && !csv.Contains(camera.Password, StringComparison.Ordinal)
                    && !csv.Contains(camera.Stream, StringComparison.Ordinal) && csv.Contains(result.Login.CheckedUtc.ToString("O")),
                    "Test recorder displays and exports the safe status and timestamp without retrying");
                await Task.Delay(TimeSpan.FromSeconds(4.2), token);
                check(Directory.EnumerateFiles(root, "*.attempt").Count() == 1 &&
                    capture.Status.Contains("Login rejected", StringComparison.Ordinal),
                    "live reconnect stays stopped beyond its normal retry interval");
            }
            finally { await capture.Stop(); }
        }
        finally
        {
            Environment.SetEnvironmentVariable(markerSetting, originalSetting);
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task VerifySoap(Action<bool, string> check)
    {
        const string url = "http://soap-test.fixture/onvif/device_service";
        var address = new Uri(url);
        var guard = new DeviceAccess();
        using var token = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var rejected = new SoapResponse(HttpStatusCode.InternalServerError, "FailedAuthentication");
        using var onvif = new Onvif(url, "viewer", "wrong-fixture-pass", rejected, guard);
        await ExpectFailure(() => onvif.Inspect(token.Token), AccessFailure.Rejected);
        check(rejected.WithCredentials == 1 && rejected.Requests == 3 &&
            guard.Status(AccessKey.Create(address, "viewer", "wrong-fixture-pass"))?.Failure == AccessFailure.Rejected,
            "ONVIF sends credentials once and stops on an explicit SOAP authentication rejection");

        using var restricted = new SoapResponse(HttpStatusCode.Forbidden, "OperationProhibited");
        using var reader = new Onvif(url, "restricted", "fixture-pass", restricted, guard);
        await ExpectFailure(() => reader.Inspect(token.Token), AccessFailure.Permission);
        check(guard.Status(AccessKey.Create(address, "restricted", "fixture-pass")) is null,
            "ONVIF permission errors remain distinct and do not block other services");

        using var locked = new SoapResponse(HttpStatusCode.Forbidden, "AccountLocked");
        using var account = new Onvif(url, "locked", "fixture-pass", locked, guard);
        await ExpectFailure(() => account.Inspect(token.Token), AccessFailure.Locked);
        check(locked.WithCredentials == 1 &&
            guard.Status(AccessKey.Create(address, "locked", "fixture-pass"))?.Failure == AccessFailure.Locked,
            "explicit account lock is reported separately and persisted");
    }

    private static async Task ExpectFailure(Func<Task> operation, AccessFailure expected)
    {
        try { await operation(); }
        catch (DeviceAccessException e) when (e.Failure == expected) { return; }
        throw new InvalidOperationException($"Operation did not report {expected}.");
    }

    private static async Task VerifyDigest(Action<bool, string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var url = $"http://127.0.0.1:{port}/onvif/device_service";
        var guard = new DeviceAccess();
        var submissions = 0;
        var challenges = 0;
        var includedSoap = false;

        var server = Serve();
        try
        {
            using var good = new Onvif(url, "viewer", "fixture-password", access: guard);
            var details = await good.Inspect(token, includeModel: false);
            check(details.Media is not null && submissions == 0,
                "public ONVIF capabilities do not submit or validate credentials");
            await good.Profiles(details.Media!, token);
            check(submissions == 1 && challenges > 0 && !includedSoap,
                "later HTTP Digest challenge accepts one credential submission without SOAP credentials");

            using var bad = new Onvif(url, "invalid-user", "fixture-password", access: guard);
            await ExpectFailure(() => bad.Profiles(details.Media!, token), AccessFailure.Rejected);
            await ExpectFailure(() => bad.Profiles(details.Media!, token), AccessFailure.Rejected);
            check(submissions == 2 && !includedSoap, "Digest rejection is final after a single credential submission");
            var address = new Uri(url);
            var prior = AccessKey.Create(address, "invalid-user", "fixture-password")!;
            var replacement = AccessKey.Create(address, "viewer", "corrected-fixture-password")!;
            guard.RequireTestAfterEdit(prior, replacement);
            using var corrected = new Onvif(url, "viewer", "corrected-fixture-password", access: guard, test: new AccessTestRun());
            await corrected.Inspect(token, includeModel: false);
            check(guard.Status(replacement)?.Failure == AccessFailure.NeedsTest, "public ONVIF responses leave edited credentials pending");
            await corrected.Profiles(details.Media!, token);
            check(guard.Status(replacement) is null && submissions == 3, "ONVIF recovery resumes only after an authenticated operation succeeds");
        }
        finally
        {
            await timeout.CancelAsync();
            try { await server; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        async Task Serve()
        {
            while (true)
            {
                using var connection = await listener.AcceptTcpClientAsync(token);
                using var stream = connection.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                _ = await reader.ReadLineAsync(token);
                string? auth = null;
                var length = 0;
                while (await reader.ReadLineAsync(token) is { Length: > 0 } header)
                {
                    if (header.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)) auth = header;
                    if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        length = int.Parse(header[(header.IndexOf(':') + 1)..].Trim());
                }
                var payload = new char[length];
                if (length > 0) await reader.ReadBlockAsync(payload, token);
                if (payload.AsSpan().Contains("UsernameToken", StringComparison.Ordinal)) includedSoap = true;
                var capabilities = payload.AsSpan().Contains("GetCapabilities", StringComparison.Ordinal);
                var publicOperation = capabilities || payload.AsSpan().Contains("GetSystemDateAndTime", StringComparison.Ordinal);
                if (!publicOperation)
                {
                    if (auth is null) Interlocked.Increment(ref challenges);
                    else Interlocked.Increment(ref submissions);
                }
                var ok = publicOperation || auth?.Contains("username=\"viewer\"", StringComparison.Ordinal) == true;
                var body = capabilities ? $"<Reply><Media><XAddr>http://127.0.0.1:{port}/media</XAddr></Media></Reply>" : "<Reply/>";
                var response = ok ? $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"
                    : "HTTP/1.1 401 Unauthorized\r\nWWW-Authenticate: Digest realm=\"fixture\", nonce=\"0123456789abcdef\", algorithm=MD5, qop=\"auth\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token);
            }
        }
    }

    private sealed class SoapResponse(HttpStatusCode code, string fault = "") : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public int WithCredentials { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            var payload = request.Content is null ? "" : await request.Content.ReadAsStringAsync(token);
            var authenticating = payload.Contains("UsernameToken", StringComparison.Ordinal);
            if (!authenticating && !payload.Contains("GetSystemDateAndTime", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            if (authenticating) WithCredentials++;
            var soap = authenticating && fault.Length > 0 ?
                $"<s:Fault><s:Code><s:Value>{fault}</s:Value></s:Code></s:Fault>" : "<Reply/>";
            return new HttpResponseMessage(authenticating ? code : HttpStatusCode.OK)
            {
                Content = new StringContent($"<s:Envelope xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\"><s:Body>{soap}</s:Body></s:Envelope>",
                    Encoding.UTF8, "application/soap+xml")
            };
        }
    }
}
