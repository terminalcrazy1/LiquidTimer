using System.Net;
using System.Text;
using System.Text.Json;
using LiquidTimer.Core;
using Xunit;

namespace LiquidTimer.Core.Tests;

public class SyncServiceTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-14T09:00:00Z");
    private static readonly Guid DeviceId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

    private const string SignUpBody = "{\"idToken\":\"id-1\",\"refreshToken\":\"refresh-1\",\"expiresIn\":\"3600\"}";

    private sealed record RecordedRequest(string Method, string Url, Dictionary<string, string> Headers, string Body)
    {
        public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];
        public Func<HttpRequestMessage, string, HttpResponseMessage> Responder { get; set; } =
            (_, _) => new HttpResponseMessage(HttpStatusCode.NotFound);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.Headers)
            {
                headers[header.Key] = string.Join(",", header.Value);
            }
            Requests.Add(new RecordedRequest(request.Method.Method, request.RequestUri!.ToString(), headers, body));
            return Responder(request, body);
        }
    }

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

    private static bool IsAuthSignUp(HttpRequestMessage r) =>
        r.Method == HttpMethod.Post && r.RequestUri!.AbsoluteUri.Contains("accounts:signUp");

    private static bool IsAuthRefresh(HttpRequestMessage r) =>
        r.Method == HttpMethod.Post && r.RequestUri!.AbsoluteUri.Contains("securetoken.googleapis.com");

    private static bool IsDocGet(HttpRequestMessage r) =>
        r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.Contains("/sync/");

    private static bool IsDocPut(HttpRequestMessage r) =>
        r.Method == HttpMethod.Put && r.RequestUri!.AbsolutePath.Contains("/sync/");

    private static HttpResponseMessage SignUpResponse() => Json(HttpStatusCode.OK, SignUpBody);

    private static string RemoteJson(long updatedAt, AppState state, int schema = 2, Guid? deviceId = null, long? changedAt = null)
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

    private static SyncConfig Config(bool enabled = true, string? refreshToken = null) => new()
    {
        Enabled = enabled,
        ApiKey = "key-1",
        DatabaseUrl = "https://demo.firebaseio.com/",
        SyncCode = "  ABC123 ",
        DeviceId = DeviceId,
        RefreshToken = refreshToken,
    };

    private sealed class Harness : IDisposable
    {
        public long NowMs = T0.ToUnixTimeMilliseconds();
        public InMemoryStateStore StateStore = new();
        public InMemorySyncConfigStore ConfigStore = new();
        public FakeHandler Handler = new();
        public TimerStore Store;
        public SyncService Service;
        public SyncConfig Config;

        public Harness(SyncConfig? config = null, bool seed = true)
        {
            var now = T0;
            Store = new TimerStore(StateStore, () => DateTimeOffset.FromUnixTimeMilliseconds(NowMs));
            if (!seed)
            {
                // Seed is always done by constructor; overwrite with empty state for custom tests.
                var empty = new AppState { HasSeeded = true };
                Store.ApplyRemote(empty, now);
            }
            Config = config ?? SyncServiceTests.Config();
            Service = new SyncService(
                Store,
                Config,
                ConfigStore,
                Handler,
                () => DateTimeOffset.FromUnixTimeMilliseconds(NowMs),
                debounceDelay: TimeSpan.FromHours(1));
        }

        public void Dispose() => Service.Dispose();
    }

    [Fact]
    public async Task Pull_RemoteNull_PushesLocalEnvelope_WithHeadersAndNormalizedConfig()
    {
        using var h = new Harness();
        HttpResponseMessage? putResponse = null;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request)) return Json(HttpStatusCode.OK, "null");
            if (IsDocPut(request)) return putResponse = Json(HttpStatusCode.OK, "{}", "\"etag-push\"");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        Assert.Equal(3, h.Handler.Requests.Count);
        var signUp = h.Handler.Requests[0];
        Assert.Equal("https://identitytoolkit.googleapis.com/v1/accounts:signUp?key=key-1", signUp.Url);
        Assert.Equal("{\"returnSecureToken\":true}", signUp.Body);

        var get = h.Handler.Requests[1];
        Assert.Equal("https://demo.firebaseio.com/sync/abc123.json?auth=id-1", get.Url);
        Assert.Equal("true", get.Header("X-Firebase-ETag"));

        var put = h.Handler.Requests[2];
        Assert.Equal("https://demo.firebaseio.com/sync/abc123.json?auth=id-1", put.Url);
        Assert.Equal("true", put.Header("X-Firebase-ETag"));
        Assert.Null(put.Header("If-Match"));

        using var doc = JsonDocument.Parse(put.Body);
        var root = doc.RootElement;
        Assert.Equal(2, root.GetProperty("schema").GetInt32());
        Assert.Equal(T0.ToUnixTimeMilliseconds(), root.GetProperty("updatedAt").GetInt64());
        Assert.Equal(0, root.GetProperty("changedAt").GetInt64());
        Assert.Equal("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE", root.GetProperty("deviceId").GetString());
        Assert.Equal("Screen Time", root.GetProperty("state").GetProperty("units")[0].GetProperty("name").GetString());
        Assert.False(root.GetProperty("state").GetProperty("isRunning").GetBoolean());
        Assert.True(root.GetProperty("state").GetProperty("hasSeeded").GetBoolean());

        var saved = h.ConfigStore.Load();
        Assert.Equal(T0.ToUnixTimeMilliseconds(), saved.LastRemoteUpdatedAt);
        Assert.Equal("\"etag-push\"", saved.LastRemoteETag);
        Assert.Equal("refresh-1", saved.RefreshToken);
        Assert.Equal("https://demo.firebaseio.com", saved.DatabaseUrl);
        Assert.Equal("abc123", saved.SyncCode);

        // Next pull sees own echo (same updatedAt) and ignores it.
        putResponse = null;
        h.Handler.Requests.Clear();
        h.Handler.Responder = (request, _) =>
        {
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(T0.ToUnixTimeMilliseconds(), h.Store.State), "\"etag-push\"");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        await h.Service.PullAsync();
        Assert.Single(h.Handler.Requests);
        Assert.Equal("GET", h.Handler.Requests[0].Method);
        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
    }

    [Fact]
    public async Task Pull_RemoteNewer_CleanLocal_AdoptsWithoutSavingOrPushing()
    {
        // Base matches local clean state, so remote's replacement units are adopted.
        using var h = new Harness();
        h.Config.SetBaseState(h.Store.State); // local clean state matches last synced base
        var saved = 0;
        h.Store.LocalSaved += () => saved++;
        var remoteState = RemoteState("Adopted");
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request)) return Json(HttpStatusCode.OK, RemoteJson(12345, remoteState), "\"etag-remote\"");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        Assert.Equal("Adopted", h.Store.State.Units[0].Name);
        Assert.Equal(1, h.Store.State.Units.Count);
        Assert.Equal(0, saved);
        Assert.Equal(2, h.Handler.Requests.Count); // signUp + GET, no PUT
        var savedConfig = h.ConfigStore.Load();
        Assert.Equal(12345, savedConfig.LastRemoteUpdatedAt);
        Assert.Equal("\"etag-remote\"", savedConfig.LastRemoteETag);
    }

    [Fact]
    public async Task Pull_RemoteNotNewer_DirtyLocal_PushesPendingStateConditionally()
    {
        var config = Config();
        config.LastRemoteUpdatedAt = 5000;
        using var h = new Harness(config);
        h.NowMs += 1000;
        h.Store.SetEnabled(h.Store.State.Units[0].Id, true); // local save -> dirty
        HttpResponseMessage? putResponse = null;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request)) return Json(HttpStatusCode.OK, RemoteJson(5000, RemoteState("Older")), "\"etag-old\"");
            if (IsDocPut(request))
            {
                putResponse = Json(HttpStatusCode.OK, "{}", "\"etag-pushed\"");
                return putResponse;
            }
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        Assert.Equal("Screen Time", h.Store.State.Units[0].Name); // not adopted
        Assert.Equal(3, h.Handler.Requests.Count); // GET + conditional PUT
        var put = h.Handler.Requests[2];
        Assert.Equal("PUT", put.Method);
        Assert.Equal("\"etag-old\"", put.Header("If-Match"));
        Assert.True(put.Header("X-Firebase-ETag") == "true");
        using var doc = JsonDocument.Parse(put.Body);
        var pushedUpdatedAt = doc.RootElement.GetProperty("updatedAt").GetInt64();
        Assert.True(pushedUpdatedAt > 5000);
        Assert.True(doc.RootElement.GetProperty("state").GetProperty("units")[0].GetProperty("isEnabled").GetBoolean());
        Assert.Equal(pushedUpdatedAt, h.ConfigStore.Load().LastRemoteUpdatedAt);
        Assert.Equal("\"etag-pushed\"", h.ConfigStore.Load().LastRemoteETag);
    }

    [Fact]
    public async Task Pull_RemoteNotNewer_CleanLocal_IsIgnoredWithoutPut()
    {
        var config = Config();
        config.LastRemoteUpdatedAt = 5000;
        using var h = new Harness(config);
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request)) return Json(HttpStatusCode.OK, RemoteJson(5000, RemoteState("Older")), "\"etag-old\"");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        Assert.Equal("Screen Time", h.Store.State.Units[0].Name);
        Assert.Equal(2, h.Handler.Requests.Count); // no PUT
        Assert.Equal(5000, h.ConfigStore.Load().LastRemoteUpdatedAt);
    }

    [Theory]
    [InlineData("http://demo.firebaseio.com", "Database URL must be a valid HTTPS URL")]
    [InlineData("ftp://demo.firebaseio.com", "Database URL must be a valid HTTPS URL")]
    [InlineData("not a url", "Database URL must be a valid HTTPS URL")]
    [InlineData("https://", "Database URL must be a valid HTTPS URL")]
    public async Task Pull_InvalidDatabaseUrl_ReportsConfigurationErrorWithoutHttp(string url, string expected)
    {
        var config = Config();
        config.DatabaseUrl = url;
        using var h = new Harness(config);
        await h.Service.PullAsync();
        Assert.Equal(SyncStatusKind.Error, h.Service.Status.Kind);
        Assert.Contains(expected, h.Service.Status.Message);
        Assert.Empty(h.Handler.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc/def")]
    [InlineData("abc?x")]
    [InlineData("abc#x")]
    [InlineData("abc def")]
    public async Task Pull_InvalidSyncCode_ReportsConfigurationErrorWithoutHttp(string code)
    {
        var config = Config();
        config.SyncCode = code;
        using var h = new Harness(config);
        await h.Service.PullAsync();
        Assert.Equal(SyncStatusKind.Error, h.Service.Status.Kind);
        Assert.Contains("Sync code", h.Service.Status.Message);
        Assert.Empty(h.Handler.Requests);
    }

    [Fact]
    public async Task Pull_MissingApiKey_ReportsApiKeyRequired()
    {
        var config = Config();
        config.ApiKey = "  ";
        using var h = new Harness(config);
        await h.Service.PullAsync();
        Assert.Equal(SyncStatusKind.Error, h.Service.Status.Kind);
        Assert.Contains("API key required", h.Service.Status.Message);
        Assert.Empty(h.Handler.Requests);
    }

    [Fact]
    public async Task DocUrl_EscapesSyncCodeAndNormalizesConfig()
    {
        var config = Config();
        config.DatabaseUrl = " https://demo.firebaseio.com/base/// ";
        config.SyncCode = "  ABC-123_% ";
        config.LastRemoteUpdatedAt = 9_999_999_999_999;
        using var h = new Harness(config);
        string? requestedUrl = null;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                requestedUrl = request.RequestUri!.AbsoluteUri;
                return Json(HttpStatusCode.OK, "null");
            }
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.NotNull(requestedUrl);
        Assert.Contains("/sync/abc-123_%25.json?auth=id-1", requestedUrl);
        Assert.Equal("https://demo.firebaseio.com/base/sync/abc-123_%25.json?auth=id-1", requestedUrl);
        var saved = h.ConfigStore.Load();
        Assert.Equal("https://demo.firebaseio.com/base", saved.DatabaseUrl);
        Assert.Equal("abc-123_%", saved.SyncCode);
    }

    [Fact]
    public void GenerateSyncCode_MatchesIosCharsetAndLength()
    {
        var allowed = "abcdefghjkmnpqrstuvwxyz23456789";
        for (var i = 0; i < 200; i++)
        {
            var code = SyncConfig.GenerateSyncCode();
            Assert.Equal(12, code.Length);
            Assert.All(code, ch => Assert.True(allowed.Contains(ch)));
            Assert.All(code, ch => Assert.False(ch is '0' or '1' or 'i' or 'l' or 'o'));
            Assert.Equal(code.ToLowerInvariant(), code);
        }
    }

    [Fact]
    public void ConfigurationError_MatchesIosMessages()
    {
        var config = Config();
        config.SyncCode = " ABC123 ";
        config.DatabaseUrl = "https://demo.firebaseio.com/";
        Assert.Null(SyncConfig.ConfigurationError(config));

        config.DatabaseUrl = "http://demo.firebaseio.com";
        Assert.Equal("Database URL must be a valid HTTPS URL", SyncConfig.ConfigurationError(config));
        config.DatabaseUrl = "https://demo.firebaseio.com";
        config.SyncCode = "";
        Assert.Equal("Sync code required", SyncConfig.ConfigurationError(config));
        config.SyncCode = "a/b";
        Assert.Equal("Sync code contains invalid characters", SyncConfig.ConfigurationError(config));
        config.SyncCode = "ok";
        config.ApiKey = "";
        Assert.Equal("API key required", SyncConfig.ConfigurationError(config));
    }

    [Fact]
    public async Task Pull_DirtyLocal_RemoteNewerThanDirtyAt_MergesRemoteAndPushesMerged()
    {
        using var h = new Harness();
        h.NowMs += 1000;
        var dirtyAt = h.NowMs;
        h.Store.SetEnabled(h.Store.State.Units[0].Id, true); // dirtyAt = T0+1000
        var remoteState = RemoteState("Remote Wins");
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request)) return Json(HttpStatusCode.OK, RemoteJson(dirtyAt + 500, remoteState), "\"etag-win\"");
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-pushed\"");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        Assert.Equal(3, h.Handler.Requests.Count); // GET + conditional PUT merged
        var put = h.Handler.Requests[2];
        Assert.Equal("\"etag-win\"", put.Header("If-Match"));
        var root = JsonDocument.Parse(put.Body).RootElement;
        Assert.Equal(dirtyAt + 500, root.GetProperty("changedAt").GetInt64());
        var pushedUnits = root.GetProperty("state").GetProperty("units").EnumerateArray()
            .Select(u => u.GetProperty("name").GetString()).ToArray();
        Assert.Contains("Remote Wins", pushedUnits);
        Assert.Contains("Screen Time", pushedUnits);
        Assert.Contains(h.Store.State.Units, u => u.Name == "Remote Wins");
        Assert.Contains(h.Store.State.Units, u => u.Name == "Screen Time");
        Assert.Equal(root.GetProperty("updatedAt").GetInt64(), h.ConfigStore.Load().LastRemoteUpdatedAt);
    }

    private static AppState RunningRemoteFromLocal(AppState local, string unitName, double accumulatedSeconds, DateTimeOffset startedAt)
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

    [Fact]
    public async Task Pull_DirtyLocalStop_NewerThanRemoteRunning_PushesStoppedWithoutStartedAt()
    {
        using var h = new Harness();
        h.NowMs += 1000;
        var unitId = h.Store.State.Units[0].Id;
        h.Store.SetEnabled(unitId, true);
        h.NowMs += 1000;
        h.Store.Start();
        h.NowMs += 5000;
        h.Store.Stop();
        var dirtyAt = h.NowMs;
        var localElapsed = h.Store.State.Units[0].AccumulatedSeconds;
        Assert.False(h.Store.State.IsRunning);
        Assert.Equal(5, localElapsed);

        var remoteState = RunningRemoteFromLocal(h.Store.State, "Remote Running", 1, T0);
        var remoteChangedAt = dirtyAt - 1000;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(dirtyAt + 1, remoteState, changedAt: remoteChangedAt), "\"etag-r\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-pushed\"");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        var put = h.Handler.Requests.Single(r => r.Method == "PUT");
        var root = JsonDocument.Parse(put.Body).RootElement;
        Assert.False(root.GetProperty("state").GetProperty("isRunning").GetBoolean());
        var pushedUnit = root.GetProperty("state").GetProperty("units").EnumerateArray()
            .Single(u => u.GetProperty("name").GetString() == "Screen Time");
        Assert.False(pushedUnit.TryGetProperty("startedAt", out _));
        Assert.Equal(localElapsed, pushedUnit.GetProperty("accumulatedSeconds").GetDouble());
        Assert.Equal(dirtyAt, root.GetProperty("changedAt").GetInt64());
        Assert.False(h.Store.State.IsRunning);
        Assert.All(h.Store.State.Units, u => Assert.Null(u.StartedAt));
    }

    [Fact]
    public async Task Pull_DirtyLocalStop_OlderThanRemoteRunning_RemoteRuntimeWins()
    {
        using var h = new Harness();
        h.NowMs += 1000;
        var unitId = h.Store.State.Units[0].Id;
        h.Store.SetEnabled(unitId, true);
        h.NowMs += 1000;
        h.Store.Start();
        h.NowMs += 5000;
        h.Store.Stop();
        var dirtyAt = h.NowMs;

        var remoteStartedAt = T0.AddSeconds(30);
        var remoteState = RunningRemoteFromLocal(h.Store.State, "Remote Running", 9, remoteStartedAt);
        var remoteChangedAt = dirtyAt + 1000;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                return Json(
                    HttpStatusCode.OK,
                    RemoteJson(dirtyAt + 2000, remoteState, changedAt: remoteChangedAt),
                    "\"etag-r\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-pushed\"");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        var put = h.Handler.Requests.Single(r => r.Method == "PUT");
        var root = JsonDocument.Parse(put.Body).RootElement;
        Assert.True(root.GetProperty("state").GetProperty("isRunning").GetBoolean());
        var pushedUnit = root.GetProperty("state").GetProperty("units").EnumerateArray()
            .Single(u => u.GetProperty("name").GetString() == "Screen Time");
        Assert.True(pushedUnit.TryGetProperty("startedAt", out _));
        Assert.Equal(9, pushedUnit.GetProperty("accumulatedSeconds").GetDouble());
        Assert.Equal(remoteChangedAt, root.GetProperty("changedAt").GetInt64());
        Assert.True(h.Store.State.IsRunning);
        Assert.NotNull(h.Store.State.Units[0].StartedAt);
    }

    private static AppState CloneState(AppState state) =>
        JsonCodec.DeserializeState(JsonCodec.SerializeState(state));

    [Fact]
    public async Task Pull_DirtyLocalUnrelatedEdit_RemoteStopped_RemoteRuntimeWinsAndPushesStopped()
    {
        using var h = new Harness();
        h.NowMs += 1000;
        var unitId = h.Store.State.Units[0].Id;
        h.Store.SetEnabled(unitId, true);
        h.Store.Start();
        var baseState = CloneState(h.Store.State);
        h.Config.SetBaseState(baseState);
        h.NowMs += 1000;
        var dirtyAt = h.NowMs;
        h.Store.SetSoundEnabled(false); // unrelated local dirty edit, runtime unchanged from base

        var remoteState = CloneState(baseState);
        remoteState.IsRunning = false;
        remoteState.Units[0].AccumulatedSeconds = 25;
        foreach (var unit in remoteState.Units)
        {
            unit.StartedAt = null;
        }
        var remoteChangedAt = dirtyAt - 1000;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                return Json(
                    HttpStatusCode.OK,
                    RemoteJson(dirtyAt + 500, remoteState, changedAt: remoteChangedAt),
                    "\"etag-r\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-pushed\"");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        var put = h.Handler.Requests.Single(r => r.Method == "PUT");
        var root = JsonDocument.Parse(put.Body).RootElement;
        Assert.False(root.GetProperty("state").GetProperty("isRunning").GetBoolean());
        Assert.False(root.GetProperty("state").GetProperty("soundEnabled").GetBoolean());
        var pushedUnit = root.GetProperty("state").GetProperty("units").EnumerateArray()
            .Single(u => u.GetProperty("name").GetString() == "Screen Time");
        Assert.False(pushedUnit.TryGetProperty("startedAt", out _));
        Assert.Equal(25, pushedUnit.GetProperty("accumulatedSeconds").GetDouble());
        Assert.Equal(dirtyAt, root.GetProperty("changedAt").GetInt64());
        Assert.False(h.Store.State.IsRunning);
        Assert.All(h.Store.State.Units, u => Assert.Null(u.StartedAt));
        Assert.False(h.Store.State.SoundEnabled);
    }

    [Fact]
    public async Task Pull_DirtyLocalStop_RemoteRunningUnchanged_RemoteNewer_LocalRuntimeStillWins()
    {
        using var h = new Harness();
        h.NowMs += 1000;
        var unitId = h.Store.State.Units[0].Id;
        h.Store.SetEnabled(unitId, true);
        h.Store.Start();
        var baseState = CloneState(h.Store.State);
        h.Config.SetBaseState(baseState);
        h.NowMs += 5000;
        h.Store.Stop();
        var dirtyAt = h.NowMs;
        var localElapsed = h.Store.State.Units[0].AccumulatedSeconds;

        var remoteState = CloneState(baseState); // running runtime unchanged from base
        remoteState.Units[0].Name = "Remote Name";
        var remoteChangedAt = dirtyAt + 1000;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                return Json(
                    HttpStatusCode.OK,
                    RemoteJson(dirtyAt + 2000, remoteState, changedAt: remoteChangedAt),
                    "\"etag-r\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-pushed\"");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        var put = h.Handler.Requests.Single(r => r.Method == "PUT");
        var root = JsonDocument.Parse(put.Body).RootElement;
        Assert.False(root.GetProperty("state").GetProperty("isRunning").GetBoolean());
        var pushedUnit = root.GetProperty("state").GetProperty("units").EnumerateArray()
            .Single(u => u.GetProperty("name").GetString() == "Remote Name");
        Assert.False(pushedUnit.TryGetProperty("startedAt", out _));
        Assert.Equal(localElapsed, pushedUnit.GetProperty("accumulatedSeconds").GetDouble());
        Assert.Equal(remoteChangedAt, root.GetProperty("changedAt").GetInt64());
        Assert.False(h.Store.State.IsRunning);
        Assert.All(h.Store.State.Units, u => Assert.Null(u.StartedAt));
    }

    [Fact]
    public async Task Pull_BothRuntimeChanged_LocalNewer_LocalRuntimeWins()
    {
        using var h = new Harness();
        h.NowMs += 1000;
        var unitId = h.Store.State.Units[0].Id;
        h.Store.SetEnabled(unitId, true);
        h.Store.Start();
        var baseState = CloneState(h.Store.State);
        h.Config.SetBaseState(baseState);
        h.NowMs += 5000;
        h.Store.Stop();
        var dirtyAt = h.NowMs;
        var localElapsed = h.Store.State.Units[0].AccumulatedSeconds;

        var remoteState = CloneState(baseState);
        var remoteStartedAt = baseState.Units[0].StartedAt!.Value.AddSeconds(10);
        remoteState.Units[0].AccumulatedSeconds = 9;
        remoteState.Units[0].StartedAt = remoteStartedAt;
        var remoteChangedAt = dirtyAt - 1000;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                return Json(
                    HttpStatusCode.OK,
                    RemoteJson(dirtyAt + 500, remoteState, changedAt: remoteChangedAt),
                    "\"etag-r\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-pushed\"");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        var put = h.Handler.Requests.Single(r => r.Method == "PUT");
        var root = JsonDocument.Parse(put.Body).RootElement;
        Assert.False(root.GetProperty("state").GetProperty("isRunning").GetBoolean());
        var pushedUnit = root.GetProperty("state").GetProperty("units").EnumerateArray()
            .Single(u => u.GetProperty("name").GetString() == "Screen Time");
        Assert.False(pushedUnit.TryGetProperty("startedAt", out _));
        Assert.Equal(localElapsed, pushedUnit.GetProperty("accumulatedSeconds").GetDouble());
        Assert.Equal(dirtyAt, root.GetProperty("changedAt").GetInt64());
    }

    [Fact]
    public async Task Pull_BothRuntimeChanged_LocalOlder_RemoteRuntimeWins()
    {
        using var h = new Harness();
        h.NowMs += 1000;
        var unitId = h.Store.State.Units[0].Id;
        h.Store.SetEnabled(unitId, true);
        h.Store.Start();
        var baseState = CloneState(h.Store.State);
        h.Config.SetBaseState(baseState);
        h.NowMs += 5000;
        h.Store.Stop();
        var dirtyAt = h.NowMs;

        var remoteState = CloneState(baseState);
        var remoteStartedAt = baseState.Units[0].StartedAt!.Value.AddSeconds(10);
        remoteState.Units[0].AccumulatedSeconds = 9;
        remoteState.Units[0].StartedAt = remoteStartedAt;
        var remoteChangedAt = dirtyAt + 1000;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                return Json(
                    HttpStatusCode.OK,
                    RemoteJson(dirtyAt + 2000, remoteState, changedAt: remoteChangedAt),
                    "\"etag-r\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-pushed\"");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        var put = h.Handler.Requests.Single(r => r.Method == "PUT");
        var root = JsonDocument.Parse(put.Body).RootElement;
        Assert.True(root.GetProperty("state").GetProperty("isRunning").GetBoolean());
        var pushedUnit = root.GetProperty("state").GetProperty("units").EnumerateArray()
            .Single(u => u.GetProperty("name").GetString() == "Screen Time");
        Assert.True(pushedUnit.TryGetProperty("startedAt", out _));
        Assert.Equal(9, pushedUnit.GetProperty("accumulatedSeconds").GetDouble());
        Assert.Equal(remoteChangedAt, root.GetProperty("changedAt").GetInt64());
        Assert.True(h.Store.State.IsRunning);
    }

    [Fact]
    public void ApplyRemote_StoppedState_SanitizesStartedAtAndElapsedFreezes()
    {
        using var h = new Harness();
        var staleUnit = new TimerUnit
        {
            Name = "Stale",
            Kind = TimerKind.StandaloneUp,
            TargetSeconds = 500,
            AccumulatedSeconds = 3,
            StartedAt = T0,
            CycleStart = T0,
            ResetRule = ResetRule.None(),
        };

        h.Store.ApplyRemote(new AppState
        {
            HasSeeded = true,
            IsRunning = false,
            Units = [staleUnit],
        }, T0.AddSeconds(10));

        var stored = h.Store.State.Units[0];
        Assert.Null(stored.StartedAt);
        Assert.Equal(3, h.Store.Elapsed(staleUnit, T0.AddSeconds(100)));
    }

    [Fact]
    public async Task Pull_DirtyLocal_RemoteOlderThanDirtyAt_ConditionalPutWithIfMatch()
    {
        using var h = new Harness();
        h.NowMs += 1000;
        var dirtyAt = h.NowMs;
        h.Store.SetEnabled(h.Store.State.Units[0].Id, true);
        var remoteUpdatedAt = dirtyAt - 500;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(remoteUpdatedAt, RemoteState("Remote Loser")), "\"etag-r\"");
            }
            if (IsDocPut(request))
            {
                return Json(HttpStatusCode.OK, "{}", "\"etag-new\"");
            }
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        Assert.Equal(3, h.Handler.Requests.Count);
        var put = h.Handler.Requests[2];
        Assert.Equal("PUT", put.Method);
        Assert.Equal("\"etag-r\"", put.Header("If-Match"));
        Assert.Equal("true", put.Header("X-Firebase-ETag"));
        using var doc = JsonDocument.Parse(put.Body);
        Assert.Equal("Screen Time", doc.RootElement.GetProperty("state").GetProperty("units")[0].GetProperty("name").GetString());
        Assert.True(doc.RootElement.GetProperty("state").GetProperty("units")[0].GetProperty("isEnabled").GetBoolean());
        var pushedUpdatedAt = doc.RootElement.GetProperty("updatedAt").GetInt64();
        Assert.True(pushedUpdatedAt > remoteUpdatedAt);

        var saved = h.ConfigStore.Load();
        Assert.Equal(pushedUpdatedAt, saved.LastRemoteUpdatedAt);
        Assert.Equal("\"etag-new\"", saved.LastRemoteETag);
        // Local state preserved (did not adopt remote).
        Assert.Equal("Screen Time", h.Store.State.Units[0].Name);
    }

    [Fact]
    public async Task Pull_412_RePullsMergesNewerRemoteAndRetriesConditionalPut()
    {
        using var h = new Harness();
        h.NowMs += 1000;
        var dirtyAt = h.NowMs;
        h.Store.SetEnabled(h.Store.State.Units[0].Id, true);
        var getCount = 0;
        var putCount = 0;
        var remoteNewer = dirtyAt + 2000;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                getCount++;
                return getCount == 1
                    ? Json(HttpStatusCode.OK, RemoteJson(dirtyAt - 500, RemoteState("Remote1")), "\"etag-1\"")
                    : Json(HttpStatusCode.OK, RemoteJson(remoteNewer, RemoteState("Remote2")), "\"etag-2\"");
            }
            if (IsDocPut(request))
            {
                putCount++;
                return putCount == 1
                    ? Json(HttpStatusCode.PreconditionFailed, "{\"error\":\"conflict\"}")
                    : Json(HttpStatusCode.OK, "{}", "\"etag-3\"");
            }
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        Assert.Equal(2, getCount);
        Assert.Equal(2, putCount);
        var puts = h.Handler.Requests.Where(r => r.Method == "PUT").ToList();
        Assert.Equal("\"etag-1\"", puts[0].Header("If-Match"));
        Assert.Equal("\"etag-2\"", puts[1].Header("If-Match"));
        using var doc = JsonDocument.Parse(puts[1].Body);
        var root = doc.RootElement;
        Assert.Equal(remoteNewer, root.GetProperty("changedAt").GetInt64());
        Assert.True(root.GetProperty("updatedAt").GetInt64() > remoteNewer);
        Assert.Contains(h.Store.State.Units, u => u.Name == "Remote2");
        Assert.Contains(h.Store.State.Units, u => u.Name == "Screen Time");
        Assert.False(h.ConfigStore.Load().Dirty);
        Assert.Equal("\"etag-3\"", h.ConfigStore.Load().LastRemoteETag);
        Assert.Equal(root.GetProperty("updatedAt").GetInt64(), h.ConfigStore.Load().LastRemoteUpdatedAt);
    }

    [Fact]
    public async Task Pull_412_RePullsAndRetriesConditionalPutOnce_WithFreshEtag()
    {
        using var h = new Harness();
        h.NowMs += 1000;
        var dirtyAt = h.NowMs;
        h.Store.SetEnabled(h.Store.State.Units[0].Id, true);
        var getCount = 0;
        var putCount = 0;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                getCount++;
                return getCount == 1
                    ? Json(HttpStatusCode.OK, RemoteJson(dirtyAt - 900, RemoteState("R1")), "\"etag-1\"")
                    : Json(HttpStatusCode.OK, RemoteJson(dirtyAt - 800, RemoteState("R2")), "\"etag-2\"");
            }
            if (IsDocPut(request))
            {
                putCount++;
                return putCount == 1
                    ? Json(HttpStatusCode.PreconditionFailed, "{}")
                    : Json(HttpStatusCode.OK, "{}", "\"etag-3\"");
            }
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        Assert.Equal(2, getCount);
        Assert.Equal(2, putCount);
        var puts = h.Handler.Requests.Where(r => r.Method == "PUT").ToList();
        Assert.Equal("\"etag-1\"", puts[0].Header("If-Match"));
        Assert.Equal("\"etag-2\"", puts[1].Header("If-Match"));
        Assert.Equal("\"etag-3\"", h.ConfigStore.Load().LastRemoteETag);
        Assert.Equal("Screen Time", h.Store.State.Units[0].Name);
    }

    [Fact]
    public async Task Pull_412_PersistingAfterRetry_ReportsError()
    {
        using var h = new Harness();
        h.NowMs += 1000;
        var dirtyAt = h.NowMs;
        h.Store.SetEnabled(h.Store.State.Units[0].Id, true);
        var getCount = 0;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                getCount++;
                return Json(HttpStatusCode.OK, RemoteJson(dirtyAt - 500, RemoteState("R")), "\"etag-x\"");
            }
            if (IsDocPut(request))
            {
                return Json(HttpStatusCode.PreconditionFailed, "{}");
            }
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Error, h.Service.Status.Kind);
        Assert.Equal(2, getCount);
        Assert.Equal(2, h.Handler.Requests.Count(r => r.Method == "PUT"));
        Assert.Equal(2, h.Handler.Requests.Count(r => r.Method == "GET"));
    }

    [Fact]
    public async Task Auth_UsesRefreshTokenEndpoint_AndCachesToken()
    {
        var config = Config(refreshToken: "old-refresh");
        config.LastRemoteUpdatedAt = 9_999_999_999_999;
        using var h = new Harness(config);
        var authPosts = 0;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthRefresh(request))
            {
                authPosts++;
                return Json(HttpStatusCode.OK, "{\"id_token\":\"refreshed-id\",\"refresh_token\":\"new-refresh\",\"expires_in\":\"3600\"}");
            }
            if (IsAuthSignUp(request))
            {
                throw new InvalidOperationException("Should use refresh token");
            }
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(1, RemoteState()), "\"etag\"");
            }
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();
        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        Assert.Equal(1, authPosts);
        var refresh = h.Handler.Requests.First(r => r.Url.Contains("securetoken.googleapis.com"));
        Assert.Equal("https://securetoken.googleapis.com/v1/token?key=key-1", refresh.Url);
        Assert.Equal("grant_type=refresh_token&refresh_token=old-refresh", refresh.Body);
        var docGet = h.Handler.Requests.First(r => r.Url.Contains("/sync/"));
        Assert.Contains("auth=refreshed-id", docGet.Url);
        var saved = h.ConfigStore.Load();
        Assert.Equal("new-refresh", saved.RefreshToken);

        // Cached token is reused for the next call.
        await h.Service.PullAsync();
        Assert.Equal(1, authPosts);

        // After token expiry-60s, refresh again.
        h.NowMs += (long)TimeSpan.FromHours(1).TotalMilliseconds;
        await h.Service.PullAsync();
        Assert.Equal(2, authPosts);
    }

    [Fact]
    public async Task Pull_401_RefreshesTokenAndRetriesOnce()
    {
        var config = Config(refreshToken: "old-refresh");
        using var h = new Harness(config);
        h.Config.SetBaseState(h.Store.State);
        var refreshCount = 0;
        var getCount = 0;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthRefresh(request))
            {
                refreshCount++;
                return Json(
                    HttpStatusCode.OK,
                    "{\"id_token\":\"id-" + refreshCount + "\",\"refresh_token\":\"r" + (refreshCount + 1) + "\",\"expires_in\":\"3600\"}");
            }
            if (IsDocGet(request))
            {
                getCount++;
                if (request.RequestUri!.AbsoluteUri.Contains("auth=id-1"))
                {
                    return Json(HttpStatusCode.Unauthorized, "{\"error\":\"unauthorized\"}");
                }
                return Json(HttpStatusCode.OK, RemoteJson(7000, RemoteState("After401")), "\"etag-401\"");
            }
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        Assert.Equal(2, refreshCount);
        Assert.Equal(2, getCount);
        Assert.Equal(4, h.Handler.Requests.Count);
        Assert.Contains("auth=id-1", h.Handler.Requests[1].Url);
        Assert.Contains("auth=id-2", h.Handler.Requests[3].Url);
        Assert.Equal("After401", h.Store.State.Units[0].Name);
        Assert.Equal(7000, h.ConfigStore.Load().LastRemoteUpdatedAt);
        Assert.Equal("\"etag-401\"", h.ConfigStore.Load().LastRemoteETag);
        Assert.Equal("r3", h.ConfigStore.Load().RefreshToken);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task Pull_UnsupportedSchema_ReportsErrorWithoutApplyingOrPutting(int schema)
    {
        using var h = new Harness();
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request)) return Json(HttpStatusCode.OK, RemoteJson(9000, RemoteState("Future"), schema: schema), "\"etag-s\"");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Error, h.Service.Status.Kind);
        Assert.Contains($"Unsupported sync schema {schema}", h.Service.Status.Message);
        Assert.Equal("Screen Time", h.Store.State.Units[0].Name);
        Assert.Equal(2, h.Handler.Requests.Count); // signUp + GET only
    }

    [Fact]
    public async Task Pull_LegacySchema1_CleanAdopt_PromotesToSchema2WithConditionalPut()
    {
        using var h = new Harness();
        h.Config.SetBaseState(h.Store.State);
        var remoteState = RemoteState("Legacy Adopted");
        var remoteUpdatedAt = T0.ToUnixTimeMilliseconds() + 1000;
        var remoteChangedAt = T0.ToUnixTimeMilliseconds() + 500;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(remoteUpdatedAt, remoteState, schema: 1, changedAt: remoteChangedAt), "\"etag-legacy\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-promoted\"");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        Assert.Equal("Legacy Adopted", h.Store.State.Units[0].Name);
        var put = h.Handler.Requests.Single(r => r.Method == "PUT");
        Assert.Equal("\"etag-legacy\"", put.Header("If-Match"));
        using var doc = JsonDocument.Parse(put.Body);
        var root = doc.RootElement;
        Assert.Equal(2, root.GetProperty("schema").GetInt32());
        Assert.Equal(remoteChangedAt, root.GetProperty("changedAt").GetInt64());
        var pushedUpdatedAt = root.GetProperty("updatedAt").GetInt64();
        Assert.True(pushedUpdatedAt > remoteUpdatedAt);
        Assert.Equal("Legacy Adopted", root.GetProperty("state").GetProperty("units")[0].GetProperty("name").GetString());
        var saved = h.ConfigStore.Load();
        Assert.False(saved.Dirty);
        Assert.Equal(pushedUpdatedAt, saved.LastRemoteUpdatedAt);
        Assert.Equal("\"etag-promoted\"", saved.LastRemoteETag);
    }

    [Fact]
    public async Task Pull_OwnEchoNewer_DirtyLocal_PushesWithoutAdoptingEcho()
    {
        using var h = new Harness();
        h.NowMs += 1000;
        var dirtyAt = h.NowMs;
        h.Store.SetEnabled(h.Store.State.Units[0].Id, true);
        var echoUpdatedAt = dirtyAt + 5000;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(echoUpdatedAt, RemoteState("Own Echo"), deviceId: DeviceId), "\"etag-echo\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-pushed\"");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        Assert.Equal("Screen Time", h.Store.State.Units[0].Name); // own echo never adopted
        Assert.Equal(3, h.Handler.Requests.Count);
        var put = h.Handler.Requests[2];
        Assert.Equal("PUT", put.Method);
        Assert.Equal("\"etag-echo\"", put.Header("If-Match"));
        using var doc = JsonDocument.Parse(put.Body);
        var pushedUpdatedAt = doc.RootElement.GetProperty("updatedAt").GetInt64();
        Assert.True(pushedUpdatedAt > echoUpdatedAt);
        Assert.True(doc.RootElement.GetProperty("state").GetProperty("units")[0].GetProperty("isEnabled").GetBoolean());
        Assert.Equal(pushedUpdatedAt, h.ConfigStore.Load().LastRemoteUpdatedAt);
        Assert.Equal("\"etag-pushed\"", h.ConfigStore.Load().LastRemoteETag);
    }

    [Fact]
    public async Task Pull_OfflineStalePush_LocalLaterChangeWins_DespiteRemoteLaterUpdatedAt()
    {
        using var h = new Harness();
        var baseMs = T0.ToUnixTimeMilliseconds();
        var t1 = baseMs + 1000;
        var t2 = baseMs + 2000;
        var t3 = baseMs + 3000;
        h.NowMs = t2;
        h.Store.SetEnabled(h.Store.State.Units[0].Id, true); // local B dirty at T2

        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                // A's stale offline edit (changedAt T1) was pushed later at T3.
                return Json(HttpStatusCode.OK, RemoteJson(t3, RemoteState("A Stale"), changedAt: t1), "\"etag-a\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-b\"");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        Assert.Equal(3, h.Handler.Requests.Count); // GET + conditional PUT
        var put = h.Handler.Requests.First(r => r.Method == "PUT");
        Assert.Equal("\"etag-a\"", put.Header("If-Match"));
        using var doc = JsonDocument.Parse(put.Body);
        var root = doc.RootElement;
        Assert.Equal(t2, root.GetProperty("changedAt").GetInt64());
        Assert.True(root.GetProperty("updatedAt").GetInt64() > t3);
        Assert.Equal("Screen Time", root.GetProperty("state").GetProperty("units")[0].GetProperty("name").GetString());
        Assert.True(root.GetProperty("state").GetProperty("units")[0].GetProperty("isEnabled").GetBoolean());
        Assert.Equal("Screen Time", h.Store.State.Units[0].Name);
        var saved = h.ConfigStore.Load();
        Assert.Equal(root.GetProperty("updatedAt").GetInt64(), saved.LastRemoteUpdatedAt);
        Assert.False(saved.Dirty);
        Assert.Equal(0, saved.DirtyAtMs);
    }

    [Fact]
    public async Task Pull_DirtyLocal_RemoteLaterChangedAt_UsesMaxChangedAtAndPushesMerged()
    {
        using var h = new Harness();
        h.NowMs += 1000;
        var dirtyAt = h.NowMs;
        h.Store.SetEnabled(h.Store.State.Units[0].Id, true);

        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                // Push revision 100 is a new remote revision (> lastRemote 0), while changedAt is later than local edit.
                return Json(HttpStatusCode.OK, RemoteJson(100, RemoteState("Later Change"), changedAt: dirtyAt + 500), "\"etag-later\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-pushed\"");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        Assert.Equal(3, h.Handler.Requests.Count); // GET + conditional PUT merged
        var put = h.Handler.Requests.Single(r => r.Method == "PUT");
        Assert.Equal("\"etag-later\"", put.Header("If-Match"));
        using var doc = JsonDocument.Parse(put.Body);
        var root = doc.RootElement;
        Assert.Equal(dirtyAt + 500, root.GetProperty("changedAt").GetInt64());
        Assert.True(root.GetProperty("updatedAt").GetInt64() > 100);
        var pushedNames = root.GetProperty("state").GetProperty("units").EnumerateArray()
            .Select(u => u.GetProperty("name").GetString()).ToArray();
        Assert.Contains("Later Change", pushedNames);
        Assert.Contains("Screen Time", pushedNames);
        Assert.Contains(h.Store.State.Units, u => u.Name == "Later Change");
        var saved = h.ConfigStore.Load();
        Assert.Equal(root.GetProperty("updatedAt").GetInt64(), saved.LastRemoteUpdatedAt);
        Assert.False(saved.Dirty);
        Assert.Equal(0, saved.DirtyAtMs);
    }

    [Fact]
    public async Task Pull_SameFieldConflict_RemoteWins_BothDeviceOrders()
    {
        var deviceA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
        var deviceB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

        foreach (var (localDevice, remoteDevice) in new[] { (deviceB, deviceA), (deviceA, deviceB) })
        {
            var config = Config();
            config.DeviceId = localDevice;
            using var h = new Harness(config);
            var baseState = JsonCodec.DeserializeState(JsonCodec.SerializeState(h.Store.State));
            h.Config.SetBaseState(baseState);
            h.NowMs += 1000;
            var dirtyAt = h.NowMs;
            var unit = h.Store.State.Units[0];
            h.Store.UpdateUnit(unit.Id, "Local Edit", unit.Kind, unit.TargetSeconds, unit.ResetRule);

            var remoteState = JsonCodec.DeserializeState(JsonCodec.SerializeState(baseState));
            remoteState.Units[0].Name = "Remote Edit";
            h.Handler.Responder = (request, _) =>
            {
                if (IsAuthSignUp(request)) return SignUpResponse();
                if (IsDocGet(request))
                {
                    return Json(HttpStatusCode.OK, RemoteJson(dirtyAt + 500, remoteState, deviceId: remoteDevice, changedAt: dirtyAt), "\"etag-remote\"");
                }
                if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-local\"");
                return new HttpResponseMessage(HttpStatusCode.NotImplemented);
            };

            await h.Service.PullAsync();

            Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
            Assert.Equal(3, h.Handler.Requests.Count);
            var put = h.Handler.Requests.Single(r => r.Method == "PUT");
            Assert.Equal("\"etag-remote\"", put.Header("If-Match"));
            using var doc = JsonDocument.Parse(put.Body);
            Assert.Equal(dirtyAt, doc.RootElement.GetProperty("changedAt").GetInt64());
            Assert.Equal("Remote Edit", h.Store.State.Units[0].Name);
            Assert.False(h.ConfigStore.Load().Dirty);
        }
    }

    [Fact]
    public async Task Pull_LegacyEnvelopeMissingChangedAt_MergesUsingUpdatedAtFallback()
    {
        using var h = new Harness();
        h.NowMs += 1000;
        var dirtyAt = h.NowMs;
        h.Store.SetEnabled(h.Store.State.Units[0].Id, true);
        var remoteUpdatedAt = dirtyAt + 500;
        var legacyJson = RemoteJson(remoteUpdatedAt, RemoteState("Legacy Wins"), schema: 1);
        Assert.DoesNotContain("\"changedAt\"", legacyJson);

        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request)) return Json(HttpStatusCode.OK, legacyJson, "\"etag-legacy\"");
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-pushed\"");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        Assert.Equal(3, h.Handler.Requests.Count);
        var put = h.Handler.Requests.Single(r => r.Method == "PUT");
        Assert.Equal("\"etag-legacy\"", put.Header("If-Match"));
        using var doc = JsonDocument.Parse(put.Body);
        var root = doc.RootElement;
        Assert.Equal(2, root.GetProperty("schema").GetInt32());
        Assert.Equal(remoteUpdatedAt, root.GetProperty("changedAt").GetInt64());
        var pushedNames = root.GetProperty("state").GetProperty("units").EnumerateArray()
            .Select(u => u.GetProperty("name").GetString()).ToArray();
        Assert.Contains("Legacy Wins", pushedNames);
        Assert.Contains("Screen Time", pushedNames);
        Assert.Equal(root.GetProperty("updatedAt").GetInt64(), h.ConfigStore.Load().LastRemoteUpdatedAt);
        Assert.False(h.ConfigStore.Load().Dirty);
    }

    [Fact]
    public async Task Pull_DirtyStatePersistsAcrossServiceRestart_AndPushesOnNextPull()
    {
        using var h = new Harness();
        h.NowMs += 1000;
        var dirtyAt = h.NowMs;
        h.Store.SetEnabled(h.Store.State.Units[0].Id, true);

        var persisted = h.ConfigStore.Load();
        Assert.True(persisted.Dirty);
        Assert.Equal(dirtyAt, persisted.DirtyAtMs);

        h.Service.Dispose();
        h.Handler.Requests.Clear();
        long remoteUpdatedAt = 100;
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(remoteUpdatedAt, RemoteState("Remote Old"), changedAt: remoteUpdatedAt), "\"etag-old\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-restarted\"");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        var store2 = new TimerStore(h.StateStore, () => DateTimeOffset.FromUnixTimeMilliseconds(h.NowMs));
        var service2 = new SyncService(
            store2,
            persisted,
            h.ConfigStore,
            h.Handler,
            () => DateTimeOffset.FromUnixTimeMilliseconds(h.NowMs),
            debounceDelay: TimeSpan.FromHours(1));
        try
        {
            await service2.PullAsync();

            Assert.Equal(SyncStatusKind.Synced, service2.Status.Kind);
            var put = h.Handler.Requests.Single(r => r.Method == "PUT");
            Assert.Equal("\"etag-old\"", put.Header("If-Match"));
            using var doc = JsonDocument.Parse(put.Body);
            var root = doc.RootElement;
            Assert.Equal(dirtyAt, root.GetProperty("changedAt").GetInt64());
            Assert.True(root.GetProperty("state").GetProperty("units")[0].GetProperty("isEnabled").GetBoolean());
            var saved = h.ConfigStore.Load();
            Assert.False(saved.Dirty);
            Assert.Equal(0, saved.DirtyAtMs);
            Assert.Equal(root.GetProperty("updatedAt").GetInt64(), saved.LastRemoteUpdatedAt);
        }
        finally
        {
            service2.Dispose();
        }
    }

    [Fact]
    public async Task Pull_RemoteCleanPushChangedAtZero_LosesToDirtyLocalEdit()
    {
        using var h = new Harness();
        h.NowMs += 1000;
        var dirtyAt = h.NowMs;
        h.Store.SetEnabled(h.Store.State.Units[0].Id, true);
        var remoteUpdatedAt = dirtyAt + 5000;

        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request))
            {
                return Json(HttpStatusCode.OK, RemoteJson(remoteUpdatedAt, RemoteState("Clean Push"), changedAt: 0), "\"etag-clean\"");
            }
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-local\"");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await h.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        Assert.Equal("Screen Time", h.Store.State.Units[0].Name);
        var put = h.Handler.Requests.Single(r => r.Method == "PUT");
        Assert.Equal("\"etag-clean\"", put.Header("If-Match"));
        using var doc = JsonDocument.Parse(put.Body);
        var root = doc.RootElement;
        Assert.Equal(dirtyAt, root.GetProperty("changedAt").GetInt64());
        Assert.True(root.GetProperty("updatedAt").GetInt64() > remoteUpdatedAt);
        Assert.True(root.GetProperty("state").GetProperty("units")[0].GetProperty("isEnabled").GetBoolean());
    }

    [Fact]
    public async Task Disabled_AndUnconfigured_ReportStatusWithoutHttp()
    {
        using var h = new Harness(Config(enabled: false));
        await h.Service.PullAsync();
        Assert.Equal(SyncStatusKind.Disabled, h.Service.Status.Kind);
        Assert.Empty(h.Handler.Requests);

        var bad = Config();
        bad.ApiKey = "   ";
        using var h2 = new Harness(bad);
        await h2.Service.PullAsync();
        Assert.Equal(SyncStatusKind.Error, h2.Service.Status.Kind);
        Assert.Empty(h2.Handler.Requests);
    }

    [Fact]
    public async Task PushAsync_UnconditionalPut_AndErrorsSurfaceStatus()
    {
        using var h = new Harness();
        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocPut(request)) return Json(HttpStatusCode.OK, "{}", "\"etag-u\"");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };
        await h.Service.PushAsync();
        Assert.Equal(SyncStatusKind.Synced, h.Service.Status.Kind);
        var put = h.Handler.Requests.Last();
        Assert.Equal("PUT", put.Method);
        Assert.Null(put.Header("If-Match"));
        Assert.Equal(T0.ToUnixTimeMilliseconds(), h.ConfigStore.Load().LastRemoteUpdatedAt);

        h.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request)) return Json(HttpStatusCode.InternalServerError, "boom");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };
        await h.Service.PullAsync();
        Assert.Equal(SyncStatusKind.Error, h.Service.Status.Kind);
        Assert.Contains("500", h.Service.Status.Message);
    }
}
