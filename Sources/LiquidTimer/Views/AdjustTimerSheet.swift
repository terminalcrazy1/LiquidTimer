import SwiftUI

struct AdjustTimerSheet: View {
    @EnvironmentObject private var store: TimerStore
    @Environment(\.dismiss) private var dismiss

    let unitID: UUID

    @State private var isAdd = true
    @State private var hours = 0
    @State private var minutes = 0
    @State private var seconds = 0

    private var deltaSeconds: Double {
        Double(max(0, hours * 3600 + minutes * 60 + seconds))
    }

    private var signedDisplayedDelta: Double {
        isAdd ? deltaSeconds : -deltaSeconds
    }

    var body: some View {
        TimelineView(.periodic(from: .now, by: 0.25)) { context in
            content(at: context.date)
        }
    }

    @ViewBuilder
    private func content(at date: Date) -> some View {
        NavigationStack {
            ZStack {
                AmbientBackground()
                if let unit = store.unit(withID: unitID) {
                    ScrollView {
                        sheetContent(for: unit, at: date)
                            .padding(.horizontal, 16)
                            .padding(.top, 8)
                            .padding(.bottom, 24)
                    }
                    .scrollContentBackground(.hidden)
                } else {
                    Text("Timer no longer exists.")
                        .foregroundStyle(.secondary)
                }
            }
            .navigationTitle("Adjust Timer")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("Cancel") { dismiss() }
                }
                ToolbarItem(placement: .confirmationAction) {
                    Button("Apply") { apply() }
                        .fontWeight(.semibold)
                        .disabled(unit(for: date) == nil || deltaSeconds <= 0)
                }
            }
        }
    }

    private func unit(for date: Date) -> TimerUnit? {
        store.unit(withID: unitID)
    }

    private func effectiveElapsedDelta(for unit: TimerUnit) -> Double {
        if unit.kind.isCountdown {
            // Displayed value for countdowns is remaining: adding remaining reduces elapsed.
            return -signedDisplayedDelta
        }
        return signedDisplayedDelta
    }

    @ViewBuilder
    private func sheetContent(for unit: TimerUnit, at date: Date) -> some View {
        let elapsedNow = store.elapsed(for: unit, at: date)
        let remainingNow = unit.targetSeconds - elapsedNow
        let displayedNow = unit.kind.isCountdown ? remainingNow : elapsedNow
        let elapsedDelta = unit.kind.isCountdown ? -signedDisplayedDelta : signedDisplayedDelta
        let previewElapsed = max(0, elapsedNow + elapsedDelta)
        let previewValue = unit.kind.isCountdown ? unit.targetSeconds - previewElapsed : previewElapsed

        VStack(alignment: .leading, spacing: 16) {
            VStack(alignment: .leading, spacing: 6) {
                Text(unit.name)
                    .font(.system(size: 20, weight: .bold, design: .rounded))
                    .lineLimit(1)
                Text("Current \(unit.kind.isCountdown ? "remaining" : "elapsed")")
                    .font(.caption.weight(.medium))
                    .foregroundStyle(.secondary)
                Text(TimeFormat.clock(displayedNow))
                    .font(.system(size: 40, weight: .bold, design: .monospaced))
                    .foregroundStyle(unit.kind.isCountdown && remainingNow <= 0 ? Color.red : Color.primary)
                    .minimumScaleFactor(0.5)
                    .lineLimit(1)
            }

            Picker("Adjustment", selection: $isAdd) {
                Text("Add").tag(true)
                Text("Subtract").tag(false)
            }
            .pickerStyle(.segmented)

            VStack(spacing: 10) {
                Stepper("Hours \(hours)", value: $hours, in: 0...99)
                Stepper("Minutes \(minutes)", value: $minutes, in: 0...59)
                Stepper("Seconds \(seconds)", value: $seconds, in: 0...59)
            }

            VStack(alignment: .leading, spacing: 6) {
                Text("Result preview")
                    .font(.caption.weight(.semibold))
                    .foregroundStyle(.secondary)
                Text(TimeFormat.clock(previewValue))
                    .font(.system(size: 34, weight: .bold, design: .monospaced))
                    .foregroundStyle(unit.kind.isCountdown && previewValue <= 0 ? Color.red : Color.primary)
                    .minimumScaleFactor(0.5)
                    .lineLimit(1)
                Text(unit.kind.isCountdown ? "Resulting remaining" : "Resulting elapsed")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
            .padding(14)
            .frame(maxWidth: .infinity, alignment: .leading)
            .glassEffect(
                .regular.tint(Color.cyan.opacity(0.18)),
                in: RoundedRectangle(cornerRadius: 18, style: .continuous)
            )
        }
        .padding(18)
        .frame(maxWidth: .infinity, alignment: .leading)
        .glassEffect(
            .regular.tint(Color.cyan.opacity(0.22)),
            in: RoundedRectangle(cornerRadius: 24, style: .continuous)
        )

        Text("Adjusts the current value without resetting; cycle start and history are unchanged. Linked group members change together. Countdowns clamp elapsed at zero, and alarms re-arm when brought back under target.")
            .font(.footnote)
            .foregroundStyle(.secondary)
            .padding(.top, 4)
    }

    private func apply() {
        guard let unit = store.unit(withID: unitID), deltaSeconds > 0 else { return }
        let elapsedDelta = effectiveElapsedDelta(for: unit)
        store.adjust(id: unitID, elapsedDelta: elapsedDelta, now: Date())
        dismiss()
    }
}
