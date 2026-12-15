import Foundation
import Combine
import UserNotifications

@MainActor
final class TimerStore: ObservableObject {
    @Published private(set) var state: AppState
    @Published private(set) var activeAlarmNames: [String] = []
    @Published var showAlarmOverlay: Bool = false
    @Published private(set) var notificationAuthState: NotificationAuthState = .notDetermined

    let historyLimit = 1000

    nonisolated(unsafe) private let notificationDelegate = NotificationDelegate()
    private let alarmPlayer = AlarmPlayer()
    private var tickerTask: Task<Void, Never>?
    /// Invoked after every local state save (never after a remote apply).
    var onLocalSave: (@MainActor () -> Void)?
    private var isApplyingRemote = false
    private var launchCatchUpChanged = false

    init() {
        let loaded = Self.loadState()
        self.state = loaded ?? AppState()
        UNUserNotificationCenter.current().delegate = notificationDelegate
        if state.units.isEmpty && !state.hasSeeded {
            seed()
        } else if loaded == nil {
            save()
        }
        refreshNotificationAuthState()
        startTicker()
        launchCatchUpChanged = processCatchUp(now: Date())
    }

    /// True once if launch-time catch-up mutated state before sync was wired in,
    /// so the sync manager can mark it dirty and push it.
    func takeLaunchPendingChange() -> Bool {
        guard launchCatchUpChanged else { return false }
        launchCatchUpChanged = false
        return true
    }

    // MARK: - Persistence

    private static var stateURL: URL {
        let fileManager = FileManager.default
        let base = (try? fileManager.url(
            for: .applicationSupportDirectory,
            in: .userDomainMask,
            appropriateFor: nil,
            create: true
        )) ?? fileManager.temporaryDirectory
        let folder = base.appendingPathComponent("LiquidTimer", isDirectory: true)
        try? fileManager.createDirectory(at: folder, withIntermediateDirectories: true)
        return folder.appendingPathComponent("state.json")
    }

    private static func loadState() -> AppState? {
        guard let data = try? Data(contentsOf: stateURL) else { return nil }
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        guard let decoded = try? decoder.decode(AppState.self, from: data) else { return nil }
        return decoded
    }

    func save() {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        encoder.outputFormatting = [.prettyPrinted]
        guard let data = try? encoder.encode(state) else { return }
        try? data.write(to: Self.stateURL, options: .atomic)
        if !isApplyingRemote {
            onLocalSave?()
        }
    }

    /// Replaces the entire state with a remote snapshot without marking it dirty
    /// or notifying sync, then refreshes notifications and catch-up state.
    func applyRemote(state newState: AppState) {
        isApplyingRemote = true
        defer { isApplyingRemote = false }
        var sanitized = newState
        if !sanitized.isRunning {
            // Sanitize legacy/inconsistent remote snapshots: a stopped state never ticks.
            for index in sanitized.units.indices {
                sanitized.units[index].startedAt = nil
            }
        }
        state = sanitized
        save()
        rescheduleNotifications()
        tick(now: Date())
    }

    private func seed(now: Date = Date()) {
        let pairID = UUID()
        let screenTime = TimerUnit(
            name: "Screen Time",
            kind: .linkedDown,
            targetSeconds: 20 * 3600,
            accumulatedSeconds: 0,
            startedAt: nil,
            cycleStart: now,
            resetRule: .none,
            alarmFired: false,
            isEnabled: false,
            pairID: pairID
        )
        let violentFPS = TimerUnit(
            name: "Violent / FPS",
            kind: .linkedDown,
            targetSeconds: 5 * 3600,
            accumulatedSeconds: 0,
            startedAt: nil,
            cycleStart: now,
            resetRule: .none,
            alarmFired: false,
            isEnabled: false,
            pairID: pairID
        )
        state.units = [screenTime, violentFPS]
        state.hasSeeded = true
        save()
    }

    // MARK: - Derived timestamp truth

    func unit(withID id: UUID) -> TimerUnit? {
        state.units.first { $0.id == id }
    }

    func elapsed(for unit: TimerUnit, at date: Date) -> Double {
        let delta: Double
        if state.isRunning, let startedAt = unit.startedAt {
            delta = max(0, date.timeIntervalSince(startedAt))
        } else {
            delta = 0
        }
        return unit.accumulatedSeconds + delta
    }

