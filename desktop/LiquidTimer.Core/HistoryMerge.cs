namespace LiquidTimer.Core;

/// <summary>
/// Deterministic history merge shared with iOS: entries are resolved over base/remote/local
/// by normalized lowercase entry id (remote wins conflicts and deletions, base-nil falls back
/// to the remote-primary union), sorted ascending by periodEnd (millisecond precision) then id
/// ascending, and the newest <see cref="TimerStore.HistoryLimit"/> are kept.
/// </summary>
public static class HistoryMerge
{
    public static string EntryKey(HistoryEntry entry) =>
        entry.Id.ToString("D").ToLowerInvariant();

    public static List<HistoryEntry> Merge(
        IReadOnlyList<HistoryEntry>? primary,
        IReadOnlyList<HistoryEntry>? secondary,
        int limit = TimerStore.HistoryLimit)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<HistoryEntry>();
        AddUnique(primary, seen, result);
        AddUnique(secondary, seen, result);
        return SortAndCap(result, limit);
    }

    /// <summary>Three-way resolve over the base history, mirroring unit resolution.</summary>
    public static List<HistoryEntry> Merge(
        IReadOnlyList<HistoryEntry>? baseHistory,
        IReadOnlyList<HistoryEntry>? remote,
        IReadOnlyList<HistoryEntry>? local,
        int limit = TimerStore.HistoryLimit)
    {
        var baseMap = MapById(baseHistory);
        var remoteMap = MapById(remote);
        var localMap = MapById(local);

        var keys = new HashSet<string>(StringComparer.Ordinal);
        keys.UnionWith(baseMap.Keys);
        keys.UnionWith(remoteMap.Keys);
        keys.UnionWith(localMap.Keys);

        var result = new List<HistoryEntry>();
        foreach (var key in keys)
        {
            baseMap.TryGetValue(key, out var b);
            localMap.TryGetValue(key, out var l);
            remoteMap.TryGetValue(key, out var r);
            var resolved = ResolveEntry(b, l, r);
            if (resolved is not null)
            {
                result.Add(resolved);
            }
        }
        return SortAndCap(result, limit);
    }

    private static Dictionary<string, HistoryEntry> MapById(IReadOnlyList<HistoryEntry>? entries)
    {
        var map = new Dictionary<string, HistoryEntry>(StringComparer.Ordinal);
        if (entries is null)
        {
            return map;
        }
        foreach (var entry in entries)
        {
            if (entry is null)
            {
                continue;
            }
            var key = EntryKey(entry);
            if (!map.ContainsKey(key))
            {
                map[key] = entry;
            }
        }
        return map;
    }

    private static HistoryEntry? ResolveEntry(HistoryEntry? b, HistoryEntry? l, HistoryEntry? r)
    {
        if (HistoryEqual(l, r))
        {
            return l;
        }
        if (HistoryEqual(r, b))
        {
            return l;
        }
        if (HistoryEqual(l, b))
        {
            return r;
        }
        if (l is null)
        {
            return r;
        }
        if (r is null)
        {
            return null;
        }
        return r;
    }

    private static bool HistoryEqual(HistoryEntry? a, HistoryEntry? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }
        if (a is null || b is null)
        {
            return false;
        }
        return a.Id == b.Id
            && a.UnitID == b.UnitID
            && string.Equals(a.UnitName, b.UnitName, StringComparison.Ordinal)
            && a.ResetType == b.ResetType
            && a.PeriodStart == b.PeriodStart
            && a.PeriodEnd == b.PeriodEnd
            && a.FinalElapsed == b.FinalElapsed
            && a.FinalRemaining == b.FinalRemaining;
    }

    private static void AddUnique(
        IReadOnlyList<HistoryEntry>? entries,
        HashSet<string> seen,
        List<HistoryEntry> result)
    {
        if (entries is null)
        {
            return;
        }
        foreach (var entry in entries)
        {
            if (entry is null)
            {
                continue;
            }
            if (seen.Add(EntryKey(entry)))
            {
                result.Add(entry);
            }
        }
    }

    private static List<HistoryEntry> SortAndCap(List<HistoryEntry> result, int limit)
    {
        result.Sort(CompareEntries);
        if (limit >= 0 && result.Count > limit)
        {
            result.RemoveRange(0, result.Count - limit);
        }
        return result;
    }

    private static int CompareEntries(HistoryEntry a, HistoryEntry b)
    {
        var byEnd = a.PeriodEnd.ToUnixTimeMilliseconds().CompareTo(b.PeriodEnd.ToUnixTimeMilliseconds());
        if (byEnd != 0)
        {
            return byEnd;
        }
        return string.CompareOrdinal(EntryKey(a), EntryKey(b));
    }
}
