namespace LiquidTimer.Core;

/// <summary>
/// Deterministic three-way state merge shared with iOS SyncManager.mergeStates.
/// History is resolved three-way by entry id over base/remote/local (remote wins conflicts
/// and deletions, base-nil falls back to the remote-primary union); units are resolved by id
/// over base/local/remote with field-wise conflict resolution (remote wins ties/new conflicts);
/// scalars use the same field pick. Runtime (global isRunning plus per-unit accumulated
/// seconds/startedAt) is applied coherently from the preferred side, and a stopped result
/// never carries startedAt. Output ordering is deterministic and inputs are not mutated.
/// </summary>
public static class StateMerge
{
    public static AppState Merge(AppState? baseState, AppState local, AppState remote, bool preferLocalRuntime = false)
    {
        var baseUnits = UnitsById(baseState?.Units);
        var localUnits = UnitsById(local.Units);
        var remoteUnits = UnitsById(remote.Units);

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in baseUnits.Keys)
        {
            keys.Add(key);
        }
        foreach (var key in localUnits.Keys)
        {
            keys.Add(key);
        }
        foreach (var key in remoteUnits.Keys)
        {
            keys.Add(key);
        }

        var resolved = new Dictionary<string, TimerUnit>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            baseUnits.TryGetValue(key, out var b);
            localUnits.TryGetValue(key, out var l);
            remoteUnits.TryGetValue(key, out var r);
            var merged = ResolveUnit(b, l, r);
            if (merged is not null)
            {
                resolved[key] = merged;
            }
        }

        // Runtime fields are applied as one coherent set from the preferred side; if that
        // side lacks a unit, fall back to the other side's runtime for that unit.
        var isRunning = preferLocalRuntime ? local.IsRunning : remote.IsRunning;
        var runtimeUnits = preferLocalRuntime ? localUnits : remoteUnits;
        var fallbackRuntimeUnits = preferLocalRuntime ? remoteUnits : localUnits;
        foreach (var key in resolved.Keys)
        {
            var merged = resolved[key];
            TimerUnit? runtimeSource = null;
            if (runtimeUnits.TryGetValue(key, out var chosen) && chosen is not null)
            {
                runtimeSource = chosen;
            }
            else if (fallbackRuntimeUnits.TryGetValue(key, out var other) && other is not null)
            {
                runtimeSource = other;
            }
            if (runtimeSource is not null)
            {
                merged.AccumulatedSeconds = runtimeSource.AccumulatedSeconds;
                merged.StartedAt = runtimeSource.StartedAt;
            }
            if (!isRunning)
            {
                merged.StartedAt = null;
            }
        }

        var hasBase = baseState is not null;
        return new AppState
        {
            Units = OrderUnits(baseState, local, remote, resolved),
            History = HistoryMerge.Merge(baseState?.History, remote.History, local.History),
            IsRunning = isRunning,
            SoundEnabled = Pick(hasBase, baseState?.SoundEnabled ?? true, local.SoundEnabled, remote.SoundEnabled),
            HasSeeded = Pick(hasBase, baseState?.HasSeeded ?? false, local.HasSeeded, remote.HasSeeded),
        };
    }

    /// <summary>
    /// Runtime equality matching iOS SyncManager.runtimeEqual: global isRunning plus
    /// per-unit accumulatedSeconds/startedAt, ignoring idle zero-runtime units.
    /// </summary>
    public static bool RuntimeEqual(AppState? a, AppState? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }
        if (a is null || b is null)
        {
            return false;
        }
        if (a.IsRunning != b.IsRunning)
        {
            return false;
        }
        var left = RuntimeUnits(a.Units);
        var right = RuntimeUnits(b.Units);
        if (left.Count != right.Count)
        {
            return false;
        }
        foreach (var (key, lhs) in left)
        {
            if (!right.TryGetValue(key, out var rhs)
                || lhs.AccumulatedSeconds != rhs.AccumulatedSeconds
                || lhs.StartedAt != rhs.StartedAt)
            {
                return false;
            }
        }
        return true;
    }

    private static Dictionary<string, (double AccumulatedSeconds, DateTimeOffset? StartedAt)> RuntimeUnits(
        List<TimerUnit>? units)
    {
        var map = new Dictionary<string, (double, DateTimeOffset?)>(StringComparer.Ordinal);
        if (units is null)
        {
            return map;
        }
        foreach (var unit in units)
        {
            if (unit is null || (unit.AccumulatedSeconds == 0 && unit.StartedAt is null))
            {
                continue;
            }
            map[UnitKey(unit)] = (unit.AccumulatedSeconds, unit.StartedAt);
        }
        return map;
    }

    /// <summary>Deep state equality matching Swift AppState/TimerUnit/HistoryEntry Equatable.</summary>
    public static bool StatesEqual(AppState? a, AppState? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }
        if (a is null || b is null)
        {
            return false;
        }
        if (a.IsRunning != b.IsRunning || a.SoundEnabled != b.SoundEnabled || a.HasSeeded != b.HasSeeded)
        {
            return false;
        }
        var aUnits = a.Units ?? [];
        var bUnits = b.Units ?? [];
        if (aUnits.Count != bUnits.Count)
        {
            return false;
        }
        for (var i = 0; i < aUnits.Count; i++)
        {
            if (!UnitsEqual(aUnits[i], bUnits[i]))
            {
                return false;
            }
        }
        var aHistory = a.History ?? [];
        var bHistory = b.History ?? [];
        if (aHistory.Count != bHistory.Count)
        {
            return false;
        }
        for (var i = 0; i < aHistory.Count; i++)
        {
            if (!HistoryEqual(aHistory[i], bHistory[i]))
            {
                return false;
            }
        }
        return true;
    }

    private static string UnitKey(TimerUnit unit) => unit.Id.ToString("D").ToLowerInvariant();

    private static Dictionary<string, TimerUnit> UnitsById(List<TimerUnit>? units)
    {
        var map = new Dictionary<string, TimerUnit>(StringComparer.Ordinal);
        if (units is null)
        {
            return map;
        }
        foreach (var unit in units)
        {
            if (unit is null)
            {
                continue;
            }
            map[UnitKey(unit)] = unit;
        }
        return map;
    }

    private static TimerUnit? ResolveUnit(TimerUnit? b, TimerUnit? l, TimerUnit? r)
    {
        if (UnitsEqual(l, r))
        {
            return Clone(l);
        }
        if (UnitsEqual(r, b))
        {
            return Clone(l);
        }
        if (UnitsEqual(l, b))
        {
            return Clone(r);
        }
        if (l is null)
        {
            return Clone(r);
        }
        if (r is null)
        {
            return null;
        }
        return MergeUnitFields(b, l, r);
    }

    private static TimerUnit MergeUnitFields(TimerUnit? b, TimerUnit l, TimerUnit r)
    {
        var hasBase = b is not null;
        var baseRule = b?.ResetRule ?? ResetRule.None();
        var localRule = l.ResetRule ?? ResetRule.None();
        var remoteRule = r.ResetRule ?? ResetRule.None();
        return new TimerUnit
        {
            Id = l.Id,
            Name = Pick(hasBase, b?.Name ?? string.Empty, l.Name, r.Name),
            Kind = Pick(hasBase, b?.Kind ?? default, l.Kind, r.Kind),
            TargetSeconds = Pick(hasBase, b?.TargetSeconds ?? 0, l.TargetSeconds, r.TargetSeconds),
            AccumulatedSeconds = Pick(hasBase, b?.AccumulatedSeconds ?? 0, l.AccumulatedSeconds, r.AccumulatedSeconds),
            StartedAt = Pick(hasBase, b?.StartedAt, l.StartedAt, r.StartedAt),
            CycleStart = Pick(hasBase, b?.CycleStart ?? default, l.CycleStart, r.CycleStart),
            ResetRule = Pick(hasBase, baseRule, localRule, remoteRule),
            AlarmFired = Pick(hasBase, b?.AlarmFired ?? false, l.AlarmFired, r.AlarmFired),
            IsEnabled = Pick(hasBase, b?.IsEnabled ?? false, l.IsEnabled, r.IsEnabled),
            PairID = Pick(hasBase, b?.PairID, l.PairID, r.PairID),
        };
    }

    private static T Pick<T>(bool hasBase, T baseValue, T local, T remote)
    {
        var comparer = EqualityComparer<T>.Default;
        if (comparer.Equals(local, remote))
        {
            return local;
        }
        if (hasBase && comparer.Equals(local, baseValue))
        {
            return remote;
        }
        if (hasBase && comparer.Equals(remote, baseValue))
        {
            return local;
        }
        return remote;
    }

    private static TimerUnit? Clone(TimerUnit? unit)
    {
        if (unit is null)
        {
            return null;
        }
        return new TimerUnit
        {
            Id = unit.Id,
            Name = unit.Name,
            Kind = unit.Kind,
            TargetSeconds = unit.TargetSeconds,
            AccumulatedSeconds = unit.AccumulatedSeconds,
            StartedAt = unit.StartedAt,
            CycleStart = unit.CycleStart,
            ResetRule = unit.ResetRule ?? ResetRule.None(),
            AlarmFired = unit.AlarmFired,
            IsEnabled = unit.IsEnabled,
            PairID = unit.PairID,
        };
    }

    private static bool UnitsEqual(TimerUnit? a, TimerUnit? b)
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
            && string.Equals(a.Name, b.Name, StringComparison.Ordinal)
            && a.Kind == b.Kind
            && a.TargetSeconds == b.TargetSeconds
            && a.AccumulatedSeconds == b.AccumulatedSeconds
            && a.StartedAt == b.StartedAt
            && a.CycleStart == b.CycleStart
            && RulesEqual(a.ResetRule, b.ResetRule)
            && a.AlarmFired == b.AlarmFired
            && a.IsEnabled == b.IsEnabled
            && a.PairID == b.PairID;
    }

    private static bool RulesEqual(ResetRule? a, ResetRule? b)
    {
        var left = a ?? ResetRule.None();
        var right = b ?? ResetRule.None();
        if (left.Kind != right.Kind)
        {
            return false;
        }
        return left.Kind switch
        {
            ResetRuleKind.None => true,
            ResetRuleKind.Daily => left.Hour == right.Hour && left.Minute == right.Minute,
            ResetRuleKind.Weekly => left.Weekday == right.Weekday && left.Hour == right.Hour && left.Minute == right.Minute,
            ResetRuleKind.Monthly => left.Day == right.Day && left.Hour == right.Hour && left.Minute == right.Minute,
            ResetRuleKind.Custom => left.IntervalSeconds == right.IntervalSeconds && left.Anchor == right.Anchor,
            _ => false,
        };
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

    private static List<TimerUnit> OrderUnits(
        AppState? baseState,
        AppState local,
        AppState remote,
        Dictionary<string, TimerUnit> resolved)
    {
        var ordered = new List<TimerUnit>();
        var added = new HashSet<string>(StringComparer.Ordinal);
        if (baseState is not null)
        {
            var baseKeys = new HashSet<string>(StringComparer.Ordinal);
            if (baseState.Units is not null)
            {
                foreach (var unit in baseState.Units)
                {
                    if (unit is null)
                    {
                        continue;
                    }
                    var key = UnitKey(unit);
                    if (!baseKeys.Add(key))
                    {
                        continue;
                    }
                    if (resolved.TryGetValue(key, out var merged) && added.Add(key))
                    {
                        ordered.Add(merged);
                    }
                }
            }
            var newKeys = resolved.Keys.Where(k => !baseKeys.Contains(k)).ToList();
            newKeys.Sort(StringComparer.Ordinal);
            foreach (var key in newKeys)
            {
                if (added.Add(key))
                {
                    ordered.Add(resolved[key]);
                }
            }
        }
        else
        {
            AppendInOrder(local.Units, resolved, added, ordered);
            AppendInOrder(remote.Units, resolved, added, ordered);
        }
        return ordered;
    }

    private static void AppendInOrder(
        List<TimerUnit>? units,
        Dictionary<string, TimerUnit> resolved,
        HashSet<string> added,
        List<TimerUnit> ordered)
    {
        if (units is null)
        {
            return;
        }
        foreach (var unit in units)
        {
            if (unit is null)
            {
                continue;
            }
            var key = UnitKey(unit);
            if (resolved.TryGetValue(key, out var merged) && added.Add(key))
            {
                ordered.Add(merged);
            }
        }
    }
}
