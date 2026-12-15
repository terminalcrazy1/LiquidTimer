namespace LiquidTimer.Core;

/// <summary>
/// Single source of truth for timer state, mirroring the iOS TimerStore semantics:
/// all elapsed values derive from timestamps, never tick counters.
/// </summary>
public sealed class TimerStore
{
    public const int HistoryLimit = 1000;

    private readonly IStateStore _storage;
    private readonly Func<DateTimeOffset> _clock;
    private bool _initialized;
    private int _suppressLocalSave;

    public AppState State { get; private set; }
    public IReadOnlyList<string> ActiveAlarmNames { get; private set; } = [];
    public bool ShowAlarmOverlay { get; private set; }

    /// <summary>Raised whenever persisted/visible state changes.</summary>
    public event Action? StateChanged;

    /// <summary>Raised for local saves only (never for seed/initial load or remote apply).</summary>
    public event Action? LocalSaved;

    public event Action<IReadOnlyList<string>>? AlarmActivated;
    public event Action? AlarmDismissed;

    public TimerStore(IStateStore? storage = null, Func<DateTimeOffset>? clock = null)
    {
        _storage = storage ?? new InMemoryStateStore();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);

        var loaded = _storage.LoadState();
        State = loaded ?? new AppState();
        if (State.Units.Count == 0 && !State.HasSeeded)
        {
            Seed(_clock());
        }
        else if (loaded is null)
        {
            Save(notifySync: false);
        }

