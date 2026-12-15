import Foundation

enum TimerKind: String, Codable, CaseIterable, Hashable, Sendable {
    case standaloneUp
    case standaloneDown
    case linkedUp
    case linkedDown

    init(from decoder: Decoder) throws {
        let container = try decoder.singleValueContainer()
        let raw = try container.decode(String.self)
        if raw == "linkedPair" {
            // Legacy persisted linked pairs migrate to countdown linked members.
            self = .linkedDown
        } else if let kind = TimerKind(rawValue: raw) {
            self = kind
        } else {
            throw DecodingError.dataCorruptedError(
                in: container,
                debugDescription: "Unknown TimerKind: \(raw)"
            )
        }
    }

    func encode(to encoder: Encoder) throws {
        var container = encoder.singleValueContainer()
        try container.encode(rawValue)
    }

    var label: String {
        switch self {
        case .standaloneUp: return "Countup"
        case .standaloneDown: return "Countdown"
        case .linkedUp: return "Linked Countup"
        case .linkedDown: return "Linked Countdown"
        }
    }

    var isLinked: Bool {
        switch self {
        case .standaloneUp, .standaloneDown: return false
        case .linkedUp, .linkedDown: return true
        }
    }

    var isCountdown: Bool {
        switch self {
        case .standaloneUp, .linkedUp: return false
        case .standaloneDown, .linkedDown: return true
        }
    }

    /// Coerces this kind into the linked or standalone family, preserving direction.
    func normalized(linked: Bool) -> TimerKind {
        if linked {
            return isCountdown ? .linkedDown : .linkedUp
        }
        return isCountdown ? .standaloneDown : .standaloneUp
    }

    var symbolName: String {
        switch self {
        case .standaloneUp: return "arrow.up.circle"
        case .standaloneDown: return "arrow.down.circle"
        case .linkedUp, .linkedDown: return "link.circle"
        }
    }
}

struct TimerMemberSpec: Equatable, Sendable {
    var name: String
    var kind: TimerKind
    var targetSeconds: Double
    var resetRule: ResetRule
}

enum ResetType: String, Codable, Hashable, Sendable {
    case manual
    case scheduled

    var label: String {
        switch self {
        case .manual: return "Manual"
        case .scheduled: return "Scheduled"
        }
    }
}

enum ResetRule: Codable, Equatable, Sendable {
    case none
    case daily(hour: Int, minute: Int)
    case weekly(weekday: Int, hour: Int, minute: Int)
    case monthly(day: Int, hour: Int, minute: Int)
    case custom(intervalSeconds: Double, anchor: Date)

    /// First reset strictly after `date`, or nil when no scheduled resets exist.
    func nextDue(after date: Date, calendar: Calendar = .current) -> Date? {
        switch self {
        case .none:
            return nil
        case .daily(let hour, let minute):
            let comps = DateComponents(hour: hour, minute: minute, second: 0)
            return calendar.nextDate(
                after: date,
                matching: comps,
                matchingPolicy: .nextTime,
                direction: .forward
            )
        case .weekly(let weekday, let hour, let minute):
            let comps = DateComponents(hour: hour, minute: minute, second: 0, weekday: weekday)
            return calendar.nextDate(
                after: date,
                matching: comps,
                matchingPolicy: .nextTime,
                direction: .forward
            )
        case .monthly(let day, let hour, let minute):
            var base = date
            for _ in 0..<48 {
                guard let monthStart = calendar.date(
                    from: calendar.dateComponents([.year, .month], from: base)
                ) else {
                    return nil
                }
                let daysInMonth = calendar.range(of: .day, in: .month, for: monthStart)?.count ?? 28
                let clampedDay = min(max(1, day), daysInMonth)
                var comps = calendar.dateComponents([.year, .month], from: monthStart)
                comps.day = clampedDay
                comps.hour = hour
                comps.minute = minute
                comps.second = 0
                if let candidate = calendar.date(from: comps), candidate > date {
                    return candidate
                }
                guard let nextMonth = calendar.date(byAdding: .month, value: 1, to: monthStart) else {
                    return nil
                }
                base = nextMonth
            }
            return nil
        case .custom(let intervalSeconds, let anchor):
            guard intervalSeconds >= 1 else { return nil }
            if anchor > date { return anchor }
            let delta = date.timeIntervalSince(anchor)
            let steps = floor(delta / intervalSeconds) + 1
            return anchor.addingTimeInterval(steps * intervalSeconds)
        }
    }

