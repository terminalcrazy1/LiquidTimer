using System.Text.Json;
using LiquidTimer.Core;
using Xunit;

namespace LiquidTimer.Core.Tests;

public class JsonParityTests
{
    private static readonly Guid UnitId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid PairId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid HistId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly DateTimeOffset Cycle = DateTimeOffset.Parse("2026-12-14T09:30:00Z");

    [Fact]
    public void AppState_SerializesExactlyLikeSwiftCodable()
    {
        var state = new AppState
        {
            Units =
            [
                new TimerUnit
                {
                    Id = UnitId,
                    Name = "Screen Time",
                    Kind = TimerKind.LinkedDown,
                    TargetSeconds = 72000,
                    AccumulatedSeconds = 0,
                    StartedAt = null,
                    CycleStart = Cycle,
                    ResetRule = ResetRule.None(),
                    AlarmFired = false,
                    IsEnabled = false,
                    PairID = PairId,
                },
            ],
            History = [],
            IsRunning = false,
            SoundEnabled = true,
            HasSeeded = true,
        };

        var json = JsonCodec.SerializeState(state);
        const string expected =
            "{\"units\":[{\"id\":\"11111111-1111-1111-1111-111111111111\",\"name\":\"Screen Time\",\"kind\":\"linkedDown\",\"targetSeconds\":72000,\"accumulatedSeconds\":0,\"cycleStart\":\"2026-12-14T09:30:00Z\",\"resetRule\":{\"none\":{}},\"alarmFired\":false,\"isEnabled\":false,\"pairID\":\"22222222-2222-2222-2222-222222222222\"}],\"history\":[],\"isRunning\":false,\"soundEnabled\":true,\"hasSeeded\":true}";

        Assert.Equal(expected, json);
    }

    [Fact]
    public void NilOptionals_AreOmitted_AndHistoryEntryKeysMatch()
    {
        var state = new AppState
        {
            Units =
            [
                new TimerUnit
                {
                    Id = UnitId,
                    Name = "Timer",
                    Kind = TimerKind.StandaloneUp,
                    TargetSeconds = 10,
                    AccumulatedSeconds = 2,
                    StartedAt = null,
                    CycleStart = Cycle,
                    ResetRule = ResetRule.Daily(8, 5),
                    AlarmFired = true,
                    IsEnabled = true,
                    PairID = null,
                },
            ],
            History =
            [
                new HistoryEntry
                {
                    Id = HistId,
                    UnitID = UnitId,
                    UnitName = "Timer",
                    ResetType = ResetType.Scheduled,
                    PeriodStart = Cycle,
                    PeriodEnd = Cycle.AddSeconds(60),
                    FinalElapsed = 12.5,
                    FinalRemaining = -2.5,
                },
            ],
        };

        var json = JsonCodec.SerializeState(state);
        Assert.DoesNotContain("startedAt", json);
        Assert.DoesNotContain("pairID", json);
        Assert.Contains("\"resetRule\":{\"daily\":{\"hour\":8,\"minute\":5}}", json);
        Assert.Contains(
            "\"history\":[{\"id\":\"33333333-3333-3333-3333-333333333333\",\"unitID\":\"11111111-1111-1111-1111-111111111111\",\"unitName\":\"Timer\",\"resetType\":\"scheduled\",\"periodStart\":\"2026-12-14T09:30:00Z\",\"periodEnd\":\"2026-12-14T09:31:00Z\",\"finalElapsed\":12.5,\"finalRemaining\":-2.5}]",
            json);
    }

