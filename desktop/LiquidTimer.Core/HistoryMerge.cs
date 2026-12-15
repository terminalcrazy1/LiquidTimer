namespace LiquidTimer.Core;

/// <summary>
/// Deterministic history merge shared with iOS: union entries by normalized lowercase
/// entry id (primary copy wins on duplicate), sort ascending by periodEnd (millisecond
/// precision) then id ascending, and keep the newest <see cref="TimerStore.HistoryLimit"/>.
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
        result.Sort(CompareEntries);
        if (limit >= 0 && result.Count > limit)
        {
            result.RemoveRange(0, result.Count - limit);
        }
        return result;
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
