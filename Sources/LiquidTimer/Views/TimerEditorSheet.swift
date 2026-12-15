import SwiftUI

enum TimerEditorMode {
    case add
    case edit(UUID)
}

enum RuleKind: String, CaseIterable, Identifiable, Hashable, Sendable {
    case none
    case daily
    case weekly
    case monthly
    case custom

    var id: String { rawValue }

    var label: String {
        switch self {
        case .none: return "None"
        case .daily: return "Daily"
        case .weekly: return "Weekly"
        case .monthly: return "Monthly"
        case .custom: return "Custom Interval"
        }
    }
}

struct ResetRuleDraft: Equatable {
    var kind: RuleKind = .none
    var hour: Int = 0
    var minute: Int = 0
    var weekday: Int = 1
    var day: Int = 1
    var intervalHours: Int = 0
    var intervalMinutes: Int = 0
    var intervalSeconds: Int = 0
    var anchor: Date = Date()

    init() {}

    init(rule: ResetRule) {
        switch rule {
        case .none:
            kind = .none
        case .daily(let hour, let minute):
            kind = .daily
            self.hour = hour
            self.minute = minute
        case .weekly(let weekday, let hour, let minute):
            kind = .weekly
            self.weekday = weekday
            self.hour = hour
            self.minute = minute
        case .monthly(let day, let hour, let minute):
            kind = .monthly
            self.day = day
            self.hour = hour
            self.minute = minute
        case .custom(let intervalSeconds, let anchor):
            kind = .custom
            let total = max(1, Int(intervalSeconds.rounded()))
            intervalHours = total / 3600
            intervalMinutes = (total % 3600) / 60
            self.intervalSeconds = total % 60
            self.anchor = anchor
        }
    }

    var intervalTotalSeconds: Double {
        Double(max(1, intervalHours * 3600 + intervalMinutes * 60 + intervalSeconds))
    }

    func toRule() -> ResetRule {
        switch kind {
        case .none:
            return .none
        case .daily:
            return .daily(hour: hour, minute: minute)
        case .weekly:
            return .weekly(weekday: weekday, hour: hour, minute: minute)
        case .monthly:
            return .monthly(day: day, hour: hour, minute: minute)
        case .custom:
            return .custom(intervalSeconds: intervalTotalSeconds, anchor: anchor)
        }
    }
}

struct UnitDraft: Identifiable, Equatable {
    var id: UUID = UUID()
    var originalID: UUID? = nil
    var name: String = ""
    var isCountdown: Bool = true
    var hours: Int = 0
    var minutes: Int = 0
    var seconds: Int = 0
    var rule: ResetRuleDraft = ResetRuleDraft()

    var targetSeconds: Double {
        Double(max(0, hours * 3600 + minutes * 60 + seconds))
    }

    init(isCountdown: Bool = true) {
        self.isCountdown = isCountdown
    }

    init(unit: TimerUnit) {
        originalID = unit.id
        name = unit.name
        isCountdown = unit.kind.isCountdown
        let total = max(0, Int(unit.targetSeconds.rounded()))
        hours = total / 3600
        minutes = (total % 3600) / 60
        seconds = total % 60
        rule = ResetRuleDraft(rule: unit.resetRule)
    }

    func kind(linked: Bool) -> TimerKind {
        if linked {
            return isCountdown ? .linkedDown : .linkedUp
        }
        return isCountdown ? .standaloneDown : .standaloneUp
    }

    func memberSpec(linked: Bool) -> TimerMemberSpec {
        TimerMemberSpec(
            name: name,
            kind: kind(linked: linked),
            targetSeconds: targetSeconds,
            resetRule: rule.toRule()
        )
    }
}

struct TimerEditorSheet: View {
    @EnvironmentObject private var store: TimerStore
    @Environment(\.dismiss) private var dismiss

    let mode: TimerEditorMode

    @State private var isLinkedGroup = false
    @State private var originalGroupID: UUID?
    @State private var drafts: [UnitDraft] = [UnitDraft()]
    @State private var loaded = false
    @State private var showDeleteConfirmation = false

    private var isEditing: Bool {
        if case .edit = mode { return true }
        return false
    }

    private var deleteLabel: String {
        isLinkedGroup ? "Delete Linked Group" : "Delete Timer"
    }

    private var deletionTargetID: UUID? {
        if case .edit(let id) = mode { return id }
        return drafts.compactMap(\.originalID).first
    }

