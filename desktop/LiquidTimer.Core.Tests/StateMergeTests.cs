using LiquidTimer.Core;
using Xunit;

namespace LiquidTimer.Core.Tests;

public class StateMergeTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-14T09:00:00Z");

    private const string IdA = "aaaaaaaa-0000-0000-0000-000000000001";
    private const string IdB = "bbbbbbbb-0000-0000-0000-000000000002";
    private const string IdC = "cccccccc-0000-0000-0000-000000000003";
    private const string IdD = "dddddddd-0000-0000-0000-000000000004";
    private const string IdLow = "11111111-0000-0000-0000-000000000006";
    private const string IdShared = "eeeeeeee-0000-0000-0000-000000000005";

    private static TimerUnit Unit(
        string id,
        string name = "Unit",
        bool isEnabled = false,
        double targetSeconds = 100,
        double accumulatedSeconds = 0,
        DateTimeOffset? startedAt = null) => new()
    {
        Id = Guid.Parse(id),
        Name = name,
        Kind = TimerKind.StandaloneUp,
        TargetSeconds = targetSeconds,
        AccumulatedSeconds = accumulatedSeconds,
        StartedAt = startedAt,
        CycleStart = T0,
        ResetRule = ResetRule.None(),
        AlarmFired = false,
        IsEnabled = isEnabled,
        PairID = null,
    };

    private static AppState State(
        IEnumerable<TimerUnit>? units = null,
        IEnumerable<HistoryEntry>? history = null,
        bool isRunning = false,
        bool soundEnabled = true,
        bool hasSeeded = true) => new()
    {
        Units = units?.ToList() ?? [],
        History = history?.ToList() ?? [],
        IsRunning = isRunning,
        SoundEnabled = soundEnabled,
        HasSeeded = hasSeeded,
    };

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

    [Fact]
    public void Merge_DifferentTimers_BothPreserved()
    {
        var baseState = State([Unit(IdA, "Base")]);
        var local = State([Unit(IdA, "Base"), Unit(IdB, "Local")]);
        var remote = State([Unit(IdA, "Base"), Unit(IdC, "Remote")]);

        var merged = StateMerge.Merge(baseState, local, remote);

        Assert.Equal(["Base", "Local", "Remote"], merged.Units.Select(u => u.Name).ToArray());
        Assert.Equal(
            [Guid.Parse(IdA), Guid.Parse(IdB), Guid.Parse(IdC)],
            merged.Units.Select(u => u.Id).ToArray());
    }

    [Fact]
    public void Merge_FieldLevel_RemoteWinsConflicts_LocalWinsNonConflictingChanges()
    {
        var baseUnit = Unit(IdA, "Old", isEnabled: false, targetSeconds: 100);
        var localUnit = Unit(IdA, "Old", isEnabled: true, targetSeconds: 100);
        var remoteUnit = Unit(IdA, "New", isEnabled: false, targetSeconds: 200);

        var merged = StateMerge.Merge(State([baseUnit]), State([localUnit]), State([remoteUnit]));

        var unit = Assert.Single(merged.Units);
        Assert.Equal("New", unit.Name); // remote changed, local unchanged
        Assert.True(unit.IsEnabled); // local changed, remote unchanged
        Assert.Equal(200, unit.TargetSeconds); // both changed differently -> remote wins
    }

    [Fact]
    public void Merge_RemoteDeletion_WinsOverLocalEdit()
    {
        var baseState = State([Unit(IdA, "Deleted"), Unit(IdB, "Kept")]);
        var local = State([Unit(IdA, "Edited", isEnabled: true), Unit(IdB, "Kept")]);
        var remote = State([Unit(IdB, "Kept")]);

        var merged = StateMerge.Merge(baseState, local, remote);

        var unit = Assert.Single(merged.Units);
        Assert.Equal(Guid.Parse(IdB), unit.Id);
        Assert.Equal("Kept", unit.Name);
    }

    [Fact]
    public void Merge_History_RemotePrimaryUnion_SortedAndDeduped()
    {
        var local = State(history:
        [
            Entry(IdA, T0.AddSeconds(20), "Local A"),
            Entry(IdShared, T0.AddSeconds(10), "Local Shared"),
        ]);
        var remote = State(history:
        [
            Entry(IdShared, T0.AddSeconds(10), "Remote Shared"),
            Entry(IdB, T0.AddSeconds(5), "Remote B"),
        ]);

        var merged = StateMerge.Merge(null, local, remote);

        Assert.Equal(
            [IdB, IdShared, IdA],
            merged.History.Select(e => e.Id.ToString("D").ToLowerInvariant()).ToArray());
        Assert.Equal("Remote Shared", merged.History.Single(e => e.Id == Guid.Parse(IdShared)).UnitName);
        Assert.Equal(2, local.History.Count);
        Assert.Equal(2, remote.History.Count);
    }

    [Fact]
    public void Merge_Scalars_ThreeWayFieldPick()
    {
        var baseState = State(isRunning: false, soundEnabled: true, hasSeeded: true);
        var local = State(isRunning: true, soundEnabled: false, hasSeeded: true);
        var remote = State(isRunning: true, soundEnabled: true, hasSeeded: false);

        var merged = StateMerge.Merge(baseState, local, remote);

        Assert.True(merged.IsRunning); // both changed same -> kept
        Assert.False(merged.SoundEnabled); // local changed, remote == base -> local wins
        Assert.False(merged.HasSeeded); // remote changed, local == base -> remote wins
    }

    [Fact]
    public void Merge_BaseNil_LocalStoppedRemoteRunning_PreferLocalRuntime_Stops()
    {
        var local = State([Unit(IdA, isEnabled: true, accumulatedSeconds: 42)], isRunning: false);
        var remote = State([Unit(IdA, isEnabled: true, accumulatedSeconds: 5, startedAt: T0)], isRunning: true);

        var merged = StateMerge.Merge(null, local, remote, preferLocalRuntime: true);

        Assert.False(merged.IsRunning);
        var unit = Assert.Single(merged.Units);
        Assert.Null(unit.StartedAt);
        Assert.Equal(42, unit.AccumulatedSeconds);
    }

    [Fact]
    public void Merge_BaseNil_PreferLocalRuntimeFalse_RemoteRuntimeWins()
    {
        var local = State([Unit(IdA, isEnabled: true, accumulatedSeconds: 42)], isRunning: false);
        var remote = State([Unit(IdA, isEnabled: true, accumulatedSeconds: 5, startedAt: T0)], isRunning: true);

        var merged = StateMerge.Merge(null, local, remote);

        Assert.True(merged.IsRunning);
        var unit = Assert.Single(merged.Units);
        Assert.Equal(T0, unit.StartedAt);
        Assert.Equal(5, unit.AccumulatedSeconds);
    }

    [Fact]
    public void Merge_StoppedResult_ClearsStartedAtOnAllUnits()
    {
        var local = State([Unit(IdA, isEnabled: true, accumulatedSeconds: 42, startedAt: T0)], isRunning: false);
        var remote = State([Unit(IdA, isEnabled: true, accumulatedSeconds: 5, startedAt: T0)], isRunning: true);

        var merged = StateMerge.Merge(null, local, remote, preferLocalRuntime: true);

        Assert.False(merged.IsRunning);
        Assert.All(merged.Units, u => Assert.Null(u.StartedAt));
    }

    [Fact]
    public void Merge_RuntimeCoherent_FallbackForUnitMissingOnPreferredSide()
    {
        var local = State([Unit(IdA, isEnabled: true, accumulatedSeconds: 42)], isRunning: false);
        var remote = State(
        [
            Unit(IdA, isEnabled: true, accumulatedSeconds: 5, startedAt: T0),
            Unit(IdB, isEnabled: true, accumulatedSeconds: 7, startedAt: T0),
        ],
            isRunning: true);

        var merged = StateMerge.Merge(null, local, remote, preferLocalRuntime: true);

        Assert.False(merged.IsRunning);
        var a = merged.Units.Single(u => u.Id == Guid.Parse(IdA));
        Assert.Null(a.StartedAt);
        Assert.Equal(42, a.AccumulatedSeconds);
        var b = merged.Units.Single(u => u.Id == Guid.Parse(IdB));
        Assert.Null(b.StartedAt);
        Assert.Equal(7, b.AccumulatedSeconds);
    }

    [Fact]
    public void RuntimeEqual_IgnoresIdleZeroUnits()
    {
        var left = State([Unit(IdA), Unit(IdB)], isRunning: false);
        var right = State([Unit(IdA, accumulatedSeconds: 0, startedAt: null)], isRunning: false);

        Assert.True(StateMerge.RuntimeEqual(left, right));
    }

    [Fact]
    public void RuntimeEqual_DetectsAccumulatedAndStartedAtDifferences()
    {
        var baseline = State([Unit(IdA, accumulatedSeconds: 5, startedAt: T0)], isRunning: true);
        var same = State([Unit(IdA, accumulatedSeconds: 5, startedAt: T0)], isRunning: true);
        var differentAccumulated = State([Unit(IdA, accumulatedSeconds: 6, startedAt: T0)], isRunning: true);
        var differentStartedAt = State([Unit(IdA, accumulatedSeconds: 5, startedAt: T0.AddSeconds(1))], isRunning: true);
        var differentRunning = State([Unit(IdA, accumulatedSeconds: 5, startedAt: T0)], isRunning: false);

        Assert.True(StateMerge.RuntimeEqual(baseline, same));
        Assert.False(StateMerge.RuntimeEqual(baseline, differentAccumulated));
        Assert.False(StateMerge.RuntimeEqual(baseline, differentStartedAt));
        Assert.False(StateMerge.RuntimeEqual(baseline, differentRunning));
    }

    [Fact]
    public void Merge_BaseRunning_LocalRunningUnrelatedEdit_RemoteStopped_PrefersRemoteRuntime()
    {
        var baseState = State([Unit(IdA, name: "Base", accumulatedSeconds: 5, startedAt: T0)], isRunning: true);
        var local = State([Unit(IdA, name: "Local", accumulatedSeconds: 5, startedAt: T0)], isRunning: true);
        var remote = State([Unit(IdA, name: "Base", accumulatedSeconds: 9, startedAt: null)], isRunning: false);

        var merged = StateMerge.Merge(baseState, local, remote, preferLocalRuntime: false);

        Assert.False(merged.IsRunning);
        var unit = Assert.Single(merged.Units);
        Assert.Equal("Local", unit.Name); // unrelated local edit preserved
        Assert.Equal(9, unit.AccumulatedSeconds);
        Assert.Null(unit.StartedAt);
    }

    [Fact]
    public void Merge_BaseRunning_LocalStoppedDirty_RemoteRunningUnchanged_PrefersLocalRuntime()
    {
        var baseState = State([Unit(IdA, name: "Base", accumulatedSeconds: 5, startedAt: T0)], isRunning: true);
        var local = State([Unit(IdA, name: "Base", accumulatedSeconds: 12, startedAt: null)], isRunning: false);
        var remote = State([Unit(IdA, name: "Remote", accumulatedSeconds: 5, startedAt: T0)], isRunning: true);

        var merged = StateMerge.Merge(baseState, local, remote, preferLocalRuntime: true);

        Assert.False(merged.IsRunning);
        var unit = Assert.Single(merged.Units);
        Assert.Equal("Remote", unit.Name);
        Assert.Equal(12, unit.AccumulatedSeconds);
        Assert.Null(unit.StartedAt);
    }

    [Fact]
    public void Merge_Order_BaseOrderThenNewIdsSortedLowercase()
    {
        var baseState = State([Unit(IdC, "C"), Unit(IdA, "A")]);
        var local = State(
        [
            Unit(IdA, "A"),
            Unit(IdC, "C"),
            Unit(IdD, "Local New"),
            Unit(IdLow, "Local Low"),
        ]);
        var remote = State([Unit(IdA, "A"), Unit(IdB, "Remote New")]);

        // Base C was deleted remotely while local left it unchanged -> deleted.
        var merged = StateMerge.Merge(baseState, local, remote);

        Assert.Equal(
            ["A", "Local Low", "Remote New", "Local New"],
            merged.Units.Select(u => u.Name).ToArray());
    }
}