        ProcessCatchUp(_clock());
        _initialized = true;
        StateChanged?.Invoke();
    }

    public DateTimeOffset Now() => _clock();

    // MARK: - Persistence

    public void Save() => Save(notifySync: true);

    private void Save(bool notifySync)
    {
        _storage.SaveState(State);
        if (notifySync && _initialized && _suppressLocalSave == 0)
        {
            LocalSaved?.Invoke();
        }
        StateChanged?.Invoke();
    }

    private void Seed(DateTimeOffset now)
    {
        var pairID = Guid.NewGuid();
        var screenTime = new TimerUnit
        {
            Name = "Screen Time",
            Kind = TimerKind.LinkedDown,
            TargetSeconds = 20 * 3600,
            AccumulatedSeconds = 0,
            StartedAt = null,
            CycleStart = now,
            ResetRule = ResetRule.None(),
            AlarmFired = false,
            IsEnabled = false,
            PairID = pairID,
        };
        var violentFps = new TimerUnit
        {
            Name = "Violent / FPS",
            Kind = TimerKind.LinkedDown,
            TargetSeconds = 5 * 3600,
            AccumulatedSeconds = 0,
            StartedAt = null,
            CycleStart = now,
            ResetRule = ResetRule.None(),
            AlarmFired = false,
            IsEnabled = false,
            PairID = pairID,
        };
        State.Units = [screenTime, violentFps];
        State.HasSeeded = true;
        Save(notifySync: false);
    }

    // MARK: - Derived timestamp truth

    public TimerUnit? Unit(Guid id) => State.Units.FirstOrDefault(u => u.Id == id);

    public double Elapsed(TimerUnit unit, DateTimeOffset at)
    {
        var delta = State.IsRunning && unit.StartedAt is { } startedAt
            ? Math.Max(0, (at - startedAt).TotalSeconds)
            : 0;
        return unit.AccumulatedSeconds + delta;
    }

    public double Remaining(TimerUnit unit, DateTimeOffset at) =>
        unit.TargetSeconds - Elapsed(unit, at);

    public bool IsActive(TimerUnit unit) => State.IsRunning && unit.IsEnabled && unit.StartedAt is not null;

    public bool UnitIsLive(TimerUnit unit) => State.IsRunning && unit.IsEnabled && unit.StartedAt is not null;

    public int ActiveCount => State.Units.Count(UnitIsLive);

    // MARK: - Ticker

    public void Tick(DateTimeOffset? now = null)
    {
        var at = now ?? _clock();
        // Check alarms before scheduled resets so a crossing that happened earlier in
        // the cycle is still reported even if a reset is also due.
        var changed = CheckAlarms(at, trigger: true);
        if (ProcessScheduledResets(at))
        {
            changed = true;
        }
        if (changed)
        {
            Save();
        }
    }

    // MARK: - Global start / stop

    public void Start(DateTimeOffset? now = null)
    {
        var at = now ?? _clock();
        if (State.IsRunning)
        {
            return;
        }
        State.IsRunning = true;
        foreach (var unit in State.Units)
        {
            if (unit.IsEnabled && unit.StartedAt is null)
            {
                unit.StartedAt = at;
            }
        }
        Save();
        Tick(at);
    }

    public void Stop(DateTimeOffset? now = null)
    {
        var at = now ?? _clock();
        if (!State.IsRunning)
        {
            return;
        }
        foreach (var unit in State.Units)
        {
            if (unit.StartedAt is { } startedAt)
            {
                unit.AccumulatedSeconds += Math.Max(0, (at - startedAt).TotalSeconds);
                unit.StartedAt = null;
            }
        }
        State.IsRunning = false;
        Save();
    }

    /// <summary>Members sharing the unit's group ID, or just the unit when standalone.</summary>
    public List<TimerUnit> GroupMembers(TimerUnit unit)
    {
        if (unit.PairID is not { } pairID)
        {
            return [unit];
        }
        var members = State.Units.Where(u => u.PairID == pairID).ToList();
        return members.Count == 0 ? [unit] : members;
    }

    // MARK: - Enable / disable (groups sync)

    public void SetEnabled(Guid id, bool enabled, DateTimeOffset? now = null)
    {
        var at = now ?? _clock();
        var anchor = State.Units.FirstOrDefault(u => u.Id == id);
        if (anchor is null)
        {
            return;
        }
        var targetIDs = GroupMembers(anchor).Select(u => u.Id).ToHashSet();
        var units = State.Units.ToList();
        foreach (var unit in units.Where(u => targetIDs.Contains(u.Id)))
        {
            if (enabled)
            {
                if (!unit.IsEnabled)
                {
                    unit.IsEnabled = true;
                    if (State.IsRunning && unit.StartedAt is null)
                    {
                        unit.StartedAt = at;
                    }
                }
            }
            else
            {
                if (unit.StartedAt is { } startedAt)
                {
                    unit.AccumulatedSeconds += Math.Max(0, (at - startedAt).TotalSeconds);
                    unit.StartedAt = null;
                }
                unit.IsEnabled = false;
            }
        }
        State.Units = units;
        Save();
    }

    // MARK: - Manual reset

    public void ManualReset(Guid id, DateTimeOffset? now = null)
    {
        var at = now ?? _clock();
        var anchor = State.Units.FirstOrDefault(u => u.Id == id);
        if (anchor is null)
        {
            return;
        }
        var targetIDs = GroupMembers(anchor).Select(u => u.Id).ToHashSet();
        var entries = new List<HistoryEntry>();
        var units = State.Units.ToList();
        foreach (var unit in units.Where(u => targetIDs.Contains(u.Id)))
        {
            var elapsedNow = Elapsed(unit, at);
            var remainingNow = unit.TargetSeconds - elapsedNow;
            entries.Add(new HistoryEntry
            {
                UnitID = unit.Id,
                UnitName = unit.Name,
                ResetType = ResetType.Manual,
                PeriodStart = unit.CycleStart,
                PeriodEnd = at,
                FinalElapsed = elapsedNow,
                FinalRemaining = remainingNow,
            });
            var active = UnitIsLive(unit);
            unit.AccumulatedSeconds = 0;
            unit.CycleStart = at;
            unit.AlarmFired = false;
            unit.StartedAt = active ? at : null;
        }
        State.Units = units;
        AppendHistory(entries);
        Save();
    }

    // MARK: - Manual adjust

    public void Adjust(Guid id, double elapsedDelta, DateTimeOffset? now = null)
    {
        var at = now ?? _clock();
        var anchor = State.Units.FirstOrDefault(u => u.Id == id);
        if (anchor is null)
        {
            return;
        }
        var currentElapsed = Elapsed(anchor, at);
        var newElapsed = Math.Max(0, currentElapsed + elapsedDelta);
        var targetIDs = GroupMembers(anchor).Select(u => u.Id).ToHashSet();
        var units = State.Units.ToList();
        foreach (var unit in units.Where(u => targetIDs.Contains(u.Id)))
        {
            var live = UnitIsLive(unit);
            unit.AccumulatedSeconds = newElapsed;
            unit.StartedAt = live ? at : null;
            if (unit.Kind.IsCountdown() && newElapsed < unit.TargetSeconds)
            {
                unit.AlarmFired = false;
            }
        }
        State.Units = units;
        Save();
        Tick(at);
    }

    // MARK: - Scheduled resets

    private bool ProcessScheduledResets(DateTimeOffset now)
    {
        var anyChange = false;
        var entries = new List<HistoryEntry>();
        var units = State.Units.ToList();

        // Standalone units process on their own; linked group members process as one
        // group so any member's due occurrence resets the whole group at that date.
        var groups = new List<List<int>>();
        var pairGroupIndex = new Dictionary<Guid, int>();
        for (var index = 0; index < units.Count; index++)
        {
            if (units[index].PairID is { } pairID)
            {
                if (pairGroupIndex.TryGetValue(pairID, out var groupIndex))
                {
                    groups[groupIndex].Add(index);
                }
                else
                {
                    pairGroupIndex[pairID] = groups.Count;
                    groups.Add([index]);
                }
            }
            else
            {
                groups.Add([index]);
            }
        }

        foreach (var group in groups)
        {
            var guardCount = 0;
            while (guardCount < 500)
            {
                var dueDates = new List<DateTimeOffset>();
                foreach (var index in group)
                {
                    var unit = units[index];
                    if (unit.ResetRule.Kind == ResetRuleKind.None)
                    {
                        continue;
                    }
                    if (unit.ResetRule.NextDue(unit.CycleStart) is { } due)
                    {
                        dueDates.Add(due);
                    }
                }
                if (dueDates.Count == 0)
                {
                    break;
                }
                var dueDate = dueDates.Min();
                if (dueDate > now)
                {
                    break;
                }
                guardCount++;

                foreach (var index in group)
                {
                    var unit = units[index];
                    var elapsedAtDue = unit.AccumulatedSeconds +
                        (unit.StartedAt is { } startedAt ? Math.Max(0, (dueDate - startedAt).TotalSeconds) : 0);
                    var remainingAtDue = unit.TargetSeconds - elapsedAtDue;
                    entries.Add(new HistoryEntry
                    {
                        UnitID = unit.Id,
                        UnitName = unit.Name,
                        ResetType = ResetType.Scheduled,
                        PeriodStart = unit.CycleStart,
                        PeriodEnd = dueDate,
                        FinalElapsed = elapsedAtDue,
                        FinalRemaining = remainingAtDue,
                    });
                    var wasActive = State.IsRunning && unit.IsEnabled && unit.StartedAt is not null;
                    unit.AccumulatedSeconds = 0;
                    unit.CycleStart = dueDate;
                    unit.AlarmFired = false;
                    unit.StartedAt = wasActive ? dueDate : null;
                    anyChange = true;
                }
            }
        }

        if (anyChange)
        {
            State.Units = units;
            // Stable sort by periodEnd keeps original selection order for ties.
            var ordered = entries.OrderBy(e => e.PeriodEnd).ToList();
            AppendHistory(ordered);
        }
        return anyChange;
    }

    private void AppendHistory(IEnumerable<HistoryEntry> entries)
    {
        var list = entries.ToList();
        if (list.Count == 0)
        {
            return;
        }
        State.History.AddRange(list);
        if (State.History.Count > HistoryLimit)
        {
            State.History.RemoveRange(0, State.History.Count - HistoryLimit);
        }
    }

    // MARK: - Alarms

    private bool CheckAlarms(DateTimeOffset now, bool trigger)
    {
        var names = new List<string>();
        var units = State.Units.ToList();
        foreach (var unit in units)
        {
            if (!unit.IsEnabled || !State.IsRunning || unit.StartedAt is null)
            {
                continue;
            }
            if (!unit.Kind.IsCountdown() || unit.TargetSeconds <= 0 || unit.AlarmFired)
            {
                continue;
            }
            var delta = unit.StartedAt is { } startedAt ? Math.Max(0, (now - startedAt).TotalSeconds) : 0;
            var elapsedNow = unit.AccumulatedSeconds + delta;
            if (unit.TargetSeconds - elapsedNow <= 0)
            {
                unit.AlarmFired = true;
                names.Add(unit.Name);
            }
        }
        if (names.Count == 0)
        {
            return false;
        }
        State.Units = units;
        if (trigger)
        {
            ActivateAlarm(names);
        }
        return true;
    }

    private void ActivateAlarm(List<string> names)
    {
        ActiveAlarmNames = names;
        ShowAlarmOverlay = true;
        AlarmActivated?.Invoke(names);
        StateChanged?.Invoke();
    }

    public void DismissAlarm()
    {
        ShowAlarmOverlay = false;
        ActiveAlarmNames = [];
        AlarmDismissed?.Invoke();
        StateChanged?.Invoke();
    }

    public void ClearHistory()
    {
        State.History.Clear();
        Save();
    }

    // MARK: - Editing

    public void AddStandalone(string name, TimerKind kind, double targetSeconds, ResetRule resetRule, DateTimeOffset? now = null)
    {
        var at = now ?? _clock();
        var trimmed = (name ?? string.Empty).Trim();
        var normalized = kind.Normalized(linked: false);
        var finalName = trimmed.Length == 0 ? (normalized.IsCountdown() ? "Countdown" : "Timer") : trimmed;
        var unit = new TimerUnit
        {
            Name = finalName,
            Kind = normalized,
            TargetSeconds = Math.Max(0, targetSeconds),
            AccumulatedSeconds = 0,
            StartedAt = null,
            CycleStart = at,
            ResetRule = resetRule,
            AlarmFired = false,
            IsEnabled = false,
            PairID = null,
        };
        State.Units.Add(unit);
        Save();
    }

    /// <summary>Creates a linked group with a fresh group ID. Requires at least 2 members.</summary>
    public void AddGroup(IReadOnlyList<TimerMemberSpec> members, DateTimeOffset? now = null)
    {
        var at = now ?? _clock();
        var specs = members.ToList();
        while (specs.Count < 2)
        {
            specs.Add(new TimerMemberSpec($"Member {specs.Count + 1}", TimerKind.LinkedDown, 0, ResetRule.None()));
        }
        var groupID = Guid.NewGuid();
        var units = new List<TimerUnit>();
        for (var index = 0; index < specs.Count; index++)
        {
            var spec = specs[index];
            var trimmed = (spec.Name ?? string.Empty).Trim();
            units.Add(new TimerUnit
            {
                Name = trimmed.Length == 0 ? $"Member {index + 1}" : trimmed,
                Kind = spec.Kind.Normalized(linked: true),
                TargetSeconds = Math.Max(0, spec.TargetSeconds),
                AccumulatedSeconds = 0,
                StartedAt = null,
                CycleStart = at,
                ResetRule = spec.ResetRule,
                AlarmFired = false,
                IsEnabled = false,
                PairID = groupID,
            });
        }
        State.Units.AddRange(units);
        Save();
    }

    /// <summary>Adds a member to an existing group, aligned with the group's current state and elapsed time.</summary>
    public void AddGroupMember(Guid groupID, TimerMemberSpec spec, DateTimeOffset? now = null)
    {
        var at = now ?? _clock();
        var members = State.Units.Where(u => u.PairID == groupID).ToList();
        var first = members.FirstOrDefault();
        if (first is null)
        {
            return;
        }
        var trimmed = (spec.Name ?? string.Empty).Trim();
        var finalName = trimmed.Length == 0 ? $"Member {members.Count + 1}" : trimmed;
        var enabled = first.IsEnabled;
        var groupElapsed = Elapsed(first, at);
        var unit = new TimerUnit
        {
            Name = finalName,
            Kind = spec.Kind.Normalized(linked: true),
            TargetSeconds = Math.Max(0, spec.TargetSeconds),
            AccumulatedSeconds = groupElapsed,
            StartedAt = State.IsRunning && enabled ? at : null,
            CycleStart = at,
            ResetRule = spec.ResetRule,
            AlarmFired = false,
            IsEnabled = enabled,
            PairID = groupID,
        };
        State.Units.Add(unit);
        Save();
    }

    public void UpdateUnit(
        Guid id,
        string name,
        TimerKind kind,
        double targetSeconds,
        ResetRule resetRule,
        DateTimeOffset? now = null)
    {
        var at = now ?? _clock();
        var unit = State.Units.FirstOrDefault(u => u.Id == id);
        if (unit is null)
        {
            return;
        }
        var isGroupMember = unit.PairID is not null;
        var normalized = kind.Normalized(linked: isGroupMember);
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length > 0)
        {
            unit.Name = trimmed;
        }
        if (unit.Kind != normalized)
        {
            unit.Kind = normalized;
            unit.AlarmFired = false;
        }
        var newTarget = Math.Max(0, targetSeconds);
        if (unit.TargetSeconds != newTarget)
        {
            unit.TargetSeconds = newTarget;
            unit.AlarmFired = false;
        }
        if (unit.ResetRule != resetRule)
        {
            unit.ResetRule = resetRule;
            // New schedules apply from now; avoids retroactive catch-up history.
            unit.CycleStart = at;
        }
        Save();
        Tick(at);
    }

    /// <summary>Removes a single member from a linked group, keeping at least 2 members.</summary>
    public void RemoveMember(Guid id)
    {
        var unit = State.Units.FirstOrDefault(u => u.Id == id);
        if (unit?.PairID is not { } groupID)
        {
            return;
        }
        var members = State.Units.Where(u => u.PairID == groupID).ToList();
        if (members.Count <= 2)
        {
            return;
        }
        State.Units.RemoveAll(u => u.Id == id);
        Save();
    }

    public void DeleteUnit(Guid id)
    {
        var unit = State.Units.FirstOrDefault(u => u.Id == id);
        if (unit is null)
        {
            return;
        }
        var idsToRemove = new HashSet<Guid> { id };
        if (unit.PairID is { } pairID)
        {
            foreach (var member in State.Units.Where(u => u.PairID == pairID))
            {
                idsToRemove.Add(member.Id);
            }
        }
        State.Units.RemoveAll(u => idsToRemove.Contains(u.Id));
        Save();
    }

    public TimerUnit? PairPartner(TimerUnit unit) =>
        GroupMembers(unit).FirstOrDefault(u => u.Id != unit.Id);

    // MARK: - Settings

    public void SetSoundEnabled(bool enabled)
    {
        State.SoundEnabled = enabled;
        if (!enabled && ShowAlarmOverlay)
        {
            AlarmDismissed?.Invoke();
        }
        Save();
    }

    // MARK: - Lifecycle / sync apply

    public void HandleForeground(DateTimeOffset? now = null)
    {
        ProcessCatchUp(now ?? _clock());
    }

    public void HandleBackground(DateTimeOffset? now = null)
    {
        Save();
    }

    public void ProcessCatchUp(DateTimeOffset? now = null)
    {
        var at = now ?? _clock();
        var changed = CheckAlarms(at, trigger: true);
        if (ProcessScheduledResets(at))
        {
            changed = true;
        }
        if (changed)
        {
            Save();
        }
    }

    /// <summary>
    /// Replaces state with a remote AppState. Saves without notifying sync, runs catch-up/tick,
    /// and never marks local dirty or echo-pushes.
    /// </summary>
    public void ApplyRemote(AppState incoming, DateTimeOffset? now = null)
    {
        var at = now ?? _clock();
        _suppressLocalSave++;
        try
        {
            // Sanitize legacy/inconsistent remote snapshots: a stopped state never ticks.
            if (!incoming.IsRunning && incoming.Units.Any(u => u is not null && u.StartedAt is not null))
            {
                var units = new List<TimerUnit>(incoming.Units.Count);
                foreach (var unit in incoming.Units)
                {
                    if (unit is null)
                    {
                        continue;
                    }
                    units.Add(new TimerUnit
                    {
                        Id = unit.Id,
                        Name = unit.Name,
                        Kind = unit.Kind,
                        TargetSeconds = unit.TargetSeconds,
                        AccumulatedSeconds = unit.AccumulatedSeconds,
                        StartedAt = null,
                        CycleStart = unit.CycleStart,
                        ResetRule = unit.ResetRule ?? ResetRule.None(),
                        AlarmFired = unit.AlarmFired,
                        IsEnabled = unit.IsEnabled,
                        PairID = unit.PairID,
                    });
                }
                incoming = new AppState
                {
                    Units = units,
                    History = incoming.History,
                    IsRunning = incoming.IsRunning,
                    SoundEnabled = incoming.SoundEnabled,
                    HasSeeded = incoming.HasSeeded,
                };
            }
            State = incoming;
            Save(notifySync: false);
            var changed = CheckAlarms(at, trigger: true);
            if (ProcessScheduledResets(at))
            {
                changed = true;
            }
            if (changed)
            {
                Save(notifySync: false);
            }
        }
        finally
        {
            _suppressLocalSave--;
        }
    }
}
