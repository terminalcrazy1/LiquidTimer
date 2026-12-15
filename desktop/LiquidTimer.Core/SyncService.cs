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
/// envelope {schema,updatedAt,changedAt,deviceId,state}. Three-way pull-merge-push against the
/// persisted last-synced base state, with remote-primary entry-id union merge for history.
/// Desktop pushes promptly on local saves and listens to the RTDB SSE stream, with an
/// always-on safety poll while active and enabled (SSE remains the fast path).
/// </summary>
public sealed class SyncService : IDisposable
{
    private const string SignUpUrlBase = "https://identitytoolkit.googleapis.com/v1/accounts:signUp";
    private const string RefreshUrlBase = "https://securetoken.googleapis.com/v1/token";
    private const int CurrentSchema = 2;
    private const int LegacySchema = 1;

    private static readonly TimeSpan[] DefaultReconnectDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30),
    ];

    private readonly TimerStore _store;
    private readonly ISyncConfigStore _configStore;
    private readonly HttpClient _http;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _debounceDelay;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _streamLivenessTimeout;
    private readonly IReadOnlyList<TimeSpan> _reconnectDelays;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _cycleLock = new();
    private readonly object _streamLifecycleLock = new();

    private string? _idToken;
    private DateTimeOffset _idTokenExpiresAt = DateTimeOffset.MinValue;
    private bool _dirty;
    private long _dirtyAtMs;
    private CancellationTokenSource? _debounceCts;
    private CancellationTokenSource? _pollCts;
    private Task? _pollTask;
    private CancellationTokenSource? _streamCts;
    private Task? _streamTask;
    private string? _streamConfigSignature;
    private string _baseConfigSignature = string.Empty;
    private bool _cycleRunning;
    private bool _cyclePending;
    private Task? _cycleTask;
    private bool _knownEnabled;
    private volatile bool _streamConnected;
    private volatile bool _active;
    private volatile bool _disposed;
    private SyncStatus _status;

    public SyncConfig Config { get; }
    public SyncStatus Status => _status;
    public bool IsStreamConnected => _streamConnected;

    public event Action<SyncStatus>? StatusChanged;
    public event Action? ConfigChanged;

    public SyncService(
        TimerStore store,
        SyncConfig config,
        ISyncConfigStore configStore,
        HttpMessageHandler? handler = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? debounceDelay = null,
        TimeSpan? pollInterval = null,
        TimeSpan? streamLivenessTimeout = null,
        IReadOnlyList<TimeSpan>? streamReconnectDelays = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _store = store;
        Config = config;
        _configStore = configStore;
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _debounceDelay = debounceDelay ?? TimeSpan.FromMilliseconds(50);
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(10);
        _streamLivenessTimeout = streamLivenessTimeout ?? TimeSpan.FromSeconds(75);
        _reconnectDelays = streamReconnectDelays ?? DefaultReconnectDelays;
        _delay = delay ?? ((duration, token) => Task.Delay(duration, token));
        _dirty = config.Dirty;
        _dirtyAtMs = config.Dirty ? config.DirtyAtMs : 0;
        _knownEnabled = config.Enabled;
        _baseConfigSignature = BaseConfigSignature();
        _status = new SyncStatus(config.Enabled ? SyncStatusKind.Idle : SyncStatusKind.Disabled, config.Enabled ? "Idle" : "Sync disabled");
        _store.LocalSaved += OnLocalSave;
    }

    private long NowMs() => _clock().ToUnixTimeMilliseconds();

    private Task DelayAsync(TimeSpan duration, CancellationToken token) => _delay(duration, token);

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

    private string ConfigSignature() =>
        $"{Config.ApiKey}\u0001{Config.DatabaseUrl}\u0001{Config.SyncCode}";

    /// <summary>Sync-document identity: base state is cleared when database/code changes.</summary>
    private string BaseConfigSignature() =>
        $"{SyncConfig.NormalizeDatabaseUrl(Config.DatabaseUrl)}\u0001{SyncConfig.NormalizeSyncCode(Config.SyncCode)}";

    /// <summary>Call after UI edits Config. Persists and reacts to enable/disable.</summary>
    public void OnConfigChanged()
    {
        var nowEnabled = Config.Enabled;
        var wasEnabled = _knownEnabled;
        _knownEnabled = nowEnabled;
        var baseSignature = BaseConfigSignature();
        if (baseSignature != _baseConfigSignature)
        {
            _baseConfigSignature = baseSignature;
            Config.SetBaseState(null);
        }
        SaveConfig();
        if (!nowEnabled)
        {
            ResetTokenCache();
            CancelDebounce();
            StopFallbackPolling();
            StopStream();
            SetStatus(SyncStatusKind.Disabled, "Sync disabled");
            return;
        }

        var signature = ConfigSignature();
        if (!wasEnabled)
        {
            ResetTokenCache();
            if (_active)
            {
                StartStream();
                StartFallbackPolling();
                _ = PullSafeAsync();
            }
            else
            {
                SetStatus(SyncStatusKind.Idle, "Idle");
            }
            return;
        }

        if (_active && signature != _streamConfigSignature)
        {
            // Enabled config changed while active: reconnect stream with new endpoint/token.
            ResetTokenCache();
            StartStream();
            StartFallbackPolling();
            _ = PullSafeAsync();
        }
    }

    /// <summary>
    /// Active means app foregrounded/visible. Starts SSE stream + fallback poll when enabled;
    /// deactivation stops the stream and best-effort flushes any dirty local state.
    /// </summary>
    public void SetActive(bool active)
    {
        _active = active;
        if (active)
        {
            if (Config.Enabled)
            {
                StartStream();
                StartFallbackPolling();
                _ = PullSafeAsync();
            }
            else
            {
                SetStatus(SyncStatusKind.Disabled, "Sync disabled");
            }
        }
        else
        {
            CancelDebounce();
            StopStream();
            StopFallbackPolling();
            if (Config.Enabled && _dirty)
            {
                _ = FlushSafeAsync();
            }
        }
    }

    // MARK: - Stream lifecycle

    private void StartStream()
    {
        StopStream();
        if (_disposed || !Config.Enabled || !_active)
        {
            return;
        }
        Config.Normalize();
        if (SyncConfig.ConfigurationError(Config) is not null)
        {
            return;
        }
        var cts = new CancellationTokenSource();
        lock (_streamLifecycleLock)
        {
            _streamCts = cts;
            _streamConnected = false;
            _streamConfigSignature = ConfigSignature();
        }
        _streamTask = StreamLoopAsync(cts);
    }

    private void StopStream()
    {
        CancellationTokenSource? cts;
        lock (_streamLifecycleLock)
        {
            _streamConnected = false;
            _streamConfigSignature = null;
            cts = _streamCts;
            _streamCts = null;
            _streamTask = null;
        }
        try
        {
            cts?.Cancel();
        }
        catch
        {
            // ignore
        }
    }

    private void SetStreamConnected(CancellationTokenSource cts, bool connected)
    {
        lock (_streamLifecycleLock)
        {
            if (ReferenceEquals(_streamCts, cts))
            {
                _streamConnected = connected;
            }
        }
    }

    private async Task StreamLoopAsync(CancellationTokenSource cts)
    {
        var token = cts.Token;
        var attempt = 0;
        try
        {
            while (!token.IsCancellationRequested && !_disposed && Config.Enabled && _active)
            {
                Config.Normalize();
                if (SyncConfig.ConfigurationError(Config) is not null)
                {
                    break;
                }

                var tokenExpired = false;
                try
                {
                    using var response = await ConnectStreamAsync(token);
                    if (!response.IsSuccessStatusCode)
                    {
                        throw new InvalidOperationException($"Stream HTTP {(int)response.StatusCode}");
                    }
                    SetStreamConnected(cts, true);
                    attempt = 0;
                    tokenExpired = await ReadStreamAsync(response, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (OperationCanceledException)
                {
                    // Connection aborted; fall through to reconnect.
                }
                catch (Exception)
                {
                    // Network/HTTP stream failure; fall through to reconnect with backoff.
                }
                finally
                {
                    SetStreamConnected(cts, false);
                }

                if (token.IsCancellationRequested || _disposed || !Config.Enabled || !_active)
                {
                    break;
                }
                if (tokenExpired)
                {
                    // Reconnect immediately; GetIdTokenAsync refreshes the expiring token.
                    continue;
                }
                if (_reconnectDelays.Count == 0)
                {
                    continue;
                }
                var delay = _reconnectDelays[Math.Min(attempt, _reconnectDelays.Count - 1)];
                attempt++;
                try
                {
                    await DelayAsync(delay, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            lock (_streamLifecycleLock)
            {
                if (ReferenceEquals(_streamCts, cts))
                {
                    _streamConnected = false;
                }
            }
            cts.Dispose();
        }
    }

    private async Task<HttpResponseMessage> ConnectStreamAsync(CancellationToken token)
    {
        var idToken = await GetIdTokenAsync();
        var response = await SendStreamOnceAsync(idToken, token);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            ResetTokenCache();
            var refreshed = await GetIdTokenAsync();
            response = await SendStreamOnceAsync(refreshed, token);
        }
        return response;
    }

    private async Task<HttpResponseMessage> SendStreamOnceAsync(string idToken, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, DocUrl(idToken));
        request.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
    }

    /// <summary>
    /// Reads SSE lines until EOF, liveness timeout, token expiry, or cancellation.
    /// Returns true when the cached token is (or just became) expired and the caller should
    /// reconnect immediately with a refreshed token.
    /// </summary>
    private async Task<bool> ReadStreamAsync(HttpResponseMessage response, CancellationToken token)
    {
        var stream = await response.Content.ReadAsStreamAsync(token);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var parser = new SseParser();
        while (!token.IsCancellationRequested)
        {
            var expiryAt = _idTokenExpiresAt - TimeSpan.FromSeconds(60);
            var expiryRemaining = expiryAt - _clock();
            if (expiryRemaining <= TimeSpan.Zero)
            {
                return true;
            }
            var timeout = expiryRemaining < _streamLivenessTimeout ? expiryRemaining : _streamLivenessTimeout;
            if (timeout <= TimeSpan.Zero)
            {
                return true;
            }

            using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            var readTask = reader.ReadLineAsync(raceCts.Token).AsTask();
            var delayTask = DelayAsync(timeout, raceCts.Token);
            var completed = await Task.WhenAny(readTask, delayTask);
            if (completed == delayTask)
            {
                raceCts.Cancel();
                Observe(readTask);
                if (token.IsCancellationRequested)
                {
                    return false;
                }
                // Timeout: expired token reconnects immediately, staleness reconnects with backoff.
                return _clock() >= expiryAt;
            }

            raceCts.Cancel();
            Observe(delayTask);
            string? line;
            try
            {
                line = await readTask;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return false;
            }
            if (line is null)
            {
                return false;
            }

            if (parser.FeedLine(line) is { } ev)
            {
                // Never apply SSE payloads directly: any put/patch conservatively triggers
                // a coalesced reconcile cycle using the existing GET/ETag/PUT logic.
                if (ev.Kind is SseEventKind.Put or SseEventKind.Patch)
                {
                    ScheduleCoalescedPush(TimeSpan.Zero);
                }
            }
        }
        return false;
    }

    private static void Observe(Task task)
    {
        _ = task.ContinueWith(
            t => { _ = t.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    // MARK: - Fallback polling

    private void StartFallbackPolling()
    {
        StopFallbackPolling();
        if (_disposed || !Config.Enabled || !_active)
        {
            return;
        }
        var cts = new CancellationTokenSource();
        _pollCts = cts;
        _pollTask = FallbackPollLoopAsync(cts.Token);
    }

    private void StopFallbackPolling()
    {
        var cts = _pollCts;
        _pollCts = null;
        _pollTask = null;
        try
        {
            cts?.Cancel();
        }
        catch
        {
            // ignore
        }
    }

    private async Task FallbackPollLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await DelayAsync(_pollInterval, token);
                if (token.IsCancellationRequested)
                {
                    break;
                }
                if (_disposed || !Config.Enabled || !_active)
                {
                    break;
                }
                // Safety net: always poll while active and enabled. The stream remains the
                // fast path, but a connected stream can still miss or stall events.
                await PullSafeAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }

    // MARK: - Immediate/coalesced local push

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
        if (_active)
        {
            ScheduleCoalescedPush(_debounceDelay);
        }
    }

    private void ScheduleCoalescedPush(TimeSpan delay)
    {
        if (_disposed || !Config.Enabled || !_active)
        {
            return;
        }
        _debounceCts?.Cancel();
        var cts = new CancellationTokenSource();
        _debounceCts = cts;
        _ = CoalescedTriggerAsync(delay, cts.Token);
    }

    private void CancelDebounce()
    {
        var cts = _debounceCts;
        _debounceCts = null;
        try
        {
            cts?.Cancel();
        }
        catch
        {
            // ignore
        }
    }

    private async Task CoalescedTriggerAsync(TimeSpan delay, CancellationToken token)
    {
        try
        {
            await DelayAsync(delay, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (token.IsCancellationRequested || _disposed)
        {
            return;
        }
        if (!Config.Enabled || !_active)
        {
            return;
        }
        await PullSafeAsync();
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

    private async Task FlushSafeAsync()
    {
        try
        {
            await FlushAsync();
        }
        catch
        {
            // best-effort background flush
        }
    }

    /// <summary>Best-effort flush of pending dirty local state (used on deactivation/background).</summary>
    public async Task FlushAsync()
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
        if (!_dirty)
        {
            return;
        }
        Config.Normalize();
        if (SyncConfig.ConfigurationError(Config) is { } configError)
        {
            SetStatus(SyncStatusKind.Error, configError);
            return;
        }
        await PullSafeAsync();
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
        await RequestCycleAsync();
    }

    /// <summary>
    /// Runs at most one sync cycle at a time. Callers arriving while a cycle is running set a
    /// pending flag and share the same in-flight loop, which runs one more cycle when done.
    /// </summary>
    private Task RequestCycleAsync()
    {
        lock (_cycleLock)
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }
            if (_cycleRunning)
            {
                _cyclePending = true;
                return _cycleTask ?? Task.CompletedTask;
            }
            _cycleRunning = true;
            var task = CycleLoopAsync();
            _cycleTask = task;
            return task;
        }
    }

    private async Task CycleLoopAsync()
    {
        try
        {
            while (true)
            {
                lock (_cycleLock)
                {
                    _cyclePending = false;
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

                lock (_cycleLock)
                {
                    if (!_cyclePending || _disposed)
                    {
                        _cycleRunning = false;
                        return;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            lock (_cycleLock)
            {
                _cycleRunning = false;
            }
            SetStatus(SyncStatusKind.Error, ex.Message);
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
        // Snapshot local state and dirty metadata before the network fetch so a concurrent
        // local save cannot be overwritten by an adopt/merge or have its dirty flag cleared.
        var dirtyAtFetchStart = _dirty ? _dirtyAtMs : 0;
        var wasDirtyAtFetchStart = _dirty;
        var localAtFetchStart = _store.State;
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

        if (env.Schema != LegacySchema && env.Schema != CurrentSchema)
        {
            throw new InvalidOperationException($"Unsupported sync schema {env.Schema}");
        }

        if (env.UpdatedAt <= Config.LastRemoteUpdatedAt)
        {
            // Already seen this revision (includes our own echo). Push any pending local changes
            // conditionally, merging remote history into local first when remote is another device.
            if (_dirty)
            {
                var pendingSnapshot = _dirtyAtMs;
                if (env.DeviceId != Config.DeviceId)
                {
                    MergeLocalHistoryWithRemote(env.State.History);
                }
                var pendingEnvelope = BuildEnvelope(pendingSnapshot, env.UpdatedAt);
                await ConditionalPutAsync(pendingEnvelope, etag ?? Config.LastRemoteETag, allowRetryOn412, pendingSnapshot);
            }
            else
            {
                if (Config.BaseState() is null)
                {
                    Config.SetBaseState(env.State);
                    SaveConfig();
                }
                if (env.Schema == LegacySchema)
                {
                    var promotedEnvelope = BuildEnvelope(
                        changedAt: env.ChangedAt ?? env.UpdatedAt,
                        remoteUpdatedAt: env.UpdatedAt,
                        state: _store.State);
                    await ConditionalPutAsync(promotedEnvelope, etag ?? Config.LastRemoteETag, allowRetryOn412, snapshotDirtyAt: 0);
                }
                else
                {
                    SetStatus(SyncStatusKind.Synced, "Synced");
                }
            }
            return;
        }

        if (env.DeviceId == Config.DeviceId)
        {
            // Newer echo of our own write (e.g. local bookmarks were lost): record, never apply/merge.
            Config.LastRemoteUpdatedAt = env.UpdatedAt;
            Config.LastRemoteETag = etag;
            Config.SetBaseState(env.State);
            SaveConfig();
            if (_dirty)
            {
                var pendingSnapshot = _dirtyAtMs;
                var pendingEnvelope = BuildEnvelope(pendingSnapshot, env.UpdatedAt);
                await ConditionalPutAsync(pendingEnvelope, etag ?? Config.LastRemoteETag, allowRetryOn412, pendingSnapshot);
            }
            else if (env.Schema == LegacySchema)
            {
                var promotedEnvelope = BuildEnvelope(
                    changedAt: env.ChangedAt ?? env.UpdatedAt,
                    remoteUpdatedAt: env.UpdatedAt,
                    state: env.State);
                await ConditionalPutAsync(promotedEnvelope, etag ?? Config.LastRemoteETag, allowRetryOn412, snapshotDirtyAt: 0);
            }
            else
            {
                SetStatus(SyncStatusKind.Synced, "Synced");
            }
            return;
        }

        var remoteChangedAt = env.ChangedAt ?? env.UpdatedAt;

        // A local save raced the fetch: re-run once with a fresh snapshot, then fall back to
        // the current local state so the retry stays bounded.
        var currentDirtyAt = _dirty ? _dirtyAtMs : 0;
        if (_dirty != wasDirtyAtFetchStart || currentDirtyAt != dirtyAtFetchStart)
        {
            if (allowRetryOn412)
            {
                await PullOnceCoreAsync(allowRetryOn412: false);
                return;
            }
            dirtyAtFetchStart = currentDirtyAt;
            wasDirtyAtFetchStart = _dirty;
            localAtFetchStart = _store.State;
        }

        var baseState = Config.BaseState();
        bool preferLocalRuntime;
        if (!wasDirtyAtFetchStart)
        {
            preferLocalRuntime = false;
        }
        else if (baseState is not null)
        {
            var localRuntimeChanged = !StateMerge.RuntimeEqual(baseState, localAtFetchStart);
            var remoteRuntimeChanged = !StateMerge.RuntimeEqual(baseState, env.State);
            if (localRuntimeChanged && !remoteRuntimeChanged)
            {
                preferLocalRuntime = true;
            }
            else if (!localRuntimeChanged && remoteRuntimeChanged)
            {
                preferLocalRuntime = false;
            }
            else if (localRuntimeChanged && remoteRuntimeChanged)
            {
                preferLocalRuntime = dirtyAtFetchStart >= remoteChangedAt;
            }
            else
            {
                preferLocalRuntime = false;
            }
        }
        else
        {
            preferLocalRuntime = dirtyAtFetchStart >= remoteChangedAt;
        }
        var merged = StateMerge.Merge(baseState, localAtFetchStart, env.State, preferLocalRuntime);

        if (!wasDirtyAtFetchStart)
        {
            if (!StateMerge.StatesEqual(merged, env.State) || env.Schema == LegacySchema)
            {
                // Local is clean but contributed extras (or legacy promotion): defer base/bookmark
                // updates until the push commits so a 412 re-pull merges against the old base.
                if (!StateMerge.StatesEqual(_store.State, merged))
                {
                    _store.ApplyRemote(merged, _clock());
                }
                var mergedEnvelope = BuildEnvelope(
                    changedAt: remoteChangedAt,
                    remoteUpdatedAt: env.UpdatedAt,
                    state: merged);
                // Snapshot 0 preserves any newer local edit made during the push.
                await ConditionalPutAsync(mergedEnvelope, etag, allowRetryOn412, snapshotDirtyAt: 0);
                return;
            }

            // Local is clean and contributed nothing: adopt remote state.
            Config.LastRemoteUpdatedAt = env.UpdatedAt;
            Config.LastRemoteETag = etag;
            Config.SetBaseState(merged);
            if (_dirtyAtMs == dirtyAtFetchStart)
            {
                ClearDirty();
            }
            SaveConfig();
            _store.ApplyRemote(merged, _clock());
            SetStatus(SyncStatusKind.Synced, "Synced");
            return;
        }

        // Local dirty and remote newer: always merge remote changes into local, then push the
        // merged state conditionally (no changedAt/deviceId winner race).
        var mergedChangedAt = Math.Max(dirtyAtFetchStart, remoteChangedAt);
        if (!StateMerge.StatesEqual(_store.State, merged))
        {
            // Suppressed apply keeps dirty/dirtyAt until the push commits.
            _store.ApplyRemote(merged, _clock());
        }
        var localEnvelope = BuildEnvelope(
            changedAt: mergedChangedAt,
            remoteUpdatedAt: env.UpdatedAt,
            state: merged);
        await ConditionalPutAsync(localEnvelope, etag, allowRetryOn412, dirtyAtFetchStart);
    }

    private void MergeLocalHistoryWithRemote(IReadOnlyList<HistoryEntry>? remoteHistory)
    {
        var localState = _store.State;
        var localHistory = localState.History ?? [];
        var merged = HistoryMerge.Merge(remoteHistory ?? [], localHistory);
        if (HistorySequenceEquals(localHistory, merged))
        {
            return;
        }
        var mergedState = WithHistory(localState, merged);
        _store.ApplyRemote(mergedState, _clock());
    }

    private static AppState WithHistory(AppState source, List<HistoryEntry> history) => new()
    {
        Units = source.Units,
        History = history,
        IsRunning = source.IsRunning,
        SoundEnabled = source.SoundEnabled,
        HasSeeded = source.HasSeeded,
    };

    private static bool HistorySequenceEquals(IReadOnlyList<HistoryEntry> a, IReadOnlyList<HistoryEntry> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }
        for (var i = 0; i < a.Count; i++)
        {
            var left = a[i];
            var right = b[i];
            if (left is null || right is null)
            {
                if (!ReferenceEquals(left, right))
                {
                    return false;
                }
                continue;
            }
            if (left.Id != right.Id
                || left.UnitID != right.UnitID
                || !string.Equals(left.UnitName, right.UnitName, StringComparison.Ordinal)
                || left.ResetType != right.ResetType
                || left.PeriodStart != right.PeriodStart
                || left.PeriodEnd != right.PeriodEnd
                || left.FinalElapsed != right.FinalElapsed
                || left.FinalRemaining != right.FinalRemaining)
            {
                return false;
            }
        }
        return true;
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
        Config.SetBaseState(envelope.State);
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

    private SyncEnvelope BuildEnvelope(long changedAt, long? remoteUpdatedAt = null, AppState? state = null) => new()
    {
        Schema = CurrentSchema,
        UpdatedAt = NextUpdatedAt(remoteUpdatedAt),
        ChangedAt = changedAt,
        DeviceId = Config.DeviceId,
        State = state ?? _store.State,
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
        CancelDebounce();
        StopStream();
        StopFallbackPolling();
        _http.Dispose();
    }
}
