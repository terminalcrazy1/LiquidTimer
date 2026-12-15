using System.Net;
using System.Text;
using System.Text.Json;
using LiquidTimer.Core;
using Xunit;

namespace LiquidTimer.Core.Tests;

public class SyncUpgradeTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-14T09:00:00Z");
    private static readonly Guid DeviceId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private const string SignUpBody = "{\"idToken\":\"id-1\",\"refreshToken\":\"refresh-1\",\"expiresIn\":\"3600\"}";

    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(7);
    private static readonly TimeSpan Liveness = TimeSpan.FromSeconds(75);
    private static readonly TimeSpan Reconnect = TimeSpan.FromSeconds(30);

    private sealed record RecordedRequest(string Method, string Url, Dictionary<string, string> Headers, string Body)
    {
        public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
    }

    private static bool IsSseRecord(RecordedRequest r) =>
        r.Method == "GET" && (r.Header("Accept")?.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) ?? false);

    private static bool IsDocGetRecord(RecordedRequest r) =>
        r.Method == "GET" && r.Url.Contains("/sync/", StringComparison.Ordinal) && !IsSseRecord(r);

    private static bool IsDocPutRecord(RecordedRequest r) =>
        r.Method == "PUT" && r.Url.Contains("/sync/", StringComparison.Ordinal);

    private static bool IsAuthSignUp(HttpRequestMessage r) =>
        r.Method == HttpMethod.Post && r.RequestUri!.AbsoluteUri.Contains("accounts:signUp");

    private static bool IsAuthRefresh(HttpRequestMessage r) =>
        r.Method == HttpMethod.Post && r.RequestUri!.AbsoluteUri.Contains("securetoken.googleapis.com");

    private static bool IsSse(HttpRequestMessage r) =>
        r.Method == HttpMethod.Get &&
        r.Headers.TryGetValues("Accept", out var values) &&
        values.Any(v => v.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase));

    private static bool IsDocGet(HttpRequestMessage r) =>
        r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.Contains("/sync/") && !IsSse(r);

    private static bool IsDocPut(HttpRequestMessage r) =>
        r.Method == HttpMethod.Put && r.RequestUri!.AbsolutePath.Contains("/sync/");

    private static HttpResponseMessage Json(HttpStatusCode status, string body, string? etag = null)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (etag is not null)
        {
            response.Headers.TryAddWithoutValidation("ETag", etag);
        }
        return response;
    }

    private static HttpResponseMessage SignUpResponse() => Json(HttpStatusCode.OK, SignUpBody);

    private static string RemoteJson(long updatedAt, AppState state, Guid? deviceId = null, long? changedAt = null)
    {
        return JsonCodec.SerializeEnvelope(new SyncEnvelope
        {
            Schema = 2,
            UpdatedAt = updatedAt,
            ChangedAt = changedAt,
            DeviceId = deviceId ?? Guid.Parse("99999999-9999-9999-9999-999999999999"),
            State = state,
        });
    }

    private static AppState RemoteState(string name = "Remote Timer")
    {
        return new AppState
        {
            HasSeeded = true,
            SoundEnabled = true,
            IsRunning = false,
            History = [],
            Units =
            [
                new TimerUnit
                {
                    Id = Guid.Parse("12345678-1234-1234-1234-123456789012"),
                    Name = name,
                    Kind = TimerKind.StandaloneUp,
                    TargetSeconds = 500,
                    AccumulatedSeconds = 3,
                    CycleStart = T0,
                    ResetRule = ResetRule.None(),
                    IsEnabled = true,
                },
            ],
        };
    }

    private static HistoryEntry Entry(string id, DateTimeOffset end, string name = "unit") => new()
    {
        Id = Guid.Parse(id),
        UnitID = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        UnitName = name,
        ResetType = ResetType.Manual,
        PeriodStart = end.AddMinutes(-1),
        PeriodEnd = end,
        FinalElapsed = 10,
        FinalRemaining = 0,
    };

    private static SyncConfig Config() => new()
    {
        Enabled = true,
        ApiKey = "key-1",
        DatabaseUrl = "https://demo.firebaseio.com/",
        SyncCode = "  ABC123 ",
        DeviceId = DeviceId,
    };

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly object _lock = new();
        private readonly List<RecordedRequest> _requests = [];
        private readonly List<(Func<RecordedRequest, bool> Predicate, int Count, TaskCompletionSource Tcs)> _waiters = [];

        public Func<HttpRequestMessage, string, HttpResponseMessage> Responder { get; set; } =
            (_, _) => new HttpResponseMessage(HttpStatusCode.NotFound);

        public IReadOnlyList<RecordedRequest> Requests
        {
            get
            {
                lock (_lock)
                {
                    return _requests.ToList();
                }
            }
        }

        public Task WaitForRequestCountAsync(Func<RecordedRequest, bool> predicate, int count)
        {
            lock (_lock)
            {
                if (_requests.Count(predicate) >= count)
                {
                    return Task.CompletedTask;
                }
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((predicate, count, tcs));
                return tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.Headers)
            {
                headers[header.Key] = string.Join(",", header.Value);
            }
            var recorded = new RecordedRequest(request.Method.Method, request.RequestUri!.ToString(), headers, body);
            lock (_lock)
            {
                _requests.Add(recorded);
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    var waiter = _waiters[i];
                    if (_requests.Count(waiter.Predicate) >= waiter.Count)
                    {
                        _waiters.RemoveAt(i);
                        waiter.Tcs.TrySetResult();
                    }
                }
            }
            return Responder(request, body);
        }
    }

    /// <summary>Deterministic injectable delay: zero durations complete immediately, others wait for Release/cancel.</summary>
    private sealed class ManualDelay
    {
        private readonly object _lock = new();
        private readonly List<(TimeSpan Duration, TaskCompletionSource Tcs)> _waiters = [];
        private readonly Dictionary<TimeSpan, int> _counts = new();
        private readonly List<(TimeSpan Duration, int Target, TaskCompletionSource Tcs)> _requestWaiters = [];

        public Task Delay(TimeSpan duration, CancellationToken token)
        {
            if (duration <= TimeSpan.Zero)
            {
                return Task.CompletedTask;
            }
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                _waiters.Add((duration, tcs));
                _counts[duration] = _counts.TryGetValue(duration, out var c) ? c + 1 : 1;
                var count = _counts[duration];
                for (var i = _requestWaiters.Count - 1; i >= 0; i--)
                {
                    var waiter = _requestWaiters[i];
                    if (waiter.Duration == duration && count >= waiter.Target)
                    {
                        _requestWaiters.RemoveAt(i);
                        waiter.Tcs.TrySetResult();
                    }
                }
            }
            if (token.CanBeCanceled)
            {
                token.Register(() => tcs.TrySetCanceled(token));
            }
            return tcs.Task;
        }

        public int Count(TimeSpan duration)
        {
            lock (_lock)
            {
                return _counts.TryGetValue(duration, out var c) ? c : 0;
            }
        }

        public void Release(TimeSpan duration)
        {
            TaskCompletionSource? toRelease = null;
            lock (_lock)
            {
                var index = _waiters.FindIndex(w => w.Duration == duration && !w.Tcs.Task.IsCompleted);
                if (index >= 0)
                {
                    toRelease = _waiters[index].Tcs;
                    _waiters.RemoveAt(index);
                }
            }
            toRelease?.TrySetResult();
        }

        public Task WaitForRequestAsync(TimeSpan duration, int count = 1)
        {
            lock (_lock)
            {
                var current = _counts.TryGetValue(duration, out var c) ? c : 0;
                if (current >= count)
                {
                    return Task.CompletedTask;
                }
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _requestWaiters.Add((duration, count, tcs));
                return tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    private sealed class BlockingStream : Stream
    {
        private readonly object _lock = new();
        private readonly List<byte> _buffer = [];
        private bool _eof;
        private TaskCompletionSource<bool>? _signal;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public void Enqueue(string text)
        {
            lock (_lock)
            {
                _buffer.AddRange(Encoding.UTF8.GetBytes(text));
                var signal = _signal;
                _signal = null;
                signal?.TrySetResult(true);
            }
        }

        public void Complete()
        {
            lock (_lock)
            {
                _eof = true;
                var signal = _signal;
                _signal = null;
                signal?.TrySetResult(true);
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                Task waitTask;
                lock (_lock)
                {
                    if (_buffer.Count > 0)
                    {
                        var count = Math.Min(destination.Length, _buffer.Count);
                        var span = destination.Span;
                        for (var i = 0; i < count; i++)
                        {
                            span[i] = _buffer[i];
                        }
                        _buffer.RemoveRange(0, count);
                        return count;
                    }
                    if (_eof)
                    {
                        return 0;
                    }
                    if (_signal is null)
                    {
                        _signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                    waitTask = _signal.Task;
                }
                await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Complete();
            }
            base.Dispose(disposing);
        }
    }

    private sealed class Harness : IDisposable
    {
        public long NowMs = T0.ToUnixTimeMilliseconds();
        public InMemoryStateStore StateStore = new();
        public InMemorySyncConfigStore ConfigStore = new();
        public FakeHandler Handler = new();
        public ManualDelay Delay = new();
        public TimerStore Store;
        public SyncService Service;
        public SyncConfig Config;

        public Harness(
            SyncConfig? config = null,
            TimeSpan? debounceDelay = null,
            TimeSpan? pollInterval = null,
            TimeSpan? livenessTimeout = null,
            TimeSpan? reconnectDelay = null)
        {
            Store = new TimerStore(StateStore, () => DateTimeOffset.FromUnixTimeMilliseconds(NowMs));
            Config = config ?? Config();
            Service = new SyncService(
                Store,
                Config,
                ConfigStore,
                Handler,
                () => DateTimeOffset.FromUnixTimeMilliseconds(NowMs),
                debounceDelay: debounceDelay ?? Debounce,
                pollInterval: pollInterval ?? Poll,
                streamLivenessTimeout: livenessTimeout ?? Liveness,
                streamReconnectDelays: [reconnectDelay ?? Reconnect],
                delay: Delay.Delay);
        }

        public void Dispose() => Service.Dispose();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Condition was not satisfied in time.");
            }
            await Task.Delay(1);
        }
    }

    private static HttpResponseMessage StreamResponse(BlockingStream stream) =>
        new(HttpStatusCode.OK)
        {
            Content = new StreamContent(stream),
        };

    // MARK: - SSE transport

    [Fact]
    public async Task Stream_PutEvent_TriggersCoalescedReconcilePull_NotDirectApply()
    {
        var config = Config();
        config.LastRemoteUpdatedAt = 100;
        using var h = new Harness(config);
        h.Config.SetBaseState(h.Store.State);
        BlockingStream? stream = null;
        var remoteAfterEvent = RemoteState("FromStream");
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsSse(request))
            {
                stream = new BlockingStream();
                return StreamResponse(stream);
            }
            if (IsDocGet(request))
            {
                var current = h.Handler.Requests.Count(IsDocGetRecord);
                return current == 1
                    ? Json(HttpStatusCode.OK, RemoteJson(100, RemoteState("Before"), changedAt: 100), "\"etag-1\"")
                    : Json(HttpStatusCode.OK, RemoteJson(200, remoteAfterEvent, changedAt: 200), "\"etag-2\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-put\"");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        h.Service.SetActive(true);
        await h.Handler.WaitForRequestCountAsync(IsSseRecord, 1);
        await WaitUntilAsync(() => h.Service.IsStreamConnected);
        await WaitUntilAsync(() => h.Handler.Requests.Count(IsDocGetRecord) >= 1);
        await WaitUntilAsync(() => h.Service.Status.Kind == SyncStatusKind.Synced);
        Assert.Equal("Screen Time", h.Store.State.Units[0].Name);

        stream!.Enqueue("event: put\ndata: {\"path\":\"/\",\"data\":null}\n\n");
        await h.Handler.WaitForRequestCountAsync(IsDocGetRecord, 2);
        await WaitUntilAsync(() => h.Store.State.Units[0].Name == "FromStream");

        Assert.Equal("FromStream", h.Store.State.Units[0].Name);
        Assert.Equal(0, h.Handler.Requests.Count(IsDocPutRecord));

        var sse = h.Handler.Requests.Single(IsSseRecord);
        Assert.Null(sse.Header("X-Firebase-ETag"));
        Assert.Contains("/sync/abc123.json?auth=", sse.Url);
        Assert.Equal("true", h.Handler.Requests.First(r => IsDocGetRecord(r)).Header("X-Firebase-ETag"));
    }

    [Fact]
    public async Task Stream_PatchEvent_And_KeepAlive_TriggerBehavior()
    {
        var config = Config();
        config.LastRemoteUpdatedAt = 100;
        using var h = new Harness(config);
        h.Config.SetBaseState(h.Store.State);
        BlockingStream? stream = null;
        var remoteAfterEvent = RemoteState("AfterPatch");
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsSse(request))
            {
                stream = new BlockingStream();
                return StreamResponse(stream);
            }
            if (IsDocGet(request))
            {
                var current = h.Handler.Requests.Count(IsDocGetRecord);
                return current == 1
                    ? Json(HttpStatusCode.OK, RemoteJson(100, RemoteState("Before"), changedAt: 100), "\"etag-1\"")
                    : Json(HttpStatusCode.OK, RemoteJson(200, remoteAfterEvent, changedAt: 200), "\"etag-2\"");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        h.Service.SetActive(true);
        await h.Handler.WaitForRequestCountAsync(IsSseRecord, 1);
        await WaitUntilAsync(() => h.Service.IsStreamConnected);
        await WaitUntilAsync(() => h.Service.Status.Kind == SyncStatusKind.Synced);

        // keep-alive alone does not trigger a reconcile GET.
        await h.Delay.WaitForRequestAsync(Liveness, 1);
        stream!.Enqueue("event: keep-alive\ndata: null\n\n");
        await h.Delay.WaitForRequestAsync(Liveness, 4); // 3 lines consumed, no timeout triggered
        Assert.Equal(1, h.Handler.Requests.Count(IsDocGetRecord));

        stream.Enqueue("event: patch\ndata: {\"path\":\"/\",\"data\":{}}\n\n");
        await h.Handler.WaitForRequestCountAsync(IsDocGetRecord, 2);
        await WaitUntilAsync(() => h.Store.State.Units[0].Name == "AfterPatch");
        Assert.Equal("AfterPatch", h.Store.State.Units[0].Name);
    }

    [Fact]
    public async Task StreamConnected_StillSafetyPollsEachInterval()
    {
        var config = Config();
        config.LastRemoteUpdatedAt = 100;
        using var h = new Harness(config);
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsSse(request)) return StreamResponse(new BlockingStream());
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(100, RemoteState("Stable"), changedAt: 100), "\"etag-1\"");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        h.Service.SetActive(true);
        await h.Handler.WaitForRequestCountAsync(IsSseRecord, 1);
        await WaitUntilAsync(() => h.Service.IsStreamConnected);
        await WaitUntilAsync(() => h.Handler.Requests.Count(IsDocGetRecord) >= 1);
        await WaitUntilAsync(() => h.Service.Status.Kind == SyncStatusKind.Synced);
        await h.Delay.WaitForRequestAsync(Poll, 1);
        Assert.Equal(1, h.Handler.Requests.Count(IsDocGetRecord));

        // Connected stream no longer suppresses the 10s safety poll.
        h.Delay.Release(Poll);
        await h.Handler.WaitForRequestCountAsync(IsDocGetRecord, 2);
        await h.Delay.WaitForRequestAsync(Poll, 2);

        h.Delay.Release(Poll);
        await h.Handler.WaitForRequestCountAsync(IsDocGetRecord, 3);
        await h.Delay.WaitForRequestAsync(Poll, 3);

        Assert.Equal(3, h.Handler.Requests.Count(IsDocGetRecord));
    }

    [Fact]
    public async Task Polling_PollsWhenStreamUnavailable()
    {
        var config = Config();
        config.LastRemoteUpdatedAt = 100;
        using var h = new Harness(config);
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsSse(request)) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(100, RemoteState("Stable"), changedAt: 100), "\"etag-1\"");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        h.Service.SetActive(true);
        await h.Handler.WaitForRequestCountAsync(IsSseRecord, 1);
        await h.Delay.WaitForRequestAsync(Reconnect, 1); // stream failed and is backing off
        await h.Handler.WaitForRequestCountAsync(IsDocGetRecord, 1);
        await h.Delay.WaitForRequestAsync(Poll, 1);
        await WaitUntilAsync(() => h.Service.Status.Kind == SyncStatusKind.Synced);
        Assert.False(h.Service.IsStreamConnected);
        Assert.Equal(1, h.Handler.Requests.Count(IsDocGetRecord));

        h.Delay.Release(Poll);
        await h.Handler.WaitForRequestCountAsync(IsDocGetRecord, 2);
        Assert.Equal(2, h.Handler.Requests.Count(IsDocGetRecord));
    }

    [Fact]
    public async Task Stream_PutEvent_TriggersReconcileCycleWithConditionalPut()
    {
        var config = Config();
        config.LastRemoteUpdatedAt = 100;
        using var h = new Harness(config);
        BlockingStream? stream = null;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsSse(request))
            {
                stream = new BlockingStream();
                return StreamResponse(stream);
            }
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(100, RemoteState("Remote"), changedAt: 100), "\"etag-1\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-2\"");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        h.Service.SetActive(true);
        await h.Handler.WaitForRequestCountAsync(IsSseRecord, 1);
        await WaitUntilAsync(() => h.Service.IsStreamConnected);
        await WaitUntilAsync(() => h.Service.Status.Kind == SyncStatusKind.Synced);

        h.NowMs += 1000;
        var dirtyAt = h.NowMs;
        h.Store.SetSoundEnabled(false); // schedules quick push, held by ManualDelay
        await h.Delay.WaitForRequestAsync(Debounce, 1);
        Assert.Equal(0, h.Handler.Requests.Count(IsDocPutRecord));

        stream!.Enqueue("event: put\ndata: {\"path\":\"/\",\"data\":null}\n\n");
        await h.Handler.WaitForRequestCountAsync(IsDocPutRecord, 1);
        await WaitUntilAsync(() => !h.ConfigStore.Load().Dirty);

        Assert.Equal(2, h.Handler.Requests.Count(IsDocGetRecord));
        Assert.Equal(1, h.Handler.Requests.Count(IsDocPutRecord));
        var put = h.Handler.Requests.Single(IsDocPutRecord);
        using var doc = JsonDocument.Parse(put.Body);
        Assert.Equal(dirtyAt, doc.RootElement.GetProperty("changedAt").GetInt64());
        Assert.False(doc.RootElement.GetProperty("state").GetProperty("soundEnabled").GetBoolean());
    }

    [Fact]
    public async Task Stream_LivenessTimeout_ReconnectsAfterBackoff()
    {
        var config = Config();
        config.LastRemoteUpdatedAt = 100;
        using var h = new Harness(config);
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsSse(request)) return StreamResponse(new BlockingStream());
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(100, RemoteState("Remote"), changedAt: 100), "\"etag-1\"");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        h.Service.SetActive(true);
        await h.Handler.WaitForRequestCountAsync(IsSseRecord, 1);
        await WaitUntilAsync(() => h.Service.IsStreamConnected);
        await h.Delay.WaitForRequestAsync(Liveness, 1);

        h.Delay.Release(Liveness); // no lines -> treat dead
        await h.Delay.WaitForRequestAsync(Reconnect, 1);
        h.Delay.Release(Reconnect);
        await h.Handler.WaitForRequestCountAsync(IsSseRecord, 2);
        await WaitUntilAsync(() => h.Service.IsStreamConnected);
        Assert.Equal(2, h.Handler.Requests.Count(IsSseRecord));
    }

    [Fact]
    public async Task Stream_TokenExpiry_ReconnectsWithRefreshedToken()
    {
        var config = Config();
        config.LastRemoteUpdatedAt = 100;
        using var h = new Harness(config);
        var refreshCount = 0;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsAuthRefresh(request))
            {
                refreshCount++;
                return Json(HttpStatusCode.OK, "{\"id_token\":\"id-2\",\"refresh_token\":\"refresh-2\",\"expires_in\":\"3600\"}");
            }
            if (IsSse(request)) return StreamResponse(new BlockingStream());
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(100, RemoteState("Remote"), changedAt: 100), "\"etag-1\"");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        h.Service.SetActive(true);
        await h.Handler.WaitForRequestCountAsync(IsSseRecord, 1);
        await WaitUntilAsync(() => h.Service.IsStreamConnected);
        await h.Delay.WaitForRequestAsync(Liveness, 1);

        // Move past token expiry (expiresAt - 60s) without waiting real time.
        h.NowMs += (long)TimeSpan.FromHours(1).TotalMilliseconds;
        h.Delay.Release(Liveness);
        await h.Handler.WaitForRequestCountAsync(IsSseRecord, 2);
        await WaitUntilAsync(() => h.Service.IsStreamConnected);

        var sseRequests = h.Handler.Requests.Where(IsSseRecord).ToList();
        Assert.Equal(2, sseRequests.Count);
        Assert.Contains("auth=id-1", sseRequests[0].Url);
        Assert.Contains("auth=id-2", sseRequests[1].Url);
        Assert.Equal(1, refreshCount);
    }

    [Fact]
    public async Task Stream_401_RefreshesTokenOnceAndReconnects()
    {
        var config = Config();
        config.LastRemoteUpdatedAt = 100;
        using var h = new Harness(config);
        var sseCount = 0;
        var refreshCount = 0;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsAuthRefresh(request))
            {
                refreshCount++;
                return Json(HttpStatusCode.OK, "{\"id_token\":\"id-2\",\"refresh_token\":\"refresh-2\",\"expires_in\":\"3600\"}");
            }
            if (IsSse(request))
            {
                sseCount++;
                return sseCount == 1
                    ? Json(HttpStatusCode.Unauthorized, "{\"error\":\"unauthorized\"}")
                    : StreamResponse(new BlockingStream());
            }
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(100, RemoteState("Remote"), changedAt: 100), "\"etag-1\"");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        h.Service.SetActive(true);
        await h.Handler.WaitForRequestCountAsync(IsSseRecord, 2);
        await WaitUntilAsync(() => h.Service.IsStreamConnected);

        var sseRequests = h.Handler.Requests.Where(IsSseRecord).ToList();
        Assert.Equal(2, sseRequests.Count);
        Assert.Contains("auth=id-1", sseRequests[0].Url);
        Assert.Contains("auth=id-2", sseRequests[1].Url);
        Assert.Equal(1, refreshCount);
    }

    // MARK: - Immediate/coalesced push and lifecycle flush

    [Fact]
    public async Task LocalSave_ImmediateCoalescedPush_PushesOnceAfterQuickDelay()
    {
        var config = Config();
        config.LastRemoteUpdatedAt = 100;
        using var h = new Harness(config);
        BlockingStream? stream = null;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsSse(request))
            {
                stream = new BlockingStream();
                return StreamResponse(stream);
            }
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(100, RemoteState("Remote"), changedAt: 100), "\"etag-1\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-2\"");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        h.Service.SetActive(true);
        await h.Handler.WaitForRequestCountAsync(IsSseRecord, 1);
        await WaitUntilAsync(() => h.Service.IsStreamConnected);
        await h.Handler.WaitForRequestCountAsync(IsDocGetRecord, 1);
        await WaitUntilAsync(() => h.Service.Status.Kind == SyncStatusKind.Synced);
        Assert.Equal(0, h.Handler.Requests.Count(IsDocPutRecord));

        // Three rapid local saves coalesce into one delayed cycle.
        h.Store.SetSoundEnabled(false);
        h.Store.SetSoundEnabled(true);
        h.Store.SetEnabled(h.Store.State.Units[0].Id, true);
        await h.Delay.WaitForRequestAsync(Debounce, 3);
        Assert.Equal(0, h.Handler.Requests.Count(IsDocPutRecord));

        h.Delay.Release(Debounce);
        await h.Handler.WaitForRequestCountAsync(IsDocPutRecord, 1);
        await WaitUntilAsync(() => !h.ConfigStore.Load().Dirty && h.Service.Status.Kind == SyncStatusKind.Synced);

        Assert.Equal(1, h.Handler.Requests.Count(IsDocPutRecord));
        var put = h.Handler.Requests.Single(IsDocPutRecord);
        Assert.Equal("\"etag-1\"", put.Header("If-Match"));
        using var doc = JsonDocument.Parse(put.Body);
        Assert.True(doc.RootElement.GetProperty("state").GetProperty("units")[0].GetProperty("isEnabled").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("state").GetProperty("soundEnabled").GetBoolean());
    }

    [Fact]
    public async Task FlushAsync_PushesDirtyState_AndSkipsWhenClean()
    {
        var config = Config();
        config.LastRemoteUpdatedAt = 100;
        using var h = new Harness(config);
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(100, RemoteState("Remote"), changedAt: 100), "\"etag-1\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-2\"");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        h.Store.SetEnabled(h.Store.State.Units[0].Id, true); // inactive local save marks dirty only
        Assert.True(h.ConfigStore.Load().Dirty);

        await h.Service.FlushAsync();
        await h.Handler.WaitForRequestCountAsync(IsDocPutRecord, 1);
        Assert.Equal(1, h.Handler.Requests.Count(IsDocPutRecord));
        Assert.False(h.ConfigStore.Load().Dirty);

        var requestsAfterFlush = h.Handler.Requests.Count;
        await h.Service.FlushAsync(); // clean -> no requests
        Assert.Equal(requestsAfterFlush, h.Handler.Requests.Count);
    }

    [Fact]
    public async Task SetActiveFalse_CancelsPendingDebounce_AndFlushesDirtyState()
    {
        var config = Config();
        config.LastRemoteUpdatedAt = 100;
        using var h = new Harness(config);
        BlockingStream? stream = null;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsSse(request))
            {
                stream = new BlockingStream();
                return StreamResponse(stream);
            }
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(100, RemoteState("Remote"), changedAt: 100), "\"etag-1\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-2\"");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        h.Service.SetActive(true);
        await h.Handler.WaitForRequestCountAsync(IsSseRecord, 1);
        await WaitUntilAsync(() => h.Service.IsStreamConnected);
        await WaitUntilAsync(() => h.Service.Status.Kind == SyncStatusKind.Synced);

        h.Store.SetSoundEnabled(false);
        await h.Delay.WaitForRequestAsync(Debounce, 1); // pending quick push, not yet fired

        h.Service.SetActive(false);
        await h.Handler.WaitForRequestCountAsync(IsDocPutRecord, 1);
        await WaitUntilAsync(() => !h.ConfigStore.Load().Dirty);
        await WaitUntilAsync(() => !h.Service.IsStreamConnected);

        Assert.Equal(1, h.Handler.Requests.Count(IsDocPutRecord));
        var put = h.Handler.Requests.Single(IsDocPutRecord);
        using var doc = JsonDocument.Parse(put.Body);
        Assert.False(doc.RootElement.GetProperty("state").GetProperty("soundEnabled").GetBoolean());
    }

    // MARK: - History merge in reconcile

    [Fact]
    public async Task Pull_LocalWins_MergesHistoryAndPushesUnion()
    {
        using var h = new Harness();
        h.NowMs += 1000;
        var dirtyAt = h.NowMs;
        var localEntry = Entry("aaaaaaaa-0000-0000-0000-000000000001", T0.AddSeconds(20), "Local");
        var remoteEntry = Entry("bbbbbbbb-0000-0000-0000-000000000002", T0.AddSeconds(10), "Remote");
        h.Store.State.History.Add(localEntry);
        h.Store.SetEnabled(h.Store.State.Units[0].Id, true); // dirty at dirtyAt

        var remoteState = RemoteState("Remote Loses");
        remoteState.History.Add(remoteEntry);
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(dirtyAt + 500, remoteState, changedAt: dirtyAt - 500), "\"etag-r\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-new\"");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        var put = h.Handler.Requests.Single(IsDocPutRecord);
        Assert.Equal("\"etag-r\"", put.Header("If-Match"));
        using var doc = JsonDocument.Parse(put.Body);
        var root = doc.RootElement;
        Assert.Equal(dirtyAt, root.GetProperty("changedAt").GetInt64());
        Assert.Equal("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE", root.GetProperty("deviceId").GetString());
        var pushedIds = root.GetProperty("state").GetProperty("history").EnumerateArray()
            .Select(e => Guid.Parse(e.GetProperty("id").GetString()!).ToString("D")).ToArray();
        Assert.Equal(
            ["bbbbbbbb-0000-0000-0000-000000000002", "aaaaaaaa-0000-0000-0000-000000000001"],
            pushedIds);
        Assert.Equal(
            [Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002"), Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001")],
            h.Store.State.History.Select(e => e.Id).ToArray());
        Assert.False(h.ConfigStore.Load().Dirty);
        Assert.Equal("Screen Time", h.Store.State.Units[0].Name); // local timer state preserved
    }

    [Fact]
    public async Task Pull_RemoteWins_CleanLocalExtras_MergesAndPushesRevision()
    {
        using var h = new Harness();
        h.Config.SetBaseState(h.Store.State);
        var localEntry = Entry("aaaaaaaa-0000-0000-0000-000000000001", T0.AddSeconds(30), "Local");
        var remoteEntry = Entry("bbbbbbbb-0000-0000-0000-000000000002", T0.AddSeconds(5), "Remote");
        h.Store.State.History.Add(localEntry);
        var savedEvents = 0;
        h.Store.LocalSaved += () => savedEvents++;

        var remoteState = RemoteState("Remote Adopted");
        remoteState.History.Add(remoteEntry);
        var baseMs = T0.ToUnixTimeMilliseconds();
        var remoteUpdatedAt = baseMs + 100;
        var remoteChangedAt = baseMs + 50;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(remoteUpdatedAt, remoteState, changedAt: remoteChangedAt), "\"etag-r\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-m\"");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        Assert.Equal("Remote Adopted", h.Store.State.Units[0].Name);
        Assert.Equal(
            [Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002"), Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001")],
            h.Store.State.History.Select(e => e.Id).ToArray());
        Assert.Equal(0, savedEvents);

        var put = h.Handler.Requests.Single(IsDocPutRecord);
        Assert.Equal("\"etag-r\"", put.Header("If-Match"));
        using var doc = JsonDocument.Parse(put.Body);
        var root = doc.RootElement;
        Assert.Equal(remoteChangedAt, root.GetProperty("changedAt").GetInt64());
        Assert.Equal(remoteUpdatedAt + 1, root.GetProperty("updatedAt").GetInt64());
        Assert.Equal("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE", root.GetProperty("deviceId").GetString());
        Assert.Equal("Remote Adopted", root.GetProperty("state").GetProperty("units")[0].GetProperty("name").GetString());
        var pushedIds = root.GetProperty("state").GetProperty("history").EnumerateArray()
            .Select(e => Guid.Parse(e.GetProperty("id").GetString()!).ToString("D")).ToArray();
        Assert.Equal(
            ["bbbbbbbb-0000-0000-0000-000000000002", "aaaaaaaa-0000-0000-0000-000000000001"],
            pushedIds);

        var saved = h.ConfigStore.Load();
        Assert.False(saved.Dirty);
        Assert.Equal(remoteUpdatedAt + 1, saved.LastRemoteUpdatedAt);
        Assert.Equal("\"etag-m\"", saved.LastRemoteETag);
    }

    [Fact]
    public async Task Pull_RemoteWins_SameFieldConflict_MergesNonConflictingFieldsAndPushesMergedRevision()
    {
        using var h = new Harness();
        h.Config.SetBaseState(h.Store.State);
        var remoteState = JsonCodec.DeserializeState(JsonCodec.SerializeState(h.Store.State));
        h.NowMs += 1000;
        var dirtyAt = h.NowMs;
        var localEntry = Entry("aaaaaaaa-0000-0000-0000-000000000001", T0.AddSeconds(30), "Local");
        var remoteEntry = Entry("bbbbbbbb-0000-0000-0000-000000000002", T0.AddSeconds(5), "Remote");
        h.Store.State.History.Add(localEntry);
        h.Store.SetEnabled(h.Store.State.Units[0].Id, true); // non-conflicting local edit, dirty at dirtyAt

        remoteState.Units[0].Name = "Remote Later"; // same-field conflict from base -> remote wins
        remoteState.History.Add(remoteEntry);
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(dirtyAt + 500, remoteState, changedAt: dirtyAt + 100), "\"etag-r\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-m\"");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        Assert.Equal("Remote Later", h.Store.State.Units[0].Name);
        Assert.True(h.Store.State.Units[0].IsEnabled);
        Assert.False(h.ConfigStore.Load().Dirty);
        var put = h.Handler.Requests.Single(IsDocPutRecord);
        using var doc = JsonDocument.Parse(put.Body);
        Assert.Equal(dirtyAt + 100, doc.RootElement.GetProperty("changedAt").GetInt64());
        Assert.Equal(2, doc.RootElement.GetProperty("state").GetProperty("history").GetArrayLength());
        Assert.Equal(2, h.Store.State.History.Count);
    }

    [Fact]
    public async Task Pull_RemoteHistorySuperset_NoExtraPush()
    {
        using var h = new Harness();
        h.Config.SetBaseState(h.Store.State);
        var sharedId = "aaaaaaaa-0000-0000-0000-000000000001";
        var remoteOnlyId = "bbbbbbbb-0000-0000-0000-000000000002";
        h.Store.State.History.Add(Entry(sharedId, T0.AddSeconds(10), "Local Copy"));
        var remoteState = RemoteState("Remote Superset");
        remoteState.History.Add(Entry(remoteOnlyId, T0.AddSeconds(5), "Remote Only"));
        remoteState.History.Add(Entry(sharedId, T0.AddSeconds(10), "Remote Copy"));
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(2000, remoteState, changedAt: 1500), "\"etag-r\"");
            }
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        Assert.Equal(0, h.Handler.Requests.Count(IsDocPutRecord));
        Assert.Equal(2, h.Store.State.History.Count);
        Assert.Equal("Remote Copy", h.Store.State.History.Single(e => e.Id == Guid.Parse(sharedId)).UnitName);
        Assert.Contains(h.Store.State.History, e => e.Id == Guid.Parse(remoteOnlyId));
        Assert.Equal(2000, h.ConfigStore.Load().LastRemoteUpdatedAt);
    }

    [Fact]
    public async Task Pull_RemoteNotNewer_DirtyLocal_MergesRemoteHistoryBeforePush()
    {
        var config = Config();
        config.LastRemoteUpdatedAt = 5000;
        using var h = new Harness(config);
        h.NowMs += 1000;
        var dirtyAt = h.NowMs;
        var localEntry = Entry("aaaaaaaa-0000-0000-0000-000000000001", T0.AddSeconds(20), "Local");
        var remoteEntry = Entry("bbbbbbbb-0000-0000-0000-000000000002", T0.AddSeconds(10), "Remote");
        h.Store.State.History.Add(localEntry);
        h.Store.SetEnabled(h.Store.State.Units[0].Id, true);

        var remoteState = RemoteState("Older Remote");
        remoteState.History.Add(remoteEntry);
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(5000, remoteState, changedAt: 4000), "\"etag-old\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-pushed\"");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        var put = h.Handler.Requests.Single(IsDocPutRecord);
        Assert.Equal("\"etag-old\"", put.Header("If-Match"));
        using var doc = JsonDocument.Parse(put.Body);
        Assert.Equal(dirtyAt, doc.RootElement.GetProperty("changedAt").GetInt64());
        Assert.Equal(2, doc.RootElement.GetProperty("state").GetProperty("history").GetArrayLength());
        Assert.Equal(2, h.Store.State.History.Count);
        Assert.False(h.ConfigStore.Load().Dirty);
    }
}
