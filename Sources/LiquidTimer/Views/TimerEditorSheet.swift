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

struct UnitDraft: Equatable {
    var name: String = ""
    var hours: Int = 0
    var minutes: Int = 0
    var seconds: Int = 0
    var rule: ResetRuleDraft = ResetRuleDraft()

    var targetSeconds: Double {
        Double(max(0, hours * 3600 + minutes * 60 + seconds))
    }

    init() {}

    init(unit: TimerUnit) {
        name = unit.name
        let total = max(0, Int(unit.targetSeconds.rounded()))
        hours = total / 3600
        minutes = (total % 3600) / 60
        seconds = total % 60
        rule = ResetRuleDraft(rule: unit.resetRule)
    }
}

struct TimerEditorSheet: View {
    @EnvironmentObject private var store: TimerStore
    @Environment(\.dismiss) private var dismiss

    let mode: TimerEditorMode

    @State private var kind: TimerKind = .standaloneDown
    @State private var firstDraft = UnitDraft()
    @State private var secondDraft = UnitDraft()
    @State private var loaded = false
    @State private var editingFirst: TimerUnit?
    @State private var editingSecond: TimerUnit?
    @State private var showDeleteConfirmation = false

    private var isEditing: Bool {
        if case .edit = mode { return true }
        return false
    }

    private var isPair: Bool {
        kind == .linkedPair
    }

    var body: some View {
        NavigationStack {
            ZStack {
                AmbientBackground()
                Form {
                    if !isEditing {
                        Section("Type") {
                            Picker("Timer Type", selection: $kind) {
                                ForEach(TimerKind.allCases, id: \.self) { option in
                                    Label(option.label, systemImage: option.symbolName).tag(option)
                                }
                            }
                            .pickerStyle(.segmented)
                        }
                    }

                    if isPair {
                        Section("First Timer") {
                            UnitFieldsView(draft: $firstDraft, isPair: true)
                        }
                    } else {
                        Section("Timer") {
                            UnitFieldsView(draft: $firstDraft, isPair: false)
                        }
                    }

                    if isPair {
                        Section("Second Timer") {
                            UnitFieldsView(draft: $secondDraft, isPair: true)
                        }
                    }

                    Section("Scheduled Reset") {
                        ruleEditor($firstDraft.rule)
                    }

                    if isPair {
                        Section("Second Timer Scheduled Reset") {
                            ruleEditor($secondDraft.rule)
                        }
                    }

                    if isEditing {
                        Section {
                            Button(role: .destructive) {
                                showDeleteConfirmation = true
                            } label: {
                                Label(isPair ? "Delete Linked Pair" : "Delete Timer", systemImage: "trash")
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
                isPair ? "Delete Linked Pair" : "Delete Timer",
                isPresented: $showDeleteConfirmation,
                titleVisibility: .visible
            ) {
                Button("Delete", role: .destructive) {
                    if let id = editingFirst?.id {
                        store.deleteUnit(id: id)
                    }
                    dismiss()
                }
                Button("Cancel", role: .cancel) {}
            } message: {
                Text(isPair
                     ? "This removes both linked timers and cancels their pending notifications."
                     : "This removes the timer and cancels its pending notifications.")
            }
        }
    }

    private func loadIfNeeded() {
        guard !loaded else { return }
        loaded = true
        guard case .edit(let id) = mode, let unit = store.unit(withID: id) else { return }
        editingFirst = unit
        kind = unit.kind
        firstDraft = UnitDraft(unit: unit)
        if let partner = store.pairPartner(of: unit) {
            editingSecond = partner
            secondDraft = UnitDraft(unit: partner)
        } else {
            kind = unit.kind == .linkedPair ? .standaloneDown : unit.kind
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
        let firstRule = firstDraft.rule.toRule()
        let secondRule = secondDraft.rule.toRule()

        switch mode {
        case .add:
            if kind == .linkedPair {
                store.addPair(
                    firstName: firstDraft.name,
                    firstTargetSeconds: firstDraft.targetSeconds,
                    firstRule: firstRule,
                    secondName: secondDraft.name,
                    secondTargetSeconds: secondDraft.targetSeconds,
                    secondRule: secondRule
                )
            } else {
                store.addStandalone(
                    name: firstDraft.name,
                    kind: kind,
                    targetSeconds: firstDraft.targetSeconds,
                    resetRule: firstRule
                )
            }
        case .edit:
            if let first = editingFirst {
                store.updateUnit(
                    id: first.id,
                    name: firstDraft.name,
                    targetSeconds: firstDraft.targetSeconds,
                    resetRule: firstRule
                )
            }
            if let second = editingSecond {
                store.updateUnit(
                    id: second.id,
                    name: secondDraft.name,
                    targetSeconds: secondDraft.targetSeconds,
                    resetRule: secondRule
                )
            }
        }
        dismiss()
    }
}

struct UnitFieldsView: View {
    @Binding var draft: UnitDraft
    let isPair: Bool

    var body: some View {
        TextField(LocalizedStringKey(isPair ? "Timer Name" : "Name"), text: $draft.name)
            .textInputAutocapitalization(.words)
            .autocorrectionDisabled(false)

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
