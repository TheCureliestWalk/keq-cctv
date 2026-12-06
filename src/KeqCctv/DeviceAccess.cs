using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace KeqCctv;

internal enum AccessProtocol { Rtsp, Onvif, Index }
internal enum AccessFailure { Rejected, Locked, Permission, NeedsTest, ProtectionUnavailable, MethodUnavailable }

internal sealed class DeviceAccessException(AccessFailure failure) : IOException(MessageFor(failure))
{
    public AccessFailure Failure { get; } = failure;

    private static string MessageFor(AccessFailure failure) => failure switch
    {
        AccessFailure.Rejected => "Login rejected. Edit the username or password.",
        AccessFailure.Locked => "Device account locked. Check the account on the recorder.",
        AccessFailure.Permission => "Access denied. Check account permissions.",
        AccessFailure.MethodUnavailable => "The device requires an unavailable login method.",
        AccessFailure.NeedsTest => "Credentials changed. Run Test recorder to resume.",
        _ => "Saved login protection is unavailable. Check access to the app settings."
    };

    internal static AccessFailure? FromResponse(HttpStatusCode status, string details = "")
    {
        if (Contains(details, "AccountLocked", "UserLocked", "account is locked", "account locked",
                "user is locked", "user locked")) return AccessFailure.Locked;
        if (Contains(details, "FailedAuthentication", "InvalidCredentials",
                "invalid credentials", "invalid password", "wrong password", "unknown user",
                "invalid username", "incorrect password")) return AccessFailure.Rejected;
        return status switch
        {
            HttpStatusCode.Unauthorized => AccessFailure.Rejected,
            HttpStatusCode.Forbidden => AccessFailure.Permission,
            _ => null
        };
    }

    private static bool Contains(string text, params string[] values) =>
        values.Any(value => text.Contains(value, StringComparison.OrdinalIgnoreCase));
}