    var detailLabel: String {
        switch self {
        case .none:
            return "No scheduled reset"
        case .daily(let hour, let minute):
            return String(format: "Daily at %02d:%02d", hour, minute)
        case .weekly(let weekday, let hour, let minute):
            let names = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"]
            let idx = min(max(weekday - 1, 0), 6)
            return String(format: "%@ at %02d:%02d", names[idx], hour, minute)
        case .monthly(let day, let hour, let minute):
            return String(format: "Monthly on day %d at %02d:%02d", day, hour, minute)
        case .custom(let intervalSeconds, _):
            return "Every \(Self.formatInterval(intervalSeconds))"
        }
    }

    var shortLabel: String {
        switch self {
        case .none: return "Off"
        case .daily: return "Daily"
        case .weekly: return "Weekly"
        case .monthly: return "Monthly"
        case .custom: return "Custom"
        }
    }

    static func formatInterval(_ seconds: Double) -> String {
        let total = max(1, Int(seconds.rounded()))
        let h = total / 3600
        let m = (total % 3600) / 60
        let s = total % 60
        if h > 0 && m > 0 { return "\(h)h \(m)m" }
        if h > 0 { return "\(h)h" }
        if m > 0 && s > 0 { return "\(m)m \(s)s" }
        if m > 0 { return "\(m)m" }
        return "\(s)s"
    }
}

struct TimerUnit: Identifiable, Codable, Equatable, Sendable {
    var id: UUID = UUID()
    var name: String
    var kind: TimerKind
    var targetSeconds: Double
    var accumulatedSeconds: Double = 0
    var startedAt: Date? = nil
    var cycleStart: Date
    var resetRule: ResetRule = .none
    var alarmFired: Bool = false
    var isEnabled: Bool = false
    var pairID: UUID? = nil
}

struct HistoryEntry: Identifiable, Codable, Equatable, Sendable {
    var id: UUID = UUID()
    var unitID: UUID
    var unitName: String
    var resetType: ResetType
    var periodStart: Date
    var periodEnd: Date
    var finalElapsed: Double
    var finalRemaining: Double
}

struct AppState: Codable, Sendable {
    var units: [TimerUnit] = []
    var history: [HistoryEntry] = []
    var isRunning: Bool = false
    var soundEnabled: Bool = true
    var hasSeeded: Bool = false
}

enum TimeFormat {
    /// Formats seconds as H:MM:SS. Negative values get a leading minus sign.
    static func clock(_ seconds: Double, alwaysSigned: Bool = false) -> String {
        let negative = seconds < 0
        let magnitude: Double
        if negative {
            magnitude = ceil(-seconds)
        } else {
            magnitude = floor(seconds)
        }
        let total = Int(max(0, magnitude))
        let h = total / 3600
        let m = (total % 3600) / 60
        let s = total % 60
        let prefix: String
        if negative {
            prefix = "-"
        } else if alwaysSigned {
            prefix = "+"
        } else {
            prefix = ""
        }
        return String(format: "%@%d:%02d:%02d", prefix, h, m, s)
    }

    static func duration(_ seconds: Double) -> String {
        let total = Int(max(0, seconds.rounded()))
        let h = total / 3600
        let m = (total % 3600) / 60
        let s = total % 60
        if h > 0 { return String(format: "%dh %02dm %02ds", h, m, s) }
        if m > 0 { return String(format: "%dm %02ds", m, s) }
        return String(format: "%ds", s)
    }
}
