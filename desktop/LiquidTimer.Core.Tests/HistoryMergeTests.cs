using LiquidTimer.Core;
using Xunit;
using static LiquidTimer.Core.Tests.TestSupport;

namespace LiquidTimer.Core.Tests;

public class HistoryMergeTests
{
    [Fact]
    public void Merge_UnionsAndDedupesByEntryId_KeepingPrimaryCopy()
    {
        var sharedId = "aaaaaaaa-0000-0000-0000-000000000001";
        var primaryEntry = Entry(sharedId, T0.AddSeconds(10), "Primary Copy");
        var secondaryDuplicate = Entry(sharedId, T0.AddSeconds(10), "Secondary Copy");
        var secondaryOnly = Entry("bbbbbbbb-0000-0000-0000-000000000002", T0.AddSeconds(20), "Secondary Only");

        var merged = HistoryMerge.Merge([primaryEntry], [secondaryDuplicate, secondaryOnly]);

        Assert.Equal(2, merged.Count);
        Assert.Same(primaryEntry, merged.Single(e => e.Id == Guid.Parse(sharedId)));
        Assert.Equal("Primary Copy", merged.Single(e => e.Id == Guid.Parse(sharedId)).UnitName);
        Assert.Contains(merged, e => e.Id == Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002"));
    }

    [Fact]
    public void Merge_SortsAscendingByPeriodEndMilliseconds_ThenIdAscending()
    {
        var lowId = "11111111-0000-0000-0000-000000000001";
        var highId = "ffffffff-0000-0000-0000-000000000002";

        var late = Entry("cccccccc-0000-0000-0000-000000000003", T0.AddSeconds(3));
        var tieHigh = Entry(highId, T0.AddSeconds(2));
        var tieLow = Entry(lowId, T0.AddSeconds(2));
        var earliest = Entry("dddddddd-0000-0000-0000-000000000004", T0.AddSeconds(1));

        var merged = HistoryMerge.Merge([late, tieHigh], [earliest, tieLow]);

        Assert.Equal(
            ["dddddddd-0000-0000-0000-000000000004", lowId, highId, "cccccccc-0000-0000-0000-000000000003"],
            merged.Select(e => e.Id.ToString("D").ToLowerInvariant()).ToArray());
    }

    [Fact]
    public void Merge_TieBreaksByNormalizedLowercaseId_AndComparesPeriodEndAtMsPrecision()
    {
        var lowId = "10000000-0000-0000-0000-000000000000";
        var highId = "a0000000-0000-0000-0000-000000000000";

        // Same millisecond (sub-millisecond ticks differ) -> id tie-break applies.
        var a = Entry(highId, T0.AddMilliseconds(500));
        var b = Entry(lowId, T0.AddMilliseconds(500).AddTicks(4000));

        var merged = HistoryMerge.Merge([a], [b]);

        Assert.Equal([lowId, highId], merged.Select(e => e.Id.ToString("D").ToLowerInvariant()).ToArray());
    }

    [Fact]
    public void Merge_CapsToNewest1000Entries()
    {
        var primary = new List<HistoryEntry>();
        var secondary = new List<HistoryEntry>();
        for (var i = 0; i < 600; i++)
        {
            var id = Guid.Parse("00000000-0000-0000-0000-" + (i + 1).ToString("D12"));
            primary.Add(Entry(id.ToString("D"), T0.AddSeconds(i)));
        }
        for (var i = 600; i < 1200; i++)
        {
            var id = Guid.Parse("00000000-0000-0000-0000-" + (i + 1).ToString("D12"));
            secondary.Add(Entry(id.ToString("D"), T0.AddSeconds(i)));
        }

        var merged = HistoryMerge.Merge(primary, secondary);

        Assert.Equal(TimerStore.HistoryLimit, merged.Count);
        Assert.Equal(T0.AddSeconds(200), merged[0].PeriodEnd);
        Assert.Equal(T0.AddSeconds(1199), merged[^1].PeriodEnd);
    }

    [Fact]
    public void Merge_NullInputs_ReturnEmptyList()
    {
        var merged = HistoryMerge.Merge(null, null);
        Assert.Empty(merged);
    }

    [Fact]
    public void Merge_ThreeWay_ClearHistory_SyncsDeletion()
    {
        var a = Entry("aaaaaaaa-0000-0000-0000-000000000001", T0.AddSeconds(10), "A");
        var b = Entry("bbbbbbbb-0000-0000-0000-000000000002", T0.AddSeconds(20), "B");

        var merged = HistoryMerge.Merge([a, b], [a, b], []);

        Assert.Empty(merged);
    }

    [Fact]
    public void Merge_ThreeWay_ClearLocal_RemoteAddsC_KeepsNewRemoteEntry()
    {
        var a = Entry("aaaaaaaa-0000-0000-0000-000000000001", T0.AddSeconds(10), "A");
        var b = Entry("bbbbbbbb-0000-0000-0000-000000000002", T0.AddSeconds(20), "B");
        var c = Entry("cccccccc-0000-0000-0000-000000000003", T0.AddSeconds(30), "C");

        var merged = HistoryMerge.Merge([a, b], [a, b, c], []);

        var only = Assert.Single(merged);
        Assert.Equal(c.Id, only.Id);
    }

    [Fact]
    public void Merge_ThreeWay_LocalAddRemoteAdd_UnionSorted()
    {
        var a = Entry("aaaaaaaa-0000-0000-0000-000000000001", T0.AddSeconds(10), "A");
        var c = Entry("cccccccc-0000-0000-0000-000000000003", T0.AddSeconds(30), "Remote C");
        var d = Entry("dddddddd-0000-0000-0000-000000000004", T0.AddSeconds(40), "Local D");

        var merged = HistoryMerge.Merge([a], [a, c], [a, d]);

        Assert.Equal(
            [a.Id, c.Id, d.Id],
            merged.Select(e => e.Id).ToArray());
    }

    [Fact]
    public void Merge_ThreeWay_LocalDeletesRemoteEdits_RemoteEditWins()
    {
        var baseEntry = Entry("aaaaaaaa-0000-0000-0000-000000000001", T0.AddSeconds(10), "Base");
        var remoteEdit = Entry("aaaaaaaa-0000-0000-0000-000000000001", T0.AddSeconds(10), "Remote Edit");

        var merged = HistoryMerge.Merge([baseEntry], [remoteEdit], []);

        var only = Assert.Single(merged);
        Assert.Equal("Remote Edit", only.UnitName);
    }

    [Fact]
    public void Merge_ThreeWay_RemoteDeletesLocalUnchanged_Removed()
    {
        var a = Entry("aaaaaaaa-0000-0000-0000-000000000001", T0.AddSeconds(10), "A");
        var b = Entry("bbbbbbbb-0000-0000-0000-000000000002", T0.AddSeconds(20), "B");

        var merged = HistoryMerge.Merge([a, b], [b], [a, b]);

        var only = Assert.Single(merged);
        Assert.Equal(b.Id, only.Id);
    }

    [Fact]
    public void Merge_ThreeWay_NullBase_UnionFallback_RemotePrimary()
    {
        var sharedId = "aaaaaaaa-0000-0000-0000-000000000001";
        var localShared = Entry(sharedId, T0.AddSeconds(20), "Local Shared");
        var remoteShared = Entry(sharedId, T0.AddSeconds(20), "Remote Shared");
        var remoteOnly = Entry("bbbbbbbb-0000-0000-0000-000000000002", T0.AddSeconds(10), "Remote Only");

        var merged = HistoryMerge.Merge(null, [remoteOnly, remoteShared], [localShared]);

        Assert.Equal(
            [remoteOnly.Id, remoteShared.Id],
            merged.Select(e => e.Id).ToArray());
        Assert.Equal("Remote Shared", merged.Single(e => e.Id == Guid.Parse(sharedId)).UnitName);
    }
}
