using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace LiquidTimer.Core;

public enum SyncStatusKind
{
    Disabled,
    Idle,
    Syncing,
    Synced,
    Error,
}

public sealed record SyncStatus(SyncStatusKind Kind, string Message);

/// <summary>
/// Firebase Realtime Database sync over its REST API with anonymous auth.
/// Protocol matches the iOS SyncManager: doc {databaseUrl}/sync/{syncCode}.json?auth=idToken,
/// envelope {schema,updatedAt,deviceId,state}. Last-writer-wins on whole AppState.
/// </summary>
public sealed class SyncService : IDisposable
{
    private const string SignUpUrlBase = "https://identitytoolkit.googleapis.com/v1/accounts:signUp";
    private const string RefreshUrlBase = "https://securetoken.googleapis.com/v1/token";

    private readonly TimerStore _store;
    private readonly ISyncConfigStore _configStore;
    private readonly HttpClient _http;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _debounceDelay;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _statusLock = new();

    private string? _idToken;
    private DateTimeOffset _idTokenExpiresAt = DateTimeOffset.MinValue;
    private bool _dirty;
    private long _dirtyAtMs;
    private CancellationTokenSource? _debounceCts;
    private CancellationTokenSource? _pollCts;
    private Task? _pollTask;
    private bool _active;
    private bool _disposed;
    private SyncStatus _status;

    public SyncConfig Config { get; }
    public SyncStatus Status => _status;

    public event Action<SyncStatus>? StatusChanged;
    public event Action? ConfigChanged;

    public SyncService(
        TimerStore store,
        SyncConfig config,
        ISyncConfigStore configStore,
        HttpMessageHandler? handler = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? debounceDelay = null)
    {
        _store = store;
        Config = config;
        _configStore = configStore;
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _debounceDelay = debounceDelay ?? TimeSpan.FromSeconds(1);
        _dirty = config.Dirty;
        _dirtyAtMs = config.Dirty ? config.DirtyAtMs : 0;
        _status = new SyncStatus(config.Enabled ? SyncStatusKind.Idle : SyncStatusKind.Disabled, config.Enabled ? "Idle" : "Sync disabled");
        _store.LocalSaved += OnLocalSave;
    }

    private long NowMs() => _clock().ToUnixTimeMilliseconds();

    private void SetStatus(SyncStatusKind kind, string message)
    {
        _status = new SyncStatus(kind, message);
        StatusChanged?.Invoke(_status);
    }

    private void SaveConfig()
    {
        Config.Normalize();
        _configStore.Save(Config);
        ConfigChanged?.Invoke();
    }

    public void ResetTokenCache()
    {
        _idToken = null;
        _idTokenExpiresAt = DateTimeOffset.MinValue;
    }

    /// <summary>Call after UI edits Config. Persists and reacts to enable/disable.</summary>
    public void OnConfigChanged()
    {
        var wasEnabled = Config.Enabled;
        SaveConfig();
        if (!Config.Enabled)
        {
            ResetTokenCache();
            StopPolling();
            SetStatus(SyncStatusKind.Disabled, "Sync disabled");
        }
        else if (!wasEnabled)
        {
            ResetTokenCache();
            if (_active)
            {
                StartPolling();
                _ = PullSafeAsync();
            }
            else
            {
                SetStatus(SyncStatusKind.Idle, "Idle");
            }
        }
    }

    /// <summary>Active means app foregrounded: poll every 10s while enabled.</summary>
    public void SetActive(bool active)
    {
        _active = active;
        if (active)
        {
            if (Config.Enabled)
            {
                StartPolling();
                _ = PullSafeAsync();
            }
            else
            {
                SetStatus(SyncStatusKind.Disabled, "Sync disabled");
            }
        }
        else
        {
            StopPolling();
        }
    }

    private void StartPolling()
    {
        StopPolling();
        var cts = new CancellationTokenSource();
        _pollCts = cts;
        _pollTask = PollLoopAsync(cts.Token);
    }

    private void StopPolling()
    {
        try
        {
            _pollCts?.Cancel();
        }
        catch
        {
            // ignore
        }
        _pollCts = null;
        _pollTask = null;
    }