internal sealed record AccessKey(string Host, string Revision)
{
    public static AccessKey? Create(Uri endpoint, string username, string password)
    {
        if (username.Length == 0 && password.Length == 0) return null;
        var host = endpoint.IdnHost.TrimEnd('.').ToLowerInvariant();
        var data = JsonSerializer.SerializeToUtf8Bytes(new[] { host, username, password });
        try { return new(host, Convert.ToHexString(SHA256.HashData(data))); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    public static AccessKey? Rtsp(Uri url)
    {
        var fields = url.UserInfo.Split(':', 2);
        return Create(url, Uri.UnescapeDataString(fields[0]),
            fields.Length == 2 ? Uri.UnescapeDataString(fields[1]) : "");
    }

    public static AccessKey? Onvif(Camera camera) =>
        DeviceAddress.Parse(camera.Onvif, "http", "https") is { } url
            ? Create(url, camera.Username, camera.Password) : null;

    public static AccessKey? Index(Camera camera) =>
        Recorder.Endpoint(camera) is { } url ? Create(url, camera.Username, camera.Password) : null;
}

// Failure is null for a replacement that has passed an explicit test.
internal sealed record AccessRecord(AccessFailure? Failure, DateTimeOffset CheckedUtc);

internal sealed class AccessTestRun
{
    private readonly ConcurrentDictionary<AccessKey, byte> attempted = new();
    internal bool TryClaim(AccessKey key) => attempted.TryAdd(key, 0);
    internal void Release(AccessKey key) => attempted.TryRemove(key, out _);
}

internal sealed class DeviceAccess
{
    private readonly object sync = new();
    private readonly Dictionary<AccessKey, Entry> entries = [];
    private readonly Dictionary<string, AccessRecord> records;
    private readonly Action<Dictionary<string, AccessRecord>>? save;
    private bool storeFailed;
    private int acceptedReplacements;
    private static readonly Lazy<DeviceAccess> Default = new(Load);
    public static DeviceAccess Shared => Default.Value;

    internal DeviceAccess(Dictionary<string, AccessRecord>? records = null,
        Action<Dictionary<string, AccessRecord>>? save = null)
    {
        this.records = records is null ? [] : new(records);
        this.save = save;
    }

    public int AcceptedReplacements => Volatile.Read(ref acceptedReplacements);

    private static DeviceAccess Load()
    {
        var path = Path.Combine(Settings.Home, "login-protection.dpapi");
        try
        {
            var existing = Settings.LoadProtected<Dictionary<string, AccessRecord>>(path);
            return new DeviceAccess(existing, records => Settings.SaveProtected(path, records));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or JsonException)
        { return new DeviceAccess { storeFailed = true }; }
    }

    public AccessRecord? Status(AccessKey? key)
    {
        if (key is null) return null;
        lock (sync)
        {
            if (records.TryGetValue(key.Revision, out var status) && status.Failure is not null) return status;
            return storeFailed ? new(AccessFailure.ProtectionUnavailable, DateTimeOffset.UtcNow) : null;
        }
    }

    public void RequireTestAfterEdit(AccessKey? previous, AccessKey? replacement)
    {
        if (previous is null || replacement is null || previous == replacement || previous.Host != replacement.Host) return;
        lock (sync)
        {
            if (!records.TryGetValue(previous.Revision, out var prior) || prior.Failure is null ||
                records.ContainsKey(replacement.Revision)) return;
            Record(replacement, AccessFailure.NeedsTest);
            if (storeFailed) throw new DeviceAccessException(AccessFailure.ProtectionUnavailable);
        }
    }

    public async ValueTask<Lease> Open(AccessKey? key, AccessProtocol protocol, CancellationToken token,
        AccessTestRun? test = null)
    {
        token.ThrowIfCancellationRequested();
        if (key is null) return new Lease(null, null, null, protocol, token, false);
        Entry entry;
        lock (sync)
        {
            if (!entries.TryGetValue(key, out entry!)) entries.Add(key, entry = new());
            ThrowIfBlocked(key, test);
            if (entry.Verified.Contains(protocol) && Status(key) is null)
                return new Lease(this, key, entry, protocol, token, false);
        }

        await entry.Initial.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (sync)
            {
                token.ThrowIfCancellationRequested();
                ThrowIfBlocked(key, test);
                var pending = Status(key)?.Failure == AccessFailure.NeedsTest;
                if (pending && test?.TryClaim(key) != true) throw new DeviceAccessException(AccessFailure.NeedsTest);
                if (!pending && entry.Verified.Contains(protocol))
                {
                    var lease = new Lease(this, key, entry, protocol, token, false);
                    entry.Initial.Release();
                    return lease;
                }
                return new Lease(this, key, entry, protocol, token, true, pending ? test : null);
            }
        }
        catch
        {
            entry.Initial.Release();
            throw;
        }
    }

    private void ThrowIfBlocked(AccessKey key, AccessTestRun? test)
    {
        var error = Status(key)?.Failure;
        if (error is { } failure && (failure != AccessFailure.NeedsTest || test is null))
            throw new DeviceAccessException(failure);
    }

    private void Record(AccessKey key, AccessFailure? failure)
    {
        records[key.Revision] = new(failure, DateTimeOffset.UtcNow);
        try { save?.Invoke(records); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
        { storeFailed = true; }
    }

    internal sealed class Entry
    {
        public SemaphoreSlim Initial { get; } = new(1, 1);
        public HashSet<AccessProtocol> Verified { get; } = [];
        public CancellationTokenSource Stopped { get; } = new();
    }

    internal sealed class Lease(DeviceAccess? guard, AccessKey? key, Entry? entry,
        AccessProtocol protocol, CancellationToken caller, bool initial, AccessTestRun? recovery = null) : IDisposable
    {
        private readonly CancellationTokenSource? linked = entry is null ? null
            : CancellationTokenSource.CreateLinkedTokenSource(caller, entry.Stopped.Token);
        private int holding = initial ? 1 : 0;
        public CancellationToken Token => linked?.Token ?? caller;

        internal void AnonymousResponse()
        {
            if (key is not null) recovery?.Release(key);
        }

        public void Accepted()
        {
            if (guard is null || key is null || entry is null) return;
            lock (guard.sync)
            {
                if (Token.IsCancellationRequested) return;
                if (guard.Status(key)?.Failure == AccessFailure.NeedsTest)
                {
                    guard.Record(key, null);
                    if (!guard.storeFailed) Interlocked.Increment(ref guard.acceptedReplacements);
                }
                entry.Verified.Add(protocol);
            }
            Release();
        }

        public void Reject(AccessFailure failure)
        {
            if (guard is null || key is null || entry is null ||
                failure is not (AccessFailure.Rejected or AccessFailure.Locked)) return;
            lock (guard.sync)
            {
                if (entry.Stopped.IsCancellationRequested) return;
                guard.Record(key, failure);
                _ = entry.Stopped.CancelAsync();
            }
            Release();
        }

        internal DeviceAccessException? BlockedDuringOperation()
        {
            if (caller.IsCancellationRequested) return null;
            var failure = guard?.Status(key)?.Failure;
            return failure is AccessFailure.Rejected or AccessFailure.Locked or AccessFailure.ProtectionUnavailable
                ? new DeviceAccessException(failure.Value) : null;
        }

        internal T Start<T>(Func<CancellationToken, T> start)
        {
            if (guard is null) return start(Token);
            lock (guard.sync)
            {
                if (BlockedDuringOperation() is { } blocked) throw blocked;
                Token.ThrowIfCancellationRequested();
                return start(Token);
            }
        }

        private void Release()
        {
            if (Interlocked.Exchange(ref holding, 0) != 0) entry!.Initial.Release();
        }

        public void Dispose()
        {
            Release();
            linked?.Dispose();
        }
    }
}
