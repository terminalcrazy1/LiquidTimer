using LiquidTimer.Core;
using Xunit;

namespace LiquidTimer.Core.Tests;

public class TimerStoreTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-14T09:00:00Z");

    private static (TimerStore Store, Action<DateTimeOffset> SetNow) Create()
    {
        var now = T0;
        var store = new TimerStore(new InMemoryStateStore(), () => now);
        return (store, next => now = next);
    }

    [Fact]
    public void Constructor_SeedsLinkedGroup_Once()
    {
        var (store, _) = Create();
        Assert.True(store.State.HasSeeded);
        Assert.Equal(2, store.State.Units.Count);
        var screen = store.State.Units[0];
        var fps = store.State.Units[1];
        Assert.Equal("Screen Time", screen.Name);
        Assert.Equal("Violent / FPS", fps.Name);
        Assert.Equal(TimerKind.LinkedDown, screen.Kind);
        Assert.Equal(TimerKind.LinkedDown, fps.Kind);
        Assert.Equal(20 * 3600, screen.TargetSeconds);
        Assert.Equal(5 * 3600, fps.TargetSeconds);
        Assert.NotNull(screen.PairID);
        Assert.Equal(screen.PairID, fps.PairID);
        Assert.False(screen.IsEnabled);
        Assert.Equal(ResetRule.None(), screen.ResetRule);

        // Reloading from same storage does not re-seed.
        var storage = new InMemoryStateStore();
        var now = T0;
        var first = new TimerStore(storage, () => now);
        var id = first.State.Units[0].PairID;
        var second = new TimerStore(storage, () => now);
        Assert.Equal(2, second.State.Units.Count);
        Assert.Equal(id, second.State.Units[0].PairID);
    }

    [Fact]
    public void ElapsedAndRemaining_DeriveFromTimestamps()
    {
        var (store, _) = Create();
        var unit = new TimerUnit
        {
            Name = "Down",
            Kind = TimerKind.StandaloneDown,
            TargetSeconds = 100,
            AccumulatedSeconds = 10,
            StartedAt = T0,
            CycleStart = T0,
        };
        Assert.Equal(10, store.Elapsed(unit, T0), 6);
        // Stopped state freezes elapsed even if startedAt is present.
        Assert.Equal(10, store.Elapsed(unit, T0.AddSeconds(30)), 6);

        store.ApplyRemote(new AppState { HasSeeded = true, IsRunning = true }, T0);
        Assert.Equal(40, store.Elapsed(unit, T0.AddSeconds(30)), 6);
        Assert.Equal(60, store.Remaining(unit, T0.AddSeconds(30)), 6);
        // Before start, delta clamps at 0.
        Assert.Equal(10, store.Elapsed(unit, T0.AddSeconds(-5)), 6);
        // Negative remaining is allowed.
        Assert.Equal(-10, store.Remaining(unit, T0.AddSeconds(100)), 6);
    }

    [Fact]
    public void Standalone_StartStop_FoldsElapsed()
    {
        var (store, setNow) = Create();
        store.AddStandalone("Work", TimerKind.StandaloneUp, 3600, ResetRule.None(), T0);
        var unit = store.State.Units.Last();
        Assert.False(unit.IsEnabled);
        store.Start(T0);
        // Not enabled -> does not start.
        Assert.True(store.State.IsRunning);
        Assert.Null(unit.StartedAt);
        store.Stop(T0);

        store.SetEnabled(unit.Id, true, T0);
        Assert.True(unit.IsEnabled);
        Assert.Null(unit.StartedAt);

        store.Start(T0);
        Assert.True(store.State.IsRunning);
        Assert.Equal(T0, unit.StartedAt);
        Assert.True(store.UnitIsLive(unit));
        Assert.Equal(1, store.ActiveCount);

        setNow(T0.AddSeconds(25));
        store.Stop();
        Assert.False(store.State.IsRunning);
        Assert.Null(unit.StartedAt);
        Assert.Equal(25, unit.AccumulatedSeconds, 6);
        Assert.False(store.UnitIsLive(unit));
    }

    [Fact]
    public void Start_IsNoOpWhenAlreadyRunning()
    {
        var (store, setNow) = Create();
        var first = store.State.Units[0];
        store.SetEnabled(first.Id, true, T0);
        store.Start(T0);
        setNow(T0.AddSeconds(10));
        store.Start();
        Assert.Equal(T0, first.StartedAt);
    }

    [Fact]
    public void EnableDisable_AppliesToWholeLinkedGroup()
    {
        var (store, setNow) = Create();
        var screen = store.State.Units[0];
        var fps = store.State.Units[1];
        store.SetEnabled(screen.Id, true, T0);
        Assert.True(screen.IsEnabled);
        Assert.True(fps.IsEnabled);

        store.Start(T0);
        Assert.Equal(T0, screen.StartedAt);
        Assert.Equal(T0, fps.StartedAt);

        setNow(T0.AddSeconds(30));
        store.SetEnabled(fps.Id, false, T0.AddSeconds(30));
        Assert.False(screen.IsEnabled);
        Assert.False(fps.IsEnabled);
        Assert.Null(screen.StartedAt);
        Assert.Equal(30, screen.AccumulatedSeconds, 6);
        Assert.Equal(30, fps.AccumulatedSeconds, 6);

        // Disabled units are skipped by global Start.
        setNow(T0.AddSeconds(40));
        store.Stop();
        store.Start(T0.AddSeconds(40));
        Assert.True(store.State.IsRunning);
        Assert.Null(screen.StartedAt);

        // Re-enabling while running stamps now.
        store.SetEnabled(screen.Id, true, T0.AddSeconds(50));
        Assert.Equal(T0.AddSeconds(50), screen.StartedAt);
        Assert.Equal(T0.AddSeconds(50), fps.StartedAt);
    }

    [Fact]
    public void ManualReset_ResetsGroup_RecordsEntryPerMember_AndRestartsLive()
    {
        var (store, setNow) = Create();
        var screen = store.State.Units[0];
        var fps = store.State.Units[1];
        store.SetEnabled(screen.Id, true, T0);
        store.Start(T0);
        setNow(T0.AddSeconds(120));
        store.ManualReset(fps.Id, T0.AddSeconds(120));

        Assert.Equal(2, store.State.History.Count);
        Assert.All(store.State.History, entry =>
        {
            Assert.Equal(ResetType.Manual, entry.ResetType);
            Assert.Equal(T0, entry.PeriodStart);
            Assert.Equal(T0.AddSeconds(120), entry.PeriodEnd);
            Assert.Equal(120, entry.FinalElapsed, 6);
        });
        Assert.Equal(20 * 3600 - 120, store.State.History.First(h => h.UnitID == screen.Id).FinalRemaining, 6);
        Assert.Equal(5 * 3600 - 120, store.State.History.First(h => h.UnitID == fps.Id).FinalRemaining, 6);

        foreach (var unit in new[] { screen, fps })
        {
            Assert.Equal(0, unit.AccumulatedSeconds, 6);
            Assert.Equal(T0.AddSeconds(120), unit.CycleStart);
            Assert.Equal(T0.AddSeconds(120), unit.StartedAt);
            Assert.False(unit.AlarmFired);
        }
    }

    [Fact]
    public void ManualReset_PausedMember_DoesNotRestart()
    {
        var (store, setNow) = Create();
        store.AddStandalone("Paused", TimerKind.StandaloneUp, 0, ResetRule.None(), T0);
        var unit = store.State.Units.Last();
        store.SetEnabled(unit.Id, true, T0);
        store.Start(T0);
        setNow(T0.AddSeconds(10));
        store.Stop();
        store.ManualReset(unit.Id, T0.AddSeconds(20));
        Assert.Null(unit.StartedAt);
        Assert.Equal(10, store.State.History.Last().FinalElapsed, 6);
        Assert.Equal(T0.AddSeconds(20), unit.CycleStart);
    }

    [Fact]
    public void Adjust_AppliesSameElapsedToGroup_ClampsAndKeepsCycleStartAndHistory()
    {
        var (store, setNow) = Create();
        store.AddGroup(
            [
                new TimerMemberSpec("Countdown", TimerKind.LinkedDown, 100, ResetRule.None()),
                new TimerMemberSpec("Countup", TimerKind.LinkedUp, 0, ResetRule.None()),
            ],
            T0);
        var members = store.State.Units.Where(u => u.Name is "Countdown" or "Countup").ToList();
        var countdown = members[0];
        var countup = members[1];
        store.SetEnabled(countdown.Id, true, T0);
        store.Start(T0);
        setNow(T0.AddSeconds(40));

        // Add displayed 30s on countdown -> elapsed delta -30 => elapsed 10.
        store.Adjust(countdown.Id, -30, T0.AddSeconds(40));
        Assert.Equal(10, countdown.AccumulatedSeconds, 6);
        Assert.Equal(10, countup.AccumulatedSeconds, 6);
        Assert.Equal(T0.AddSeconds(40), countdown.StartedAt);
        Assert.Equal(T0, countdown.CycleStart);
        Assert.Empty(store.State.History);

        // Subtract displayed 200s -> elapsed delta +200 => new elapsed = max(0, 10+200)=210.
        setNow(T0.AddSeconds(50));
        store.Adjust(countdown.Id, 200, T0.AddSeconds(50));
        // Current elapsed at adjust is 10 + 10 = 20; 20 + 200 = 220.
        Assert.Equal(220, countdown.AccumulatedSeconds, 6);
        Assert.Equal(220, countup.AccumulatedSeconds, 6);
        Assert.Equal(T0.AddSeconds(50), countdown.StartedAt);
        Assert.Equal(-120, store.Remaining(countdown, T0.AddSeconds(50)), 6);

        // Clamp elapsed at 0.
        store.Adjust(countdown.Id, -10000, T0.AddSeconds(60));
        Assert.Equal(0, countdown.AccumulatedSeconds, 6);
        Assert.Equal(0, countup.AccumulatedSeconds, 6);
    }

    [Fact]
    public void Adjust_PausedTimer_StoresAccumulatedAndClearsStartedAt()
    {
        var (store, setNow) = Create();
        store.AddStandalone("Paused", TimerKind.StandaloneUp, 0, ResetRule.None(), T0);
        var unit = store.State.Units.Last();
        store.SetEnabled(unit.Id, true, T0);
        store.Start(T0);
        setNow(T0.AddSeconds(30));
        store.Stop();
        setNow(T0.AddSeconds(100));
        store.Adjust(unit.Id, 15, T0.AddSeconds(100));
        Assert.Null(unit.StartedAt);
        Assert.Equal(45, unit.AccumulatedSeconds, 6);
    }

    [Fact]
    public void Alarm_FiresOncePerCycle_AndReArmsOnResetAndAdjustBelowTarget()
    {
        var (store, setNow) = Create();
        store.AddStandalone("Alarm", TimerKind.StandaloneDown, 10, ResetRule.None(), T0);
        var unit = store.State.Units.Last();
        var fired = new List<IReadOnlyList<string>>();
        store.AlarmActivated += names => fired.Add(names);
        store.SetEnabled(unit.Id, true, T0);
        store.Start(T0);

        store.Tick(T0.AddSeconds(9));
        Assert.Empty(fired);
        Assert.False(unit.AlarmFired);

        store.Tick(T0.AddSeconds(10));
        Assert.Single(fired);
        Assert.Equal(["Alarm"], fired[0]);
        Assert.True(unit.AlarmFired);
        Assert.True(store.ShowAlarmOverlay);
        Assert.Equal(["Alarm"], store.ActiveAlarmNames);

        store.Tick(T0.AddSeconds(11));
        Assert.Single(fired);

        store.DismissAlarm();
        Assert.False(store.ShowAlarmOverlay);
        Assert.Empty(store.ActiveAlarmNames);

        // Manual reset clears alarmFired, so next crossing fires again.
        setNow(T0.AddSeconds(12));
        store.ManualReset(unit.Id, T0.AddSeconds(12));
        Assert.False(unit.AlarmFired);
        store.Tick(T0.AddSeconds(22));
        Assert.Equal(2, fired.Count);

        store.DismissAlarm();
        // Adjust back under target re-arms without reset.
        setNow(T0.AddSeconds(23));
        store.Adjust(unit.Id, -5, T0.AddSeconds(23));
        Assert.False(unit.AlarmFired);
        store.Tick(T0.AddSeconds(28));
        Assert.Equal(3, fired.Count);
    }

    [Fact]
    public void Alarm_OnlyEnabledActiveCountdownMembers_Fire()
    {
        var (store, setNow) = Create();
        var screen = store.State.Units[0];
        var fps = store.State.Units[1];
        var fired = new List<string>();
        store.AlarmActivated += names => fired.AddRange(names);
        store.SetEnabled(screen.Id, true, T0);
        store.Start(T0);
        // Screen Time target 20h, FPS target 5h.
        store.Tick(T0.AddSeconds(5 * 3600));
        Assert.Equal(["Violent / FPS"], fired);
        Assert.False(screen.AlarmFired);
        Assert.True(fps.AlarmFired);
    }

    [Fact]
    public void ScheduledRule_CatchUp_ReplaysMissedOccurrences_AndResetsGroupTogether()
    {
        var (store, setNow) = Create();
        store.AddGroup(
            [
                new TimerMemberSpec("WithRule", TimerKind.LinkedDown, 1000, ResetRule.Custom(3600, T0)),
                new TimerMemberSpec("NoRule", TimerKind.LinkedDown, 1000, ResetRule.None()),
            ],
            T0);
        var a = store.State.Units.First(u => u.Name == "WithRule");
        var b = store.State.Units.First(u => u.Name == "NoRule");
        store.SetEnabled(a.Id, true, T0);
        store.Start(T0);

        var now = T0.AddSeconds(3 * 3600 + 100);
        setNow(now);
        store.Tick(now);

        // Three due occurrences at +1h, +2h, +3h, each logging two entries.
        Assert.Equal(6, store.State.History.Count);
        var ordered = store.State.History.OrderBy(h => h.PeriodEnd).ToList();
        Assert.Equal(T0.AddHours(1), ordered[0].PeriodEnd);
        Assert.Equal(T0.AddHours(3), ordered[^1].PeriodEnd);
        Assert.All(store.State.History, h => Assert.Equal(ResetType.Scheduled, h.ResetType));
        Assert.Equal(3, store.State.History.Count(h => h.UnitID == b.Id));

        // Both cycle starts advanced to the last due date.
        Assert.Equal(T0.AddHours(3), a.CycleStart);
        Assert.Equal(T0.AddHours(3), b.CycleStart);
        // Both restarted from the last due date, so elapsed at now is 100s.
        Assert.Equal(100, store.Elapsed(a, now), 6);
        Assert.Equal(100, store.Elapsed(b, now), 6);
        Assert.Equal(T0.AddHours(3), a.StartedAt);

        // Paused group logs remaining without restarting.
        store.Stop(now);
        Assert.Equal(100, store.State.Units.First(u => u.Id == a.Id).AccumulatedSeconds, 6);
    }

    [Fact]
    public void History_IsCappedAt1000_DroppingOldest()
    {
        var (store, _) = Create();
        store.AddStandalone("Frequent", TimerKind.StandaloneUp, 0, ResetRule.Custom(1, T0), T0);
        var before = store.State.History.Count;
        var now = T0.AddSeconds(1200);
        // processScheduledResets processes at most 500 iterations per call.
        store.Tick(now);
        store.Tick(now);
        store.Tick(now);
        Assert.Equal(1000, store.State.History.Count - before);
        Assert.True(store.State.History.Count <= TimerStore.HistoryLimit);
        // Newest surviving entry is the 1200th second.
        Assert.Equal(T0.AddSeconds(1200), store.State.History[^1].PeriodEnd);
        Assert.Equal(T0.AddSeconds(201), store.State.History[0].PeriodEnd);
    }

    [Fact]
    public void ClearHistory_EmptiesHistory()
    {
        var (store, _) = Create();
        store.ManualReset(store.State.Units[0].Id, T0.AddSeconds(5));
        Assert.NotEmpty(store.State.History);
        store.ClearHistory();
        Assert.Empty(store.State.History);
    }

    [Fact]
    public void Editing_StandaloneGroupMember_AddRemove_Delete()
    {
        var (store, setNow) = Create();
        store.AddStandalone("   ", TimerKind.StandaloneDown, -5, ResetRule.None(), T0);
        var cd = store.State.Units.Last();
        Assert.Equal("Countdown", cd.Name);
        Assert.Equal(0, cd.TargetSeconds);
        Assert.Null(cd.PairID);

        store.AddStandalone("", TimerKind.StandaloneUp, 10, ResetRule.None(), T0);
        Assert.Equal("Timer", store.State.Units.Last().Name);

        // Group pads to 2 members.
        store.AddGroup([new TimerMemberSpec("Solo", TimerKind.LinkedUp, 5, ResetRule.None())], T0);
        var group = store.State.Units.Where(u => u.Name is "Solo" or "Member 2").ToList();
        Assert.Equal(2, group.Count);
        Assert.Equal(TimerKind.LinkedUp, group[0].Kind);
        Assert.Equal(TimerKind.LinkedDown, group[1].Kind); // padding default matches Swift spec
        Assert.Equal(group[0].PairID, group[1].PairID);
        var groupId = group[0].PairID!.Value;

        store.SetEnabled(group[0].Id, true, T0);
        store.Start(T0);
        setNow(T0.AddSeconds(40));
        store.AddGroupMember(groupId, new TimerMemberSpec("Third", TimerKind.LinkedDown, 30, ResetRule.None()), T0.AddSeconds(40));
        var third = store.State.Units.First(u => u.Name == "Third");
        Assert.Equal(TimerKind.LinkedDown, third.Kind);
        Assert.True(third.IsEnabled);
        Assert.Equal(40, third.AccumulatedSeconds, 6);
        Assert.Equal(T0.AddSeconds(40), third.StartedAt);

        // Remove allowed while > 2.
        store.RemoveMember(third.Id);
        Assert.Equal(2, store.State.Units.Count(u => u.PairID == groupId));
        // Third cannot be removed again; at 2 removal is blocked.
        store.RemoveMember(group[0].Id);
        Assert.Equal(2, store.State.Units.Count(u => u.PairID == groupId));

        // Edit direction normalized to linked family; rule change sets cycleStart now; target change clears alarmFired.
        var member = store.State.Units.First(u => u.Id == group[0].Id);
        member.AlarmFired = true;
        store.UpdateUnit(member.Id, "Renamed", TimerKind.StandaloneUp, 10, ResetRule.Daily(1, 2), T0.AddSeconds(100));
        Assert.Equal("Renamed", member.Name);
        Assert.Equal(TimerKind.LinkedUp, member.Kind);
        Assert.False(member.AlarmFired);
        Assert.Equal(T0.AddSeconds(100), member.CycleStart);

        // Delete removes whole group.
        store.DeleteUnit(member.Id);
        Assert.DoesNotContain(store.State.Units, u => u.PairID == groupId);
    }

    [Fact]
    public void ApplyRemote_ReplacesState_WithoutLocalSavedAndRunsCatchUp()
    {
        var (store, _) = Create();
        var saved = 0;
        store.LocalSaved += () => saved++;
        var remote = new AppState
        {
            HasSeeded = true,
            IsRunning = true,
            Units =
            [
                new TimerUnit
                {
                    Name = "Remote",
                    Kind = TimerKind.StandaloneDown,
                    TargetSeconds = 10,
                    StartedAt = T0,
                    CycleStart = T0,
                    IsEnabled = true,
                },
            ],
        };
        store.ApplyRemote(remote, T0.AddSeconds(5));
        Assert.Equal("Remote", store.State.Units[0].Name);
        Assert.Equal(0, saved);
        Assert.Equal(5, store.Elapsed(store.State.Units[0], T0.AddSeconds(5)), 6);

        // Catch-up alarm inside applyRemote still must not mark local dirty.
        var fired = new List<string>();
        store.AlarmActivated += names => fired.AddRange(names);
        store.ApplyRemote(remote, T0.AddSeconds(20));
        Assert.Equal(["Remote"], fired);
        Assert.True(store.State.Units[0].AlarmFired);
        Assert.Equal(0, saved);
    }

    [Fact]
    public void SoundEnabled_Toggle_Persists()
    {
        var (store, _) = Create();
        Assert.True(store.State.SoundEnabled);
        store.SetSoundEnabled(false);
        Assert.False(store.State.SoundEnabled);
    }

    [Fact]
    public void TimeFormat_MatchesSwiftFormatting()
    {
        Assert.Equal("0:00:00", TimeFormat.Clock(0));
        Assert.Equal("1:02:03", TimeFormat.Clock(3723.9));
        Assert.Equal("-0:00:01", TimeFormat.Clock(-0.2));
        Assert.Equal("-1:00:00", TimeFormat.Clock(-3600));
        Assert.Equal("+0:00:05", TimeFormat.Clock(5, alwaysSigned: true));
        Assert.Equal("1h 00m 05s", TimeFormat.Duration(3605));
        Assert.Equal("2m 05s", TimeFormat.Duration(125));
        Assert.Equal("9s", TimeFormat.Duration(9));
        Assert.Equal("1h 1m", ResetRule.FormatInterval(3660));
        Assert.Equal("1s", ResetRule.FormatInterval(0));
    }

    [Fact]
    public void ResetRule_NextDue_Custom_Never_AndFutureAnchor()
    {
        Assert.Null(ResetRule.None().NextDue(T0));
        Assert.Null(ResetRule.Custom(0.5, T0).NextDue(T0));
        var future = T0.AddHours(5);
        Assert.Equal(future, ResetRule.Custom(60, future).NextDue(T0));
        Assert.Equal(T0.AddSeconds(60), ResetRule.Custom(60, T0).NextDue(T0));
        Assert.Equal(T0.AddSeconds(120), ResetRule.Custom(60, T0).NextDue(T0.AddSeconds(60)));
        Assert.Equal(T0.AddSeconds(120), ResetRule.Custom(60, T0).NextDue(T0.AddSeconds(61)));
    }

    [Fact]
    public void ResetRule_NextDue_Daily_Weekly_Monthly()
    {
        var localZone = TimeZoneInfo.Local;

        // Daily strictly after a matching instant rolls to next day.
        var localAt = new DateTime(2026, 12, 14, 10, 15, 0, DateTimeKind.Unspecified);
        var at = new DateTimeOffset(localAt, localZone.GetUtcOffset(localAt));
        var daily = ResetRule.Daily(10, 15).NextDue(at);
        Assert.NotNull(daily);
        Assert.True(daily > at);
        var dailyLocal = TimeZoneInfo.ConvertTime(daily.Value, localZone);
        Assert.Equal(10, dailyLocal.Hour);
        Assert.Equal(15, dailyLocal.Minute);
        Assert.Equal(0, dailyLocal.Second);
        Assert.Equal(localAt.AddDays(1), dailyLocal.DateTime);

        // Weekly picks next matching weekday.
        var targetDow = (int)DayOfWeek.Wednesday;
        var weekly = ResetRule.Weekly(targetDow + 1, 6, 30).NextDue(at);
        Assert.NotNull(weekly);
        Assert.True(weekly > at);
        var weeklyLocal = TimeZoneInfo.ConvertTime(weekly.Value, localZone);
        Assert.Equal(DayOfWeek.Wednesday, weeklyLocal.DayOfWeek);
        Assert.Equal(6, weeklyLocal.Hour);
        Assert.Equal(30, weeklyLocal.Minute);
        Assert.True(weeklyLocal.DateTime <= localAt.AddDays(7));

        // Monthly clamps day to month length (April has 30 days, Feb 2026 has 28).
        var apr = new DateTimeOffset(new DateTime(2026, 4, 15, 12, 0, 0), localZone.GetUtcOffset(new DateTime(2026, 4, 15)));
        var monthly = ResetRule.Monthly(31, 8, 0).NextDue(apr);
        Assert.NotNull(monthly);
        var monthlyLocal = TimeZoneInfo.ConvertTime(monthly.Value, localZone);
        Assert.Equal(4, monthlyLocal.Month);
        Assert.Equal(30, monthlyLocal.Day);
        Assert.Equal(8, monthlyLocal.Hour);

        var feb = new DateTimeOffset(new DateTime(2026, 2, 1, 12, 0, 0), localZone.GetUtcOffset(new DateTime(2026, 2, 1)));
        var febNext = ResetRule.Monthly(31, 8, 0).NextDue(feb);
        Assert.NotNull(febNext);
        Assert.Equal(28, TimeZoneInfo.ConvertTime(febNext.Value, localZone).Day);

        // Monthly day 15 at 10:15 exact rolls to next month.
        var monthlyRoll = ResetRule.Monthly(14, 10, 15).NextDue(at);
        Assert.NotNull(monthlyRoll);
        var rolledLocal = TimeZoneInfo.ConvertTime(monthlyRoll.Value, localZone);
        Assert.Equal(1, rolledLocal.Month);
        Assert.Equal(14, rolledLocal.Day);
    }
}
