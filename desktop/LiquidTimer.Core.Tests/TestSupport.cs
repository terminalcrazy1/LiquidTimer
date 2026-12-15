using System.Net;
using System.Text;
using LiquidTimer.Core;
using Xunit;

namespace LiquidTimer.Core.Tests;

internal static partial class TestSupport
{
    public static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-14T09:00:00Z");
    public static readonly Guid DeviceId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

    public const string SignUpBody = "{\"idToken\":\"id-1\",\"refreshToken\":\"refresh-1\",\"expiresIn\":\"3600\"}";
}

internal sealed record RecordedRequest(string Method, string Url, Dictionary<string, string> Headers, string Body)
{
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

internal static class TestHttp
{
    public static bool IsSseRecord(RecordedRequest r) =>
        r.Method == "GET" && (r.Header("Accept")?.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) ?? false);

    public static bool IsDocGetRecord(RecordedRequest r) =>
        r.Method == "GET" && r.Url.Contains("/sync/", StringComparison.Ordinal) && !IsSseRecord(r);

    public static bool IsDocPutRecord(RecordedRequest r) =>
        r.Method == "PUT" && r.Url.Contains("/sync/", StringComparison.Ordinal);

    public static bool IsAuthSignUp(HttpRequestMessage r) =>
        r.Method == HttpMethod.Post && r.RequestUri!.AbsoluteUri.Contains("accounts:signUp");

    public static bool IsAuthRefresh(HttpRequestMessage r) =>
        r.Method == HttpMethod.Post && r.RequestUri!.AbsoluteUri.Contains("securetoken.googleapis.com");

    public static bool IsSse(HttpRequestMessage r) =>
        r.Method == HttpMethod.Get &&
        r.Headers.TryGetValues("Accept", out var values) &&
        values.Any(v => v.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase));

    public static bool IsDocGet(HttpRequestMessage r) =>
        r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.Contains("/sync/") && !IsSse(r);

    public static bool IsDocPut(HttpRequestMessage r) =>
        r.Method == HttpMethod.Put && r.RequestUri!.AbsolutePath.Contains("/sync/");
}

internal sealed class FakeHandler : HttpMessageHandler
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

    public void ClearRequests()
    {
        lock (_lock)
        {
            _requests.Clear();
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
internal sealed class ManualDelay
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

internal sealed class BlockingStream : Stream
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

internal sealed class Harness : IDisposable
{
    public static readonly TimeSpan LiveDebounce = TimeSpan.FromMilliseconds(50);
    public static readonly TimeSpan LivePoll = TimeSpan.FromMilliseconds(7);
    public static readonly TimeSpan LiveLiveness = TimeSpan.FromSeconds(75);
    public static readonly TimeSpan LiveReconnect = TimeSpan.FromSeconds(30);

    public long NowMs = TestSupport.T0.ToUnixTimeMilliseconds();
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
        Config = config ?? TestSupport.Config();
        Service = new SyncService(
            Store,
            Config,
            ConfigStore,
            Handler,
            () => DateTimeOffset.FromUnixTimeMilliseconds(NowMs),
            debounceDelay: debounceDelay ?? TimeSpan.FromHours(1),
            pollInterval: pollInterval,
            streamLivenessTimeout: livenessTimeout,
            streamReconnectDelays: reconnectDelay is null ? null : [reconnectDelay.Value],
            delay: Delay.Delay);
    }

    public static Harness Live(SyncConfig? config = null) =>
        new(config, LiveDebounce, LivePoll, LiveLiveness, LiveReconnect);

    public void Dispose() => Service.Dispose();
}

internal static partial class TestSupport
{
    public static HttpResponseMessage Json(HttpStatusCode status, string body, string? etag = null)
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

    public static HttpResponseMessage SignUpResponse() => Json(HttpStatusCode.OK, SignUpBody);

    public static string RemoteJson(long updatedAt, AppState state, int schema = 2, Guid? deviceId = null, long? changedAt = null)
    {
        return JsonCodec.SerializeEnvelope(new SyncEnvelope
        {
            Schema = schema,
            UpdatedAt = updatedAt,
            ChangedAt = changedAt,
            DeviceId = deviceId ?? Guid.Parse("99999999-9999-9999-9999-999999999999"),
            State = state,
        });
    }

    public static AppState RemoteState(string name = "Remote Timer")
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

    public static SyncConfig Config(bool enabled = true, string? refreshToken = null) => new()
    {
        Enabled = enabled,
        ApiKey = "key-1",
        DatabaseUrl = "https://demo.firebaseio.com/",
        SyncCode = "  ABC123 ",
        DeviceId = DeviceId,
        RefreshToken = refreshToken,
    };

    public static AppState CloneState(AppState state) =>
        JsonCodec.DeserializeState(JsonCodec.SerializeState(state));

    public static AppState RunningRemoteFromLocal(AppState local, string unitName, double accumulatedSeconds, DateTimeOffset startedAt)
    {
        var source = local.Units[0];
        return new AppState
        {
            HasSeeded = true,
            SoundEnabled = true,
            IsRunning = true,
            History = [],
            Units =
            [
                new TimerUnit
                {
                    Id = source.Id,
                    Name = source.Name,
                    Kind = source.Kind,
                    TargetSeconds = source.TargetSeconds,
                    AccumulatedSeconds = accumulatedSeconds,
                    StartedAt = startedAt,
                    CycleStart = source.CycleStart,
                    ResetRule = ResetRule.None(),
                    AlarmFired = false,
                    IsEnabled = true,
                    PairID = source.PairID,
                },
            ],
        };
    }

    public static HistoryEntry Entry(string id, DateTimeOffset end, string name = "unit") => new()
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

    public static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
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

    public static HttpResponseMessage StreamResponse(BlockingStream stream) =>
        new(HttpStatusCode.OK)
        {
            Content = new StreamContent(stream),
        };
}