    func remaining(for unit: TimerUnit, at date: Date) -> Double {
        unit.targetSeconds - elapsed(for: unit, at: date)
    }

    func isActive(_ unit: TimerUnit) -> Bool {
        state.isRunning && unit.isEnabled && unit.startedAt != nil
    }

    func unitIsLive(_ unit: TimerUnit) -> Bool {
        state.isRunning && unit.isEnabled && unit.startedAt != nil
    }

    /// Units that currently hold running time (enabled, active, started).
    var activeCount: Int {
        state.units.filter { unitIsLive($0) }.count
    }

    // MARK: - Ticker

    private func startTicker() {
        tickerTask?.cancel()
        tickerTask = Task { @MainActor [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(for: .milliseconds(250))
                guard let self else { break }
                self.tick(now: Date())
            }
        }
    }

    func tick(now: Date = Date()) {
        // Check alarms before scheduled resets so a crossing that happened earlier in
        // the cycle is still reported even if a reset is also due.
        var changed = checkAlarms(now: now, trigger: true)
        if processScheduledResets(now: now) {
            changed = true
        }
        if changed {
            save()
            rescheduleNotifications(now: now)
        }
    }

    // MARK: - Global start / stop

    func start(now: Date = Date()) {
        guard !state.isRunning else { return }
        state.isRunning = true
        for index in state.units.indices where state.units[index].isEnabled {
            if state.units[index].startedAt == nil {
                state.units[index].startedAt = now
            }
        }
        save()
        rescheduleNotifications(now: now)
        tick(now: now)
    }

    func stop(now: Date = Date()) {
        guard state.isRunning else { return }
        for index in state.units.indices {
            if let startedAt = state.units[index].startedAt {
                state.units[index].accumulatedSeconds += max(0, now.timeIntervalSince(startedAt))
                state.units[index].startedAt = nil
            }
        }
        state.isRunning = false
        save()
        rescheduleNotifications(now: now)
    }

    /// Members sharing the unit's group ID, or just the unit when standalone.
    func groupMembers(of unit: TimerUnit) -> [TimerUnit] {
        guard let pairID = unit.pairID else { return [unit] }
        let members = state.units.filter { $0.pairID == pairID }
        return members.isEmpty ? [unit] : members
    }

    // MARK: - Enable / disable (groups sync)

    func setEnabled(id: UUID, enabled: Bool, now: Date = Date()) {
        guard let anchor = state.units.first(where: { $0.id == id }) else { return }
        let targetIDs = Set(groupMembers(of: anchor).map { $0.id })
        var units = state.units
        for index in units.indices where targetIDs.contains(units[index].id) {
            if enabled {
                if !units[index].isEnabled {
                    units[index].isEnabled = true
                    if state.isRunning && units[index].startedAt == nil {
                        units[index].startedAt = now
                    }
                }
            } else {
                if let startedAt = units[index].startedAt {
                    units[index].accumulatedSeconds += max(0, now.timeIntervalSince(startedAt))
                    units[index].startedAt = nil
                }
                units[index].isEnabled = false
            }
        }
        state.units = units
        save()
        rescheduleNotifications(now: now)
    }

    // MARK: - Manual reset

    func manualReset(id: UUID, now: Date = Date()) {
        guard let anchor = state.units.first(where: { $0.id == id }) else { return }
        let targetIDs = Set(groupMembers(of: anchor).map { $0.id })
        var entries: [HistoryEntry] = []
        var units = state.units
        for index in units.indices where targetIDs.contains(units[index].id) {
            var unit = units[index]
            let elapsedNow = elapsed(for: unit, at: now)
            let remainingNow = unit.targetSeconds - elapsedNow
            entries.append(HistoryEntry(
                unitID: unit.id,
                unitName: unit.name,
                resetType: .manual,
                periodStart: unit.cycleStart,
                periodEnd: now,
                finalElapsed: elapsedNow,
                finalRemaining: remainingNow
            ))
            let active = unitIsLive(unit)
            unit.accumulatedSeconds = 0
            unit.cycleStart = now
            unit.alarmFired = false
            unit.startedAt = active ? now : nil
            units[index] = unit
        }
        state.units = units
        appendHistory(entries)
        save()
        rescheduleNotifications(now: now)
    }

