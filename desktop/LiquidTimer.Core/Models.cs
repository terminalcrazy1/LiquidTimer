using System.Globalization;
using System.Text.Json.Serialization;

namespace LiquidTimer.Core;

public enum TimerKind
{
    StandaloneUp,
    StandaloneDown,
    LinkedUp,
    LinkedDown,
}

public static class TimerKindExtensions
{
    public static string RawValue(this TimerKind kind) => kind switch
    {
        TimerKind.StandaloneUp => "standaloneUp",
        TimerKind.StandaloneDown => "standaloneDown",
        TimerKind.LinkedUp => "linkedUp",
        TimerKind.LinkedDown => "linkedDown",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static string Label(this TimerKind kind) => kind switch
    {
        TimerKind.StandaloneUp => "Countup",
        TimerKind.StandaloneDown => "Countdown",
        TimerKind.LinkedUp => "Linked Countup",
        TimerKind.LinkedDown => "Linked Countdown",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static bool IsLinked(this TimerKind kind) =>
        kind is TimerKind.LinkedUp or TimerKind.LinkedDown;

    public static bool IsCountdown(this TimerKind kind) =>
        kind is TimerKind.StandaloneDown or TimerKind.LinkedDown;

    public static TimerKind Normalized(this TimerKind kind, bool linked)
    {
        if (linked)
        {
            return kind.IsCountdown() ? TimerKind.LinkedDown : TimerKind.LinkedUp;
        }
        return kind.IsCountdown() ? TimerKind.StandaloneDown : TimerKind.StandaloneUp;
    }
}

public sealed record TimerMemberSpec(
    string Name,
    TimerKind Kind,
    double TargetSeconds,
    ResetRule ResetRule);

public enum ResetType
{
    Manual,
    Scheduled,
}

public static class ResetTypeExtensions
{
    public static string Label(this ResetType type) => type == ResetType.Manual ? "Manual" : "Scheduled";
}

public enum ResetRuleKind
{
    None,
    Daily,
    Weekly,
    Monthly,
    Custom,
}

public sealed record ResetRule
{
    public ResetRuleKind Kind { get; init; } = ResetRuleKind.None;
    public int Hour { get; init; }
    public int Minute { get; init; }
    public int Weekday { get; init; } = 1;
    public int Day { get; init; } = 1;
    public double IntervalSeconds { get; init; }
    public DateTimeOffset Anchor { get; init; }

    public static ResetRule None() => new() { Kind = ResetRuleKind.None };

    public static ResetRule Daily(int hour, int minute) =>
        new() { Kind = ResetRuleKind.Daily, Hour = hour, Minute = minute };

    public static ResetRule Weekly(int weekday, int hour, int minute) =>
        new() { Kind = ResetRuleKind.Weekly, Weekday = weekday, Hour = hour, Minute = minute };

    public static ResetRule Monthly(int day, int hour, int minute) =>
        new() { Kind = ResetRuleKind.Monthly, Day = day, Hour = hour, Minute = minute };

    public static ResetRule Custom(double intervalSeconds, DateTimeOffset anchor) =>
        new() { Kind = ResetRuleKind.Custom, IntervalSeconds = intervalSeconds, Anchor = anchor };

    /// <summary>First reset strictly after <paramref name="date"/>, or null when no scheduled resets exist.</summary>
    public DateTimeOffset? NextDue(DateTimeOffset date)
    {
        var localZone = TimeZoneInfo.Local;
        switch (Kind)
        {
            case ResetRuleKind.None:
                return null;
            case ResetRuleKind.Daily:
            {
                var localDate = TimeZoneInfo.ConvertTime(date, localZone).Date;
                for (var offset = 0; offset < 4; offset++)
                {
                    var local = localDate.AddDays(offset).AddHours(Hour).AddMinutes(Minute);
                    var candidate = FromLocal(local, localZone);
                    if (candidate > date)
                    {
                        return candidate;
                    }
                }
                return null;
            }
            case ResetRuleKind.Weekly:
            {
                var localDate = TimeZoneInfo.ConvertTime(date, localZone).Date;
                var targetDow = Math.Clamp(Weekday - 1, 0, 6);
                var todayDow = (int)localDate.DayOfWeek;
                var delta = (targetDow - todayDow + 7) % 7;
                for (var week = 0; week < 3; week++)
                {
                    var local = localDate.AddDays(delta + week * 7).AddHours(Hour).AddMinutes(Minute);
                    var candidate = FromLocal(local, localZone);
                    if (candidate > date)
                    {
                        return candidate;
                    }
                }
                return null;
            }
            case ResetRuleKind.Monthly:
            {
                var localNow = TimeZoneInfo.ConvertTime(date, localZone);
                var year = localNow.Year;
                var month = localNow.Month;
                for (var i = 0; i < 48; i++)
                {
                    var daysInMonth = DateTime.DaysInMonth(year, month);
                    var clampedDay = Math.Min(Math.Max(1, Day), daysInMonth);
                    var local = new DateTime(year, month, clampedDay, Hour, Minute, 0, DateTimeKind.Unspecified);
                    var candidate = FromLocal(local, localZone);
                    if (candidate > date)
                    {
                        return candidate;
                    }
                    month++;
                    if (month > 12)
                    {
                        month = 1;
                        year++;
                    }
                }
                return null;
            }
            case ResetRuleKind.Custom:
            {
                if (IntervalSeconds < 1)
                {
                    return null;
                }
                if (Anchor > date)
                {
                    return Anchor;
                }
                var delta = (date - Anchor).TotalSeconds;
                var steps = Math.Floor(delta / IntervalSeconds) + 1;
                return Anchor.AddSeconds(steps * IntervalSeconds);
            }
            default:
                return null;
        }
    }

    private static DateTimeOffset FromLocal(DateTime local, TimeZoneInfo zone)
    {
        if (zone.IsInvalidTime(local))
        {
            local = local.AddHours(1);
        }
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    public string DetailLabel => Kind switch
    {
        ResetRuleKind.None => "No scheduled reset",
        ResetRuleKind.Daily => string.Format(CultureInfo.InvariantCulture, "Daily at {0:00}:{1:00}", Hour, Minute),
        ResetRuleKind.Weekly => string.Format(
            CultureInfo.InvariantCulture,
            "{0} at {1:00}:{2:00}",
            WeekdayNames[Math.Clamp(Weekday - 1, 0, 6)],
            Hour,
            Minute),
        ResetRuleKind.Monthly => string.Format(CultureInfo.InvariantCulture, "Monthly on day {0} at {1:00}:{2:00}", Day, Hour, Minute),
        ResetRuleKind.Custom => $"Every {FormatInterval(IntervalSeconds)}",
        _ => "No scheduled reset",
    };

    public string ShortLabel => Kind switch
    {
        ResetRuleKind.None => "Off",
        ResetRuleKind.Daily => "Daily",
        ResetRuleKind.Weekly => "Weekly",
        ResetRuleKind.Monthly => "Monthly",
        ResetRuleKind.Custom => "Custom",
        _ => "Off",
    };

    private static readonly string[] WeekdayNames = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];

    public static string WeekdayLongName(int value)
    {
        string[] names = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];
        return names[Math.Clamp(value - 1, 0, 6)];
    }

    public static string FormatInterval(double seconds)
    {
        var total = Math.Max(1, (int)Math.Round(seconds, MidpointRounding.AwayFromZero));
        var h = total / 3600;
        var m = (total % 3600) / 60;
        var s = total % 60;
        if (h > 0 && m > 0) return $"{h}h {m}m";
        if (h > 0) return $"{h}h";
        if (m > 0 && s > 0) return $"{m}m {s}s";
        if (m > 0) return $"{m}m";
        return $"{s}s";
    }
}

public sealed class TimerUnit
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; } = Guid.NewGuid();

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public TimerKind Kind { get; set; }

    [JsonPropertyName("targetSeconds")]
    public double TargetSeconds { get; set; }

    [JsonPropertyName("accumulatedSeconds")]
    public double AccumulatedSeconds { get; set; }

    [JsonPropertyName("startedAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? StartedAt { get; set; }

    [JsonPropertyName("cycleStart")]
    public DateTimeOffset CycleStart { get; set; }

    [JsonPropertyName("resetRule")]
    public ResetRule ResetRule { get; set; } = ResetRule.None();

    [JsonPropertyName("alarmFired")]
    public bool AlarmFired { get; set; }

    [JsonPropertyName("isEnabled")]
    public bool IsEnabled { get; set; }

    [JsonPropertyName("pairID")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PairID { get; set; }
}

public sealed class HistoryEntry
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; } = Guid.NewGuid();

    [JsonPropertyName("unitID")]
    public Guid UnitID { get; set; }

    [JsonPropertyName("unitName")]
    public string UnitName { get; set; } = string.Empty;

    [JsonPropertyName("resetType")]
    public ResetType ResetType { get; set; }

    [JsonPropertyName("periodStart")]
    public DateTimeOffset PeriodStart { get; set; }

    [JsonPropertyName("periodEnd")]
    public DateTimeOffset PeriodEnd { get; set; }

    [JsonPropertyName("finalElapsed")]
    public double FinalElapsed { get; set; }

    [JsonPropertyName("finalRemaining")]
    public double FinalRemaining { get; set; }
}

