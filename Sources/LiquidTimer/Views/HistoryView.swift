import SwiftUI

struct HistoryView: View {
    @EnvironmentObject private var store: TimerStore

    private var entriesNewestFirst: [HistoryEntry] {
        Array(store.state.history.reversed())
    }

    var body: some View {
        NavigationStack {
            ScrollView {
                LazyVStack(spacing: 14) {
                    if entriesNewestFirst.isEmpty {
                        emptyState
                    } else {
                        ForEach(entriesNewestFirst) { entry in
                            HistoryRow(entry: entry)
                        }
                    }
                }
                .padding(.horizontal, 16)
                .padding(.top, 8)
                .padding(.bottom, 28)
            }
            .scrollContentBackground(.hidden)
            .background(Color.clear)
            .navigationTitle("History")
            .toolbar {
                if !store.state.history.isEmpty {
                    ToolbarItem(placement: .topBarTrailing) {
                        Button(role: .destructive) {
                            store.clearHistory()
                        } label: {
                            Label("Clear History", systemImage: "trash")
                        }
                        .buttonStyle(.glass)
                    }
                }
            }
        }
    }

    private var emptyState: some View {
        VStack(spacing: 12) {
            Image(systemName: "clock.arrow.circlepath")
                .font(.system(size: 44, weight: .semibold))
                .foregroundStyle(.cyan)
            Text("No History Yet")
                .font(.title2.weight(.bold))
            Text("Manual and scheduled resets are recorded here with their final elapsed and remaining times.")
                .font(.subheadline)
                .foregroundStyle(.secondary)
                .multilineTextAlignment(.center)
        }
        .padding(28)
        .frame(maxWidth: .infinity)
        .glassEffect(
            .regular.tint(Color.cyan.opacity(0.18)),
            in: RoundedRectangle(cornerRadius: 24, style: .continuous)
        )
        .padding(.top, 60)
    }
}

struct HistoryRow: View {
    let entry: HistoryEntry

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .center, spacing: 8) {
                Text(entry.unitName)
                    .font(.system(size: 18, weight: .bold, design: .rounded))
                    .lineLimit(1)
                Spacer(minLength: 8)
                Text(entry.resetType.label)
                    .font(.caption2.weight(.bold))
                    .foregroundStyle(entry.resetType == .manual ? Color.cyan : Color.purple)
                    .padding(.horizontal, 8)
                    .padding(.vertical, 3)
                    .background(
                        (entry.resetType == .manual ? Color.cyan : Color.purple).opacity(0.16),
                        in: Capsule()
                    )
            }

            VStack(alignment: .leading, spacing: 3) {
                Label("\(entry.periodStart.formatted(date: .abbreviated, time: .shortened)) → \(entry.periodEnd.formatted(date: .abbreviated, time: .shortened))", systemImage: "calendar")
                    .font(.caption.weight(.medium))
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
                    .minimumScaleFactor(0.75)
            }

            HStack(spacing: 14) {
                VStack(alignment: .leading, spacing: 2) {
                    Text("Final Elapsed")
                        .font(.caption2.weight(.semibold))
                        .foregroundStyle(.secondary)
                    Text(TimeFormat.clock(entry.finalElapsed))
                        .font(.system(.subheadline, design: .monospaced).weight(.bold))
                }
                VStack(alignment: .leading, spacing: 2) {
                    Text("Final Remaining")
                        .font(.caption2.weight(.semibold))
                        .foregroundStyle(.secondary)
                    Text(TimeFormat.clock(entry.finalRemaining))
                        .font(.system(.subheadline, design: .monospaced).weight(.bold))
                        .foregroundStyle(entry.finalRemaining < 0 ? Color.red : Color.primary)
                }
                Spacer(minLength: 0)
            }
        }
        .padding(16)
        .frame(maxWidth: .infinity, alignment: .leading)
        .glassEffect(
            .regular.tint(Color.cyan.opacity(0.16)),
            in: RoundedRectangle(cornerRadius: 22, style: .continuous)
        )
    }
}