    // MARK: - Manual adjust

    func adjust(id: UUID, elapsedDelta: Double, now: Date = Date()) {
        guard let anchor = state.units.first(where: { $0.id == id }) else { return }
        let currentElapsed = elapsed(for: anchor, at: now)
        let newElapsed = max(0, currentElapsed + elapsedDelta)
        let targetIDs = Set(groupMembers(of: anchor).map { $0.id })
        var units = state.units
        for index in units.indices where targetIDs.contains(units[index].id) {
            var unit = units[index]
            let live = unitIsLive(unit)
            unit.accumulatedSeconds = newElapsed
            unit.startedAt = live ? now : nil
            if unit.kind.isCountdown, newElapsed < unit.targetSeconds {
                unit.alarmFired = false
            }
            units[index] = unit
        }
        state.units = units
        save()
        rescheduleNotifications(now: now)
        tick(now: now)
    }

    // MARK: - Scheduled resets

    @discardableResult
    private func processScheduledResets(now: Date) -> Bool {
        var anyChange = false
        var entries: [HistoryEntry] = []
        var units = state.units

        // Standalone units process on their own; linked group members process as one
        // group so any member's due occurrence resets the whole group at that date.
        var groups: [[Int]] = []
        var pairGroupIndex: [UUID: Int] = [:]
        for index in units.indices {
            if let pairID = units[index].pairID {
                if let groupIndex = pairGroupIndex[pairID] {
                    groups[groupIndex].append(index)
                } else {
                    pairGroupIndex[pairID] = groups.count
                    groups.append([index])
                }
            } else {
                groups.append([index])
            }
        }

        for group in groups {
            var guardCount = 0
            while guardCount < 500 {
                let dues = group.compactMap { index -> Date? in
                    let unit = units[index]
                    guard unit.resetRule != .none else { return nil }
                    return unit.resetRule.nextDue(after: unit.cycleStart)
                }
                guard let dueDate = dues.min(), dueDate <= now else { break }
                guardCount += 1

                for index in group {
                    var unit = units[index]
                    let elapsedAtDue = unit.accumulatedSeconds + (unit.startedAt.map { max(0, dueDate.timeIntervalSince($0)) } ?? 0)
                    let remainingAtDue = unit.targetSeconds - elapsedAtDue
                    entries.append(HistoryEntry(
                        unitID: unit.id,
                        unitName: unit.name,
                        resetType: .scheduled,
                        periodStart: unit.cycleStart,
                        periodEnd: dueDate,
                        finalElapsed: elapsedAtDue,
                        finalRemaining: remainingAtDue
                    ))
                    let wasActive = state.isRunning && unit.isEnabled && unit.startedAt != nil
                    unit.accumulatedSeconds = 0
                    unit.cycleStart = dueDate
                    unit.alarmFired = false
                    unit.startedAt = wasActive ? dueDate : nil
                    units[index] = unit
                    anyChange = true
                }
            }
        }
        if anyChange {
            state.units = units
            // Groups process independently, so interleave entries chronologically
            // while keeping original selection order for entries at the same instant.
            let ordered = entries.enumerated().sorted { lhs, rhs in
                if lhs.element.periodEnd != rhs.element.periodEnd {
                    return lhs.element.periodEnd < rhs.element.periodEnd
                }
                return lhs.offset < rhs.offset
            }.map { $0.element }
            appendHistory(ordered)
        }
        return anyChange
    }

    private func appendHistory(_ entries: [HistoryEntry]) {
        guard !entries.isEmpty else { return }
        state.history.append(contentsOf: entries)
        if state.history.count > historyLimit {
            state.history.removeFirst(state.history.count - historyLimit)
        }
    }

    // MARK: - Alarms

    /// Marks countdown units that reached/passed target as fired; triggers alert when requested.
    @discardableResult
    private func checkAlarms(now: Date, trigger: Bool) -> Bool {
        var names: [String] = []
        var units = state.units
        for index in units.indices {
            let unit = units[index]
            guard unit.isEnabled, state.isRunning, unit.startedAt != nil else { continue }
            guard unit.kind.isCountdown, unit.targetSeconds > 0, !unit.alarmFired else { continue }
            let delta = unit.startedAt.map { max(0, now.timeIntervalSince($0)) } ?? 0
            let elapsedNow = unit.accumulatedSeconds + delta
            if unit.targetSeconds - elapsedNow <= 0 {
                units[index].alarmFired = true
                names.append(unit.name)
            }
        }
        guard !names.isEmpty else { return false }
        state.units = units
        if trigger {
            activateAlarm(names: names)
        }
        return true
    }