    private async Task PollLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), token);
                if (token.IsCancellationRequested)
                {
                    break;
                }
                await PullAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }

    private void OnLocalSave()
    {
        if (_disposed)
        {
            return;
        }
        _dirty = true;
        _dirtyAtMs = NowMs();
        Config.Dirty = true;
        Config.DirtyAtMs = _dirtyAtMs;
        SaveConfig();
        if (!Config.Enabled)
        {
            return;
        }
        ScheduleDebouncedPush();
    }

    private void ScheduleDebouncedPush()
    {
        _debounceCts?.Cancel();
        var cts = new CancellationTokenSource();
        _debounceCts = cts;
        _ = DebouncedPushAsync(cts.Token);
    }

    private async Task DebouncedPushAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(_debounceDelay, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (token.IsCancellationRequested || _disposed)
        {
            return;
        }
        await PullAsync();
    }

    // MARK: - Public sync entry points

    public async Task SyncNowAsync()
    {
        await PullAsync();
    }

    private async Task PullSafeAsync()
    {
        try
        {
            await PullAsync();
        }
        catch
        {
            // PullAsync already records error status for expected failures.
        }
    }

    /// <summary>Conflict-resolving sync cycle: GET remote, adopt if newer, else conditional PUT.</summary>
    public async Task PullAsync()
    {
        if (_disposed)
        {
            return;
        }
        if (!Config.Enabled)
        {
            SetStatus(SyncStatusKind.Disabled, "Sync disabled");
            return;
        }
        Config.Normalize();
        if (SyncConfig.ConfigurationError(Config) is { } configError)
        {
            SetStatus(SyncStatusKind.Error, configError);
            return;
        }

        await _gate.WaitAsync();
        try
        {
            SetStatus(SyncStatusKind.Syncing, "Syncing…");
            await PullOnceCoreAsync(allowRetryOn412: true);
        }
        catch (OperationCanceledException)
        {
            SetStatus(SyncStatusKind.Idle, "Idle");
        }
        catch (Exception ex)
        {
            SetStatus(SyncStatusKind.Error, ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Unconditional PUT of the local state (used for initial push / tests).</summary>
    public async Task PushAsync()
    {
        if (_disposed)
        {
            return;
        }
        if (!Config.Enabled)
        {
            SetStatus(SyncStatusKind.Disabled, "Sync disabled");
            return;
        }
        Config.Normalize();
        await _gate.WaitAsync();
        try
        {
            SetStatus(SyncStatusKind.Syncing, "Syncing…");
            var snapshotDirtyAt = _dirty ? _dirtyAtMs : 0;
            var envelope = BuildEnvelope(snapshotDirtyAt);
            var result = await SendPutAsync(envelope, ifMatch: null);
            if (!result.Success)
            {
                throw new InvalidOperationException($"HTTP {(int)result.StatusCode}: {result.Body}");
            }
            CommitPush(envelope, result.ETag, snapshotDirtyAt: snapshotDirtyAt);
        }
        catch (Exception ex)
        {
            SetStatus(SyncStatusKind.Error, ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    // MARK: - Core pull/push

    private async Task PullOnceCoreAsync(bool allowRetryOn412)
    {
        var remote = await GetRemoteAsync();

        if (remote is null)
        {
            // Remote null -> push local.
            var initialSnapshot = _dirty ? _dirtyAtMs : 0;
            var envelope = BuildEnvelope(initialSnapshot);
            var result = await SendPutAsync(envelope, ifMatch: null);
            if (!result.Success)
            {
                throw new InvalidOperationException($"HTTP {(int)result.StatusCode}: {result.Body}");
            }
            CommitPush(envelope, result.ETag, snapshotDirtyAt: initialSnapshot);
            return;
        }

        var env = remote.Value.Envelope;
        var etag = remote.Value.ETag;

        if (env.Schema != 1)
        {
            throw new InvalidOperationException($"Unsupported sync schema {env.Schema}");
        }

        if (env.UpdatedAt <= Config.LastRemoteUpdatedAt)
        {
            // Already seen this revision (includes our own echo). Push any pending local changes
            // conditionally, mirroring iOS SyncManager.pullAndReconcile.
            if (_dirty)
            {
                var pendingSnapshot = _dirtyAtMs;
                var pendingEnvelope = BuildEnvelope(pendingSnapshot, env.UpdatedAt);
                await ConditionalPutAsync(pendingEnvelope, etag ?? Config.LastRemoteETag, allowRetryOn412, pendingSnapshot);
            }
            else
            {
                SetStatus(SyncStatusKind.Synced, "Synced");
            }
            return;
        }

        if (env.DeviceId == Config.DeviceId)
        {
            // Newer echo of our own write (e.g. local bookmarks were lost): record, never apply.
            Config.LastRemoteUpdatedAt = env.UpdatedAt;
            Config.LastRemoteETag = etag;
            SaveConfig();
            if (_dirty)
            {
                var pendingSnapshot = _dirtyAtMs;
                var pendingEnvelope = BuildEnvelope(pendingSnapshot, env.UpdatedAt);
                await ConditionalPutAsync(pendingEnvelope, etag ?? Config.LastRemoteETag, allowRetryOn412, pendingSnapshot);
            }
            else
            {
                SetStatus(SyncStatusKind.Synced, "Synced");
            }
            return;
        }

        var dirtySnapshot = _dirtyAtMs;
        var isDirty = _dirty;
        var remoteChangedAt = env.ChangedAt ?? env.UpdatedAt;

        if (!isDirty || CompareConflictTuple(remoteChangedAt, env.DeviceId, dirtySnapshot, Config.DeviceId) > 0)
        {
            // Remote wins by (changedAt, deviceId) or local is clean -> adopt remote without marking dirty.
            Config.LastRemoteUpdatedAt = env.UpdatedAt;
            Config.LastRemoteETag = etag;
            if (_dirtyAtMs == dirtySnapshot)
            {
                ClearDirty();
            }
            SaveConfig();
            _store.ApplyRemote(env.State, _clock());
            SetStatus(SyncStatusKind.Synced, "Synced");
            return;
        }

        // Local dirty and wins (or ties with larger deviceId) -> conditional PUT must win or surface conflict.
        var localEnvelope = BuildEnvelope(dirtySnapshot, env.UpdatedAt);
        await ConditionalPutAsync(localEnvelope, etag, allowRetryOn412, dirtySnapshot);
    }

    private async Task ConditionalPutAsync(
        SyncEnvelope envelope,
        string? etag,
        bool allowRetryOn412,
        long snapshotDirtyAt)
    {
        var putResult = await SendPutAsync(envelope, ifMatch: etag);
        if (putResult.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            if (allowRetryOn412)
            {
                // Re-pull and retry once.
                await PullOnceCoreAsync(allowRetryOn412: false);
                return;
            }
            throw new InvalidOperationException("Sync conflict (HTTP 412) persisted after retry");
        }
        if (!putResult.Success)
        {
            throw new InvalidOperationException($"HTTP {(int)putResult.StatusCode}: {putResult.Body}");
        }
        CommitPush(envelope, putResult.ETag, snapshotDirtyAt);
    }

    private void CommitPush(SyncEnvelope envelope, string? etag, long snapshotDirtyAt)
    {
        Config.LastRemoteUpdatedAt = envelope.UpdatedAt;
        if (etag is not null)
        {
            Config.LastRemoteETag = etag;
        }
        if (_dirtyAtMs == snapshotDirtyAt)
        {
            ClearDirty();
        }
        SaveConfig();
        SetStatus(SyncStatusKind.Synced, "Synced");
    }

    private void ClearDirty()
    {
        _dirty = false;
        _dirtyAtMs = 0;
        Config.Dirty = false;
        Config.DirtyAtMs = 0;
    }

    private static int CompareConflictTuple(long changedAtA, Guid deviceIdA, long changedAtB, Guid deviceIdB)
    {
        var byChangedAt = changedAtA.CompareTo(changedAtB);
        if (byChangedAt != 0)
        {
            return byChangedAt;
        }
        return string.CompareOrdinal(
            deviceIdA.ToString("D").ToLowerInvariant(),
            deviceIdB.ToString("D").ToLowerInvariant());
    }

    private long NextUpdatedAt(long? remoteUpdatedAt = null)
    {
        var nowMs = NowMs();
        var updatedAt = nowMs > Config.LastRemoteUpdatedAt ? nowMs : Config.LastRemoteUpdatedAt + 1;
        if (remoteUpdatedAt is { } remote && remote >= updatedAt)
        {
            updatedAt = remote + 1;
        }
        return updatedAt;
    }

    private SyncEnvelope BuildEnvelope(long changedAt, long? remoteUpdatedAt = null) => new()
    {
        Schema = 1,
        UpdatedAt = NextUpdatedAt(remoteUpdatedAt),
        ChangedAt = changedAt,
        DeviceId = Config.DeviceId,
        State = _store.State,
    };

    private string DocUrl(string idToken)
    {
        var code = SyncConfig.NormalizeSyncCode(Config.SyncCode);
        return $"{Config.DatabaseUrl}/sync/{Uri.EscapeDataString(code)}.json?auth={Uri.EscapeDataString(idToken)}";
    }

    private async Task<RemoteResult?> GetRemoteAsync()
    {
        using var response = await SendAuthorizedAsync(token =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, DocUrl(token));
            request.Headers.TryAddWithoutValidation("X-Firebase-ETag", "true");
            return request;
        });
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"HTTP {(int)response.StatusCode}: {body}");
        }
        var etag = ReadETag(response);
        var trimmed = body.Trim();
        if (trimmed.Length == 0 || trimmed == "null")
        {
            return null;
        }
        var envelope = JsonCodec.DeserializeEnvelope(body);
        return new RemoteResult(envelope, etag);
    }

    private static string? ReadETag(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("ETag", out var values))
        {
            return values.FirstOrDefault();
        }
        return response.Headers.ETag?.Tag;
    }

    private async Task<PutResult> SendPutAsync(SyncEnvelope envelope, string? ifMatch)
    {
        var json = JsonCodec.SerializeEnvelope(envelope);
        using var response = await SendAuthorizedAsync(token =>
        {
            var request = new HttpRequestMessage(HttpMethod.Put, DocUrl(token));
            request.Headers.TryAddWithoutValidation("X-Firebase-ETag", "true");
            if (ifMatch is not null)
            {
                request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
            }
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            return request;
        });
        var body = await response.Content.ReadAsStringAsync();
        return new PutResult(response.IsSuccessStatusCode, response.StatusCode, ReadETag(response), body);
    }

    /// <summary>
    /// Sends a sync document request with the cached anonymous token; on 401 clears the cached
    /// id token (keeping the refresh token) and retries once, mirroring iOS performAuthorized.
    /// </summary>
    private async Task<HttpResponseMessage> SendAuthorizedAsync(Func<string, HttpRequestMessage> createRequest)
    {
        var token = await GetIdTokenAsync();
        var first = await SendOnceAsync(createRequest(token));
        if (first.StatusCode != HttpStatusCode.Unauthorized)
        {
            return first;
        }
        first.Dispose();
        _idToken = null;
        _idTokenExpiresAt = DateTimeOffset.MinValue;
        var refreshed = await GetIdTokenAsync();
        return await SendOnceAsync(createRequest(refreshed));
    }

    private async Task<HttpResponseMessage> SendOnceAsync(HttpRequestMessage request)
    {
        using (request)
        {
            return await _http.SendAsync(request);
        }
    }

    // MARK: - Auth

    private async Task<string> GetIdTokenAsync()
    {
        var now = _clock();
        if (!string.IsNullOrEmpty(_idToken) && now < _idTokenExpiresAt - TimeSpan.FromSeconds(60))
        {
            return _idToken;
        }

        if (!string.IsNullOrEmpty(Config.RefreshToken))
        {
            try
            {
                return await RefreshTokenAsync(Config.RefreshToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or JsonException)
            {
                // Fall through to anonymous sign-up.
            }
        }
        return await SignUpAsync();
    }

    private async Task<string> SignUpAsync()
    {
        var url = $"{SignUpUrlBase}?key={Uri.EscapeDataString(Config.ApiKey)}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new StringContent("{\"returnSecureToken\":true}", Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Auth sign-up failed (HTTP {(int)response.StatusCode}): {body}");
        }
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var idToken = RequireString(root, "idToken");
        var refreshToken = RequireString(root, "refreshToken");
        var expiresIn = ParseExpiresIn(root, "expiresIn");
        Config.RefreshToken = refreshToken;
        SaveConfig();
        _idToken = idToken;
        _idTokenExpiresAt = _clock() + TimeSpan.FromSeconds(expiresIn);
        return idToken;
    }

    private async Task<string> RefreshTokenAsync(string refreshToken)
    {
        var url = $"{RefreshUrlBase}?key={Uri.EscapeDataString(Config.ApiKey)}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new StringContent(
            $"grant_type=refresh_token&refresh_token={Uri.EscapeDataString(refreshToken)}",
            Encoding.UTF8,
            "application/x-www-form-urlencoded");
        using var response = await _http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Token refresh failed (HTTP {(int)response.StatusCode}): {body}");
        }
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var idToken = RequireString(root, "id_token");
        var newRefresh = RequireString(root, "refresh_token");
        var expiresIn = ParseExpiresIn(root, "expires_in");
        Config.RefreshToken = newRefresh;
        SaveConfig();
        _idToken = idToken;
        _idTokenExpiresAt = _clock() + TimeSpan.FromSeconds(expiresIn);
        return idToken;
    }

    private static string RequireString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop))
        {
            throw new InvalidOperationException($"Auth response missing {name}");
        }
        return prop.ValueKind == JsonValueKind.String ? prop.GetString() ?? string.Empty : prop.ToString();
    }

    private static double ParseExpiresIn(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop))
        {
            return 3600;
        }
        if (prop.ValueKind == JsonValueKind.String &&
            double.TryParse(prop.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var number))
        {
            return number;
        }
        return 3600;
    }

    private readonly record struct RemoteResult(SyncEnvelope Envelope, string? ETag);

    private readonly record struct PutResult(bool Success, HttpStatusCode StatusCode, string? ETag, string Body);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _store.LocalSaved -= OnLocalSave;
        _debounceCts?.Cancel();
        StopPolling();
        _http.Dispose();
    }
}