    [Fact]
    public void Dates_AreUtcSecondPrecision_AndRoundTrip()
    {
        var withFraction = new DateTimeOffset(2026, 12, 14, 11, 30, 45, 987, TimeSpan.FromHours(2));
        var json = JsonSerializer.Serialize(withFraction, JsonCodec.Compact);
        Assert.Equal("\"2026-12-14T09:30:45Z\"", json);
        var parsed = JsonSerializer.Deserialize<DateTimeOffset>(json, JsonCodec.Compact);
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 9, 30, 45, TimeSpan.Zero), parsed);
    }

    [Fact]
    public void OptionalDatesAndPairId_RoundTripWhenPresent()
    {
        var started = DateTimeOffset.Parse("2026-12-14T09:31:00Z");
        var state = new AppState
        {
            Units =
            [
                new TimerUnit
                {
                    Id = UnitId,
                    Name = "Timer",
                    Kind = TimerKind.LinkedUp,
                    TargetSeconds = 10,
                    AccumulatedSeconds = 2,
                    StartedAt = started,
                    CycleStart = Cycle,
                    ResetRule = ResetRule.None(),
                    AlarmFired = false,
                    IsEnabled = true,
                    PairID = PairId,
                },
            ],
        };
        var json = JsonCodec.SerializeState(state);
        Assert.Contains("\"startedAt\":\"2026-12-14T09:31:00Z\"", json);
        Assert.Contains("\"pairID\":\"22222222-2222-2222-2222-222222222222\"", json);
        var back = JsonCodec.DeserializeState(json);
        Assert.Equal(started, back.Units[0].StartedAt);
        Assert.Equal(PairId, back.Units[0].PairID);
        Assert.Equal(UnitId, back.Units[0].Id);
    }

    [Fact]
    public void LegacyLinkedPair_DecodesAsLinkedDown()
    {
        const string json =
            "{\"units\":[{\"id\":\"11111111-1111-1111-1111-111111111111\",\"name\":\"Old Pair\",\"kind\":\"linkedPair\",\"targetSeconds\":100,\"accumulatedSeconds\":0,\"cycleStart\":\"2026-12-14T09:30:00Z\",\"resetRule\":{\"none\":{}},\"alarmFired\":false,\"isEnabled\":false,\"pairID\":\"22222222-2222-2222-2222-222222222222\"}],\"history\":[],\"isRunning\":false,\"soundEnabled\":true,\"hasSeeded\":true}";
        var state = JsonCodec.DeserializeState(json);
        Assert.Equal(TimerKind.LinkedDown, state.Units[0].Kind);
        Assert.Equal(PairId, state.Units[0].PairID);
        Assert.Null(state.Units[0].StartedAt);
    }

    [Theory]
    [InlineData("{\"none\":{}}")]
    [InlineData("{\"daily\":{\"hour\":7,\"minute\":45}}")]
    [InlineData("{\"weekly\":{\"weekday\":3,\"hour\":1,\"minute\":2}}")]
    [InlineData("{\"monthly\":{\"day\":31,\"hour\":23,\"minute\":59}}")]
    [InlineData("{\"custom\":{\"intervalSeconds\":3600,\"anchor\":\"2026-12-14T09:30:00Z\"}}")]
    [InlineData("{\"custom\":{\"intervalSeconds\":1.5,\"anchor\":\"2026-12-14T09:30:00Z\"}}")]
    public void ResetRule_SingleKeyShape_RoundTripsExactly(string wire)
    {
        var rule = JsonSerializer.Deserialize<ResetRule>(wire, JsonCodec.Compact);
        Assert.NotNull(rule);
        var back = JsonSerializer.Serialize(rule, JsonCodec.Compact);
        Assert.Equal(wire, back);
    }

    [Fact]
    public void UnknownTimerKind_Throws()
    {
        const string json =
            "{\"units\":[{\"id\":\"11111111-1111-1111-1111-111111111111\",\"name\":\"X\",\"kind\":\"bogus\",\"targetSeconds\":1,\"accumulatedSeconds\":0,\"cycleStart\":\"2026-12-14T09:30:00Z\",\"resetRule\":{\"none\":{}},\"alarmFired\":false,\"isEnabled\":false}],\"history\":[],\"isRunning\":false,\"soundEnabled\":true,\"hasSeeded\":true}";
        Assert.Throws<JsonException>(() => JsonCodec.DeserializeState(json));
    }

    [Fact]
    public void Envelope_HasExactKeys_AndUppercaseDeviceId()
    {
        var envelope = new SyncEnvelope
        {
            UpdatedAt = 1700000000000,
            ChangedAt = 1699999999000,
            DeviceId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
            State = new AppState { HasSeeded = true },
        };
        var json = JsonCodec.SerializeEnvelope(envelope);
        Assert.Equal(
            "{\"schema\":1,\"updatedAt\":1700000000000,\"changedAt\":1699999999000,\"deviceId\":\"AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE\",\"state\":{\"units\":[],\"history\":[],\"isRunning\":false,\"soundEnabled\":true,\"hasSeeded\":true}}",
            json);
        var back = JsonCodec.DeserializeEnvelope(json);
        Assert.Equal(envelope.DeviceId, back.DeviceId);
        Assert.Equal(1700000000000, back.UpdatedAt);
        Assert.Equal(1699999999000, back.ChangedAt);
        Assert.True(back.State.HasSeeded);
    }

    [Fact]
    public void Envelope_ChangedAtRoundTrips_AndLegacyMissingChangedAtDecodesNull()
    {
        var envelope = new SyncEnvelope
        {
            UpdatedAt = 1700000000000,
            ChangedAt = 1699999999000,
            DeviceId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
            State = new AppState { HasSeeded = true },
        };
        var json = JsonCodec.SerializeEnvelope(envelope);
        Assert.Contains("\"changedAt\":1699999999000", json);
        var back = JsonCodec.DeserializeEnvelope(json);
        Assert.Equal(1699999999000, back.ChangedAt);

        const string legacy =
            "{\"schema\":1,\"updatedAt\":1700000000000,\"deviceId\":\"AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE\",\"state\":{\"units\":[],\"history\":[],\"isRunning\":false,\"soundEnabled\":true,\"hasSeeded\":true}}";
        var legacyBack = JsonCodec.DeserializeEnvelope(legacy);
        Assert.Null(legacyBack.ChangedAt);
        Assert.Equal(1700000000000, legacyBack.UpdatedAt);
        Assert.True(legacyBack.State.HasSeeded);

        // Nullable changedAt on a hand-built envelope is omitted so legacy-shaped JSON stays legacy-shaped.
        var legacySerialized = JsonCodec.SerializeEnvelope(new SyncEnvelope
        {
            UpdatedAt = 1700000000000,
            DeviceId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
            State = new AppState { HasSeeded = true },
        });
        Assert.DoesNotContain("\"changedAt\"", legacySerialized);
    }

    [Fact]
    public void PrettyStateJson_IsIndentedAndValid()
    {
        var store = new TimerStore(new InMemoryStateStore());
        var pretty = JsonCodec.SerializeState(store.State, pretty: true);
        Assert.Contains("\n", pretty);
        var back = JsonCodec.DeserializeState(pretty);
        Assert.Equal(2, back.Units.Count);
    }
}