public sealed class AppState
{
    [JsonPropertyName("units")]
    public List<TimerUnit> Units { get; set; } = [];

    [JsonPropertyName("history")]
    public List<HistoryEntry> History { get; set; } = [];

    [JsonPropertyName("isRunning")]
    public bool IsRunning { get; set; }

    [JsonPropertyName("soundEnabled")]
    public bool SoundEnabled { get; set; } = true;

    [JsonPropertyName("hasSeeded")]
    public bool HasSeeded { get; set; }
}

public sealed class SyncEnvelope
{
    [JsonPropertyName("schema")]
    public int Schema { get; set; } = 2;

    [JsonPropertyName("updatedAt")]
    public long UpdatedAt { get; set; }

    [JsonPropertyName("changedAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ChangedAt { get; set; }

    [JsonPropertyName("deviceId")]
    public Guid DeviceId { get; set; }

    [JsonPropertyName("state")]
    public AppState State { get; set; } = new();
}

public static class TimeFormat
{
    /// <summary>Formats seconds as H:MM:SS. Negative values get a leading minus sign.</summary>
    public static string Clock(double seconds, bool alwaysSigned = false)
    {
        var negative = seconds < 0;
        double magnitude;
        if (negative)
        {
            magnitude = Math.Ceiling(-seconds);
        }
        else
        {
            magnitude = Math.Floor(seconds);
        }
        var total = (int)Math.Max(0, magnitude);
        var h = total / 3600;
        var m = (total % 3600) / 60;
        var s = total % 60;
        string prefix;
        if (negative)
        {
            prefix = "-";
        }
        else if (alwaysSigned)
        {
            prefix = "+";
        }
        else
        {
            prefix = "";
        }
        return string.Format(CultureInfo.InvariantCulture, "{0}{1}:{2:00}:{3:00}", prefix, h, m, s);
    }

    public static string Duration(double seconds)
    {
        var total = (int)Math.Max(0, Math.Round(seconds, MidpointRounding.AwayFromZero));
        var h = total / 3600;
        var m = (total % 3600) / 60;
        var s = total % 60;
        if (h > 0) return string.Format(CultureInfo.InvariantCulture, "{0}h {1:00}m {2:00}s", h, m, s);
        if (m > 0) return string.Format(CultureInfo.InvariantCulture, "{0}m {1:00}s", m, s);
        return string.Format(CultureInfo.InvariantCulture, "{0}s", s);
    }
}