    var body: some View {
        NavigationStack {
            ZStack {
                AmbientBackground()
                Form {
                    if !isEditing {
                        Section("Type") {
                            Picker("Timer Type", selection: Binding(
                                get: { isLinkedGroup },
                                set: { setLinked($0) }
                            )) {
                                Text("Standalone").tag(false)
                                Text("Linked Group").tag(true)
                            }
                            .pickerStyle(.segmented)
                        }
                    }

                    ForEach($drafts) { $draft in
                        Section {
                            UnitFieldsView(draft: $draft, isGroupMember: isLinkedGroup)
                            if isLinkedGroup && drafts.count > 2 {
                                Button(role: .destructive) {
                                    removeDraft(id: $draft.wrappedValue.id)
                                } label: {
                                    Label("Remove Member", systemImage: "minus.circle")
                                }
                            }
                        } header: {
                            Text(sectionHeader(for: $draft.wrappedValue))
                        }

                        Section(isLinkedGroup ? "\(sectionHeader(for: $draft.wrappedValue)) Scheduled Reset" : "Scheduled Reset") {
                            ruleEditor($draft.rule)
                        }
                    }

                    if isLinkedGroup {
                        Section {
                            Button {
                                addMemberDraft()
                            } label: {
                                Label("Add Member", systemImage: "plus.circle")
                            }
                        }
                    }

                    if isEditing {
                        Section {
                            Button(role: .destructive) {
                                showDeleteConfirmation = true
                            } label: {
                                Label(deleteLabel, systemImage: "trash")
                            }
                        }
                    }

                    Section {
                        Text("Target is used as the countdown goal. Resets clear elapsed time and record a history entry. Start and Stop are global controls on the Timers tab.")
                            .font(.footnote)
                            .foregroundStyle(.secondary)
                    }
                }
                .scrollContentBackground(.hidden)
            }
            .navigationTitle(isEditing ? "Edit Timer" : "New Timer")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("Cancel") { dismiss() }
                }
                ToolbarItem(placement: .confirmationAction) {
                    Button("Save") { save() }
                        .fontWeight(.semibold)
                }
            }
            .onAppear {
                loadIfNeeded()
            }
            .confirmationDialog(
                deleteLabel,
                isPresented: $showDeleteConfirmation,
                titleVisibility: .visible
            ) {
                Button("Delete", role: .destructive) {
                    if let id = deletionTargetID {
                        store.deleteUnit(id: id)
                    }
                    dismiss()
                }
                Button("Cancel", role: .cancel) {}
            } message: {
                Text(deleteConfirmationMessage)
            }
        }
    }

    private var deleteConfirmationMessage: String {
        if isLinkedGroup {
            return "This removes all \(drafts.count) linked timers and cancels their pending notifications."
        }
        return "This removes the timer and cancels its pending notifications."
    }

    private func sectionHeader(for draft: UnitDraft) -> String {
        if !isLinkedGroup { return "Timer" }
        let index = drafts.firstIndex { $0.id == draft.id } ?? 0
        return "Member \(index + 1)"
    }

    private func setLinked(_ linked: Bool) {
        guard linked != isLinkedGroup else { return }
        isLinkedGroup = linked
        if linked {
            while drafts.count < 2 {
                drafts.append(UnitDraft())
            }
        } else if drafts.count > 1 {
            drafts = [drafts[0]]
        }
    }

    private func addMemberDraft() {
        drafts.append(UnitDraft())
    }

    private func removeDraft(id: UUID) {
        guard drafts.count > 2 else { return }
        drafts.removeAll { $0.id == id }
    }

    private func loadIfNeeded() {
        guard !loaded else { return }
        loaded = true
        guard case .edit(let id) = mode, let unit = store.unit(withID: id) else { return }
        if unit.kind.isLinked || unit.pairID != nil {
            isLinkedGroup = true
            originalGroupID = unit.pairID
            let members = store.groupMembers(of: unit)
            drafts = members.map { UnitDraft(unit: $0) }
            while drafts.count < 2 {
                drafts.append(UnitDraft())
            }
        } else {
            isLinkedGroup = false
            originalGroupID = nil
            drafts = [UnitDraft(unit: unit)]
        }
    }

    @ViewBuilder
    private func ruleEditor(_ draft: Binding<ResetRuleDraft>) -> some View {
        Picker("Rule", selection: draft.kind) {
            ForEach(RuleKind.allCases) { option in
                Text(option.label).tag(option)
            }
        }

        switch draft.wrappedValue.kind {
        case .none:
            Text("No scheduled resets. Only manual resets apply.")
                .font(.footnote)
                .foregroundStyle(.secondary)
        case .daily:
            timePickers(draft)
        case .weekly:
            Picker("Weekday", selection: draft.weekday) {
                ForEach(1...7, id: \.self) { value in
                    Text(weekdayName(value)).tag(value)
                }
            }
            timePickers(draft)
        case .monthly:
            Stepper("Day \(draft.wrappedValue.day)", value: draft.day, in: 1...31)
            timePickers(draft)
        case .custom:
            Stepper("Hours \(draft.wrappedValue.intervalHours)", value: draft.intervalHours, in: 0...99)
            Stepper("Minutes \(draft.wrappedValue.intervalMinutes)", value: draft.intervalMinutes, in: 0...59)
            Stepper("Seconds \(draft.wrappedValue.intervalSeconds)", value: draft.intervalSeconds, in: 0...59)
            Text("Resets every \(ResetRule.formatInterval(draft.wrappedValue.intervalTotalSeconds))")
                .font(.footnote)
                .foregroundStyle(.secondary)
        }
    }

    @ViewBuilder
    private func timePickers(_ draft: Binding<ResetRuleDraft>) -> some View {
        Stepper(LocalizedStringKey(String(format: "Hour %02d", draft.wrappedValue.hour)), value: draft.hour, in: 0...23)
        Stepper(LocalizedStringKey(String(format: "Minute %02d", draft.wrappedValue.minute)), value: draft.minute, in: 0...59)
    }

    private func weekdayName(_ value: Int) -> String {
        let names = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"]
        let index = min(max(value - 1, 0), 6)
        return names[index]
    }

    private func save() {
        let now = Date()
        switch mode {
        case .add:
            if isLinkedGroup {
                store.addGroup(
                    members: drafts.map { $0.memberSpec(linked: true) },
                    now: now
                )
            } else if let draft = drafts.first {
                store.addStandalone(
                    name: draft.name,
                    kind: draft.kind(linked: false),
                    targetSeconds: draft.targetSeconds,
                    resetRule: draft.rule.toRule(),
                    now: now
                )
            }
        case .edit:
            saveEdits(now: now)
        }
        dismiss()
    }

    private func saveEdits(now: Date) {
        if !isLinkedGroup {
            guard let draft = drafts.first, let originalID = draft.originalID else { return }
            store.updateUnit(
                id: originalID,
                name: draft.name,
                kind: draft.kind(linked: false),
                targetSeconds: draft.targetSeconds,
                resetRule: draft.rule.toRule(),
                now: now
            )
            return
        }

        let groupID = originalGroupID ?? drafts
            .compactMap(\.originalID)
            .compactMap { store.unit(withID: $0)?.pairID }
            .first
        var existingIDs: Set<UUID> = []
        if let groupID {
            existingIDs = Set(store.state.units.filter { $0.pairID == groupID }.map { $0.id })
        }

        // Update existing members first.
        for draft in drafts {
            guard let originalID = draft.originalID else { continue }
            store.updateUnit(
                id: originalID,
                name: draft.name,
                kind: draft.kind(linked: true),
                targetSeconds: draft.targetSeconds,
                resetRule: draft.rule.toRule(),
                now: now
            )
        }

        // Add newly created members to the same group.
        if let groupID {
            for draft in drafts where draft.originalID == nil {
                store.addGroupMember(
                    groupID: groupID,
                    spec: draft.memberSpec(linked: true),
                    now: now
                )
            }
        }

        // Remove members that were dropped from the editor.
        let keptIDs = Set(drafts.compactMap(\.originalID))
        for removedID in existingIDs.subtracting(keptIDs) {
            store.removeMember(id: removedID)
        }
    }
}

struct UnitFieldsView: View {
    @Binding var draft: UnitDraft
    let isGroupMember: Bool

    var body: some View {
        TextField(LocalizedStringKey(isGroupMember ? "Member Name" : "Name"), text: $draft.name)
            .textInputAutocapitalization(.words)
            .autocorrectionDisabled(false)

        Picker("Direction", selection: $draft.isCountdown) {
            Text("Countup").tag(false)
            Text("Countdown").tag(true)
        }
        .pickerStyle(.segmented)

        Stepper("Hours \(draft.hours)", value: $draft.hours, in: 0...99)
        Stepper("Minutes \(draft.minutes)", value: $draft.minutes, in: 0...59)
        Stepper("Seconds \(draft.seconds)", value: $draft.seconds, in: 0...59)

        HStack {
            Text("Target")
                .foregroundStyle(.secondary)
            Spacer()
            Text(TimeFormat.duration(draft.targetSeconds))
                .font(.system(.body, design: .monospaced).weight(.semibold))
                .foregroundStyle(.cyan)
        }
    }
}