    private func activateAlarm(names: [String]) {
        activeAlarmNames = names
        showAlarmOverlay = true
        alarmPlayer.start(soundEnabled: state.soundEnabled)
    }

    func dismissAlarm() {
        showAlarmOverlay = false
        activeAlarmNames = []
        alarmPlayer.stop()
    }

    func clearHistory() {
        state.history = []
        save()
    }

    // MARK: - Editing

    func addStandalone(name: String, kind: TimerKind, targetSeconds: Double, resetRule: ResetRule, now: Date = Date()) {
        let trimmed = name.trimmingCharacters(in: .whitespacesAndNewlines)
        let normalized = kind.normalized(linked: false)
        let finalName = trimmed.isEmpty ? (normalized.isCountdown ? "Countdown" : "Timer") : trimmed
        let unit = TimerUnit(
            name: finalName,
            kind: normalized,
            targetSeconds: max(0, targetSeconds),
            accumulatedSeconds: 0,
            startedAt: nil,
            cycleStart: now,
            resetRule: resetRule,
            alarmFired: false,
            isEnabled: false,
            pairID: nil
        )
        state.units.append(unit)
        save()
    }

    /// Creates a linked group with a fresh group ID. Requires at least 2 members.
    func addGroup(members: [TimerMemberSpec], now: Date = Date()) {
        var specs = members
        while specs.count < 2 {
            specs.append(TimerMemberSpec(
                name: "Member \(specs.count + 1)",
                kind: .linkedDown,
                targetSeconds: 0,
                resetRule: .none
            ))
        }
        let groupID = UUID()
        let units = specs.enumerated().map { index, spec -> TimerUnit in
            let trimmed = spec.name.trimmingCharacters(in: .whitespacesAndNewlines)
            return TimerUnit(
                name: trimmed.isEmpty ? "Member \(index + 1)" : trimmed,
                kind: spec.kind.normalized(linked: true),
                targetSeconds: max(0, spec.targetSeconds),
                accumulatedSeconds: 0,
                startedAt: nil,
                cycleStart: now,
                resetRule: spec.resetRule,
                alarmFired: false,
                isEnabled: false,
                pairID: groupID
            )
        }
        state.units.append(contentsOf: units)
        save()
    }

    /// Adds a member to an existing group, aligned with the group's current state and elapsed time.
    func addGroupMember(groupID: UUID, spec: TimerMemberSpec, now: Date = Date()) {
        let members = state.units.filter { $0.pairID == groupID }
        guard let first = members.first else { return }
        let trimmed = spec.name.trimmingCharacters(in: .whitespacesAndNewlines)
        let finalName = trimmed.isEmpty ? "Member \(members.count + 1)" : trimmed
        let enabled = first.isEnabled
        let groupElapsed = elapsed(for: first, at: now)
        let unit = TimerUnit(
            name: finalName,
            kind: spec.kind.normalized(linked: true),
            targetSeconds: max(0, spec.targetSeconds),
            accumulatedSeconds: groupElapsed,
            startedAt: (state.isRunning && enabled) ? now : nil,
            cycleStart: now,
            resetRule: spec.resetRule,
            alarmFired: false,
            isEnabled: enabled,
            pairID: groupID
        )
        state.units.append(unit)
        save()
        rescheduleNotifications(now: now)
    }

    func updateUnit(
        id: UUID,
        name: String,
        kind: TimerKind,
        targetSeconds: Double,
        resetRule: ResetRule,
        now: Date = Date()
    ) {
        guard let index = state.units.firstIndex(where: { $0.id == id }) else { return }
        let isGroupMember = state.units[index].pairID != nil
        let normalized = kind.normalized(linked: isGroupMember)
        let trimmed = name.trimmingCharacters(in: .whitespacesAndNewlines)
        state.units[index].name = trimmed.isEmpty ? state.units[index].name : trimmed
        if state.units[index].kind != normalized {
            state.units[index].kind = normalized
            state.units[index].alarmFired = false
        }
        let newTarget = max(0, targetSeconds)
        if state.units[index].targetSeconds != newTarget {
            state.units[index].targetSeconds = newTarget
            state.units[index].alarmFired = false
        }
        if state.units[index].resetRule != resetRule {
            state.units[index].resetRule = resetRule
            // New schedules apply from now; avoids retroactive catch-up history
            // for occurrences that predate the rule change.
            state.units[index].cycleStart = now
        }
        save()
        tick(now: now)
        rescheduleNotifications(now: now)
    }

