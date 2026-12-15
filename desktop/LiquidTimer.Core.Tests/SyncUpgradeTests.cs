using System.Net;
using System.Text.Json;
using LiquidTimer.Core;
using Xunit;
using static LiquidTimer.Core.Tests.TestSupport;
using static LiquidTimer.Core.Tests.TestHttp;

namespace LiquidTimer.Core.Tests;

public class SyncUpgradeTests
{
    private static readonly TimeSpan Debounce = Harness.LiveDebounce;
    private static readonly TimeSpan Poll = Harness.LivePoll;
    private static readonly TimeSpan Liveness = Harness.LiveLiveness;
    private static readonly TimeSpan Reconnect = Harness.LiveReconnect;

    // MARK: - SSE transport

    [Fact]
    public async Task Stream_PutEvent_TriggersCoalescedReconcilePull_NotDirectApply()
    {
        var config = Config();
        config.LastRemoteUpdatedAt = 100;
        using var h = Harness.Live(config);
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
        using var h = Harness.Live(config);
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
        using var h = Harness.Live(config);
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
        using var h = Harness.Live(config);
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
        using var h = Harness.Live(config);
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
        using var h = Harness.Live(config);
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
        using var h = Harness.Live(config);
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
        using var h = Harness.Live(config);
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
        using var h = Harness.Live(config);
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
        using var h = Harness.Live(config);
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
        using var h = Harness.Live(config);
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
        using var h = Harness.Live();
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
        using var h = Harness.Live();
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
        using var h = Harness.Live();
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
        using var h = Harness.Live();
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
        using var h = Harness.Live(config);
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

    [Fact]
    public async Task Pull_ClearHistory_PushesEmpty_AndRemoteDeviceAppliesClear()
    {
        var entryA = Entry("aaaaaaaa-0000-0000-0000-000000000001", T0.AddSeconds(10), "A");
        var entryB = Entry("bbbbbbbb-0000-0000-0000-000000000002", T0.AddSeconds(20), "B");

        using var deviceA = Harness.Live();
        deviceA.Store.State.History.AddRange([entryA, entryB]);
        var baseSnapshot = JsonCodec.DeserializeState(JsonCodec.SerializeState(deviceA.Store.State));
        deviceA.Config.SetBaseState(baseSnapshot);
        deviceA.Config.LastRemoteUpdatedAt = 5000;
        deviceA.Store.ClearHistory(); // dirty; local history now empty

        string? pushedBody = null;
        deviceA.Handler.Responder = (request, body) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request)) return Json(HttpStatusCode.OK, RemoteJson(5000, baseSnapshot), "\"etag-a\"");
            if (IsDocPut(request))
            {
                pushedBody = body;
                return Json(HttpStatusCode.OK, "{}", "\"etag-clear\"");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        await deviceA.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, deviceA.Service.Status.Kind);
        Assert.NotNull(pushedBody);
        Assert.Empty(deviceA.Store.State.History);
        using (var pushedDoc = JsonDocument.Parse(pushedBody!))
        {
            Assert.Equal(0, pushedDoc.RootElement.GetProperty("state").GetProperty("history").GetArrayLength());
        }

        // Second device has the old history as local+base, then pulls the pushed empty history.
        var configB = Config();
        configB.DeviceId = Guid.Parse("bbbbbbbb-1111-2222-3333-444444444444");
        using var deviceB = Harness.Live(configB);
        deviceB.Store.ApplyRemote(baseSnapshot, T0);
        deviceB.Config.SetBaseState(baseSnapshot);
        deviceB.Handler.Responder = (request, _) =>
        {
            if (IsAuthSignUp(request)) return SignUpResponse();
            if (IsDocGet(request)) return Json(HttpStatusCode.OK, pushedBody!, "\"etag-clear\"");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        };

        await deviceB.Service.PullAsync();

        Assert.Equal(SyncStatusKind.Synced, deviceB.Service.Status.Kind);
        Assert.Empty(deviceB.Store.State.History);
        Assert.Equal(0, deviceB.Handler.Requests.Count(IsDocPutRecord));
    }
}