    /// Removes a single member from a linked group, keeping at least 2 members.
    func removeMember(id: UUID) {
        guard let unit = state.units.first(where: { $0.id == id }), let groupID = unit.pairID else { return }
        let members = state.units.filter { $0.pairID == groupID }
        guard members.count > 2 else { return }
        state.units.removeAll { $0.id == id }
        save()
        rescheduleNotifications()
    }

    func deleteUnit(id: UUID) {
        guard let unit = state.units.first(where: { $0.id == id }) else { return }
        var idsToRemove: Set<UUID> = [id]
        if let pairID = unit.pairID {
            idsToRemove.formUnion(state.units.filter { $0.pairID == pairID }.map { $0.id })
        }
        state.units.removeAll { idsToRemove.contains($0.id) }
        save()
        rescheduleNotifications()
    }

    func pairPartner(of unit: TimerUnit) -> TimerUnit? {
        groupMembers(of: unit).first { $0.id != unit.id }
    }

    // MARK: - Settings

    func setSoundEnabled(_ enabled: Bool) {
        state.soundEnabled = enabled
        if !enabled && showAlarmOverlay {
            alarmPlayer.stop()
        }
        save()
        rescheduleNotifications()
    }

    // MARK: - Lifecycle

    func handleForeground(now: Date = Date()) {
        refreshNotificationAuthState()
        processCatchUp(now: now)
    }

    func handleBackground(now: Date = Date()) {
        save()
        rescheduleNotifications(now: now)
    }

    @discardableResult
    func processCatchUp(now: Date = Date()) -> Bool {
        var changed = checkAlarms(now: now, trigger: true)
        if processScheduledResets(now: now) {
            changed = true
        }
        if changed {
            save()
        }
        rescheduleNotifications(now: now)
        return changed
    }

    // MARK: - Notifications

    func requestNotificationAuthorization() {
        let center = UNUserNotificationCenter.current()
        center.requestAuthorization(options: [.alert, .sound, .badge]) { [weak self] _, _ in
            Task { @MainActor in
                self?.refreshNotificationAuthState()
            }
        }
    }

    func refreshNotificationAuthState() {
        let center = UNUserNotificationCenter.current()
        center.getNotificationSettings { [weak self] settings in
            let mapped = NotificationAuthState.from(settings.authorizationStatus)
            Task { @MainActor in
                self?.notificationAuthState = mapped
            }
        }
    }

    /// Rebuilds pending deadline notifications from current timestamp state.
    func rescheduleNotifications(now: Date = Date()) {
        let center = UNUserNotificationCenter.current()
        center.removeAllPendingNotificationRequests()
        guard state.isRunning else { return }
        if notificationAuthState == .notDetermined {
            requestNotificationAuthorization()
        }
        let contentSound: UNNotificationSound? = state.soundEnabled ? .default : nil
        for unit in state.units {
            guard unit.isEnabled, unit.startedAt != nil, unit.kind.isCountdown else { continue }
            guard unit.targetSeconds > 0, !unit.alarmFired else { continue }
            let elapsedNow = elapsed(for: unit, at: now)
            let remainingNow = unit.targetSeconds - elapsedNow
            guard remainingNow > 0 else { continue }
            let content = UNMutableNotificationContent()
            content.title = "Time's Up — \(unit.name)"
            content.body = "\(unit.name) reached its target."
            content.sound = contentSound
            content.interruptionLevel = .timeSensitive
            let trigger = UNTimeIntervalNotificationTrigger(
                timeInterval: max(1, remainingNow),
                repeats: false
            )
            let request = UNNotificationRequest(
                identifier: "deadline-\(unit.id.uuidString)",
                content: content,
                trigger: trigger
            )
            center.add(request) { _ in }
        }
    }
}
